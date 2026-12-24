extern alias linkitgen;

using System;
using System.Linq;
using Microsoft.CodeAnalysis;
using Xunit;

namespace LinKit.Generator.Tests;

/// <summary>
/// Covers route-group discovery and the generated MapGroup wiring. Before this pass class-level
/// <c>[ApiRouteGroup]</c> was accepted by the attribute but never read, and a group tag was emitted twice.
/// </summary>
public sealed class EndpointsGeneratorTests
{
    [Fact]
    public void AssemblyGroupAppliesItsPrefixAndTagOnce()
    {
        const string source = """
            using System;
            using LinKit.Core.Cqrs;
            using LinKit.Core.Endpoints;

            [assembly: ApiRouteGroup("api/v1", Tag = "V1")]

            [HttpGet("api/v1/things/{id:guid}")]
            public sealed record GetThing(Guid Id) : IQuery<int>;

            [CqrsHandler]
            public sealed class GetThingHandler : IQueryHandler<GetThing, int>
            {
                public System.Threading.Tasks.Task<int> HandleAsync(
                    GetThing request,
                    System.Threading.CancellationToken cancellationToken = default) =>
                    System.Threading.Tasks.Task.FromResult(1);
            }
            """;

        var compilation = GeneratorHost.Compile(source);
        var (run, output, _) = GeneratorHost.Run(
            new linkitgen::LinKit.Generator.Generators.RootGenerator(),
            compilation
        );

        Assert.Null(run.Exception);
        string text = GeneratorHost.AllGeneratedText(run);

        Assert.Contains("app.MapGroup(\"/api/v1\")", text);
        // The prefix is stripped from the endpoint route and the group tag is not duplicated on the endpoint.
        Assert.Contains(".MapGet(\"things/{id:guid}\"", text);
        Assert.Equal(1, Count(text, ".WithTags(\"V1\")"));
        GeneratorHost.AssertCompiles(output);
    }

    [Fact]
    public void ClassLevelGroupIsScopedToItsNamespace()
    {
        const string source = """
            using System;
            using LinKit.Core.Cqrs;
            using LinKit.Core.Endpoints;

            namespace Shop.Features.Catalog
            {
                [ApiRouteGroup("api/catalog", Tag = "Catalog")]
                public sealed class CatalogModule;

                [HttpGet("products")]
                public sealed record ListProducts : IQuery<int>;

                [CqrsHandler]
                public sealed class ListProductsHandler : IQueryHandler<ListProducts, int>
                {
                    public System.Threading.Tasks.Task<int> HandleAsync(
                        ListProducts request,
                        System.Threading.CancellationToken cancellationToken = default) =>
                        System.Threading.Tasks.Task.FromResult(1);
                }
            }

            namespace Shop.Features.Orders
            {
                [HttpGet("orders")]
                public sealed record ListOrders : IQuery<int>;

                [CqrsHandler]
                public sealed class ListOrdersHandler : IQueryHandler<ListOrders, int>
                {
                    public System.Threading.Tasks.Task<int> HandleAsync(
                        ListOrders request,
                        System.Threading.CancellationToken cancellationToken = default) =>
                        System.Threading.Tasks.Task.FromResult(1);
                }
            }
            """;

        var compilation = GeneratorHost.Compile(source);
        var (run, output, _) = GeneratorHost.Run(
            new linkitgen::LinKit.Generator.Generators.RootGenerator(),
            compilation
        );

        Assert.Null(run.Exception);
        string text = GeneratorHost.AllGeneratedText(run);

        Assert.Contains("app.MapGroup(\"/api/catalog\")", text);
        Assert.Contains(".MapGet(\"products\"", text);
        // The Orders endpoint is outside the Catalog namespace and must stay on the root builder.
        Assert.Contains("app.MapGet(\"orders\"", text);
        GeneratorHost.AssertCompiles(output);
    }

