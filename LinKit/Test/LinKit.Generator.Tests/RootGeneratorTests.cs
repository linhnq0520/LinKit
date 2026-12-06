extern alias linkitgen;

using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace LinKit.Generator.Tests;

/// <summary>
/// Drives <see cref="RootGenerator"/> the way the compiler does, so generated output is compiled and incremental
/// caching is observable instead of being inferred from source reading.
/// </summary>
public sealed class RootGeneratorTests
{
    private const string HandlerSource = """
        using System.Threading;
        using System.Threading.Tasks;
        using LinKit.Core.Cqrs;

        public sealed record Ping(int Value) : IQuery<int>;

        [CqrsHandler]
        public sealed class PingHandler : IQueryHandler<Ping, int>
        {
            public Task<int> HandleAsync(Ping query, CancellationToken cancellationToken) =>
                Task.FromResult(query.Value);
        }
        """;

    [Fact]
    public void GeneratesACompilingMediatorForAHandler()
    {
        var compilation = GeneratorHost.Compile(HandlerSource);

        var (run, output, diagnostics) = GeneratorHost.Run(new linkitgen::LinKit.Generator.Generators.RootGenerator(), compilation);

        Assert.Null(run.Exception);
        Assert.DoesNotContain(diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(run.GeneratedSources, s => s.HintName.EndsWith("Mediator.g.cs"));
        Assert.Contains("PingHandler", GeneratorHost.AllGeneratedText(run));
        GeneratorHost.AssertCompiles(output);
    }

    [Fact]
    public void EmitsAMediatorEvenWhenTheProjectHasNoHandlers()
    {
        // A background-job-only project needs the generated mediator; before this change the mediator was skipped
        // and the generated job registration failed to compile.
        var compilation = GeneratorHost.Compile("public sealed class NotAHandler { }");

        var (run, output, _) = GeneratorHost.Run(new linkitgen::LinKit.Generator.Generators.RootGenerator(), compilation);

        Assert.Null(run.Exception);
        Assert.Contains(run.GeneratedSources, s => s.HintName.EndsWith("Mediator.g.cs"));
        GeneratorHost.AssertCompiles(output);
    }

    [Fact]
    public void SecondRunOverAnUnchangedCompilationHitsTheIncrementalCache()
    {
        var compilation = GeneratorHost.Compile(HandlerSource);
        GeneratorDriver driver = GeneratorHost.CreateDriver(new linkitgen::LinKit.Generator.Generators.RootGenerator());

        driver = driver.RunGenerators(compilation);
        driver = driver.RunGenerators(compilation);

        GeneratorRunResult result = driver.GetRunResult().Results.Single();
        Assert.True(result.TrackedSteps.ContainsKey("LinKit.Cqrs.Services"));

        IncrementalStepRunReason[] reasons = result
            .TrackedSteps["LinKit.Cqrs.Services"]
            .SelectMany(step => step.Outputs)
            .Select(output => output.Reason)
            .ToArray();

        Assert.Contains(
            reasons,
            reason =>
                reason is IncrementalStepRunReason.Cached
                    or IncrementalStepRunReason.Unchanged
        );
    }

    [Fact]
    public void MalformedConvertWithDoesNotCrashTheGenerator()
    {
        const string source = """
            using System;
            using LinKit.Core.Mapping;

            public sealed class Source { public string Name { get; set; } = ""; }
            public sealed class Destination { public string Name { get; set; } = ""; }

            [MapperContext]
            public sealed class Profile : IMappingConfigurator
            {
                public void Configure(IMapperConfigurationBuilder builder)
                {
                    // Missing the source expression: this used to throw IndexOutOfRangeException (CS8785).
                    builder.CreateMap<Source, Destination>()
                        .ForMember(d => d.Name, o => o.ConvertWith<Source, string>("ToUpper"));
                }
            }
            """;

        var compilation = GeneratorHost.Compile(source);

        var (run, _, _) = GeneratorHost.Run(new linkitgen::LinKit.Generator.Generators.RootGenerator(), compilation);

        Assert.Null(run.Exception);
    }
}
