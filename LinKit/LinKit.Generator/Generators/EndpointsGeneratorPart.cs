using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace LinKit.Generator.Generators;

internal record RouteGroupInfo(
    string Prefix,
    string? Tag,
    string? Feature,
    bool RequireAuthorization,
    string? Policies,
    IReadOnlyList<string> Filters,
    // Set for a class-level [ApiRouteGroup]; null for an assembly-level one. When set, the group applies to endpoints
    // declared in that namespace (or a child namespace), which is how a module marker class scopes its group.
    string? OwnerNamespace = null
);

internal record EndpointInfo(
    string RequestType,
    string ResponseType,
    string? CustomResponseType,
    string HttpMethod,
    string Route,
    bool IsCommandWithoutResult,
    bool IsCommand,
    string FeatureName,
    string? CustomName,
    string? GroupPrefix,
    string? Policies,
    string? Roles,
    bool RequireAuthorization,
    bool AllowAnonymous,
    string? Summary,
    string? Description,
    string? RateLimitPolicy,
    string? CorsPolicy,
    string? Version,
    string? Tag,
    string? MediatorKey,
    IReadOnlyList<string> Filters,
    int SuccessStatusCode,
    IReadOnlyList<int> ProducesStatusCodes,
    bool AsParameters,
    bool Deprecated,
    bool ExcludeFromDescription,
    string? OperationId
);

internal record ExceptionMappingInfo(
    string ExceptionType,
    int StatusCode,
    string? Title,
    bool IncludeDetails,
    bool LogException,
    string LogLevel
);

internal sealed class RouteGroupListComparer : IEqualityComparer<List<RouteGroupInfo>>
{
    public static readonly RouteGroupListComparer Instance = new();

    public bool Equals(List<RouteGroupInfo>? left, List<RouteGroupInfo>? right)
    {
        if (ReferenceEquals(left, right))
            return true;
        if (left is null || right is null || left.Count != right.Count)
            return false;

        for (int i = 0; i < left.Count; i++)
        {
            RouteGroupInfo a = left[i];
            RouteGroupInfo b = right[i];
            if (
                a.Prefix != b.Prefix
                || a.Tag != b.Tag
                || a.Feature != b.Feature
                || a.RequireAuthorization != b.RequireAuthorization
                || a.Policies != b.Policies
                || a.OwnerNamespace != b.OwnerNamespace
                || !a.Filters.SequenceEqual(b.Filters, StringComparer.Ordinal)
            )
            {
                return false;
            }
        }

        return true;
    }

    public int GetHashCode(List<RouteGroupInfo> groups)
    {
        unchecked
        {
            int hash = 17;
            foreach (RouteGroupInfo group in groups)
            {
                hash = (hash * 31) + StringComparer.Ordinal.GetHashCode(group.Prefix);
                hash =
                    (hash * 31)
                    + (group.Tag is null ? 0 : StringComparer.Ordinal.GetHashCode(group.Tag));
                hash =
                    (hash * 31)
                    + (group.Feature is null
                        ? 0
                        : StringComparer.Ordinal.GetHashCode(group.Feature));
                hash = (hash * 31) + group.RequireAuthorization.GetHashCode();
                hash =
                    (hash * 31)
                    + (group.Policies is null
                        ? 0
                        : StringComparer.Ordinal.GetHashCode(group.Policies));
                hash =
                    (hash * 31)
                    + (group.OwnerNamespace is null
                        ? 0
                        : StringComparer.Ordinal.GetHashCode(group.OwnerNamespace));
                foreach (string filter in group.Filters)
                    hash = (hash * 31) + StringComparer.Ordinal.GetHashCode(filter);
                hash = (hash * 31) + group.Filters.Count;
            }
            return (hash * 31) + groups.Count;
        }
    }
}

internal static class EndpointsGeneratorPart
{
    private const string EndpointAttributeName = "LinKit.Core.Endpoints.ApiEndpointAttribute";
    private const string RouteGroupAttributeName = "LinKit.Core.Endpoints.ApiRouteGroupAttribute";
    private const string ExceptionMappingAttributeName =
        "LinKit.Core.Endpoints.ApiExceptionMappingAttribute";
    private const string EndpointFilterAttributeName =
        "LinKit.Core.Endpoints.EndpointFilterAttribute";
    private const string HttpGetAttributeName = "LinKit.Core.Endpoints.HttpGetAttribute";
    private const string HttpPostAttributeName = "LinKit.Core.Endpoints.HttpPostAttribute";
    private const string HttpPutAttributeName = "LinKit.Core.Endpoints.HttpPutAttribute";
    private const string HttpDeleteAttributeName = "LinKit.Core.Endpoints.HttpDeleteAttribute";
    private const string HttpPatchAttributeName = "LinKit.Core.Endpoints.HttpPatchAttribute";
    private const string ICommandInterfaceName = "LinKit.Core.Cqrs.ICommand";
    private const string IQueryInterfaceName = "LinKit.Core.Cqrs.IQuery";

