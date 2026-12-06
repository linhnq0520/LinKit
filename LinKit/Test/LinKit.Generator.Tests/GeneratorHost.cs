using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace LinKit.Generator.Tests;

/// <summary>
/// Minimal Roslyn host for driving the incremental generators: builds a compilation with the running framework
/// references plus the LinKit contract assemblies, then runs one generator and returns both the run result and the
/// updated compilation so tests can assert on generated source and on compiled diagnostics.
/// </summary>
internal static class GeneratorHost
{
    private static readonly ImmutableArray<MetadataReference> References = CreateReferences();

    public static CSharpCompilation Compile(string source, params string[] extraSources)
    {
        var trees = new List<SyntaxTree>
        {
            CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest)),
        };
        foreach (string extra in extraSources)
        {
            trees.Add(
                CSharpSyntaxTree.ParseText(extra, new CSharpParseOptions(LanguageVersion.Latest))
            );
        }

        return CSharpCompilation.Create(
            assemblyName: "GeneratorTestAssembly",
            syntaxTrees: trees,
            references: References,
            options: new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable
            )
        );
    }

    public static GeneratorDriver CreateDriver(IIncrementalGenerator generator) =>
        CSharpGeneratorDriver.Create(
            generators: new[] { generator.AsSourceGenerator() },
            additionalTexts: null,
            parseOptions: new CSharpParseOptions(LanguageVersion.Latest),
            driverOptions: new GeneratorDriverOptions(
                IncrementalGeneratorOutputKind.None,
                trackIncrementalGeneratorSteps: true
            )
        );

    public static (GeneratorRunResult Run, Compilation Output, ImmutableArray<Diagnostic> Diagnostics) Run(
        IIncrementalGenerator generator,
        CSharpCompilation compilation
    )
    {
        GeneratorDriver driver = CreateDriver(generator);
        driver = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out Compilation output,
            out ImmutableArray<Diagnostic> diagnostics
        );
        return (driver.GetRunResult().Results.Single(), output, diagnostics);
    }

    public static string AllGeneratedText(GeneratorRunResult run) =>
        string.Join(
            "\n",
            run.GeneratedSources.Select(source => source.SourceText.ToString())
        );

    public static void AssertCompiles(Compilation output)
    {
        Diagnostic[] errors = output
            .GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToArray();
        if (errors.Length > 0)
        {
            throw new Xunit.Sdk.XunitException(
                "Generated output failed to compile:\n" + string.Join("\n", errors.Select(e => e.ToString()))
            );
        }
    }

    private static ImmutableArray<MetadataReference> CreateReferences()
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string trusted)
        {
            foreach (string path in trusted.Split(Path.PathSeparator))
            {
                if (path.Length > 0)
                    paths.Add(path);
            }
        }

        // LinKit contracts used by the sample compilations.
        paths.Add(typeof(LinKit.Core.Cqrs.ICommand).Assembly.Location);
        paths.Add(typeof(LinKit.Data.TableAttribute).Assembly.Location);
        paths.Add(typeof(System.ComponentModel.DataAnnotations.Schema.TableAttribute).Assembly.Location);

        // The test host copies the generator assemblies to its output, so they appear in the trusted platform list.
        // They link the attribute sources into themselves; referencing them alongside LinKit.Core would define every
        // attribute twice (CS0433). A real consumer sees the generator as an analyzer, never as a reference.
        paths.RemoveWhere(path =>
            Path.GetFileName(path) is "LinKit.Generator.dll" or "LinKit.Data.Generator.dll"
        );

        return paths
            .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path))
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .ToImmutableArray();
    }
}
