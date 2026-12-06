using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace LinKit.Generator.Generators;

internal record HandlerInfo(
    string HandlerType,
    string RequestType,
    string ResponseType,
    Location HandlerLocation,
    ITypeSymbol RequestSymbol,
    ITypeSymbol ResponseSymbol,
    IReadOnlyList<ITypeSymbol> RequestMarkers,
    string HandlerInterface,
    IReadOnlyList<string> SpecificBehaviors,
    bool IsNotification
);

internal record BehaviorInfo(
    string UnboundBehaviorType,
    int Order,
    ITypeSymbol TargetType,
    ITypeParameterSymbol? RequestParameter,
    ITypeParameterSymbol? ResponseParameter,
    IReadOnlyList<ITypeSymbol> RequestConstraints,
    IReadOnlyList<ITypeSymbol> ResponseConstraints
);

internal static class CqrsGeneratorPart
{
    private const string ICommandHandlerName = "LinKit.Core.Cqrs.ICommandHandler";
    private const string IQueryHandlerName = "LinKit.Core.Cqrs.IQueryHandler";
    private const string INotificationHandlerName = "LinKit.Core.Cqrs.INotificationHandler";
    private const string IRequestName = "LinKit.Core.Cqrs.IRequest";
    private const string IPipelineBehaviorName = "LinKit.Core.Cqrs.IPipelineBehavior";
    private const string HandlerAttributeName = "LinKit.Core.Cqrs.CqrsHandlerAttribute";
    private const string ContextAttributeName = "LinKit.Core.Cqrs.CqrsContextAttribute";
    private const string BehaviorAttributeName = "LinKit.Core.Cqrs.CqrsBehaviorAttribute";
    private const string ApplyBehaviorAttributeName = "LinKit.Core.Cqrs.ApplyBehaviorAttribute";
    private const string UnitTypeName = "global::LinKit.Core.Cqrs.Unit";
    private static readonly DiagnosticDescriptor DuplicateHandler = new(
        id: "LNKCQRS001",
        title: "Duplicate request handler",
        messageFormat: "Request '{0}' has multiple handlers: '{1}' and '{2}'. Commands and queries must have exactly one handler.",
        category: "CQRS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true
    );

    private static string GetCleanName(string fullName)
    {
        if (string.IsNullOrEmpty(fullName))
            return fullName;
        string name = fullName;
        if (name.StartsWith("global::"))
            name = name.Substring(8);
        int angleIndex = name.IndexOf('<');
        return angleIndex > 0 ? name.Substring(0, angleIndex) : name;
    }

    private static string GetSafeMethodSuffix(string typeName)
    {
        var sb = new StringBuilder(typeName.Length);
        string clean = typeName.StartsWith("global::") ? typeName.Substring(8) : typeName;
        foreach (char c in clean)
        {
            sb.Append(char.IsLetterOrDigit(c) ? c : '_');
        }
        return sb.ToString();
    }

    private static bool IsBehaviorApplicable(BehaviorInfo behavior, HandlerInfo handler)
    {
        if (
            behavior.TargetType.SpecialType != SpecialType.System_Object
            && !handler.RequestMarkers.Any(marker =>
                IsBehaviorTargetMatch(behavior.TargetType, marker)
            )
        )
            return false;

        return SatisfiesConstraints(
                handler.RequestSymbol,
                behavior.RequestParameter,
                behavior.RequestConstraints,
                behavior,
                handler
            )
            && SatisfiesConstraints(
                handler.ResponseSymbol,
                behavior.ResponseParameter,
                behavior.ResponseConstraints,
                behavior,
                handler
            );
    }