    private static readonly DiagnosticDescriptor EndpointMissingCqrsContract = new(
        id: "LNKEP001",
        title: "Endpoint request does not implement ICommand or IQuery",
        messageFormat: "Type '{0}' has an endpoint attribute but does not implement ICommand or IQuery; no endpoint will be generated for it",
        category: "LinKit.Endpoints",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Endpoint request types must implement LinKit.Core.Cqrs.ICommand or IQuery to be mapped.");

    #region Pipeline Setup

    public static void Initialize(
        IncrementalGeneratorInitializationContext context,
        IncrementalValueProvider<string> generatedNamespace)
    {
        // Assembly-level groups keep their existing semantics. Class-level groups were accepted by the attribute but
        // ignored by the generator; they are collected here and scoped to the declaring namespace (or the Feature they
        // name), so a module marker class can own its group without touching every endpoint.
        IncrementalValueProvider<(List<RouteGroupInfo> Groups, List<string> Filters)> assemblyGroups =
            context.CompilationProvider.Select(
                (compilation, _) =>
                {
                    List<RouteGroupInfo> groups = [];
                    List<string> assemblyFilters = [];

                    foreach (AttributeData attr in compilation.Assembly.GetAttributes())
                    {
                        if (attr.AttributeClass?.ToDisplayString() == EndpointFilterAttributeName)
                        {
                            if (attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is ITypeSymbol filterSymbol)
                            {
                                assemblyFilters.Add(filterSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
                            }
                        }
                    }

                    foreach (AttributeData attr in compilation.Assembly.GetAttributes())
                    {
                        if (attr.AttributeClass?.ToDisplayString() == RouteGroupAttributeName)
                        {
                            RouteGroupInfo? group = ExtractRouteGroupInfo(attr, ownerNamespace: null);
                            if (group != null)
                                groups.Add(ApplyAssemblyFilters(group, assemblyFilters));
                        }
                    }
                    return (groups, assemblyFilters);
                }
            );

        IncrementalValuesProvider<RouteGroupInfo> classGroups = context
            .SyntaxProvider.ForAttributeWithMetadataName(
                RouteGroupAttributeName,
                predicate: static (node, _) => node is ClassDeclarationSyntax,
                transform: static (ctx, _) =>
                {
                    string? ownerNamespace = ctx.TargetSymbol.ContainingNamespace?.ToDisplayString();
                    List<RouteGroupInfo> groups = [];
                    foreach (AttributeData attr in ctx.Attributes)
                    {
                        RouteGroupInfo? group = ExtractRouteGroupInfo(attr, ownerNamespace);
                        if (group != null)
                            groups.Add(group);
                    }
                    return (IReadOnlyList<RouteGroupInfo>)groups;
                }
            )
            .SelectMany(static (items, _) => items);

        IncrementalValueProvider<List<RouteGroupInfo>> routeGroups = assemblyGroups
            .Combine(classGroups.Collect())
            .Select(
                (data, _) =>
                {
                    List<RouteGroupInfo> groups = [.. data.Left.Groups];

                    foreach (RouteGroupInfo group in data.Right)
                    {
                        // Assembly-level EndpointFilter attributes apply to every group, including class-level ones.
                        RouteGroupInfo effective = ApplyAssemblyFilters(group, data.Left.Filters);
                        bool duplicate = groups.Any(existing =>
                            existing.Prefix == effective.Prefix
                            && existing.Feature == effective.Feature
                            && existing.OwnerNamespace == effective.OwnerNamespace
                            && existing.Tag == effective.Tag
                            && existing.RequireAuthorization == effective.RequireAuthorization
                            && existing.Policies == effective.Policies
                        );
                        if (!duplicate)
                            groups.Add(effective);
                    }

                    // Deterministic ordering keeps the generated file stable across incremental runs.
                    groups.Sort(
                        static (left, right) =>
                        {
                            int byNamespace = string.CompareOrdinal(
                                left.OwnerNamespace ?? string.Empty,
                                right.OwnerNamespace ?? string.Empty
                            );
                            if (byNamespace != 0)
                                return byNamespace;
                            int byFeature = string.CompareOrdinal(
                                left.Feature ?? string.Empty,
                                right.Feature ?? string.Empty
                            );
                            return byFeature != 0
                                ? byFeature
                                : string.CompareOrdinal(left.Prefix, right.Prefix);
                        }
                    );

                    return groups;
                }
            )
            .WithComparer(RouteGroupListComparer.Instance);

        IncrementalValuesProvider<EndpointInfo?> endpointDeclarations =
            GetEndpointDeclarations(context);

        var invalidEndpoints = context.SyntaxProvider.CreateSyntaxProvider(
            static (node, _) =>
                node is TypeDeclarationSyntax { AttributeLists.Count: > 0 } and
                    (ClassDeclarationSyntax or RecordDeclarationSyntax),
            static (ctx, _) =>
            {
                if (ctx.SemanticModel.GetDeclaredSymbol(ctx.Node) is not INamedTypeSymbol symbol)
                    return ((string Name, Location Location)?)null;

                bool hasEndpointAttribute = symbol.GetAttributes().Any(a =>
                {
                    var name = a.AttributeClass?.ToDisplayString();
                    return name is EndpointAttributeName or HttpGetAttributeName or HttpPostAttributeName
                        or HttpPutAttributeName or HttpDeleteAttributeName or HttpPatchAttributeName;
                });
                if (!hasEndpointAttribute) return null;

                bool hasCqrsContract = symbol.AllInterfaces.Any(i =>
                {
                    var name = i.OriginalDefinition.ToDisplayString();
                    return name.StartsWith(IQueryInterfaceName, StringComparison.Ordinal)
                        || name.StartsWith(ICommandInterfaceName, StringComparison.Ordinal);
                });
                if (hasCqrsContract) return null;

                var location = (ctx.Node as TypeDeclarationSyntax)?.Identifier.GetLocation() ?? ctx.Node.GetLocation();
                return (symbol.ToDisplayString(), location);
            }
        ).Where(static item => item is not null);

        context.RegisterSourceOutput(invalidEndpoints.Collect(), static (spc, items) =>
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in items)
            {
                if (item is { } valid && seen.Add(valid.Name))
                {
                    spc.ReportDiagnostic(Diagnostic.Create(EndpointMissingCqrsContract, valid.Location, valid.Name));
                }
            }
        });

        IncrementalValuesProvider<ExceptionMappingInfo?> exceptionMappings = context
            .SyntaxProvider.ForAttributeWithMetadataName(
                ExceptionMappingAttributeName,
                predicate: (node, _) => node is ClassDeclarationSyntax,
                transform: (ctx, _) => GetExceptionMappingInfo(ctx)
            )
            .Where(info => info is not null);

        context.RegisterSourceOutput(
            endpointDeclarations.Collect().Combine(routeGroups).Combine(generatedNamespace),
            (spc, data) =>
            {
                spc.CancellationToken.ThrowIfCancellationRequested();
                var (endpointsAndGroups, namespaceName) = data;
                var (endpoints, groups) = endpointsAndGroups;
                List<EndpointInfo> validEndpoints = endpoints.OfType<EndpointInfo>().ToList();
                if (!validEndpoints.Any())
                {
                    return;
                }

                string source = GenerateEndpointsExtension(validEndpoints, groups, namespaceName);
                spc.AddSource("LinKit.Core.Endpoints.g.cs", SourceText.From(source, Encoding.UTF8));
            }
        );

        context.RegisterSourceOutput(
            exceptionMappings.Collect().Combine(context.CompilationProvider).Combine(generatedNamespace),
            (spc, data) =>
            {
                var (mappingsAndCompilation, namespaceName) = data;
                var (mappings, compilation) = mappingsAndCompilation;

                // Console/worker apps do not reference ASP.NET Core; emitting the middleware there would not compile.
                if (compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Builder.IApplicationBuilder") is null)
                {
                    return;
                }

                List<ExceptionMappingInfo> validMappings = mappings
                    .OfType<ExceptionMappingInfo>()
                    .ToList();
                string source = GenerateExceptionHandlerMiddleware(validMappings, namespaceName);
                spc.AddSource("LinKit.Core.ExceptionHandler.g.cs", SourceText.From(source, Encoding.UTF8));
            }
        );
    }

    #endregion

    #region Data Collection

    private static IncrementalValuesProvider<EndpointInfo?> GetEndpointDeclarations(
        IncrementalGeneratorInitializationContext context
    )
    {
        var endpoints = context
            .SyntaxProvider.ForAttributeWithMetadataName(
                EndpointAttributeName,
                static (node, _) =>
                    node is ClassDeclarationSyntax or RecordDeclarationSyntax,
                static (attributeContext, _) =>
                    GetEndpointInfoFromSymbol(
                        (INamedTypeSymbol)attributeContext.TargetSymbol,
                        EndpointAttributeName
                    )
            )
            .Collect()
            .Combine(
                context
                    .SyntaxProvider.ForAttributeWithMetadataName(
                        HttpGetAttributeName,
                        static (node, _) =>
                            node is ClassDeclarationSyntax or RecordDeclarationSyntax,
                        static (attributeContext, _) =>
                            GetEndpointInfoFromSymbol(
                                (INamedTypeSymbol)attributeContext.TargetSymbol,
                                HttpGetAttributeName
                            )
                    )
                    .Collect()
            )
            .Select((pair, _) => pair.Left.AddRange(pair.Right))
            .Combine(
                context
                    .SyntaxProvider.ForAttributeWithMetadataName(
                        HttpPostAttributeName,
                        static (node, _) =>
                            node is ClassDeclarationSyntax or RecordDeclarationSyntax,
                        static (attributeContext, _) =>
                            GetEndpointInfoFromSymbol(
                                (INamedTypeSymbol)attributeContext.TargetSymbol,
                                HttpPostAttributeName
                            )
                    )
                    .Collect()
            )
            .Select((pair, _) => pair.Left.AddRange(pair.Right))
            .Combine(
                context
                    .SyntaxProvider.ForAttributeWithMetadataName(
                        HttpPutAttributeName,
                        static (node, _) =>
                            node is ClassDeclarationSyntax or RecordDeclarationSyntax,
                        static (attributeContext, _) =>
                            GetEndpointInfoFromSymbol(
                                (INamedTypeSymbol)attributeContext.TargetSymbol,
                                HttpPutAttributeName
                            )
                    )
                    .Collect()
            )
            .Select((pair, _) => pair.Left.AddRange(pair.Right))
            .Combine(
                context
                    .SyntaxProvider.ForAttributeWithMetadataName(
                        HttpDeleteAttributeName,
                        static (node, _) =>
                            node is ClassDeclarationSyntax or RecordDeclarationSyntax,
                        static (attributeContext, _) =>
                            GetEndpointInfoFromSymbol(
                                (INamedTypeSymbol)attributeContext.TargetSymbol,
                                HttpDeleteAttributeName
                            )
                    )
                    .Collect()
            )
            .Select((pair, _) => pair.Left.AddRange(pair.Right))
            .Combine(
                context
                    .SyntaxProvider.ForAttributeWithMetadataName(
                        HttpPatchAttributeName,
                        static (node, _) =>
                            node is ClassDeclarationSyntax or RecordDeclarationSyntax,
                        static (attributeContext, _) =>
                            GetEndpointInfoFromSymbol(
                                (INamedTypeSymbol)attributeContext.TargetSymbol,
                                HttpPatchAttributeName
                            )
                    )
                    .Collect()
            )
            .Select((pair, _) => pair.Left.AddRange(pair.Right));

        return endpoints.SelectMany((items, _) => items);
    }

    private static RouteGroupInfo? ExtractRouteGroupInfo(
        AttributeData attr,
        string? ownerNamespace
    )
    {
        if (attr.ConstructorArguments.Length == 0)
        {
            return null;
        }

        string? prefix = attr.ConstructorArguments[0].Value as string;
        if (string.IsNullOrEmpty(prefix))
        {
            return null;
        }

        string? tag = null,
            feature = null,
            policies = null;
        bool requireAuth = false;
        List<string> filters = [];

        foreach (KeyValuePair<string, TypedConstant> named in attr.NamedArguments)
        {
            switch (named.Key)
            {
                case "Tag":
                    tag = named.Value.Value as string;
                    break;
                case "Feature":
                    feature = named.Value.Value as string;
                    break;
                case "RequireAuthorization":
                    requireAuth = (bool)(named.Value.Value ?? false);
                    break;
                case "Policies":
                    policies = named.Value.Value as string;
                    break;
                case "Filters":
                    if (named.Value.Kind == TypedConstantKind.Array)
                    {
                        foreach (var item in named.Value.Values)
                        {
                            if (item.Value is ITypeSymbol filterSymbol)
                            {
                                filters.Add(filterSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
                            }
                        }
                    }
                    break;
            }
        }
        return new RouteGroupInfo(
            prefix!,
            tag,
            feature,
            requireAuth,
            policies,
            filters,
            ownerNamespace
        );
    }

    /// <summary>Merges the assembly-level <c>[EndpointFilter]</c> types into a group without duplicating entries.</summary>
    private static RouteGroupInfo ApplyAssemblyFilters(
        RouteGroupInfo group,
        IReadOnlyList<string> assemblyFilters
    )
    {
        if (assemblyFilters.Count == 0)
            return group;

        List<string> combined = [.. group.Filters];
        foreach (string filter in assemblyFilters)
        {
            if (!combined.Contains(filter))
                combined.Add(filter);
        }

        return group with { Filters = combined };
    }

    private static EndpointInfo? GetEndpointInfoFromSymbol(
        INamedTypeSymbol symbol,
        string expectedAttributeName
    )
    {
        var attributeData = symbol.GetAttributes().FirstOrDefault(a =>
        {
            var name = a.AttributeClass?.ToDisplayString();
            return name != null && (name == EndpointAttributeName ||
                   name == HttpGetAttributeName ||
                   name == HttpPostAttributeName ||
                   name == HttpPutAttributeName ||
                   name == HttpDeleteAttributeName ||
                   name == HttpPatchAttributeName);
        });

        if (
            attributeData?.AttributeClass?.ToDisplayString() != expectedAttributeName
        )
            return null;

        INamedTypeSymbol requestSymbol = symbol;
        string httpMethodStr = "Get";
        string route = "";

        string attrName = attributeData.AttributeClass?.Name ?? "";
        if (attrName.StartsWith("HttpGet")) httpMethodStr = "Get";
        else if (attrName.StartsWith("HttpPost")) httpMethodStr = "Post";
        else if (attrName.StartsWith("HttpPut")) httpMethodStr = "Put";
        else if (attrName.StartsWith("HttpDelete")) httpMethodStr = "Delete";
        else if (attrName.StartsWith("HttpPatch")) httpMethodStr = "Patch";

        if (attributeData.ConstructorArguments.Length >= 2)
        {
            var methodValue = attributeData.ConstructorArguments[0].Value;
            httpMethodStr = methodValue is int i
                ? ((LinKit.Core.Endpoints.ApiMethod)i).ToString()
                : "Get";
            route = attributeData.ConstructorArguments[1].Value as string ?? "";
        }
        else if (attributeData.ConstructorArguments.Length == 1)
        {
            route = attributeData.ConstructorArguments[0].Value as string ?? "";
        }

        route = NormalizeRoute(route);

        INamedTypeSymbol? cqrsInterface = requestSymbol.AllInterfaces.FirstOrDefault(i =>
            i.OriginalDefinition.ToDisplayString().StartsWith(IQueryInterfaceName)
            || i.OriginalDefinition.ToDisplayString().StartsWith(ICommandInterfaceName)
        );

        if (cqrsInterface is null)
        {
            return null;
        }

        string responseType;
        bool isCommandWithoutResult = false;
        bool isCommand = cqrsInterface
            .OriginalDefinition.ToDisplayString()
            .StartsWith(ICommandInterfaceName);

        if (cqrsInterface.TypeArguments.Length > 0)
        {
            responseType = cqrsInterface
                .TypeArguments[0]
                .ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        }
        else
        {
            responseType = "System.ValueTuple";
            isCommandWithoutResult = true;
        }

        string featureName =
            requestSymbol.ContainingNamespace.ToDisplayString().Split('.').LastOrDefault()
            ?? "Default";

        string? customName = null,
            groupPrefix = null,
            policies = null,
            roles = null,
            summary = null,
            description = null,
            rateLimitPolicy = null,
            corsPolicy = null,
            version = null,
            tag = null,
            mediatorKey = null,
            customResponseType = null,
            operationId = null;
        bool requireAuth = false,
            allowAnonymous = false,
            asParameters = false,
            deprecated = false,
            excludeFromDescription = false;
        int successStatusCode = 200;
        List<int> producesStatusCodes = [];
        List<(string FilterType, int Order)> orderedFilters = [];

        foreach (KeyValuePair<string, TypedConstant> named in attributeData.NamedArguments)
        {
            switch (named.Key)
            {
                case "Tag":
                    tag = named.Value.Value as string;
                    break;
                case "Name":
                    customName = named.Value.Value as string;
                    break;
                case "Group":
                    groupPrefix = named.Value.Value as string;
                    break;
                case "Policies":
                    policies = named.Value.Value as string;
                    break;
                case "Roles":
                    roles = named.Value.Value as string;
                    break;
                case "RequireAuthorization":
                    requireAuth = (bool)(named.Value.Value ?? false);
                    break;
                case "AllowAnonymous":
                    allowAnonymous = (bool)(named.Value.Value ?? false);
                    break;
                case "Summary":
                    summary = named.Value.Value as string;
                    break;
                case "Description":
                    description = named.Value.Value as string;
                    break;
                case "RateLimitPolicy":
                    rateLimitPolicy = named.Value.Value as string;
                    break;
                case "CorsPolicy":
                    corsPolicy = named.Value.Value as string;
                    break;
                case "Version":
                    version = named.Value.Value as string;
                    break;
                case "MediatorKey":
                    mediatorKey = named.Value.Value as string;
                    break;
                case "ResponseType":
                    if (named.Value.Value is ITypeSymbol resType)
                    {
                        customResponseType = resType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                    }
                    break;
                case "SuccessStatusCode":
                    if (named.Value.Value is int sc)
                    {
                        successStatusCode = sc;
                    }
                    break;
                case "ProducesStatusCodes":
                    if (named.Value.Kind == TypedConstantKind.Array)
                    {
                        foreach (var val in named.Value.Values)
                        {
                            if (val.Value is int pCode)
                                producesStatusCodes.Add(pCode);
                        }
                    }
                    break;
                case "AsParameters":
                    asParameters = (bool)(named.Value.Value ?? false);
                    break;
                case "Deprecated":
                    deprecated = (bool)(named.Value.Value ?? false);
                    break;
                case "ExcludeFromDescription":
                    excludeFromDescription = (bool)(named.Value.Value ?? false);
                    break;
                case "OperationId":
                    operationId = named.Value.Value as string;
                    break;
                case "Filters":
                    if (named.Value.Kind == TypedConstantKind.Array)
                    {
                        int idx = 0;
                        foreach (var val in named.Value.Values)
                        {
                            if (val.Value is ITypeSymbol fType)
                            {
                                orderedFilters.Add((fType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), idx++));
                            }
                        }
                    }
                    break;
            }
        }

        // Also collect [EndpointFilter(typeof(MyFilter), Order = ...)] attributes from requestSymbol
        foreach (var attr in requestSymbol.GetAttributes())
        {
            if (attr.AttributeClass?.ToDisplayString() == EndpointFilterAttributeName)
            {
                if (attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is ITypeSymbol filterType)
                {
                    int order = 0;
                    if (attr.ConstructorArguments.Length > 1 && attr.ConstructorArguments[1].Value is int o)
                    {
                        order = o;
                    }
                    foreach (var named in attr.NamedArguments)
                    {
                        if (named.Key == "Order" && named.Value.Value is int ord)
                        {
                            order = ord;
                        }
                    }
                    orderedFilters.Add((filterType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), order));
                }
            }
        }

        var sortedFilters = orderedFilters
            .OrderBy(f => f.Order)
            .Select(f => f.FilterType)
            .Distinct()
            .ToList();

        return new EndpointInfo(
            RequestType: requestSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            ResponseType: responseType,
            CustomResponseType: customResponseType,
            HttpMethod: httpMethodStr,
            Route: route,
            IsCommandWithoutResult: isCommandWithoutResult,
            IsCommand: isCommand,
            FeatureName: featureName,
            CustomName: customName,
            GroupPrefix: groupPrefix,
            Policies: policies,
            Roles: roles,
            RequireAuthorization: requireAuth,
            AllowAnonymous: allowAnonymous,
            Summary: summary,
            Description: description,
            RateLimitPolicy: rateLimitPolicy,
            CorsPolicy: corsPolicy,
            Version: version,
            Tag: tag,
            MediatorKey: mediatorKey,
            Filters: sortedFilters,
            SuccessStatusCode: successStatusCode,
            ProducesStatusCodes: producesStatusCodes,
            AsParameters: asParameters,
            Deprecated: deprecated,
            ExcludeFromDescription: excludeFromDescription,
            OperationId: operationId
        );
    }

