// -----------------------------------------------------------------------
// <copyright file="LifetimeAnalyzerTestHelper.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

using TedToolkit.Annotations.Analyzer;

namespace TedToolkit.Annotations.Lifetime.Tests;

/// <summary>
/// Provides helper methods for testing <see cref="LifetimeAnalyzer"/> and <see cref="LifetimeCodeFixProvider"/>.
/// </summary>
internal static class LifetimeAnalyzerTestHelper
{
    /// <summary>
    /// Gets or performs AnalyzeAsync.
    /// </summary>
    /// <param name="source">The source.</param>
    /// <param name="mode">The mode.</param>
    /// <param name="additionalReferences">The additionalReferences.</param>
    /// <returns>The result.</returns>
    internal static Task<ImmutableArray<Diagnostic>> AnalyzeAsync(
        string source,
        string? mode = null,
        params MetadataReference[] additionalReferences)
    {
        return AnalyzeAsync(source, mode, usePerFileConfig: false, additionalReferences);
    }

    /// <summary>
    /// Analyzes source code with optional per-file or global mode configuration.
    /// </summary>
    /// <param name="source">The source code.</param>
    /// <param name="mode">The mode.</param>
    /// <param name="usePerFileConfig">Whether to apply mode via per-tree options instead of global options.</param>
    /// <param name="additionalReferences">Additional metadata references.</param>
    /// <returns>The analyzer diagnostics.</returns>
    internal static Task<ImmutableArray<Diagnostic>> AnalyzeAsync(
        string source,
        string? mode,
        bool usePerFileConfig,
        params MetadataReference[] additionalReferences)
    {
        return AnalyzeAsync(source, mode, usePerFileConfig, allowUnsafe: false, additionalReferences);
    }

