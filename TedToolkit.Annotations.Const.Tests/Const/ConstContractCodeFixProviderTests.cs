// -----------------------------------------------------------------------
// <copyright file="ConstContractCodeFixProviderTests.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

using TedToolkit.Annotations.Const;

namespace TedToolkit.Annotations.Analyzer.Tests.Const;

/// <summary>
/// Contains tests for const contract code fix provider.
/// </summary>
internal sealed class ConstContractCodeFixProviderTests
{
    /// <summary>
    /// 验证修复会根据接收者和实参访问深度生成方法及参数 Const 契约。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_generate_method_and_parameter_contracts_when_annotated_calls_require_them()
    {
        var updatedSource = await ApplyFixAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Node
            {
                public Node Child { get; } = null!;

                [Const(ConstDepth.DEPTH0)]
                public void Read() { }
            }

            sealed class Sample
            {
                private readonly Node cache = null!;

                [Const(ConstDepth.DEPTH0)]
                private void Validate([Const(ConstDepth.DEPTH1)] Node node) { }

                void Inspect(Node node)
                {
                    cache.Read();
                    Validate(node.Child);
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(updatedSource).Contains("[Const(ConstDepth.DEPTH1_OR_LOWER)]\n    void Inspect");
        await Assert.That(updatedSource).Contains("void Inspect([Const(ConstDepth.DEPTH2)] Node node)");
    }

    /// <summary>
    /// 验证直接对 this 调用保护全部深度的 Const 方法时，推断的契约会简化为无参数的 Const 特性。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_omit_depth_argument_when_inferred_contract_protects_all_depths()
    {
        var updatedSource = await ApplyFixAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Sample
            {
                [Const]
                private void Read() { }

                void Inspect() => Read();
            }
            """).ConfigureAwait(false);

        await Assert.That(updatedSource).Contains("[Const]\n    void Inspect");
    }

    /// <summary>
    /// 验证通过实例字段调用 Const 方法时，推断的契约会饱和左移一位以允许修改其他直接字段。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_shift_inferred_contract_for_member_receiver_calls()
    {
        var updatedSource = await ApplyFixAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Node
            {
                [Const]
                public void Read() { }
            }

            sealed class Sample
            {
                private readonly Node cache = null!;

                void Inspect() => cache.Read();
            }
            """).ConfigureAwait(false);

        await Assert.That(updatedSource).Contains("[Const(ConstDepth.DEPTH1_OR_GREATER)]\n    void Inspect");
    }

    /// <summary>
    /// 验证方法体直接修改受保护成员时不会推荐相互矛盾的 Const 契约。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_not_offer_fix_when_method_directly_mutates_inferred_depth()
    {
        var diagnostics = await AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Sample
            {
                private int _count;

                [Const(ConstDepth.DEPTH0)]
                private void Read() { }

                private void MutateAndRead()
                {
                    _count++;
                    Read();
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Where(candidate => candidate.Id == ConstContractInferenceAnalyzer.DIAGNOSTIC_ID)).IsEmpty();
    }

    /// <summary>
    /// 验证调用未标注 Const 的方法时不会提供契约生成修复。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_not_offer_fix_when_an_invoked_method_has_no_const_contract()
    {
        var diagnostics = await AnalyzeAsync("""
            sealed class Sample
            {
                private void Mutate() { }

                private void Inspect() => Mutate();
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Where(candidate => candidate.Id == ConstContractInferenceAnalyzer.DIAGNOSTIC_ID)).IsEmpty();
    }

    /// <summary>
    /// 验证多个不连续深度会合并为按位或的 ConstDepth 表达式。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_combine_disjoint_depths_when_multiple_invocations_require_them()
    {
        var updatedSource = await ApplyFixAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Sample
            {
                [Const(ConstDepth.DEPTH0)]
                private void InspectDirectState() { }

                [Const(ConstDepth.DEPTH2)]
                private void InspectNestedState() { }

                private void Inspect()
                {
                    InspectDirectState();
                    InspectNestedState();
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(updatedSource).Contains(
            "ConstDepth.DEPTH0 | ConstDepth.DEPTH2");
    }

    /// <summary>
    /// 验证连续深度掩码会保留为对应的边界枚举成员。
    /// </summary>
    /// <param name="depthName">The <paramref name="depthName"/> value for the test case.</param>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    [Arguments("DEPTH1_OR_GREATER")]
    [Arguments("DEPTH2_OR_LOWER")]
    public async Task Should_preserve_contiguous_depth_range_when_formatting_inferred_contract(string depthName)
    {
        var updatedSource = await ApplyFixAsync($$"""
            using TedToolkit.Annotations.Const;

            sealed class Sample
            {
                [Const(ConstDepth.{{depthName}})]
                private void InspectState() { }

                private void Inspect() => InspectState();
            }
            """).ConfigureAwait(false);

        await Assert.That(updatedSource).Contains(
            $"ConstDepth.{depthName}");
    }

    private static async Task<string> ApplyFixAsync(string source)
    {
        using var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();
        var documentId = DocumentId.CreateNewId(projectId);
        var solution = workspace.CurrentSolution
            .AddProject(projectId, "ConstCodeFixTests", "ConstCodeFixTests", LanguageNames.CSharp)
            .WithProjectCompilationOptions(projectId, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .WithProjectParseOptions(projectId, new CSharpParseOptions(LanguageVersion.Preview))
            .AddMetadataReferences(projectId, GetMetadataReferences())
            .AddDocument(documentId, "Sample.cs", SourceText.From(source));
        workspace.TryApplyChanges(solution);

        var document = workspace.CurrentSolution.GetDocument(documentId)!;
        var diagnostic = (await AnalyzeAsync(document).ConfigureAwait(false)).Single(
            candidate => candidate.Id == ConstContractInferenceAnalyzer.DIAGNOSTIC_ID);
        var actions = new List<CodeAction>();
        await new ConstContractCodeFixProvider().RegisterCodeFixesAsync(
            new CodeFixContext(document, diagnostic, (action, _) => actions.Add(action), CancellationToken.None)).ConfigureAwait(false);
        await Assert.That(actions).Count().IsEqualTo(1);

        var operations = await actions[0].GetOperationsAsync(CancellationToken.None).ConfigureAwait(false);
        var updatedDocument = operations.OfType<ApplyChangesOperation>().Single().ChangedSolution.GetDocument(documentId)!;
        return (await updatedDocument.GetTextAsync().ConfigureAwait(false)).ToString().ReplaceLineEndings("\n");
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(Document document)
    {
        var compilation = await document.Project.GetCompilationAsync().ConfigureAwait(false);
        return await compilation!
            .WithAnalyzers(
                ImmutableArray.Create<DiagnosticAnalyzer>(new ConstContractInferenceAnalyzer()),
                ConstAnalyzerTestHelper.CreateAnalyzerOptions(ConstAnalysisMode.Balanced))
            .GetAnalyzerDiagnosticsAsync().ConfigureAwait(false);
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source)
    {
        using var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();
        var documentId = DocumentId.CreateNewId(projectId);
        var solution = workspace.CurrentSolution
            .AddProject(projectId, "ConstCodeFixDiagnostics", "ConstCodeFixDiagnostics", LanguageNames.CSharp)
            .WithProjectCompilationOptions(projectId, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .WithProjectParseOptions(projectId, new CSharpParseOptions(LanguageVersion.Preview))
            .AddMetadataReferences(projectId, GetMetadataReferences())
            .AddDocument(documentId, "Sample.cs", SourceText.From(source));
        workspace.TryApplyChanges(solution);

        return await AnalyzeAsync(workspace.CurrentSolution.GetDocument(documentId)!).ConfigureAwait(false);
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
}