    private static ExceptionMappingInfo? GetExceptionMappingInfo(
        GeneratorAttributeSyntaxContext context
    )
    {
        if (context.TargetSymbol is not INamedTypeSymbol exceptionSymbol)
        {
            return null;
        }

        AttributeData attributeData = context.Attributes[0];
        int statusCode = (int)(attributeData.ConstructorArguments[0].Value ?? 500);

        string? title = null;
        bool includeDetails = true,
            logException = true;
        string logLevel = "Error";

        foreach (KeyValuePair<string, TypedConstant> named in attributeData.NamedArguments)
        {
            switch (named.Key)
            {
                case "Title":
                    title = named.Value.Value as string;
                    break;
                case "IncludeDetails":
                    includeDetails = (bool)(named.Value.Value ?? true);
                    break;
                case "LogException":
                    logException = (bool)(named.Value.Value ?? true);
                    break;
                case "LogLevel":
                    logLevel = named.Value.Value as string ?? "Error";
                    break;
            }
        }

        return new ExceptionMappingInfo(
            exceptionSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            statusCode,
            title,
            includeDetails,
            logException,
            logLevel
        );
    }

    #endregion

    #region Route Utilities

    private static string NormalizeRoute(string route)
    {
        if (string.IsNullOrWhiteSpace(route))
        {
            return "";
        }

        route = route.Trim();
        if (!route.StartsWith("/"))
        {
            route = "/" + route;
        }

        route = Regex.Replace(route, @"/+", "/");
        if (route.Length > 1 && route.EndsWith("/"))
        {
            route = route.TrimEnd('/');
        }

        // Never throw inside Source Generator to prevent compiler crash (CS8785)
        return route;
    }