    [Fact]
    public void GroupAuthorizationAndFiltersAreEmittedOnTheGroup()
    {
        const string source = """
            using System;
            using System.Threading.Tasks;
            using LinKit.Core.Cqrs;
            using LinKit.Core.Endpoints;
            using Microsoft.AspNetCore.Http;

            [assembly: ApiRouteGroup("api/secure", RequireAuthorization = true, Policies = "Admin,Ops", Filters = new[] { typeof(AuditFilter) })]

            public sealed class AuditFilter : IEndpointFilter
            {
                public ValueTask<object?> InvokeAsync(
                    EndpointFilterInvocationContext context,
                    EndpointFilterDelegate next) => next(context);
            }

            [HttpGet("api/secure/values")]
            public sealed record GetSecureValue : IQuery<int>;

            [CqrsHandler]
            public sealed class GetSecureValueHandler : IQueryHandler<GetSecureValue, int>
            {
                public Task<int> HandleAsync(
                    GetSecureValue request,
                    System.Threading.CancellationToken cancellationToken = default) =>
                    Task.FromResult(1);
            }
            """;

        var compilation = GeneratorHost.Compile(source);
        var (run, output, _) = GeneratorHost.Run(
            new linkitgen::LinKit.Generator.Generators.RootGenerator(),
            compilation
        );

        Assert.Null(run.Exception);
        string text = GeneratorHost.AllGeneratedText(run);

        Assert.Contains(".RequireAuthorization(\"Admin\", \"Ops\")", text);
        Assert.Contains(".AddEndpointFilter<global::AuditFilter>()", text);
        GeneratorHost.AssertCompiles(output);
    }

    [Fact]
    public void GeneratedExceptionHandlerMapsLinKitValidationExceptionToBadRequest()
    {
        const string source = """
            using System;
            using System.Threading.Tasks;
            using LinKit.Core.Cqrs;
            using LinKit.Core.Endpoints;

            [HttpPost("things")]
            public sealed record CreateThing : ICommand<int>;

            [CqrsHandler]
            public sealed class CreateThingHandler : ICommandHandler<CreateThing, int>
            {
                public Task<int> HandleAsync(
                    CreateThing request,
                    System.Threading.CancellationToken cancellationToken = default) =>
                    Task.FromResult(1);
            }
            """;

        var compilation = GeneratorHost.Compile(source);
        var (run, output, _) = GeneratorHost.Run(
            new linkitgen::LinKit.Generator.Generators.RootGenerator(),
            compilation
        );

        Assert.Null(run.Exception);
        string text = GeneratorHost.AllGeneratedText(run);

        Assert.Contains("case global::LinKit.Core.Validation.ValidationException ex:", text);
        Assert.Contains(
            "case global::System.ComponentModel.DataAnnotations.ValidationException ex:",
            text
        );
        GeneratorHost.AssertCompiles(output);
    }

    [Fact]
    public void ResultEndpointsKeepThePayloadTypeForAotAndOpenApi()
    {
        const string source = """
            using System;
            using System.Threading.Tasks;
            using LinKit.Core.Cqrs;
            using LinKit.Core.Endpoints;
            using LinKit.Core.Results;

            [HttpGet("things/{id:guid}")]
            public sealed record GetThing(Guid Id) : IQuery<Result<int>>;

            [CqrsHandler]
            public sealed class GetThingHandler : IQueryHandler<GetThing, Result<int>>
            {
                public Task<Result<int>> HandleAsync(
                    GetThing request,
                    System.Threading.CancellationToken cancellationToken = default) =>
                    Task.FromResult(Result<int>.Success(1));
            }
            """;

        var compilation = GeneratorHost.Compile(source);
        var (run, output, _) = GeneratorHost.Run(
            new linkitgen::LinKit.Generator.Generators.RootGenerator(),
            compilation
        );

        Assert.Null(run.Exception);
        string text = GeneratorHost.AllGeneratedText(run);

        Assert.Contains(
            "ToResult<T>(global::LinKit.Core.Results.Result<T> result",
            text
        );
        Assert.Contains(".Produces<int>(200)", text);
        Assert.DoesNotContain(
            ".Produces<global::LinKit.Core.Results.Result<int>>",
            text
        );
        GeneratorHost.AssertCompiles(output);
    }

    private static int Count(string text, string value)
    {
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }
        return count;
    }
}
