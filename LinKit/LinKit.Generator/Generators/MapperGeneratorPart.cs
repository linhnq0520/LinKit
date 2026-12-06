using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace LinKit.Generator.Generators;

internal sealed record ForMemberRule(
    string DestinationMember,
    string? SourceExpression,
    bool Ignore = false,
    HashSet<string>? ExtraNamespaces = null
);

internal sealed record MapConfig(
    INamedTypeSymbol SourceSymbol,
    INamedTypeSymbol DestSymbol,
    List<ForMemberRule> Rules
);

internal sealed record MapConfigWithDiags(MapConfig Config, ImmutableArray<Diagnostic> Diagnostics);

internal sealed record MapperInfo(
    string Namespace,
    string SourceType,
    string DestType,
    string DestShortName,
    IReadOnlyList<string> ConstructorArgs,
    IReadOnlyList<(string Name, string Expr)> InitOnlyAssignments,
    IReadOnlyList<(string Name, string Expr)> SettableAssignments,
    HashSet<string> ExtraNamespaces
);

public static class MapperGeneratorPart
{
    private const string MapperContextAttr = "LinKit.Core.Mapping.MapperContextAttribute";

    private static readonly DiagnosticDescriptor InvalidMappingConfiguration = new(
        id: "LKM002",
        title: "Invalid mapping configuration",
        messageFormat: "Invalid mapping configuration: {0}",
        category: "Mapping",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true
    );

    public static void Initialize(
        IncrementalGeneratorInitializationContext context,
        IncrementalValueProvider<string> generatedNamespace)
    {
        var mapConfigsPerClass = context.SyntaxProvider.ForAttributeWithMetadataName(
            MapperContextAttr,
            static (node, _) => node is ClassDeclarationSyntax,
            static (ctx, _) =>
            {
                var classSyntax = (ClassDeclarationSyntax)ctx.TargetNode;
                SemanticModel model = ctx.SemanticModel;
                if (ctx.TargetSymbol is not INamedTypeSymbol classSymbol)
                        return (Namespace: "", Configs: ImmutableArray<MapConfigWithDiags>.Empty);

                    string classNamespace = classSymbol.ContainingNamespace.IsGlobalNamespace
                        ? ""
                        : classSymbol.ContainingNamespace.ToDisplayString();

                    var configureMethodSyntax = classSyntax
                        .Members.OfType<MethodDeclarationSyntax>()
                        .FirstOrDefault(m => m.Identifier.Text == "Configure");

                    if (configureMethodSyntax is null)
                        return (
                            Namespace: classNamespace,
                            Configs: ImmutableArray<MapConfigWithDiags>.Empty
                        );

                    var configsWithDiags = new List<MapConfigWithDiags>();
                    var invocations = configureMethodSyntax
                        .DescendantNodes()
                        .OfType<InvocationExpressionSyntax>();

                    foreach (var inv in invocations)
                    {
                        if (
                            inv.Expression
                                is MemberAccessExpressionSyntax { Name: GenericNameSyntax gns }
                            && gns.Identifier.Text == "CreateMap"
                        )
                        {
                            var typeArgs = gns.TypeArgumentList.Arguments;
                            if (typeArgs.Count != 2)
                                continue;

                            if (
                                model.GetTypeInfo(typeArgs[0]).Type is not INamedTypeSymbol srcType
                                || model.GetTypeInfo(typeArgs[1]).Type
                                    is not INamedTypeSymbol dstType
                            )
                                continue;

                            var (rules, diags) = CollectForMemberChain(inv, model);
                            configsWithDiags.Add(
                                new MapConfigWithDiags(
                                    new MapConfig(srcType, dstType, rules),
                                    diags.ToImmutableArray()
                                )
                            );
                        }
                    }
                    return (
                        Namespace: classNamespace,
                        Configs: configsWithDiags.ToImmutableArray()
                    );
                }
            );

        context.RegisterSourceOutput(
            mapConfigsPerClass.Collect().Combine(generatedNamespace),
            (spc, data) =>
            {
                var allConfigsBatch = data.Left;
                var allConfigsWithDiags = allConfigsBatch
                    .SelectMany(tuple => tuple.Configs.Select(cfg => (tuple.Namespace, cfg)))
                    .ToList();
                var mapPairs = allConfigsWithDiags
                    .Select(x => (Src: x.cfg.Config.SourceSymbol, Dst: x.cfg.Config.DestSymbol))
                    .ToList();
                var mapperInfos = new List<MapperInfo>();
                foreach (var item in allConfigsWithDiags)
                {
                    foreach (var d in item.cfg.Diagnostics)
                        spc.ReportDiagnostic(d);

                    var info = BuildMapperInfo(item.Namespace, item.cfg.Config, mapPairs);
                    mapperInfos.Add(info);
                }

                if (mapperInfos.Count > 0)
                {
                    spc.AddSource(
                        "LinKit.Core.Mappers.g.cs",
                        SourceText.From(GenerateCode(mapperInfos, data.Right), Encoding.UTF8)
                    );
                }
            }
        );
    }