    private static bool IsValidRoute(string route)
    {
        string paramPattern = @"\{[a-zA-Z_][a-zA-Z0-9_]*(:.*?)?\}";
        string[] segments = route.Split('/');
        foreach (string segment in segments)
        {
            if (string.IsNullOrEmpty(segment))
            {
                continue;
            }

            if (segment.Contains("{") && !Regex.IsMatch(segment, $"^{paramPattern}$"))
            {
                return false;
            }
        }
        return true;
    }

    #endregion

    #region Source Generation

    private static string GenerateEndpointsExtension(
        IReadOnlyList<EndpointInfo> endpoints,
        IReadOnlyList<RouteGroupInfo> routeGroups,
        string generatedNamespace
    )
    {
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("// <auto-generated> by LinKit.Generator");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using LinKit.Core.Cqrs;");
        sb.AppendLine("using Microsoft.AspNetCore.Builder;");
        sb.AppendLine("using Microsoft.AspNetCore.Http;");
        sb.AppendLine("using Microsoft.AspNetCore.Routing;");
        sb.AppendLine("using Microsoft.Extensions.DependencyInjection;"); // Required for Keyed Services
        sb.AppendLine("using LinKit.Core.Endpoints;");
        // Generated code must compile even when the consumer disables ImplicitUsings.
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Threading;");
        sb.AppendLine("using System.Threading.Tasks;");
        sb.AppendLine();
        sb.AppendLine($"namespace {generatedNamespace}");
        sb.AppendLine("{");
        sb.AppendLine(
            "    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage(\"Trimming\", \"IL2026:RequiresUnreferencedCode\", Justification = \"Generated endpoint routes and response formatting are configured with source generated JSON contexts\")]"
        );
        sb.AppendLine(
            "    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage(\"AOT\", \"IL3050:RequiresDynamicCode\", Justification = \"Generated endpoint routes and response formatting are configured with source generated JSON contexts\")]"
        );
        sb.AppendLine("    internal static partial class GeneratedEndpointsExtensions");
        sb.AppendLine("    {");
        sb.AppendLine();
        sb.AppendLine("        private static IResult ToResult<T>(T result, int statusCode = 200)");
        sb.AppendLine("        {");
        sb.AppendLine("            if (result is null) return Microsoft.AspNetCore.Http.Results.NotFound();");
        sb.AppendLine("            if (result is IResult r) return r;");
        sb.AppendLine();
        sb.AppendLine("            // 0. Clean Architecture Result / Result<T>");
        sb.AppendLine("            if (result is LinKit.Core.Results.Result res)");
        sb.AppendLine("            {");
        sb.AppendLine("                if (!res.IsSuccess)");
        sb.AppendLine("                {");
        sb.AppendLine("                    return res.Status switch");
        sb.AppendLine("                    {");
        sb.AppendLine("                        LinKit.Core.Results.ResultStatus.NotFound => Microsoft.AspNetCore.Http.Results.Problem(detail: res.ErrorMessage, title: res.ErrorCode ?? \"Not Found\", statusCode: 404),");
        sb.AppendLine("                        LinKit.Core.Results.ResultStatus.Conflict => Microsoft.AspNetCore.Http.Results.Problem(detail: res.ErrorMessage, title: res.ErrorCode ?? \"Conflict\", statusCode: 409),");
        sb.AppendLine("                        LinKit.Core.Results.ResultStatus.Unauthorized => Microsoft.AspNetCore.Http.Results.Unauthorized(),");
        sb.AppendLine("                        LinKit.Core.Results.ResultStatus.Forbidden => Microsoft.AspNetCore.Http.Results.Forbid(),");
        sb.AppendLine("                        LinKit.Core.Results.ResultStatus.BadRequest => res.ValidationErrors.Count > 0");
        sb.AppendLine("                            ? Microsoft.AspNetCore.Http.Results.ValidationProblem(System.Linq.Enumerable.ToDictionary(System.Linq.Enumerable.GroupBy(res.ValidationErrors, e => e.PropertyName), g => g.Key, g => System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Select(g, e => e.ErrorMessage))))");
        sb.AppendLine("                            : Microsoft.AspNetCore.Http.Results.Problem(detail: res.ErrorMessage, title: res.ErrorCode ?? \"Bad Request\", statusCode: 400),");
        sb.AppendLine("                        _ => Microsoft.AspNetCore.Http.Results.Problem(detail: res.ErrorMessage, statusCode: 500)");
        sb.AppendLine("                    };");
        sb.AppendLine("                }");
        sb.AppendLine("                var val = res.GetRawValue();");
        sb.AppendLine("                if (val is null) return statusCode switch { 204 => Microsoft.AspNetCore.Http.Results.NoContent(), 201 => Microsoft.AspNetCore.Http.Results.StatusCode(201), 202 => Microsoft.AspNetCore.Http.Results.Accepted(), _ => Microsoft.AspNetCore.Http.Results.StatusCode(statusCode) };");
        // Serialize the payload, not the Result wrapper: TypedResults.Ok(result) would emit
        // { IsSuccess, Status, ErrorCode, Value, ... } as the response body.
        sb.AppendLine("                return statusCode switch { 201 => Microsoft.AspNetCore.Http.TypedResults.Created(string.Empty, val), 202 => Microsoft.AspNetCore.Http.TypedResults.Accepted(string.Empty, val), 204 => Microsoft.AspNetCore.Http.Results.NoContent(), 200 => Microsoft.AspNetCore.Http.TypedResults.Ok(val), _ => Microsoft.AspNetCore.Http.Results.Json(val, statusCode: statusCode) };");
        sb.AppendLine("            }");
        sb.AppendLine();
        sb.AppendLine("            // 1. Clean Architecture FileResponse");
        sb.AppendLine("            if (result is FileResponse file)");
        sb.AppendLine("            {");
        sb.AppendLine("                if (file.Stream is not null)");
        sb.AppendLine("                    return Microsoft.AspNetCore.Http.Results.File(file.Stream, file.ContentType, file.FileName, enableRangeProcessing: file.EnableRangeProcessing, lastModified: file.LastModified);");
        sb.AppendLine("                if (file.Bytes is not null)");
        sb.AppendLine("                    return Microsoft.AspNetCore.Http.Results.File(file.Bytes, file.ContentType, file.FileName, enableRangeProcessing: file.EnableRangeProcessing, lastModified: file.LastModified);");
        sb.AppendLine("                if (!string.IsNullOrEmpty(file.FilePath))");
        sb.AppendLine("                    return Microsoft.AspNetCore.Http.Results.File(file.FilePath, file.ContentType, file.FileName, enableRangeProcessing: file.EnableRangeProcessing, lastModified: file.LastModified);");
        sb.AppendLine("            }");
        sb.AppendLine();
        sb.AppendLine("            // 2. Raw Stream or byte array");
        sb.AppendLine("            if (result is System.IO.Stream s)");
        sb.AppendLine("                return Microsoft.AspNetCore.Http.Results.File(s, \"application/octet-stream\");");
        sb.AppendLine("            if (result is byte[] b)");
        sb.AppendLine("                return Microsoft.AspNetCore.Http.Results.File(b, \"application/octet-stream\");");
        sb.AppendLine();
        sb.AppendLine("            // 3. HTTP Redirects (OAuth, Payment Gateways)");
        sb.AppendLine("            if (result is RedirectResponse redir)");
        sb.AppendLine("                return Microsoft.AspNetCore.Http.Results.Redirect(redir.Url, redir.Permanent, redir.PreserveMethod);");
        sb.AppendLine();
        sb.AppendLine("            // 4. Raw Text, HTML, or XML (Webhooks, SVG)");
        sb.AppendLine("            if (result is ContentResponse content)");
        sb.AppendLine("                return Microsoft.AspNetCore.Http.Results.Content(content.Content, content.ContentType, content.Encoding, content.StatusCode ?? statusCode);");
        sb.AppendLine();
        sb.AppendLine("            // 5. Default JSON / StatusCode Response");
        sb.AppendLine("            return statusCode switch");
        sb.AppendLine("            {");
        sb.AppendLine("                200 => Microsoft.AspNetCore.Http.TypedResults.Ok(result),");
        sb.AppendLine("                201 => Microsoft.AspNetCore.Http.TypedResults.Created(string.Empty, result),");
        sb.AppendLine("                202 => Microsoft.AspNetCore.Http.TypedResults.Accepted(string.Empty, result),");
        sb.AppendLine("                204 => Microsoft.AspNetCore.Http.Results.NoContent(),");
        sb.AppendLine("                _ => Microsoft.AspNetCore.Http.Results.Json(result, statusCode: statusCode)");
        sb.AppendLine("            };");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine("        // Keep the static payload type for System.Text.Json source generation and Native AOT. The generic");
        sb.AppendLine("        // overload above receives Result<T> as T, so its GetRawValue() would box to object and Ok<object>");
        sb.AppendLine("        // would look for JsonTypeInfo<object> under Native AOT.");
        sb.AppendLine("        private static IResult ToResult<T>(global::LinKit.Core.Results.Result<T> result, int statusCode = 200)");
        sb.AppendLine("        {");
        sb.AppendLine("            if (result is null)");
        sb.AppendLine("                return Microsoft.AspNetCore.Http.Results.NotFound();");
        sb.AppendLine("            if (!result.IsSuccess)");
        sb.AppendLine("                return ToResult((global::LinKit.Core.Results.Result)result, statusCode);");
        sb.AppendLine();
        sb.AppendLine("            T value = result.Value;");
        sb.AppendLine("            if (value is null)");
        sb.AppendLine("                return statusCode switch { 204 => Microsoft.AspNetCore.Http.Results.NoContent(), 201 => Microsoft.AspNetCore.Http.Results.StatusCode(201), 202 => Microsoft.AspNetCore.Http.Results.Accepted(), _ => Microsoft.AspNetCore.Http.Results.StatusCode(statusCode) };");
        sb.AppendLine();
        sb.AppendLine("            return statusCode switch");
        sb.AppendLine("            {");
        sb.AppendLine("                200 => Microsoft.AspNetCore.Http.TypedResults.Ok(value),");
        sb.AppendLine("                201 => Microsoft.AspNetCore.Http.TypedResults.Created(string.Empty, value),");
        sb.AppendLine("                202 => Microsoft.AspNetCore.Http.TypedResults.Accepted(string.Empty, value),");
        sb.AppendLine("                204 => Microsoft.AspNetCore.Http.Results.NoContent(),");
        sb.AppendLine("                _ => Microsoft.AspNetCore.Http.TypedResults.Json(value, statusCode: statusCode)");
        sb.AppendLine("            };");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine("        private sealed class DeferredEndpointResult(Func<HttpContext, Task> execute) : IResult");
        sb.AppendLine("        {");
        sb.AppendLine("            public Task ExecuteAsync(HttpContext context) => execute(context);");
        sb.AppendLine("        }");
        sb.AppendLine();

        sb.AppendLine(
            "        public static IEndpointRouteBuilder MapGeneratedEndpoints(this IEndpointRouteBuilder app)"
        );
        sb.AppendLine("        {");

        // Resolve the group per endpoint. A class-level [ApiRouteGroup] is scoped to its namespace, so two modules can
        // share a feature name (or have no group) without forcing every endpoint through one MapGroup call.
        var assignments = endpoints
            .OrderBy(endpoint => endpoint.RequestType, StringComparer.Ordinal)
            .Select(endpoint => (Endpoint: endpoint, Group: ResolveRouteGroup(endpoint, routeGroups)))
            .ToList();

        var groupVariables = new Dictionary<string, string>(StringComparer.Ordinal);
        int groupIndex = 0;

        foreach ((EndpointInfo endpoint, RouteGroupInfo? groupInfo) in assignments)
        {
            string builder = "app";
            if (groupInfo != null)
            {
                string configKey = GroupConfigKey(groupInfo);
                if (!groupVariables.TryGetValue(configKey, out string? groupVariable))
                {
                    string suffix = SanitizeIdentifier(groupInfo.Feature ?? groupInfo.Prefix);
                    groupVariable =
                        $"group_{(suffix.Length == 0 ? "root" : suffix)}_{groupIndex++}";
                    groupVariables[configKey] = groupVariable;

                    sb.AppendLine(
                        $"            // Group: {groupInfo.Prefix} ({groupInfo.Feature ?? groupInfo.OwnerNamespace ?? "assembly"})"
                    );
                    sb.AppendLine(
                        $"            var {groupVariable} = app.MapGroup(\"{EscapeString(NormalizeRoute(groupInfo.Prefix))}\")"
                    );
                    if (!string.IsNullOrEmpty(groupInfo.Tag))
                    {
                        sb.AppendLine($"                .WithTags(\"{EscapeString(groupInfo.Tag!)}\")");
                    }

                    if (groupInfo.RequireAuthorization)
                    {
                        sb.AppendLine("                .RequireAuthorization()");
                    }

                    if (!string.IsNullOrEmpty(groupInfo.Policies))
                    {
                        var policies = groupInfo
                            .Policies!.Split(',')
                            .Select(p => $"\"{EscapeString(p.Trim())}\"");
                        sb.AppendLine(
                            $"                .RequireAuthorization({string.Join(", ", policies)})"
                        );
                    }

                    foreach (var filter in groupInfo.Filters)
                    {
                        sb.AppendLine($"                .AddEndpointFilter<{filter}>()");
                    }

                    sb.AppendLine("                ;");
                    sb.AppendLine();
                }

                builder = groupVariable;
            }

            GenerateEndpoint(sb, endpoint, groupInfo, builder);
        }

        sb.AppendLine("            return app;");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("}");

        return sb.ToString();
    }

