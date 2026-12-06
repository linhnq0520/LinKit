extern alias linkitdatagen;

using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace LinKit.Generator.Tests;

/// <summary>
/// Drives the LinKit data generator so the emitted repository SQL and attribute discovery are verified against real
/// generated source instead of being inferred from the generator code.
/// </summary>
public sealed class DataGeneratorTests
{
    private const string SchemaSource = """
        using LinKit.Data;

        [Table("Orders", Schema = "sales")]
        public sealed class Order
        {
            [PrimaryKey]
            public int Id { get; set; }

            public string Name { get; set; } = "";
        }

        [DataRepository]
        public interface IOrderRepository : IRepository<Order, int>
        {
        }
        """;

    [Fact]
    public void GeneratedRepositorySqlIsSchemaQualified()
    {
        var compilation = GeneratorHost.Compile(SchemaSource);

        var (run, output, _) = GeneratorHost.Run(new linkitdatagen::LinKit.Data.Generator.DataGenerator(), compilation);

        Assert.Null(run.Exception);
        string text = GeneratorHost.AllGeneratedText(run);

        Assert.Contains("[sales].[Orders]", text);
        Assert.Contains("`sales`.`Orders`", text);
        // The ANSI variant is emitted inside a C# string literal, so it carries escaped quotes.
        Assert.Contains("\\\"sales\\\".\\\"Orders\\\"", text);
        GeneratorHost.AssertCompiles(output);
    }

    [Fact]
    public void DataAnnotationsTableIsNotTreatedAsALinKitEntity()
    {
        const string source = """
            public sealed class ExternalEntity
            {
                [System.ComponentModel.DataAnnotations.Key]
                public int Id { get; set; }

                [System.ComponentModel.DataAnnotations.Schema.Table("External")]
                public string Name { get; set; } = "";
            }
            """;

        var compilation = GeneratorHost.Compile(source);

        var (run, _, _) = GeneratorHost.Run(new linkitdatagen::LinKit.Data.Generator.DataGenerator(), compilation);

        Assert.Null(run.Exception);
        Assert.DoesNotContain("ExternalEntity", GeneratorHost.AllGeneratedText(run));
    }

    [Fact]
    public void EditingAnUnrelatedFileKeepsTheEntityPipelineCached()
    {
        var compilation = GeneratorHost.Compile(SchemaSource);
        GeneratorDriver driver = GeneratorHost.CreateDriver(
            new linkitdatagen::LinKit.Data.Generator.DataGenerator()
        );

        driver = driver.RunGenerators(compilation);
        var firstRun = driver.GetRunResult().Results.Single();

        var withUnrelatedFile = compilation.AddSyntaxTrees(
            CSharpSyntaxTree.ParseText(
                "public sealed class UnrelatedEdit { }",
                new CSharpParseOptions(LanguageVersion.Latest)
            )
        );
        driver = driver.RunGenerators(withUnrelatedFile);
        var secondRun = driver.GetRunResult().Results.Single();

        Assert.True(secondRun.TrackedSteps.ContainsKey("LinKit.Data.Entities"));
        IncrementalStepRunReason[] entityReasons = secondRun
            .TrackedSteps["LinKit.Data.Entities"]
            .SelectMany(step => step.Outputs)
            .Select(output => output.Reason)
            .ToArray();
        string? firstDifference =
            linkitdatagen::LinKit.Data.Generator.ModelComparerDiagnostics.LastDifference;
        Assert.True(
            entityReasons.Any(reason =>
                reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged
            ),
            $"Entity step re-ran. First differing member: {firstDifference}"
        );

        Assert.True(secondRun.TrackedSteps.ContainsKey("LinKit.Data.Combined"));
        Assert.Contains(
            secondRun
                .TrackedSteps["LinKit.Data.Combined"]
                .SelectMany(step => step.Outputs)
                .Select(output => output.Reason),
            reason =>
                reason is IncrementalStepRunReason.Cached
                    or IncrementalStepRunReason.Unchanged
        );

        Assert.Equal(
            GeneratorHost.AllGeneratedText(firstRun),
            GeneratorHost.AllGeneratedText(secondRun)
        );
    }

    [Fact]
    public void StructuralComparerUsesAStableNonZeroHash()
    {
        var comparer = linkitdatagen::LinKit.Data.Generator.ModelComparer<HashModel>.Instance;
        var first = new HashModel
        {
            Name = "widget",
            Value = 7,
            Tags = ["a", "b"],
        };
        var equal = new HashModel
        {
            Name = "widget",
            Value = 7,
            Tags = ["a", "b"],
        };
        var different = new HashModel
        {
            Name = "widget",
            Value = 8,
            Tags = ["a", "b"],
        };

        Assert.True(comparer.Equals(first, equal));
        Assert.Equal(comparer.GetHashCode(first), comparer.GetHashCode(equal));
        Assert.NotEqual(0, comparer.GetHashCode(first));
        Assert.NotEqual(comparer.GetHashCode(first), comparer.GetHashCode(different));

        var set = new HashSet<HashModel>(comparer) { first };
        Assert.Contains(equal, set);
    }

    private sealed class HashModel
    {
        public string Name { get; set; } = string.Empty;

        public int Value { get; set; }

        public List<string> Tags { get; set; } = [];
    }

    [Fact]
    public void GeneratedSourcesCompileForASchemaQualifiedRepository()
    {
        var compilation = GeneratorHost.Compile(SchemaSource);

        var (run, output, _) = GeneratorHost.Run(new linkitdatagen::LinKit.Data.Generator.DataGenerator(), compilation);

        Assert.DoesNotContain(
            run.Diagnostics,
            diagnostic => diagnostic.Severity == DiagnosticSeverity.Error
        );
        GeneratorHost.AssertCompiles(output);
    }
}