    #region Analysis & Building logic

    private static MapperInfo BuildMapperInfo(
        string ns,
        MapConfig cfg,
        List<(INamedTypeSymbol Src, INamedTypeSymbol Dst)> allMapPairs
    )
    {
        var constructorArgs = new List<string>();
        var initAssignments = new List<(string Name, string Expr)>();
        var settableAssignments = new List<(string Name, string Expr)>();
        var extraNs = new HashSet<string>();

        var rules = new Dictionary<string, ForMemberRule>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in cfg.Rules)
        {
            rules[rule.DestinationMember] = rule;
        }
        var srcProps = GetReadableProps(cfg.SourceSymbol).ToList();
        var mappedMembers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // --- LOGIC CHỌN CONSTRUCTOR MỚI: ƯU TIÊN PARAMETERLESS ---
        var parameterlessCtor = cfg.DestSymbol.Constructors.FirstOrDefault(c =>
            c.Parameters.Length == 0
            && c.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal
        );

        IMethodSymbol? selectedCtor = null;

        if (parameterlessCtor != null)
        {
            // Nếu có constructor rỗng, dùng nó luôn để an toàn
            selectedCtor = parameterlessCtor;
        }
        else
        {
            // Nếu bắt buộc phải có tham số (ví dụ Record), tìm Constructor map được nhiều nhất
            var constructors = cfg
                .DestSymbol.Constructors.Where(c =>
                    c.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal
                )
                .OrderByDescending(c => c.Parameters.Length);

            foreach (var ctor in constructors)
            {
                var currentArgs = new List<string>();
                bool canMapAll = true;
                foreach (var p in ctor.Parameters)
                {
                    var expr = rules.TryGetValue(p.Name, out var r)
                        ? r.SourceExpression
                        : TryAutoMap(p.Name, p.Type, srcProps, allMapPairs, null);
                    if (expr == null)
                    {
                        canMapAll = false;
                        break;
                    }
                    currentArgs.Add(expr);
                }
                if (canMapAll)
                {
                    selectedCtor = ctor;
                    constructorArgs = currentArgs;
                    break;
                }
            }

            // Fallback cuối cùng nếu ko tìm được cái nào khớp hoàn toàn (tránh lỗi compile)
            if (selectedCtor == null)
            {
                selectedCtor = constructors.FirstOrDefault();
                if (selectedCtor != null)
                {
                    foreach (var p in selectedCtor.Parameters)
                    {
                        var expr = rules.TryGetValue(p.Name, out var r)
                            ? r.SourceExpression
                            : TryAutoMap(p.Name, p.Type, srcProps, allMapPairs, null);
                        constructorArgs.Add(
                            expr
                                ?? $"default({p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})!"
                        );
                    }
                }
            }
        }

        if (selectedCtor != null)
        {
            foreach (var p in selectedCtor.Parameters)
                mappedMembers.Add(p.Name);
        }