    /// <summary>Unwraps <c>Result&lt;TPayload&gt;</c> for OpenAPI, which documents the response body, not the wrapper.</summary>
    private static string OpenApiPayloadType(string responseType)
    {
        const string globalPrefix = "global::LinKit.Core.Results.Result<";
        const string shortPrefix = "LinKit.Core.Results.Result<";
        string? prefix = responseType.StartsWith(globalPrefix, StringComparison.Ordinal)
            ? globalPrefix
            : responseType.StartsWith(shortPrefix, StringComparison.Ordinal)
                ? shortPrefix
                : null;
        return prefix is not null && responseType.EndsWith(">", StringComparison.Ordinal)
            ? responseType.Substring(prefix.Length, responseType.Length - prefix.Length - 1)
            : responseType;
    }

    /// <summary>
    /// Picks the group that applies to one endpoint. Precedence: an exact namespace match from a class-level group,
    /// then a class-level group below that namespace, then an explicit <see cref="RouteGroupInfo.Feature"/>, then the
    /// endpoint's <c>Group</c> prefix, then the legacy rule (group prefix equals the feature/prefix key).
    /// </summary>
    private static RouteGroupInfo? ResolveRouteGroup(
        EndpointInfo endpoint,
        IReadOnlyList<RouteGroupInfo> groups
    )
    {
        string endpointNamespace = NamespaceOf(endpoint.RequestType);
        RouteGroupInfo? best = null;
        int bestScore = -1;

        foreach (RouteGroupInfo group in groups)
        {
            int score = -1;

            if (group.OwnerNamespace is not null)
            {
                if (string.Equals(endpointNamespace, group.OwnerNamespace, StringComparison.Ordinal))
                    score = 100 + group.OwnerNamespace.Length;
                else if (
                    endpointNamespace.StartsWith(
                        group.OwnerNamespace + ".",
                        StringComparison.Ordinal
                    )
                )
                    score = 80 + group.OwnerNamespace.Length;
            }

            if (
                score < 0
                && !string.IsNullOrEmpty(group.Feature)
                && string.Equals(group.Feature, endpoint.FeatureName, StringComparison.OrdinalIgnoreCase)
            )
            {
                score = 60;
            }

            if (
                score < 0
                && endpoint.GroupPrefix is not null
                && string.Equals(group.Prefix, endpoint.GroupPrefix, StringComparison.OrdinalIgnoreCase)
            )
            {
                score = 40;
            }

            if (score < 0)
            {
                // The endpoint route already starts with the group prefix (the common assembly-level layout). Match on
                // the route boundary so /api/v1 does not capture /api/v10.
                string normalizedPrefix = NormalizeRoute(group.Prefix);
                if (
                    endpoint.Route.Equals(normalizedPrefix, StringComparison.OrdinalIgnoreCase)
                    || endpoint.Route.StartsWith(
                        normalizedPrefix + "/",
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                {
                    score = 30;
                }
            }

            if (
                score < 0
                && string.Equals(
                    group.Prefix,
                    endpoint.GroupPrefix ?? endpoint.FeatureName,
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                // Backward compatibility: before class-level groups existed, a group was matched by prefix == feature.
                score = 20;
            }

            if (score > bestScore)
            {
                best = group;
                bestScore = score;
            }
        }

        return best;
    }

    private static string NamespaceOf(string fullyQualifiedTypeName)
    {
        string name = fullyQualifiedTypeName.StartsWith("global::", StringComparison.Ordinal)
            ? fullyQualifiedTypeName.Substring("global::".Length)
            : fullyQualifiedTypeName;

        int lastDot = name.LastIndexOf('.');
        return lastDot <= 0 ? string.Empty : name.Substring(0, lastDot);
    }

    /// <summary>
    /// Identity of a group configuration. Endpoints that resolve to the same configuration share one MapGroup call;
    /// two modules with the same prefix but different tags/filters get separate calls.
    /// </summary>
    private static string GroupConfigKey(RouteGroupInfo group) =>
        string.Join(
            "|",
            group.Prefix,
            group.Tag ?? string.Empty,
            group.Feature ?? string.Empty,
            group.RequireAuthorization ? "1" : "0",
            group.Policies ?? string.Empty,
            string.Join(",", group.Filters)
        );

    private static void GenerateEndpoint(
        StringBuilder sb,
        EndpointInfo endpoint,
        RouteGroupInfo? groupInfo,
        string builder
    )
    {
        List<string> handlerParams = [];
        bool isBodyMethod = !new[] { "GET", "DELETE" }.Contains(endpoint.HttpMethod.ToUpper());
        bool useAsParameters = endpoint.AsParameters || !isBodyMethod;

        if (useAsParameters)
        {
            handlerParams.Add(
                $"[Microsoft.AspNetCore.Http.AsParameters] {endpoint.RequestType} request"
            );
        }
        else
        {
            handlerParams.Add(
                $"[Microsoft.AspNetCore.Mvc.FromBody] {endpoint.RequestType} request"
            );
        }

        // Mediator Injection (Check for Keyed Services)
        string mediatorAttr = string.IsNullOrEmpty(endpoint.MediatorKey)
            ? "[Microsoft.AspNetCore.Mvc.FromServices]"
            : $"[Microsoft.Extensions.DependencyInjection.FromKeyedServices(\"{EscapeString(endpoint.MediatorKey!)}\")]";

        handlerParams.Add($"{mediatorAttr} IMediator mediator");
        handlerParams.Add("CancellationToken cancellationToken");

        string mapMethod = $"Map{endpoint.HttpMethod}";
        string finalRoute;
        if (groupInfo != null)
        {
            string normPrefix = NormalizeRoute(groupInfo.Prefix);
            string routePath = endpoint.Route;
            // Require a segment boundary ('/' or exact match) so prefix "/api/order" never strips "/api/orders" into "/api/order/s".
            if (routePath.Equals(normPrefix, StringComparison.OrdinalIgnoreCase))
            {
                routePath = string.Empty;
            }
            else if (
                routePath.StartsWith(normPrefix + "/", StringComparison.OrdinalIgnoreCase)
            )
            {
                routePath = routePath.Substring(normPrefix.Length);
            }
            finalRoute = routePath.TrimStart('/');
        }
        else
        {
            // Keep the root route "/" intact, but emit the common case without a redundant leading slash. Both forms
            // are equivalent to ASP.NET Core; the trimmed form keeps the generated file consistent with grouped routes.
            finalRoute =
                endpoint.Route.Length > 1 ? endpoint.Route.TrimStart('/') : endpoint.Route;
        }

        sb.AppendLine(
            $"            {builder}.{mapMethod}(\"{EscapeString(finalRoute)}\", ({string.Join(", ", handlerParams)}) =>"
        );
        sb.AppendLine("                new DeferredEndpointResult(async httpContext =>");
        sb.AppendLine("                {");

        if (endpoint.IsCommandWithoutResult)
        {
            sb.AppendLine("                    await mediator.SendAsync(request, cancellationToken);");
            string successResult = endpoint.SuccessStatusCode switch
            {
                204 => "Microsoft.AspNetCore.Http.Results.NoContent()",
                201 => "Microsoft.AspNetCore.Http.Results.StatusCode(Microsoft.AspNetCore.Http.StatusCodes.Status201Created)",
                200 => "Microsoft.AspNetCore.Http.Results.Ok()",
                _ => $"Microsoft.AspNetCore.Http.Results.StatusCode({endpoint.SuccessStatusCode})",
            };
            sb.AppendLine($"                    await {successResult}.ExecuteAsync(httpContext);");
        }
        else
        {
            string call = endpoint.IsCommand ? "SendAsync" : "QueryAsync";
            sb.AppendLine(
                $"                    var result = await mediator.{call}(request, cancellationToken);"
            );
            // Use the ToResult helper to avoid boxing and handle ValueTypes correctly
            sb.AppendLine(
                $"                    await ToResult(result, {endpoint.SuccessStatusCode}).ExecuteAsync(httpContext);"
            );
        }

        sb.AppendLine("                })");
        sb.AppendLine("            )");

        // Filters
        foreach (var filter in endpoint.Filters)
        {
            sb.AppendLine($"            .AddEndpointFilter<{filter}>()");
        }

        // Metadata preservation
        string endpointName = endpoint.OperationId ?? endpoint.CustomName ?? GenerateEndpointName(endpoint);
        sb.AppendLine(
            $"            .WithName(\"{EscapeString(endpointName)}\")"
        );
        // Precedence: explicit endpoint tag, then the group tag, then the feature name. A group tag already flows to
        // every endpoint through MapGroup(), so tagging them again would duplicate the metadata in OpenAPI.
        string? finalTag = !string.IsNullOrEmpty(endpoint.Tag)
            ? endpoint.Tag
            : string.IsNullOrEmpty(groupInfo?.Tag)
                ? endpoint.FeatureName
                : null;
        if (finalTag is not null)
        {
            sb.AppendLine($"            .WithTags(\"{EscapeString(finalTag)}\")");
        }

        if (!string.IsNullOrEmpty(endpoint.Summary))
        {
            sb.AppendLine($"            .WithSummary(\"{EscapeString(endpoint.Summary!)}\")");
        }

        if (!string.IsNullOrEmpty(endpoint.Description))
        {
            sb.AppendLine(
                $"            .WithDescription(\"{EscapeString(endpoint.Description!)}\")"
            );
        }

        if (endpoint.AllowAnonymous)
        {
            sb.AppendLine("            .AllowAnonymous()");
        }
        else if (
            endpoint.RequireAuthorization
            || !string.IsNullOrEmpty(endpoint.Policies)
            || !string.IsNullOrEmpty(endpoint.Roles)
        )
        {
            if (!string.IsNullOrEmpty(endpoint.Roles))
            {
                sb.AppendLine(
                    $"            .RequireAuthorization(new Microsoft.AspNetCore.Authorization.AuthorizeAttribute {{ Roles = \"{EscapeString(endpoint.Roles!)}\" }})"
                );
            }
            else if (!string.IsNullOrEmpty(endpoint.Policies))
            {
                sb.AppendLine(
                    $"            .RequireAuthorization({string.Join(", ", endpoint.Policies!.Split(',').Select(p => $"\"{EscapeString(p.Trim())}\""))})"
                );
            }
            else
            {
                sb.AppendLine("            .RequireAuthorization()");
            }
        }