    /// <summary>
    /// Analyzes source code with optional per-file or global mode configuration and unsafe compilation support.
    /// </summary>
    /// <param name="source">The source code.</param>
    /// <param name="mode">The mode.</param>
    /// <param name="usePerFileConfig">Whether to apply mode via per-tree options instead of global options.</param>
    /// <param name="allowUnsafe">Whether to enable unsafe code in compilation options.</param>
    /// <param name="additionalReferences">Additional metadata references.</param>
    /// <returns>The analyzer diagnostics.</returns>
    internal static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(
        string source,
        string? mode,
        bool usePerFileConfig,
        bool allowUnsafe,
        params MetadataReference[] additionalReferences)
    {
        var compilation = CSharpCompilation.Create(
            assemblyName: "LifetimeTests",
            syntaxTrees: [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview)),],
            references: GetMetadataReferences().AddRange(additionalReferences),
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: allowUnsafe));

        var compilerDiagnostics = compilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToImmutableArray();
        await Assert.That(compilerDiagnostics).IsEmpty();

        return await compilation
            .WithAnalyzers([new LifetimeAnalyzer(),], CreateAnalyzerOptions(mode, usePerFileConfig))
            .GetAnalyzerDiagnosticsAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Gets or performs CompileToMetadataReferenceAsync.
    /// </summary>
    /// <param name="source">The source.</param>
    /// <param name="assemblyName">The assemblyName.</param>
    /// <returns>The result.</returns>
    internal static async Task<MetadataReference> CompileToMetadataReferenceAsync(
        string source,
        string assemblyName = "ExternalLibrary")
    {
        var compilation = CSharpCompilation.Create(
            assemblyName: assemblyName,
            syntaxTrees: [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview)),],
            references: GetMetadataReferences(),
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var stream = new MemoryStream();
        await using var _ = stream.ConfigureAwait(false);
        var emitResult = compilation.Emit(stream);
        var errors = emitResult.Diagnostics
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToImmutableArray();
        await Assert.That(errors).IsEmpty();
        await Assert.That(emitResult.Success).IsTrue();

        return MetadataReference.CreateFromImage(stream.ToArray());
    }

    /// <summary>
    /// Gets or performs ApplyCodeFixAsync.
    /// </summary>
    /// <param name="source">The source.</param>
    /// <param name="diagnosticId">The diagnosticId.</param>
    /// <returns>The result.</returns>
    internal static async Task<string> ApplyCodeFixAsync(string source, string diagnosticId)
    {
        var (documentId, actions) = await GetCodeFixActionsAsync(source, diagnosticId).ConfigureAwait(false);
        await Assert.That(actions).IsNotEmpty();

        var operations = await actions[0].GetOperationsAsync(CancellationToken.None).ConfigureAwait(false);
        var applyOp = operations.OfType<ApplyChangesOperation>().Single();
        var updatedDoc = applyOp.ChangedSolution.GetDocument(documentId)!;
        var updatedText = await updatedDoc.GetTextAsync().ConfigureAwait(false);
        return updatedText.ToString();
    }

    /// <summary>
    /// Registers code fixes for the first diagnostic matching <paramref name="diagnosticId"/>.
    /// </summary>
    /// <param name="source">The source code.</param>
    /// <param name="diagnosticId">The target diagnostic identifier.</param>
    /// <returns>The document identifier and registered code actions.</returns>
    internal static async Task<(DocumentId DocumentId, List<CodeAction> Actions)> GetCodeFixActionsAsync(
        string source,
        string diagnosticId)
    {
        using var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();
        var documentId = DocumentId.CreateNewId(projectId);

        var solution = workspace.CurrentSolution
            .AddProject(projectId, "CodeFixTest", "CodeFixTest", LanguageNames.CSharp)
            .WithProjectCompilationOptions(projectId, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .WithProjectParseOptions(projectId, new CSharpParseOptions(LanguageVersion.Preview))
            .AddMetadataReferences(projectId, GetMetadataReferences())
            .AddDocument(documentId, "Test.cs", SourceText.From(source));

        var document = solution.GetDocument(documentId)!;
        var compilation = (await document.Project.GetCompilationAsync().ConfigureAwait(false))!;
        var diagnostics = await compilation
            .WithAnalyzers([new LifetimeAnalyzer(),], CreateAnalyzerOptions(mode: null))
            .GetAnalyzerDiagnosticsAsync().ConfigureAwait(false);

        var targetDiagnostic = diagnostics.First(d => d.Id == diagnosticId);
        var actions = new List<CodeAction>();
        var provider = new LifetimeCodeFixProvider();
        var context = new CodeFixContext(
            document,
            targetDiagnostic,
            (action, _) => actions.Add(action),
            CancellationToken.None);

        await provider.RegisterCodeFixesAsync(context).ConfigureAwait(false);
        return (documentId, actions);
    }

    private static AnalyzerOptions CreateAnalyzerOptions(string? mode, bool usePerFileConfig = false)
    {
        var options = mode is null
            ? ImmutableDictionary<string, string>.Empty
            : ImmutableDictionary<string, string>.Empty.Add(LifetimeAnalysisOptions.EDITORCONFIG_MODE_KEY, mode);
        return usePerFileConfig
            ? new([], new TestAnalyzerConfigOptionsProvider([], options))
            : new([], new TestAnalyzerConfigOptionsProvider(options, []));
    }

    private static ImmutableArray<MetadataReference> GetMetadataReferences()
    {
        return AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!
            .ToString()!
            .Split(Path.PathSeparator)
            .Where(File.Exists)
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .Append(MetadataReference.CreateFromFile(typeof(OwnedAttribute).Assembly.Location))
            .ToImmutableArray();
    }

    /// <summary>
    /// Gets or performs TestAnalyzerConfigOptionsProvider.
    /// </summary>
    /// <param name="globalOptions">The globalOptions.</param>
    /// <param name="treeOptions">The treeOptions.</param>
    private sealed class TestAnalyzerConfigOptionsProvider(
        ImmutableDictionary<string, string> globalOptions,
        ImmutableDictionary<string, string> treeOptions)
        : AnalyzerConfigOptionsProvider
    {
        /// <summary>
        /// Gets or performs GlobalOptions.
        /// </summary>
        public override AnalyzerConfigOptions GlobalOptions { get; } = new TestAnalyzerConfigOptions(globalOptions);

        /// <summary>
        /// Gets or performs GetOptions.
        /// </summary>
        /// <param name="tree">The tree.</param>
        /// <returns>The result.</returns>
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree)
        {
            return new TestAnalyzerConfigOptions(treeOptions);
        }

        /// <summary>
        /// Gets or performs GetOptions.
        /// </summary>
        /// <param name="textFile">The textFile.</param>
        /// <returns>The result.</returns>
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile)
        {
            return Empty;
        }

        private static AnalyzerConfigOptions Empty { get; } = new TestAnalyzerConfigOptions([]);
    }

    /// <summary>
    /// Gets or performs TestAnalyzerConfigOptions.
    /// </summary>
    /// <param name="options">The options.</param>
    private sealed class TestAnalyzerConfigOptions(ImmutableDictionary<string, string> options) : AnalyzerConfigOptions
    {
        /// <summary>
        /// Gets or performs TryGetValue.
        /// </summary>
        /// <param name="key">The key.</param>
        /// <param name="value">The value.</param>
        /// <returns>The result.</returns>
        public override bool TryGetValue(string key, out string value)
        {
            return options.TryGetValue(key, out value!);
        }
    }
}