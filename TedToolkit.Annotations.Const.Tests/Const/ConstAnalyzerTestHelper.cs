// -----------------------------------------------------------------------
// <copyright file="ConstAnalyzerTestHelper.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

using TedToolkit.Annotations.Const;

namespace TedToolkit.Annotations.Analyzer.Tests.Const;

/// <summary>
/// Provides shared functionality for const analyzer test helper.
/// </summary>
internal static class ConstAnalyzerTestHelper
{
    /// <summary>
    /// Analyzes source with default (no explicit options) const analysis settings.
    /// </summary>
    /// <param name="source">The source code to analyze.</param>
    /// <param name="additionalReferences">Additional compilation references.</param>
    /// <returns>The analyzer diagnostics.</returns>
    internal static Task<ImmutableArray<Diagnostic>> AnalyzeAsync(
        string source,
        params MetadataReference[] additionalReferences)
    {
        return AnalyzeAsync(source, mode: null, additionalReferences: additionalReferences);
    }

    /// <summary>
    /// Analyzes source with the requested const analysis mode.
    /// </summary>
    /// <param name="source">The source code to analyze.</param>
    /// <param name="mode">The mode to configure, or <see langword="null"/> for default behavior.</param>
    /// <param name="additionalReferences">Additional compilation references.</param>
    /// <returns>The analyzer diagnostics.</returns>
    internal static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(
        string source,
        ConstAnalysisMode? mode,
        params MetadataReference[] additionalReferences)
    {
        var compilation = CreateCompilation(source, additionalReferences);
        var compilerDiagnostics = compilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToImmutableArray();
        await Assert.That(compilerDiagnostics).IsEmpty();

        return await compilation
            .WithAnalyzers(
                ImmutableArray.Create<DiagnosticAnalyzer>(new ConstMutationAnalyzer()),
                CreateAnalyzerOptions(mode))
            .GetAnalyzerDiagnosticsAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Analyzes source with custom global and optional per-tree analyzer options.
    /// </summary>
    /// <param name="source">The source code to analyze.</param>
    /// <param name="globalOptions">The global analyzer config options.</param>
    /// <param name="treeOptions">Optional per-tree analyzer config options.</param>
    /// <param name="additionalReferences">Additional compilation references.</param>
    /// <returns>The analyzer diagnostics.</returns>
    internal static async Task<ImmutableArray<Diagnostic>> AnalyzeWithOptionsAsync(
        string source,
        ImmutableDictionary<string, string> globalOptions,
        ImmutableDictionary<string, string>? treeOptions = null,
        params MetadataReference[] additionalReferences)
    {
        var compilation = CreateCompilation(source, additionalReferences);
        var compilerDiagnostics = compilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToImmutableArray();
        await Assert.That(compilerDiagnostics).IsEmpty();

        return await compilation
            .WithAnalyzers(
                ImmutableArray.Create<DiagnosticAnalyzer>(new ConstMutationAnalyzer()),
                new AnalyzerOptions([], new TestAnalyzerConfigOptionsProvider(globalOptions, treeOptions)))
            .GetAnalyzerDiagnosticsAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Creates analyzer options for the requested const-analysis setting.
    /// </summary>
    /// <param name="enableConstAnalysis">Whether const analysis is enabled via legacy property.</param>
    /// <returns>The configured analyzer options.</returns>
    internal static AnalyzerOptions CreateAnalyzerOptions(bool enableConstAnalysis)
    {
        var options = ImmutableDictionary<string, string>.Empty.Add(
            ConstAnalysisOptions.ENABLE_CONST_ANALYSIS_PROPERTY_NAME,
            enableConstAnalysis ? bool.TrueString : bool.FalseString);
        return new([], new TestAnalyzerConfigOptionsProvider(options));
    }

    /// <summary>
    /// Creates analyzer options for the requested <see cref="ConstAnalysisMode"/>.
    /// </summary>
    /// <param name="mode">The mode to configure, or <see langword="null"/> for default behavior.</param>
    /// <returns>The configured analyzer options.</returns>
    internal static AnalyzerOptions CreateAnalyzerOptions(ConstAnalysisMode? mode)
    {
        if (mode is null)
        {
            return new([], new TestAnalyzerConfigOptionsProvider(ImmutableDictionary<string, string>.Empty));
        }

        var modeValue = mode.Value switch
        {
            ConstAnalysisMode.Disabled => "disabled",
            ConstAnalysisMode.AnnotatedOnly => "annotated_only",
            ConstAnalysisMode.Balanced => "balanced",
            ConstAnalysisMode.Strict => "strict",
            _ => "balanced",
        };
        var options = ImmutableDictionary<string, string>.Empty.Add(
            ConstAnalysisOptions.EDITORCONFIG_MODE_KEY,
            modeValue);
        return new([], new TestAnalyzerConfigOptionsProvider(options));
    }

    /// <summary>
    /// Compiles source code into an in-memory metadata reference.
    /// </summary>
    /// <param name="source">The source code to compile.</param>
    /// <returns>The compiled metadata reference.</returns>
    /// <exception cref="InvalidOperationException">The source code cannot be compiled.</exception>
    internal static MetadataReference CompileReference(string source)
    {
        using var stream = new MemoryStream();
        var compilation = CreateCompilation(source, []);
        var emitResult = compilation.Emit(stream);
        if (!emitResult.Success)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, emitResult.Diagnostics));
        }

        return MetadataReference.CreateFromImage(stream.ToArray());
    }

    private static CSharpCompilation CreateCompilation(
        string source,
        IReadOnlyCollection<MetadataReference> additionalReferences)
    {
        return CSharpCompilation.Create(
            "ConstAnalyzerTests",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview)),],
            GetMetadataReferences().AddRange(additionalReferences),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary).WithAllowUnsafe(true));
    }

    private static ImmutableArray<MetadataReference> GetMetadataReferences()
    {
        var trustedPlatformAssemblies = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        return trustedPlatformAssemblies!
            .Split(Path.PathSeparator)
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .Append(MetadataReference.CreateFromFile(typeof(ConstAttribute).Assembly.Location))
            .ToImmutableArray();
    }

    private sealed class TestAnalyzerConfigOptionsProvider(
        ImmutableDictionary<string, string> globalOptions,
        ImmutableDictionary<string, string>? treeOptions = null)
        : AnalyzerConfigOptionsProvider
    {
        private readonly AnalyzerConfigOptions _treeOptions = treeOptions is null
            ? Empty
            : new TestAnalyzerConfigOptions(treeOptions);

        public override AnalyzerConfigOptions GlobalOptions { get; } = new TestAnalyzerConfigOptions(globalOptions);

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree)
        {
            return _treeOptions;
        }

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile)
        {
            return Empty;
        }

        private static AnalyzerConfigOptions Empty { get; } = new TestAnalyzerConfigOptions([]);
    }

    private sealed class TestAnalyzerConfigOptions(ImmutableDictionary<string, string> options) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, out string value)
        {
            return options.TryGetValue(key, out value!);
        }
    }
}