        if (!string.IsNullOrEmpty(endpoint.RateLimitPolicy))
        {
            sb.AppendLine($"            .RequireRateLimiting(\"{EscapeString(endpoint.RateLimitPolicy!)}\")");
        }

        if (!string.IsNullOrEmpty(endpoint.CorsPolicy))
        {
            sb.AppendLine($"            .RequireCors(\"{EscapeString(endpoint.CorsPolicy!)}\")");
        }

        if (endpoint.Deprecated)
        {
            sb.AppendLine("            .WithMetadata(new System.ObsoleteAttribute())");
        }

        if (endpoint.ExcludeFromDescription)
        {
            sb.AppendLine("            .ExcludeFromDescription()");
        }

        string producesType = OpenApiPayloadType(
            endpoint.CustomResponseType ?? endpoint.ResponseType
        );

        if (endpoint.IsCommandWithoutResult)
        {
            sb.AppendLine($"            .Produces({endpoint.SuccessStatusCode})");
        }
        else if (producesType.Contains("FileResponse") || producesType.Contains("Stream") || producesType.Contains("byte[]"))
        {
            sb.AppendLine($"            .Produces({endpoint.SuccessStatusCode}, contentType: \"application/octet-stream\")");
            sb.AppendLine("            .Produces(StatusCodes.Status404NotFound)");
        }
        else if (producesType.Contains("RedirectResponse"))
        {
            sb.AppendLine($"            .Produces(StatusCodes.Status302Found)");
        }
        else if (producesType.Contains("ContentResponse"))
        {
            sb.AppendLine($"            .Produces<string>({endpoint.SuccessStatusCode}, contentType: \"text/plain\")");
        }
        else
        {
            sb.AppendLine(
                $"            .Produces<{producesType}>({endpoint.SuccessStatusCode})"
            );
            sb.AppendLine("            .Produces(StatusCodes.Status404NotFound)");
        }