        // 2. Map tất cả Properties còn lại (bao gồm cả của class cha)
        foreach (var dp in GetSettableProps(cfg.DestSymbol))
        {
            // Nếu property đã được map qua constructor rồi thì thôi (trừ khi dùng ctor rỗng)
            if (mappedMembers.Contains(dp.Name))
                continue;

            string? expr = null;
            if (rules.TryGetValue(dp.Name, out var rule))
            {
                if (rule.Ignore)
                    continue;
                expr = rule.SourceExpression;
                if (rule.ExtraNamespaces != null)
                    foreach (var ens in rule.ExtraNamespaces)
                        extraNs.Add(ens);
            }
            else
                expr = TryAutoMap(dp.Name, dp.Type, srcProps, allMapPairs, dp);

            if (expr != null)
            {
                if (dp.SetMethod?.IsInitOnly == true)
                    initAssignments.Add((dp.Name, expr));
                else
                    settableAssignments.Add((dp.Name, expr));
            }
        }

        return new MapperInfo(
            ns,
            cfg.SourceSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            cfg.DestSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            cfg.DestSymbol.Name,
            constructorArgs,
            initAssignments,
            settableAssignments,
            extraNs
        );
    }

    private static string? TryAutoMap(
        string destName,
        ITypeSymbol destType,
        List<IPropertySymbol> srcProps,
        List<(INamedTypeSymbol Src, INamedTypeSymbol Dst)> pairs,
        IPropertySymbol? destProp
    )
    {
        if (destProp != null)
        {
            var destJson = GetJsonPropertyName(destProp);
            if (destJson != null)
            {
                var sp = srcProps.FirstOrDefault(s =>
                    string.Equals(
                        GetJsonPropertyName(s),
                        destJson,
                        StringComparison.OrdinalIgnoreCase
                    )
                );
                if (
                    sp != null
                    && TryBuildExpr(sp.Type, destType, $"source.{sp.Name}", pairs, out var e)
                )
                    return e;
            }
        }
        var spName = srcProps.FirstOrDefault(s =>
            s.Name.Equals(destName, StringComparison.OrdinalIgnoreCase)
        );
        if (
            spName != null
            && TryBuildExpr(spName.Type, destType, $"source.{spName.Name}", pairs, out var e2)
        )
            return e2;
        return null;
    }

    private static bool TryBuildExpr(
        ITypeSymbol s,
        ITypeSymbol d,
        string expr,
        List<(INamedTypeSymbol Src, INamedTypeSymbol Dst)> pairs,
        out string? res
    )
    {
        res = null;
        if (SymbolEqualityComparer.Default.Equals(s, d) || AreCompatible(s, d))
        {
            res =
                (
                    s.NullableAnnotation == NullableAnnotation.Annotated
                    && d.NullableAnnotation != NullableAnnotation.Annotated
                )
                    ? $"{expr} ?? default!"
                    : expr;
            return true;
        }
        if (IsEnumerable(s, out var si) && IsEnumerable(d, out var di) && si != null && di != null)
        {
            if (SymbolEqualityComparer.Default.Equals(si, di))
            {
                res = $"{expr}?.ToList()";
                return true;
            }
            if (HasMap(pairs, si, di))
            {
                res = $"{expr}?.Select(x => x.To{di.Name}()).Where(x => x != null).ToList()!";
                return true;
            }
        }
        if (HasMap(pairs, s, d))
        {
            res = $"{expr}?.To{d.Name}()";
            return true;
        }
        return false;
    }

    private static string GenerateCode(List<MapperInfo> infos, string generatedNamespace)
    {
        var sb = new StringBuilder();
        sb.AppendLine(
            "// <auto-generated/> by LinKit.Generator\n#nullable enable\nusing System.Collections.Generic;\nusing System.Linq;"
        );
        foreach (var extraNamespace in infos.SelectMany(info => info.ExtraNamespaces).Distinct())
            sb.AppendLine($"using {extraNamespace};");

        foreach (var nsGroup in infos.GroupBy(m => m.Namespace))
        {
            sb.AppendLine($"namespace {generatedNamespace}\n{{");
            string indent = "    ";
            sb.AppendLine(
                $"{indent}public static partial class {GetMappingExtensionsName(nsGroup.Key)}\n{indent}{{"
            );

            foreach (var m in nsGroup)
            {
                string mi = indent + "    ";
                sb.AppendLine(
                    $"{mi}[return: global::System.Diagnostics.CodeAnalysis.NotNullIfNotNull(\"source\")]\n{mi}[return: global::System.Diagnostics.CodeAnalysis.NotNullIfNotNull(\"destination\")]\n{mi}public static {m.DestType}? To{m.DestShortName}(this {m.SourceType}? source, {m.DestType}? destination = default)\n{mi}{{"
                );
                sb.AppendLine($"{mi}    if (source == null) return destination;");
                sb.AppendLine($"{mi}    if (destination == null)\n{mi}    {{");
                string ctorArgs = string.Join(", ", m.ConstructorArgs);
                sb.Append($"{mi}        destination = new {m.DestType}({ctorArgs})");
                var allInit = m.InitOnlyAssignments.Concat(m.SettableAssignments).ToList();
                if (allInit.Any())
                {
                    sb.AppendLine($"\n{mi}        {{");
                    foreach (var a in allInit)
                        sb.AppendLine($"{mi}            {a.Name} = {a.Expr},");
                    sb.AppendLine($"{mi}        }};");
                }
                else
                    sb.AppendLine(";");
                sb.AppendLine($"{mi}    }}");
                sb.AppendLine($"{mi}    else");
                sb.AppendLine($"{mi}    {{");

                foreach (var a in m.SettableAssignments)
                    sb.AppendLine($"{mi}        destination.{a.Name} = {a.Expr};");
                sb.AppendLine($"{mi}    }}");
                sb.AppendLine($"{mi}    return destination;\n{mi}}}\n");

                sb.AppendLine(
                    $"{mi}public static List<{m.DestType}> To{m.DestShortName}List(this IEnumerable<{m.SourceType}>? source)\n{mi}{{"
                );
                sb.AppendLine($"{mi}    if (source == null) return new List<{m.DestType}>();");
                sb.AppendLine(
                    $"{mi}    return source.Select(x => x.To{m.DestShortName}()).Where(x => x != null).ToList()!;"
                );
                sb.AppendLine($"{mi}}}\n");
            }
            sb.AppendLine($"{indent}}}\n}}");
        }
        return sb.ToString();
    }

    private static string GetMappingExtensionsName(string sourceNamespace)
    {
        uint hash = 2166136261;
        foreach (char character in sourceNamespace)
            hash = unchecked((hash ^ character) * 16777619);

        var prefix = string.IsNullOrEmpty(sourceNamespace)
            ? "Global"
            : new string(sourceNamespace.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
        return $"{prefix}_MappingExtensions_{hash:X8}";
    }

    #endregion

    #region Parsing Logic (Bao gồm logic inheritance)

    private static IEnumerable<IPropertySymbol> GetSettableProps(INamedTypeSymbol t)
    {
        var seen = new HashSet<string>();
        var curr = t;
        while (curr != null)
        {
            foreach (var p in curr.GetMembers().OfType<IPropertySymbol>())
                if (!p.IsStatic && p.SetMethod != null && seen.Add(p.Name))
                    yield return p;
            curr = curr.BaseType;
        }
    }

    private static IEnumerable<IPropertySymbol> GetReadableProps(INamedTypeSymbol t)
    {
        var seen = new HashSet<string>();
        var curr = t;
        while (curr != null)
        {
            foreach (var p in curr.GetMembers().OfType<IPropertySymbol>())
                if (!p.IsStatic && p.GetMethod != null && seen.Add(p.Name))
                    yield return p;
            curr = curr.BaseType;
        }
    }

    private static (List<ForMemberRule> Rules, List<Diagnostic> Diagnostics) CollectForMemberChain(
        InvocationExpressionSyntax createMapCall,
        SemanticModel model
    )
    {
        var rules = new List<ForMemberRule>();
        var diagnostics = new List<Diagnostic>();
        SyntaxNode? current = createMapCall;
        while (
            current?.Parent is MemberAccessExpressionSyntax ma
            && ma.Name.Identifier.Text == "ForMember"
            && ma.Parent is InvocationExpressionSyntax forMemberInv
        )
        {
            var (rule, diag) = ParseForMemberInvocation(forMemberInv, model);
            if (rule != null)
                rules.Add(rule);
            if (diag != null)
                diagnostics.Add(diag);
            current = forMemberInv;
        }
        return (rules, diagnostics);
    }

    private static (ForMemberRule? Rule, Diagnostic? Diagnostic) ParseForMemberInvocation(
        InvocationExpressionSyntax invocation,
        SemanticModel model
    )
    {
        var args = invocation.ArgumentList.Arguments;
        if (args.Count != 2)
            return (null, null);
        if (
            args[0].Expression is not LambdaExpressionSyntax destLambda
            || destLambda.Body is not MemberAccessExpressionSyntax destMa
        )
            return (null, null);
        string destName = destMa.Name.Identifier.ValueText;
        if (
            args[1].Expression is not LambdaExpressionSyntax optLambda
            || optLambda.Body is not InvocationExpressionSyntax optInv
            || optInv.Expression is not MemberAccessExpressionSyntax optMa
        )
            return (null, null);

        string methodName = optMa.Name.Identifier.ValueText;
        switch (methodName)
        {
            case "Ignore":
                return (new ForMemberRule(destName, null, true), null);
            case "MapFrom":
                if (
                    optInv.ArgumentList.Arguments.Count == 1
                    && optInv.ArgumentList.Arguments[0].Expression
                        is LambdaExpressionSyntax srcLambda
                )
                {
                    var ns = new HashSet<string>();
                    CollectRequiredNamespaces(srcLambda.Body, model, ns);
                    return (
                        new ForMemberRule(
                            destName,
                            LambdaBodyRewriter.Translate(srcLambda, "source"),
                            false,
                            ns
                        ),
                        null
                    );
                }
                break;
            case "ConvertWith":
                return ParseConvertWith(destName, optInv, model);
        }
        return (null, null);
    }

    private static (ForMemberRule?, Diagnostic?) ParseConvertWith(
        string destName,
        InvocationExpressionSyntax inv,
        SemanticModel model
    )
    {
        string? convType = null;
        string? method = null;
        LambdaExpressionSyntax? srcLambda = null;
        if (inv.Expression is MemberAccessExpressionSyntax { Name: GenericNameSyntax gns })
        {
            // Guard the argument count: a half-written ConvertWith in the editor must not crash the generator with
            // CS8785 (IndexOutOfRangeException). Diagnostics are reported where possible; here we simply skip.
            if (inv.ArgumentList.Arguments.Count < 2)
                return (null, null);

            convType = (
                model.GetTypeInfo(gns.TypeArgumentList.Arguments[0]).Type as INamedTypeSymbol
            )?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            method = GetMethodName(inv.ArgumentList.Arguments[0]);
            srcLambda = inv.ArgumentList.Arguments[1].Expression as LambdaExpressionSyntax;
        }
        else if (inv.ArgumentList.Arguments.Count == 3)
        {
            var typeOf = inv.ArgumentList.Arguments[0].Expression as TypeOfExpressionSyntax;
            if (typeOf is null)
                return (null, null);

            convType = (model.GetTypeInfo(typeOf.Type).Type as INamedTypeSymbol)?.ToDisplayString(
                SymbolDisplayFormat.FullyQualifiedFormat
            );
            method = GetMethodName(inv.ArgumentList.Arguments[1]);
            srcLambda = inv.ArgumentList.Arguments[2].Expression as LambdaExpressionSyntax;
        }
        if (convType != null && method != null && srcLambda != null)
        {
            var ns = new HashSet<string>();
            CollectRequiredNamespaces(srcLambda.Body, model, ns);
            return (
                new ForMemberRule(
                    destName,
                    $"{convType}.{method}({LambdaBodyRewriter.Translate(srcLambda, "source")})",
                    false,
                    ns
                ),
                null
            );
        }
        return (null, null);
    }

    private static string? GetMethodName(ArgumentSyntax arg) =>
        arg.Expression switch
        {
            LiteralExpressionSyntax lit => lit.Token.ValueText,
            InvocationExpressionSyntax inv when inv.Expression.ToString() == "nameof" => (
                inv.ArgumentList.Arguments[0].Expression as MemberAccessExpressionSyntax
            )
                ?.Name
                .Identifier
                .ValueText
                ?? (inv.ArgumentList.Arguments[0].Expression as IdentifierNameSyntax)
                    ?.Identifier
                    .ValueText,
            _ => null,
        };

    private static void CollectRequiredNamespaces(
        SyntaxNode node,
        SemanticModel model,
        HashSet<string> ns
    )
    {
        foreach (var desc in node.DescendantNodesAndSelf())
        {
            var sym = model.GetSymbolInfo(desc).Symbol;
            if (sym?.ContainingNamespace != null && !sym.ContainingNamespace.IsGlobalNamespace)
                ns.Add(sym.ContainingNamespace.ToDisplayString());
        }
    }

    private class LambdaBodyRewriter : CSharpSyntaxRewriter
    {
        private readonly string _old,
            _new;

        private LambdaBodyRewriter(string o, string n)
        {
            _old = o;
            _new = n;
        }

        public static string Translate(LambdaExpressionSyntax lambda, string newName)
        {
            var p = lambda switch
            {
                SimpleLambdaExpressionSyntax s => s.Parameter,
                ParenthesizedLambdaExpressionSyntax px =>
                    px.ParameterList.Parameters.FirstOrDefault(),
                _ => null,
            };
            if (p == null)
                return lambda.Body.ToString();
            return new LambdaBodyRewriter(p.Identifier.ValueText, newName)
                .Visit(lambda.Body)
                .ToString();
        }

        public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node) =>
            node.Identifier.ValueText == _old
                ? SyntaxFactory.IdentifierName(_new)
                : base.VisitIdentifierName(node);
    }

    private static bool IsEnumerable(ITypeSymbol t, out ITypeSymbol? item)
    {
        item = null;
        if (t.SpecialType == SpecialType.System_String)
            return false;
        var iface = t
            .AllInterfaces.Concat(new[] { t as INamedTypeSymbol })
            .FirstOrDefault(i =>
                i?.OriginalDefinition.SpecialType
                == SpecialType.System_Collections_Generic_IEnumerable_T
            );
        if (iface != null)
        {
            item = iface.TypeArguments[0];
            return true;
        }
        return false;
    }

    private static bool AreCompatible(ITypeSymbol s, ITypeSymbol d)
    {
        var su = (s as INamedTypeSymbol)?.TypeArguments.FirstOrDefault() ?? s;
        var du = (d as INamedTypeSymbol)?.TypeArguments.FirstOrDefault() ?? d;
        return su.IsValueType && du.IsValueType && SymbolEqualityComparer.Default.Equals(su, du);
    }

    private static bool HasMap(
        List<(INamedTypeSymbol Src, INamedTypeSymbol Dst)> pairs,
        ITypeSymbol s,
        ITypeSymbol d
    ) =>
        s is INamedTypeSymbol sn
        && d is INamedTypeSymbol dn
        && pairs.Any(p =>
            SymbolEqualityComparer.Default.Equals(p.Src, sn)
            && SymbolEqualityComparer.Default.Equals(p.Dst, dn)
        );

    private static string? GetJsonPropertyName(ISymbol s) =>
        s.GetAttributes()
            .FirstOrDefault(a => a.AttributeClass?.Name.Contains("JsonProperty") == true)
            ?.ConstructorArguments.FirstOrDefault()
            .Value?.ToString();

    #endregion
}