    private static bool IsBehaviorTargetMatch(ITypeSymbol target, ITypeSymbol marker)
    {
        if (SymbolEqualityComparer.Default.Equals(target, marker))
            return true;

        if (target is not INamedTypeSymbol targetNamed || marker is not INamedTypeSymbol markerNamed)
            return false;

        if (targetNamed.IsUnboundGenericType)
        {
            return SymbolEqualityComparer.Default.Equals(
                targetNamed.OriginalDefinition,
                markerNamed.OriginalDefinition
            );
        }

        if (targetNamed.IsGenericType)
            return string.Equals(GetTypeIdentity(target), GetTypeIdentity(marker), StringComparison.Ordinal);

        // Preserve the established shorthand where a non-generic interface target such as ICommand
        // also applies to its generic request contract, ICommand<TResponse>.
        return targetNamed.TypeKind == TypeKind.Interface
            && markerNamed.TypeKind == TypeKind.Interface
            && markerNamed.IsGenericType
            && string.Equals(
                GetCleanName(targetNamed.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)),
                GetCleanName(markerNamed.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)),
                StringComparison.Ordinal
            );
    }

    private static bool SatisfiesConstraints(
        ITypeSymbol actualType,
        ITypeParameterSymbol? parameter,
        IReadOnlyList<ITypeSymbol> constraints,
        BehaviorInfo behavior,
        HandlerInfo handler
    )
    {
        if (parameter is null)
            return true;

        if (
            parameter.HasReferenceTypeConstraint
            && actualType.IsValueType
            || parameter.HasValueTypeConstraint
            && !actualType.IsValueType
            || parameter.HasUnmanagedTypeConstraint
            && !actualType.IsUnmanagedType
        )
            return false;

        if (
            parameter.HasConstructorConstraint
            && actualType is INamedTypeSymbol namedType
            && !namedType.IsValueType
            && (
                namedType.IsAbstract
                || !namedType.InstanceConstructors.Any(constructor =>
                    constructor.Parameters.Length == 0
                    && constructor.DeclaredAccessibility == Accessibility.Public
                )
            )
        )
            return false;

        var actualMarkers = GetTypeMarkers(actualType);
        foreach (var constraint in constraints)
        {
            if (constraint.SpecialType == SpecialType.System_Object)
                continue;

            string expectedIdentity = GetTypeIdentity(
                constraint,
                behavior.RequestParameter,
                behavior.ResponseParameter,
                handler
            );
            if (!actualMarkers.Any(marker =>
                string.Equals(
                    GetTypeIdentity(marker),
                    expectedIdentity,
                    StringComparison.Ordinal
                )
            ))
                return false;
        }

        return true;
    }

    private static List<ITypeSymbol> GetTypeMarkers(ITypeSymbol type)
    {
        var markers = new List<ITypeSymbol> { type };
        foreach (var interfaceType in type.AllInterfaces)
            markers.Add(interfaceType);

        for (
            ITypeSymbol? baseType = type.BaseType;
            baseType is not null;
            baseType = baseType.BaseType
        )
            markers.Add(baseType);

        return markers;
    }

    private static string GetTypeIdentity(
        ITypeSymbol type,
        ITypeParameterSymbol? requestParameter = null,
        ITypeParameterSymbol? responseParameter = null,
        HandlerInfo? handler = null
    )
    {
        if (type is ITypeParameterSymbol typeParameter && handler is not null)
        {
            if (SymbolEqualityComparer.Default.Equals(typeParameter, requestParameter))
                return GetTypeIdentity(handler.RequestSymbol);
            if (SymbolEqualityComparer.Default.Equals(typeParameter, responseParameter))
                return GetTypeIdentity(handler.ResponseSymbol);
        }

        if (type is IArrayTypeSymbol arrayType)
        {
            return $"array:{arrayType.Rank}:{GetTypeIdentity(arrayType.ElementType, requestParameter, responseParameter, handler)}";
        }

        if (type is IPointerTypeSymbol pointerType)
        {
            return $"pointer:{GetTypeIdentity(pointerType.PointedAtType, requestParameter, responseParameter, handler)}";
        }

        if (type is INamedTypeSymbol namedType)
        {
            string typeName = namedType.OriginalDefinition.ToDisplayString(
                SymbolDisplayFormat.FullyQualifiedFormat
            );
            if (namedType.IsUnboundGenericType)
                return $"open:{typeName}";
            if (namedType.IsGenericType)
            {
                string typeArguments = string.Join(
                    ",",
                    namedType.TypeArguments.Select(typeArgument =>
                        GetTypeIdentity(
                            typeArgument,
                            requestParameter,
                            responseParameter,
                            handler
                        )
                    )
                );
                return $"closed:{typeName}[{typeArguments}]";
            }
        }

        return $"type:{type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}";
    }

    #region Pipeline & Services Setup

    public static IncrementalValueProvider<(
        IReadOnlyList<HandlerInfo> Handlers,
        IReadOnlyList<BehaviorInfo> Behaviors
    )> CreatePipeline(IncrementalGeneratorInitializationContext context)
    {
        var scannedClassesFromContext = GetScannedClassesFromContext(context);
        var collectedHandlers = GetCollectedHandlers(context, scannedClassesFromContext);
        var collectedBehaviors = GetCollectedBehaviors(context, scannedClassesFromContext);
        return collectedHandlers.Combine(collectedBehaviors);
    }

    public static IncrementalValueProvider<IReadOnlyList<CqrsServiceInfo>> GetServices(
        IncrementalValueProvider<(
            IReadOnlyList<HandlerInfo> Handlers,
            IReadOnlyList<BehaviorInfo> Behaviors
        )> combined,
        IncrementalValueProvider<string> generatedNamespace
    )
    {
        return combined
            .Combine(generatedNamespace)
            .Select(
                (data, _) =>
                {
                    var source = data.Left;
                    var (handlers, behaviors) = source;
                    var services = new List<CqrsServiceInfo>();

                    foreach (var handler in handlers)
                    {
                        services.Add(
                            new CqrsServiceInfo(
                                $"services.AddTransient<{handler.HandlerInterface}, {handler.HandlerType}>();"
                            )
                        );

                        if (handler.IsNotification)
                            continue;

                        var registeredForThisHandler = new HashSet<string>();

                        // 1. Specific Behaviors
                        foreach (var sbType in handler.SpecificBehaviors)
                        {
                            string closedType = GetClosedBehaviorType(sbType, handler);
                            if (registeredForThisHandler.Add(closedType))
                                services.Add(
                                    new CqrsServiceInfo($"services.AddTransient<{closedType}>();")
                                );
                        }

                        // 2. Global Behaviors
                        var applicable = GetApplicableBehaviors(handler, behaviors);

                        foreach (var b in applicable)
                        {
                            string closedType =
                                $"{b.UnboundBehaviorType}<{handler.RequestType}, {handler.ResponseType}>";
                            if (registeredForThisHandler.Add(closedType))
                                services.Add(
                                    new CqrsServiceInfo($"services.AddTransient<{closedType}>();")
                                );
                        }
                    }
                    return (IReadOnlyList<CqrsServiceInfo>)services;
                }
            );
    }

    public static void Initialize(
        IncrementalGeneratorInitializationContext context,
        IncrementalValueProvider<(
            IReadOnlyList<HandlerInfo> Handlers,
            IReadOnlyList<BehaviorInfo> Behaviors
        )> combined,
        IncrementalValueProvider<string> generatedNamespace
    )
    {
        // Structural comparer: the tuple holds lists and symbols, whose default equality is reference-based, so without
        // this every unrelated edit was treated as "changed" and regenerated the mediator. The comparer only reports
        // equal when every field the generator reads is equal, so a cached run cannot produce stale output.
        var trackedServices = combined
            .WithComparer(new CqrsServicesComparer())
            .WithTrackingName("LinKit.Cqrs.Services");

        context.RegisterSourceOutput(
            trackedServices.Combine(generatedNamespace),
            (spc, source) =>
            {
                spc.CancellationToken.ThrowIfCancellationRequested();

                // Emit the mediator even when there are no handlers. A project that only uses [BackgroundJob] still
                // needs the generated mediator (the job runner injects it), and an empty mediator fails loudly with
                // HandlerNotFoundException instead of producing a compile error in generated code.
                ReportDuplicateHandlers(spc, source.Left.Handlers);
                IReadOnlyList<HandlerInfo> dispatchHandlers = GetUniqueDispatchHandlers(
                    source.Left.Handlers
                );
                string mediatorSource = GenerateMediatorClass(
                    dispatchHandlers,
                    source.Left.Behaviors,
                    source.Right
                );
                spc.AddSource(
                    "LinKit.Core.Cqrs.Mediator.g.cs",
                    SourceText.From(mediatorSource, Encoding.UTF8)
                );

                string extensionsSource = GenerateMediatorExtensions(
                    dispatchHandlers,
                    source.Right
                );
                spc.AddSource(
                    "LinKit.Core.Cqrs.MediatorExtensions.g.cs",
                    SourceText.From(extensionsSource, Encoding.UTF8)
                );
            }
        );
    }

    #endregion

    #region Data Collection (Handlers, Behaviors & Context)

    // [MỚI] Luồng quét Assembly dùng chung cho cả Handler và Behavior
    private static IncrementalValuesProvider<INamedTypeSymbol> GetScannedClassesFromContext(
        IncrementalGeneratorInitializationContext context
    )
    {
        return context
            .SyntaxProvider.ForAttributeWithMetadataName(
                ContextAttributeName,
                (n, _) => n is ClassDeclarationSyntax,
                (c, _) =>
                {
                    var attr = c.Attributes.FirstOrDefault(a =>
                        GetCleanName(a.AttributeClass?.ToDisplayString() ?? "")
                        == GetCleanName(ContextAttributeName)
                    );
                    if (attr == null || attr.ConstructorArguments.Length == 0)
                        return ImmutableArray<INamedTypeSymbol>.Empty;

                    var arg = attr.ConstructorArguments[0];
                    if (arg.Kind != TypedConstantKind.Array)
                        return ImmutableArray<INamedTypeSymbol>.Empty;

                    var markerSymbols = arg
                        .Values.Select(v => v.Value as INamedTypeSymbol)
                        .Where(s => s != null);
                    var scannedTypes = new HashSet<INamedTypeSymbol>(
                        SymbolEqualityComparer.Default
                    );

                    foreach (var marker in markerSymbols)
                    {
                        if (marker?.ContainingAssembly is null)
                            continue;

                        // Types internal to the current assembly can be referenced by generated code (same assembly);
                        // types from a referenced marker assembly must be public to be referenced at all.
                        bool sameAssembly = SymbolEqualityComparer.Default.Equals(
                            marker.ContainingAssembly,
                            c.SemanticModel.Compilation.Assembly
                        );

                        CollectClassTypes(
                            marker.ContainingAssembly.GlobalNamespace,
                            scannedTypes,
                            sameAssembly
                        );
                    }
                    return scannedTypes.ToImmutableArray();
                }
            )
            .SelectMany((symbols, _) => symbols);
    }

    /// <summary>
    /// Walks every type of an assembly for <see cref="CqrsContextAttribute"/> discovery. Internal types are included
    /// when the assembly being scanned is the one being compiled (generated code lives in the same assembly); nested
    /// types are included because handlers are often declared inside a module class. Compiler-generated, abstract and
    /// static types are skipped: they can never be resolved from the container.
    /// </summary>
    private static void CollectClassTypes(
        INamespaceSymbol namespaceSymbol,
        HashSet<INamedTypeSymbol> scannedTypes,
        bool includeNonPublic
    )
    {
        foreach (var type in namespaceSymbol.GetTypeMembers())
        {
            CollectType(type, scannedTypes, includeNonPublic);
        }

        foreach (var childNamespace in namespaceSymbol.GetNamespaceMembers())
        {
            CollectClassTypes(childNamespace, scannedTypes, includeNonPublic);
        }
    }

    private static void CollectType(
        INamedTypeSymbol type,
        HashSet<INamedTypeSymbol> scannedTypes,
        bool includeNonPublic
    )
    {
        bool accessible =
            type.DeclaredAccessibility == Accessibility.Public
            || (includeNonPublic && type.DeclaredAccessibility == Accessibility.Internal);

        if (
            type.TypeKind == TypeKind.Class
            && accessible
            && !type.IsAbstract
            && !type.IsStatic
            && !type.IsImplicitlyDeclared
        )
        {
            scannedTypes.Add(type);
        }

        // Nested handler classes are common (module -> feature -> handler).
        foreach (var nested in type.GetTypeMembers())
        {
            CollectType(nested, scannedTypes, includeNonPublic);
        }
    }

    private static IncrementalValueProvider<IReadOnlyList<HandlerInfo>> GetCollectedHandlers(
        IncrementalGeneratorInitializationContext context,
        IncrementalValuesProvider<INamedTypeSymbol> scannedClassesFromContext
    )
    {
        var localHandlers = context.SyntaxProvider.ForAttributeWithMetadataName(
            HandlerAttributeName,
            // A record can implement a handler interface; ClassDeclarationSyntax does not match it.
            (n, _) => n is ClassDeclarationSyntax or RecordDeclarationSyntax,
            (c, _) => (INamedTypeSymbol)c.TargetSymbol
        );

        return localHandlers
            .Collect()
            .Combine(scannedClassesFromContext.Collect())
            .Select(
                (tuple, _) =>
                {
                    var uniqueSymbols = new HashSet<INamedTypeSymbol>(
                        SymbolEqualityComparer.Default
                    );
                    foreach (var s in tuple.Left)
                        uniqueSymbols.Add(s);
                    foreach (var s in tuple.Right)
                        uniqueSymbols.Add(s);

                    return (IReadOnlyList<HandlerInfo>)
                        uniqueSymbols.SelectMany(GetHandlerInfos).ToList();
                }
            );
    }

    private static IncrementalValueProvider<IReadOnlyList<BehaviorInfo>> GetCollectedBehaviors(
        IncrementalGeneratorInitializationContext context,
        IncrementalValuesProvider<INamedTypeSymbol> scannedClassesFromContext
    )
    {
        var localBehaviors = context.SyntaxProvider.ForAttributeWithMetadataName(
            BehaviorAttributeName,
            (n, _) => n is ClassDeclarationSyntax,
            (c, _) => (INamedTypeSymbol)c.TargetSymbol
        );

        return localBehaviors
            .Collect()
            .Combine(scannedClassesFromContext.Collect())
            .Select(
                (tuple, _) =>
                {
                    var uniqueSymbols = new HashSet<INamedTypeSymbol>(
                        SymbolEqualityComparer.Default
                    );
                    foreach (var s in tuple.Left)
                        uniqueSymbols.Add(s);
                    foreach (var s in tuple.Right)
                        uniqueSymbols.Add(s);

                    return (IReadOnlyList<BehaviorInfo>)
                        uniqueSymbols.SelectMany(GetBehaviorInfos).ToList();
                }
            );
    }

    private static IEnumerable<BehaviorInfo> GetBehaviorInfos(INamedTypeSymbol symbol)
    {
        var attributes = symbol
            .GetAttributes()
            .Where(ad =>
                GetCleanName(ad.AttributeClass?.ToDisplayString() ?? "")
                == GetCleanName(BehaviorAttributeName)
            );
        var pipelineBehavior = symbol.AllInterfaces.FirstOrDefault(i =>
            GetCleanName(
                i.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
            ) == IPipelineBehaviorName
        );
        var requestParameter = pipelineBehavior?.TypeArguments[0] as ITypeParameterSymbol;
        var responseParameter = pipelineBehavior?.TypeArguments[1] as ITypeParameterSymbol;
        var requestConstraints =
            requestParameter?.ConstraintTypes.ToList() ?? new List<ITypeSymbol>();
        var responseConstraints =
            responseParameter?.ConstraintTypes.ToList() ?? new List<ITypeSymbol>();

        foreach (var attr in attributes)
        {
            if (
                attr.ConstructorArguments.Length == 0
                || attr.ConstructorArguments[0].Value is not ITypeSymbol targetType
            )
                continue;

            int order = 0;
            if (attr.ConstructorArguments.Length > 1 && attr.ConstructorArguments[1].Value is int o)
            {
                order = o;
            }
            else if (
                attr.NamedArguments.FirstOrDefault(kvp => kvp.Key == "Order").Value.Value
                is int namedOrder
            )
            {
                order = namedOrder;
            }

            string unboundName = symbol.IsGenericType
                ? symbol.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
                : symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

            yield return new BehaviorInfo(
                unboundName.Split('<')[0],
                order,
                targetType,
                requestParameter,
                responseParameter,
                requestConstraints,
                responseConstraints
            );
        }
    }

    // Một class có thể implement nhiều handler interface (vd. nhiều INotificationHandler<T>);
    // sinh một descriptor cho mỗi interface thay vì chỉ lấy interface đầu tiên.
    private static IEnumerable<HandlerInfo> GetHandlerInfos(INamedTypeSymbol classSymbol)
    {
        foreach (var handlerInterface in classSymbol.AllInterfaces)
        {
            var name = GetCleanName(
                handlerInterface.OriginalDefinition.ToDisplayString(
                    SymbolDisplayFormat.FullyQualifiedFormat
                )
            );
            bool isNotification = name == INotificationHandlerName;
            if (!isNotification && name != ICommandHandlerName && name != IQueryHandlerName)
                continue;

            yield return BuildHandlerInfo(classSymbol, handlerInterface, isNotification);
        }
    }

    private static HandlerInfo BuildHandlerInfo(
        INamedTypeSymbol classSymbol,
        INamedTypeSymbol handlerInterface,
        bool isNotification
    )
    {
        var requestType = handlerInterface.TypeArguments[0];

        var responseTypeSymbol =
            (!isNotification && handlerInterface.TypeArguments.Length > 1)
                ? handlerInterface.TypeArguments[1]
                : requestType.AllInterfaces
                    .FirstOrDefault(i =>
                        GetCleanName(
                            i.OriginalDefinition.ToDisplayString(
                                SymbolDisplayFormat.FullyQualifiedFormat
                            )
                        ) == IRequestName
                        && i.TypeArguments.Length == 1
                    )
                    ?.TypeArguments[0] ?? requestType;
        var responseType =
            (!isNotification && handlerInterface.TypeArguments.Length > 1)
                ? responseTypeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
                : UnitTypeName;

        // AllInterfaces includes inherited interfaces; explicitly add each class in the base chain too.
        var requestMarkers = GetTypeMarkers(requestType);

        var specificBehaviors = new List<string>();

        if (!isNotification)
        {
            var applyAttrs = requestType
                .GetAttributes()
                .Where(ad =>
                    GetCleanName(ad.AttributeClass?.ToDisplayString() ?? "")
                    == GetCleanName(ApplyBehaviorAttributeName)
                );
            foreach (var attr in applyAttrs)
            {
                if (
                    attr.ConstructorArguments.Length > 0
                    && attr.ConstructorArguments[0].Kind == TypedConstantKind.Array
                )
                {
                    foreach (var val in attr.ConstructorArguments[0].Values)
                        if (val.Value is INamedTypeSymbol bSymbol)
                            specificBehaviors.Add(
                                bSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
                            );
                }
            }
        }

        return new HandlerInfo(
            classSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            requestType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            responseType,
            classSymbol.Locations.FirstOrDefault(location => location.IsInSource) ?? Location.None,
            requestType,
            responseTypeSymbol,
            requestMarkers,
            handlerInterface.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            specificBehaviors,
            isNotification
        );
    }

    private static IEnumerable<
        IGrouping<(string RequestType, string HandlerKind), HandlerInfo>
    > GetDispatchHandlerGroups(IEnumerable<HandlerInfo> handlers) =>
        handlers
            .Where(handler => !handler.IsNotification)
            .GroupBy(handler =>
                (
                    handler.RequestType,
                    GetCleanName(handler.HandlerInterface)
                        .StartsWith(ICommandHandlerName, System.StringComparison.Ordinal)
                        ? ICommandHandlerName
                        : IQueryHandlerName
                )
            );

    private static void ReportDuplicateHandlers(
        SourceProductionContext context,
        IReadOnlyList<HandlerInfo> handlers
    )
    {
        foreach (var group in GetDispatchHandlerGroups(handlers))
        {
            HandlerInfo[] ordered = group.OrderBy(handler => handler.HandlerType).ToArray();
            for (int i = 1; i < ordered.Length; i++)
            {
                context.ReportDiagnostic(
                    Diagnostic.Create(
                        DuplicateHandler,
                        ordered[i].HandlerLocation,
                        ordered[i].RequestType,
                        ordered[0].HandlerType,
                        ordered[i].HandlerType
                    )
                );
            }
        }
    }

    private static IReadOnlyList<HandlerInfo> GetUniqueDispatchHandlers(
        IReadOnlyList<HandlerInfo> handlers
    )
    {
        var duplicateDispatchHandlers = new HashSet<HandlerInfo>(
            GetDispatchHandlerGroups(handlers)
                .SelectMany(group => group.OrderBy(handler => handler.HandlerType).Skip(1))
        );
        return handlers.Where(handler => !duplicateDispatchHandlers.Contains(handler)).ToList();
    }

    #endregion

    #region Source Generation

    private static string GenerateMediatorClass(
        IReadOnlyList<HandlerInfo> handlers,
        IReadOnlyList<BehaviorInfo?> behaviors,
        string generatedNamespace
    )
    {
        StringBuilder sb = new StringBuilder();
        sb.AppendLine(
            @"// <auto-generated />
#nullable enable
using LinKit.Core.Cqrs;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Threading;
using System.Threading.Tasks;

"
        );
        sb.AppendLine($"namespace {generatedNamespace}");
        sb.AppendLine("{");
        sb.AppendLine(
            @"    internal sealed class Mediator : IMediator
    {
        private readonly IServiceProvider _serviceProvider;
        public Mediator(IServiceProvider serviceProvider) => _serviceProvider = serviceProvider;

        public Task DispatchAsync(ICommand command, CancellationToken cancellationToken = default) => (object)command! switch {"
        );

        foreach (
            var h in handlers.Where(x =>
                !x.IsNotification
                && GetCleanName(x.HandlerInterface) == ICommandHandlerName
                && x.ResponseType == UnitTypeName
            )
        )
        {
            sb.AppendLine(
                $"            {h.RequestType} c => HandleVoidRequest(c, cancellationToken),"
            );
        }

        sb.AppendLine(
            @"            _ => throw new HandlerNotFoundException(command.GetType())
        };

        public Task<TResponse> DispatchAsync<TResponse>(ICommand<TResponse> command, CancellationToken cancellationToken = default) => (object)command! switch {"
        );

        foreach (
            var h in handlers.Where(x =>
                !x.IsNotification
                && GetCleanName(x.HandlerInterface) == ICommandHandlerName
                && x.ResponseType != UnitTypeName
            )
        )
        {
            sb.AppendLine(
                $"            {h.RequestType} c => (Task<TResponse>)(object)HandleResultRequest(c, cancellationToken),"
            );
        }

        sb.AppendLine(
            @"            _ => throw new HandlerNotFoundException(command.GetType())
        };

        public Task<TResponse> DispatchQueryAsync<TResponse>(IQuery<TResponse> query, CancellationToken cancellationToken = default) => (object)query! switch {"
        );

        foreach (
            var h in handlers.Where(x =>
                !x.IsNotification && GetCleanName(x.HandlerInterface) == IQueryHandlerName
            )
        )
        {
            sb.AppendLine(
                $"            {h.RequestType} q => (Task<TResponse>)(object)HandleResultRequest(q, cancellationToken),"
            );
        }

        sb.AppendLine(
            @"            _ => throw new HandlerNotFoundException(query.GetType())
        };

        public Task DispatchNotificationAsync<TNotification>(TNotification notification, PublishStrategy strategy = PublishStrategy.Sequential, CancellationToken ct = default) where TNotification : INotification => (object)notification! switch {"
        );

        var notificationGroups = handlers
            .Where(h => h.IsNotification)
            .GroupBy(h => h.RequestType)
            .ToList();
        foreach (var group in notificationGroups)
        {
            string safeName = GetSafeMethodSuffix(group.Key);
            sb.AppendLine($"            {group.Key} n => Publish_{safeName}(n, strategy, ct),");
        }

        sb.AppendLine(
            @"            _ => Task.CompletedTask
        };"
        );

        // Gen logic Command/Query Handler internal methods
        foreach (var h in handlers.Where(h => !h.IsNotification))
        {
            var applicableBehaviors = GetApplicableBehaviorTypes(h, behaviors!);

            if (h.ResponseType == UnitTypeName)
            {
                if (applicableBehaviors.Count == 0)
                {
                    // Zero-allocation Fast-path: Direct call without delegate/closure or async state machine
                    sb.AppendLine(
                        $@"
        internal Task HandleVoidRequest({h.RequestType} request, CancellationToken cancellationToken)
            => _serviceProvider.GetRequiredService<{h.HandlerInterface}>().HandleAsync(request, cancellationToken);"
                    );
                }
                else
                {
                    sb.AppendLine(
                        $@"
        internal async Task HandleVoidRequest({h.RequestType} request, CancellationToken cancellationToken)
        {{
            Func<Task> next = () => _serviceProvider.GetRequiredService<{h.HandlerInterface}>().HandleAsync(request, cancellationToken);"
                    );
                    foreach (var closedType in applicableBehaviors)
                    {
                        AppendBehaviorWrap(sb, closedType, false);
                    }
                    sb.AppendLine("            await next().ConfigureAwait(false);\n        }");
                }
            }
            else
            {
                if (applicableBehaviors.Count == 0)
                {
                    // Zero-allocation Fast-path: Direct call without delegate/closure or async state machine
                    sb.AppendLine(
                        $@"
        internal Task<{h.ResponseType}> HandleResultRequest({h.RequestType} request, CancellationToken cancellationToken)
            => _serviceProvider.GetRequiredService<{h.HandlerInterface}>().HandleAsync(request, cancellationToken);"
                    );
                }
                else
                {
                    sb.AppendLine(
                        $@"
        internal Task<{h.ResponseType}> HandleResultRequest({h.RequestType} request, CancellationToken cancellationToken)
        {{
            RequestHandlerDelegate<{h.ResponseType}> next = () => _serviceProvider.GetRequiredService<{h.HandlerInterface}>().HandleAsync(request, cancellationToken);"
                    );
                    foreach (var closedType in applicableBehaviors)
                    {
                        AppendBehaviorWrap(sb, closedType, true);
                    }
                    sb.AppendLine("            return next();\n        }");
                }
            }
        }

        // Gen logic Notification Publisher internal methods
        foreach (var group in notificationGroups)
        {
            string safeName = GetSafeMethodSuffix(group.Key);
            string handlerInterface = group.First().HandlerInterface; // INotificationHandler<T>

            sb.AppendLine(
                $@"
        internal async Task Publish_{safeName}({group.Key} notification, PublishStrategy strategy, CancellationToken ct)
        {{
            var handlers = _serviceProvider.GetServices<{handlerInterface}>();

            if (strategy == PublishStrategy.Sequential)
            {{
                foreach (var handler in handlers)
                {{
                    await handler.HandleAsync(notification, ct).ConfigureAwait(false);
                }}
            }}
            else
            {{
                var tasks = new System.Collections.Generic.List<Task>();
                foreach (var handler in handlers)
                {{
                    tasks.Add(handler.HandleAsync(notification, ct));
                }}
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }}
        }}"
            );
        }

        sb.AppendLine("    }\n}");
        return sb.ToString();
    }

    private static IEnumerable<BehaviorInfo> GetApplicableBehaviors(
        HandlerInfo handler,
        IReadOnlyList<BehaviorInfo> availableBehaviors
    ) =>
        availableBehaviors
            .Where(b => IsBehaviorApplicable(b, handler))
            .OrderBy(b => b.Order)
            .ThenBy(b => b.UnboundBehaviorType, System.StringComparer.Ordinal)
            .GroupBy(b => b.UnboundBehaviorType)
            .Select(group => group.First());

    private static string GetClosedBehaviorType(string behaviorType, HandlerInfo handler)
    {
        return $"global::{GetCleanName(behaviorType)}<{handler.RequestType}, {handler.ResponseType}>";
    }

    private static List<string> GetApplicableBehaviorTypes(
        HandlerInfo handler,
        IReadOnlyList<BehaviorInfo> availableBehaviors
    )
    {
        var globalBehaviors = GetApplicableBehaviors(handler, availableBehaviors).ToList();

        string requestType = handler.RequestType;
        string responseType = handler.ResponseType;

        // Wrapping iterates the returned list front-to-back; the last wrap is outermost and runs first.
        // Documented execution order: global/contract behaviors by Order, then specific behaviors
        // closest to the handler. Reverse each group so the first-declared runs first within the group.
        var specificClosedTypes = handler
            .SpecificBehaviors.Select(sbType => GetClosedBehaviorType(sbType, handler))
            .Distinct(System.StringComparer.Ordinal)
            .ToList();
        var specificTypeSet = new HashSet<string>(specificClosedTypes);

        var globalClosedTypes = globalBehaviors
            .Select(b => $"{b.UnboundBehaviorType}<{requestType}, {responseType}>")
            .Where(closedType => !specificTypeSet.Contains(closedType));

        return specificClosedTypes
            .AsEnumerable()
            .Reverse()
            .Concat(globalClosedTypes.Reverse())
            .ToList();
    }

    private static void AppendBehaviorWrap(StringBuilder sb, string closedType, bool hasResult)
    {
        string asyncModifier = hasResult ? "" : "async ";
        string awaitModifier = hasResult ? "" : "await ";
        string configureAwait = hasResult ? "" : ".ConfigureAwait(false)";
        string nextDelegate = hasResult
            ? "capturedNext"
            : $"async () => {{ await capturedNext().ConfigureAwait(false); return {UnitTypeName}.Value; }}";

        sb.AppendLine(
            $$"""
                        {
                            var capturedNext = next;
                            next = {{asyncModifier}}() => {{awaitModifier}}_serviceProvider
                                .GetRequiredService<{{closedType}}>()
                                .HandleAsync(
                                    request,
                                    {{nextDelegate}},
                                    cancellationToken){{configureAwait}};
                        }
            """
        );
    }

    private static string GenerateMediatorExtensions(
        IReadOnlyList<HandlerInfo> handlers,
        string generatedNamespace
    )
    {
        StringBuilder sb = new StringBuilder();
        sb.AppendLine(
            @"// <auto-generated />
#nullable enable
using LinKit.Core.Cqrs;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

"
        );
        sb.AppendLine($"namespace {generatedNamespace}");
        sb.AppendLine("{");
        sb.AppendLine("    public static class MediatorGeneratedExtensions");
        sb.AppendLine("    {");

        // Commands (Void)
        foreach (
            var h in handlers.Where(x =>
                !x.IsNotification
                && GetCleanName(x.HandlerInterface) == ICommandHandlerName
                && x.ResponseType == UnitTypeName
            )
        )
        {
            sb.AppendLine(
                $@"        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Task SendAsync(
            this IMediator mediator,
            {h.RequestType} command,
            CancellationToken cancellationToken = default)
        {{
            if (mediator is global::{generatedNamespace}.Mediator m)
            {{
                return m.HandleVoidRequest(command, cancellationToken);
            }}
            return mediator.DispatchAsync(command, cancellationToken);
        }}
"
            );
        }

        // Commands (With Response)
        foreach (
            var h in handlers.Where(x =>
                !x.IsNotification
                && GetCleanName(x.HandlerInterface) == ICommandHandlerName
                && x.ResponseType != UnitTypeName
            )
        )
        {
            sb.AppendLine(
                $@"        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Task<{h.ResponseType}> SendAsync(
            this IMediator mediator,
            {h.RequestType} command,
            CancellationToken cancellationToken = default)
        {{
            if (mediator is global::{generatedNamespace}.Mediator m)
            {{
                return m.HandleResultRequest(command, cancellationToken);
            }}
            return mediator.DispatchAsync<{h.ResponseType}>(command, cancellationToken);
        }}
"
            );
        }

        // Queries
        foreach (
            var h in handlers.Where(x =>
                !x.IsNotification && GetCleanName(x.HandlerInterface) == IQueryHandlerName
            )
        )
        {
            sb.AppendLine(
                $@"        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Task<{h.ResponseType}> QueryAsync(
            this IMediator mediator,
            {h.RequestType} query,
            CancellationToken cancellationToken = default)
        {{
            if (mediator is global::{generatedNamespace}.Mediator m)
            {{
                return m.HandleResultRequest(query, cancellationToken);
            }}
            return mediator.DispatchQueryAsync<{h.ResponseType}>(query, cancellationToken);
        }}
"
            );
        }

        // Notifications
        var notificationGroups = handlers
            .Where(h => h.IsNotification)
            .GroupBy(h => h.RequestType)
            .ToList();

        foreach (var group in notificationGroups)
        {
            string safeName = GetSafeMethodSuffix(group.Key);
            sb.AppendLine(
                $@"        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Task PublishAsync(
            this IMediator mediator,
            {group.Key} notification,
            PublishStrategy strategy = PublishStrategy.Sequential,
            CancellationToken ct = default)
        {{
            if (mediator is global::{generatedNamespace}.Mediator m)
            {{
                return m.Publish_{safeName}(notification, strategy, ct);
            }}
            return mediator.DispatchNotificationAsync(notification, strategy, ct);
        }}
"
            );
        }

        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }
    #endregion

    /// <summary>
    /// Structural equality for the CQRS pipeline model, so an unrelated edit does not regenerate the mediator.
    /// Every field the generator reads is compared; symbols use semantic equality and locations compare by file and
    /// span because each compilation creates new <see cref="Location"/> instances.
    /// </summary>
    private sealed class CqrsServicesComparer
        : IEqualityComparer<(
            IReadOnlyList<HandlerInfo> Handlers,
            IReadOnlyList<BehaviorInfo> Behaviors
        )>
    {
        public bool Equals(
            (IReadOnlyList<HandlerInfo> Handlers, IReadOnlyList<BehaviorInfo> Behaviors) x,
            (IReadOnlyList<HandlerInfo> Handlers, IReadOnlyList<BehaviorInfo> Behaviors) y
        )
        {
            if (ReferenceEquals(x.Handlers, y.Handlers) && ReferenceEquals(x.Behaviors, y.Behaviors))
                return true;

            if (x.Handlers.Count != y.Handlers.Count || x.Behaviors.Count != y.Behaviors.Count)
                return false;

            for (int i = 0; i < x.Handlers.Count; i++)
            {
                if (!HandlerEquals(x.Handlers[i], y.Handlers[i]))
                    return false;
            }

            for (int i = 0; i < x.Behaviors.Count; i++)
            {
                if (!BehaviorEquals(x.Behaviors[i], y.Behaviors[i]))
                    return false;
            }

            return true;
        }

        public int GetHashCode(
            (IReadOnlyList<HandlerInfo> Handlers, IReadOnlyList<BehaviorInfo> Behaviors) obj
        ) => (obj.Handlers.Count * 397) ^ obj.Behaviors.Count;

        private static bool HandlerEquals(HandlerInfo x, HandlerInfo y) =>
            x.HandlerType == y.HandlerType
            && x.RequestType == y.RequestType
            && x.ResponseType == y.ResponseType
            && x.HandlerInterface == y.HandlerInterface
            && x.IsNotification == y.IsNotification
            && LocationEquals(x.HandlerLocation, y.HandlerLocation)
            && SymbolEquals(x.RequestSymbol, y.RequestSymbol)
            && SymbolEquals(x.ResponseSymbol, y.ResponseSymbol)
            && SymbolsEqual(x.RequestMarkers, y.RequestMarkers)
            && StringsEqual(x.SpecificBehaviors, y.SpecificBehaviors);

        private static bool BehaviorEquals(BehaviorInfo x, BehaviorInfo y) =>
            x.UnboundBehaviorType == y.UnboundBehaviorType
            && x.Order == y.Order
            && SymbolEquals(x.TargetType, y.TargetType)
            && SymbolEquals(x.RequestParameter, y.RequestParameter)
            && SymbolEquals(x.ResponseParameter, y.ResponseParameter)
            && SymbolsEqual(x.RequestConstraints, y.RequestConstraints)
            && SymbolsEqual(x.ResponseConstraints, y.ResponseConstraints);

        private static bool SymbolEquals(ISymbol? x, ISymbol? y) =>
            SymbolEqualityComparer.Default.Equals(x, y);

        private static bool SymbolsEqual(IReadOnlyList<ITypeSymbol> x, IReadOnlyList<ITypeSymbol> y)
        {
            if (x.Count != y.Count)
                return false;
            for (int i = 0; i < x.Count; i++)
            {
                if (!SymbolEqualityComparer.Default.Equals(x[i], y[i]))
                    return false;
            }
            return true;
        }

        private static bool StringsEqual(IReadOnlyList<string> x, IReadOnlyList<string> y)
        {
            if (x.Count != y.Count)
                return false;
            for (int i = 0; i < x.Count; i++)
            {
                if (x[i] != y[i])
                    return false;
            }
            return true;
        }

        private static bool LocationEquals(Location x, Location y) =>
            x.SourceTree?.FilePath == y.SourceTree?.FilePath && x.SourceSpan == y.SourceSpan;
    }
}