        foreach (int statusCode in endpoint.ProducesStatusCodes)
        {
            sb.AppendLine($"            .Produces({statusCode})");
        }

        sb.AppendLine(
            "            .ProducesValidationProblem().ProducesProblem(StatusCodes.Status500InternalServerError);"
        );
    }

    private static string GenerateEndpointName(EndpointInfo endpoint)
    {
        string requestTypeName = endpoint
            .RequestType.Split('.')
            .Last()
            .Replace("Query", "")
            .Replace("Command", "")
            .Replace("Request", "");
        return $"{endpoint.HttpMethod}{requestTypeName}";
    }

    private static string GenerateExceptionHandlerMiddleware(
        IReadOnlyList<ExceptionMappingInfo> mappings,
        string generatedNamespace
    )
    {
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("// <auto-generated> by LinKit.Generator");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using Microsoft.AspNetCore.Builder;");
        sb.AppendLine("using Microsoft.AspNetCore.Http;");
        sb.AppendLine("using Microsoft.AspNetCore.Diagnostics;");
        sb.AppendLine("using Microsoft.Extensions.Logging;");
        sb.AppendLine("using Microsoft.Extensions.Hosting;");
        sb.AppendLine("using System;");
        sb.AppendLine("using System.ComponentModel.DataAnnotations;");
        sb.AppendLine("using System.Net;");
        sb.AppendLine("using System.Threading.Tasks;");
        sb.AppendLine();
        sb.AppendLine($"namespace {generatedNamespace}");
        sb.AppendLine("{");
        sb.AppendLine("    internal static class GeneratedExceptionHandlerExtensions");
        sb.AppendLine("    {");
        sb.AppendLine(
            "        public static IApplicationBuilder UseGeneratedExceptionHandler(this IApplicationBuilder app)"
        );
        sb.AppendLine("        {");
        sb.AppendLine("            app.UseExceptionHandler(appError =>");
        sb.AppendLine("            {");
        sb.AppendLine("                appError.Run(async context =>");
        sb.AppendLine("                {");
        sb.AppendLine(
            "                    var contextFeature = context.Features.Get<IExceptionHandlerFeature>();"
        );
        sb.AppendLine("                    if (contextFeature == null) return;");
        sb.AppendLine(
            "                    var logger = context.RequestServices.GetService(typeof(ILogger<object>)) as ILogger;"
        );
        sb.AppendLine(
            "                    var env = context.RequestServices.GetService(typeof(IHostEnvironment)) as IHostEnvironment;"
        );
        sb.AppendLine("                    var isDevelopment = env?.IsDevelopment() ?? false;");
        sb.AppendLine("                    var exception = contextFeature.Error;");
        sb.AppendLine(
            "                    context.Response.ContentType = \"application/problem+json\";"
        );
        sb.AppendLine("                    switch (exception)");
        sb.AppendLine("                    {");

        // Built-in handlers. LinKit's pipeline throws LinKit.Core.Validation.ValidationException, which is unrelated to
        // System.ComponentModel.DataAnnotations.ValidationException; qualify the type so the generated handler does not
        // silently fall through to 500. The DataAnnotations variant is mapped too for handlers that use it directly.
        AddBuiltInException(
            sb,
            "global::LinKit.Core.Validation.ValidationException",
            "HttpStatusCode.BadRequest",
            "Validation Error",
            400,
            "ex.Message"
        );
        AddBuiltInException(
            sb,
            "global::System.ComponentModel.DataAnnotations.ValidationException",
            "HttpStatusCode.BadRequest",
            "Validation Error",
            400,
            "ex.Message"
        );
        AddBuiltInException(
            sb,
            "UnauthorizedAccessException",
            "HttpStatusCode.Forbidden",
            "Forbidden",
            403,
            "\"You do not have permission to access this resource.\""
        );
        AddBuiltInException(
            sb,
            "ArgumentException",
            "HttpStatusCode.BadRequest",
            "Bad Request",
            400,
            "ex.Message"
        );

        foreach (var mapping in mappings)
        {
            sb.AppendLine($"                        case {mapping.ExceptionType} ex:");
            if (mapping.LogException)
            {
                string logMethod = mapping.LogLevel switch
                {
                    "Warning" => "LogWarning",
                    "Information" => "LogInformation",
                    "Debug" => "LogDebug",
                    "Critical" => "LogCritical",
                    _ => "LogError",
                };
                sb.AppendLine(
                    $"                            logger?.{logMethod}(ex, \"Exception occurred\");"
                );
            }
            sb.AppendLine(
                $"                            context.Response.StatusCode = {mapping.StatusCode};"
            );
            string detailExpr = mapping.IncludeDetails
                ? "isDevelopment ? ex.Message : \"An error occurred.\""
                : "\"An error occurred.\"";
            sb.AppendLine(
                $"                            await WriteProblemJsonAsync(context, \"https://tools.ietf.org/html/rfc7231\", \"{EscapeString(mapping.Title ?? "Error")}\", {mapping.StatusCode}, {detailExpr}, null); break;"
            );
        }

        sb.AppendLine("                        default:");
        sb.AppendLine(
            "                            logger?.LogError(exception, \"Unhandled exception occurred\");"
        );
        sb.AppendLine(
            "                            context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;"
        );
        sb.AppendLine(
            "                            await WriteProblemJsonAsync(context, \"https://tools.ietf.org/html/rfc7231#section-6.6.1\", \"Internal Server Error\", 500, isDevelopment ? exception.Message : \"An unexpected error occurred.\", isDevelopment ? exception.StackTrace : null); break;"
        );
        sb.AppendLine("                    }");
        sb.AppendLine("                });");
        sb.AppendLine("            }); return app;");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine("        private static async Task WriteProblemJsonAsync(HttpContext context, string type, string title, int status, string? detail, string? stackTrace)");
        sb.AppendLine("        {");
        sb.AppendLine("            using var ms = new System.IO.MemoryStream();");
        sb.AppendLine("            using (var writer = new System.Text.Json.Utf8JsonWriter(ms))");
        sb.AppendLine("            {");
        sb.AppendLine("                writer.WriteStartObject();");
        sb.AppendLine("                writer.WriteString(\"type\", type);");
        sb.AppendLine("                writer.WriteString(\"title\", title);");
        sb.AppendLine("                writer.WriteNumber(\"status\", status);");
        sb.AppendLine("                if (detail != null) writer.WriteString(\"detail\", detail);");
        sb.AppendLine("                writer.WriteString(\"instance\", context.Request.Path.Value ?? string.Empty);");
        sb.AppendLine("                if (stackTrace != null) writer.WriteString(\"stackTrace\", stackTrace);");
        sb.AppendLine("                writer.WriteEndObject();");
        sb.AppendLine("            }");
        sb.AppendLine("            await context.Response.Body.WriteAsync(ms.GetBuffer().AsMemory(0, (int)ms.Length), context.RequestAborted);");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static void AddBuiltInException(
        StringBuilder sb,
        string type,
        string statusEnum,
        string title,
        int code,
        string detail
    )
    {
        sb.AppendLine($"                        case {type} ex:");
        sb.AppendLine($"                            logger?.LogWarning(ex, \"{title} occurred\");");
        sb.AppendLine(
            $"                            context.Response.StatusCode = (int){statusEnum};"
        );
        sb.AppendLine(
            $"                            await WriteProblemJsonAsync(context, \"https://tools.ietf.org/html/rfc7231\", \"{title}\", {code}, {detail}, null); break;"
        );
    }

    private static string SanitizeIdentifier(string input) =>
        Regex.Replace(input, @"[^a-zA-Z0-9_]", "_");

    private static string EscapeString(string input) =>
        Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(input, quote: false);

    #endregion
}
