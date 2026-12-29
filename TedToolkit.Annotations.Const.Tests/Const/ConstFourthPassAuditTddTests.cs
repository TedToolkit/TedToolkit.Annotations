// -----------------------------------------------------------------------
// <copyright file="ConstFourthPassAuditTddTests.cs" company="TedToolkit">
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
/// Fourth-pass TDD regression and coverage tests for Deconstruct/positional patterns,
/// ref/out storage escape, property accessor inheritance, LINQ/collection operations,
/// dynamic/null-conditional/fixed/field/event operations, contract inference shifts, and TAC308 exemptions.
/// </summary>
internal sealed class ConstFourthPassAuditTddTests
{
    /// <summary>
    /// 验证自定义或 record 的 Deconstruct、元组变量解构与字典 KeyValuePair 解构能传播 Const 契约并拦截逃逸。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_track_deconstruction_aliases_and_escapes_for_records_tuples_and_dictionaries()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using System.Collections.Generic;
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }
            sealed record Box(Node Child, int Id);

            sealed class Sample
            {
                private Node? _leaked;

                public void Run(
                    [Const] Box protectedBox,
                    [Const] Node protectedNode,
                    [Const] Dictionary<string, Node> protectedDict)
                {
                    var (child, _) = protectedBox;
                    child.Value = 1;

                    var pair = (protectedNode, 1);
                    var (a, _) = pair;
                    a.Value = 1;

                    (this._leaked, _) = protectedBox;
                    (this._leaked, _) = pair;

                    foreach (var (_, v) in protectedDict)
                    {
                        v.Value = 1;
                    }
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
        ]);
    }

    /// <summary>
    /// 验证位置递归模式、switch 语句模式、元组变量模式与嵌套列表模式能传播 Const 契约。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_track_positional_recursive_switch_tuple_and_list_patterns()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Node
            {
                public Node? Child;
                public int Value;
            }

            sealed record Box(Node Child, int Id);

            sealed class Sample
            {
                public void Run([Const] Box protectedBox, [Const] Node protectedNode, [Const] Node[] protectedNodes)
                {
                    if (protectedBox is (var child, _))
                    {
                        child.Value = 1;
                    }

                    switch (protectedBox)
                    {
                        case (var switchedChild, _):
                            switchedChild.Value = 1;
                            break;
                    }

                    var pair = (protectedNode, 1);
                    if (pair is (var n, _))
                    {
                        n.Value = 1;
                    }

                    if (protectedNodes is [{ Child: var c, }, ..])
                    {
                        c!.Value = 1;
                    }
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
        ]);
    }

    /// <summary>
    /// 验证 out/ref 参数、ref 局部变量、ref 返回值与 ref 三元表达式的存储逃逸检查与别名传播。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_detect_storage_escape_through_out_ref_parameters_ref_locals_ref_returns_and_ref_ternary()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Sample
            {
                private Node? _leaked;
                private Node? _slotA;
                private Node? _slotB;

                private ref Node? GetSlot() => ref _slotA;

                public void LeakOut(out Node slot, [Const] Node n)
                {
                    slot = n;
                }

                public void LeakRef(ref Node slot, [Const] Node n)
                {
                    slot = n;
                }

                public void SafeConstRef([Const(ConstDepth.DEPTH1_OR_GREATER)] ref Node slot, [Const] Node n)
                {
                    slot = n;
                }

                public void RefLocalToLocal([Const] Node protectedNode)
                {
                    Node local = new();
                    ref var r = ref local;
                    r = protectedNode;
                    local.Value = 1;
                }

                public void RefLocalAndReturnsEscape(bool flag, [Const] Node protectedNode)
                {
                    ref var f = ref _leaked;
                    f = protectedNode;

                    GetSlot() = protectedNode;
                    (flag ? ref _slotA : ref _slotB) = protectedNode;
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
        ]);
    }

    /// <summary>
    /// 验证属性访问器与接口/基类属性之间削弱 Const 契约时会报告 TAC307。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_report_tac307_when_accessor_or_property_weakens_inherited_property_or_accessor_contract()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            interface IProp
            {
                [Const]
                int Value { get; }
            }

            interface IGetter
            {
                int Value { [Const] get; }
            }

            sealed class Weak1 : IProp
            {
                public int Value
                {
                    [Const(ConstDepth.NONE)]
                    get => 0;
                }
            }

            sealed class Weak2 : IGetter
            {
                [Const(ConstDepth.NONE)]
                public int Value => 0;
            }

            sealed class WeakExplicit : IProp
            {
                int IProp.Value
                {
                    [Const(ConstDepth.NONE)]
                    get => 0;
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.CONFLICTING_CONTRACT_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.CONFLICTING_CONTRACT_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.CONFLICTING_CONTRACT_DIAGNOSTIC_ID,
        ]);
    }

    /// <summary>
    /// 验证 LINQ Enumerable、List 查找/拷贝与不可变/可变物化方法的契约传播与逃逸检查。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_support_linq_queries_materializers_and_element_callbacks()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using System.Collections.Generic;
            using System.Collections.Immutable;
            using System.Linq;
            using TedToolkit.Annotations.Const;

            sealed class Node
            {
                public Node? Child;
                public int Value;
                public string Name = string.Empty;

                [Const]
                public void Read() { }

                public void Mutate() { Value++; }
            }

            sealed class Sample
            {
                private static bool ReadNode([Const] Node n) { n.Read(); return true; }
                private static bool MutateNode(Node n) { n.Mutate(); return true; }

                public void SafeQueries(
                    [Const] Node[] nodes,
                    [Const] int[] ints,
                    [Const] List<int> listInts,
                    [Const(ConstDepth.DEPTH1)] List<Node> shallowNodes)
                {
                    _ = nodes.Count();
                    _ = nodes.Any();
                    _ = nodes.All(n => n.Value > 0);
                    _ = ints.Sum();
                    _ = ints.Contains(1);
                    _ = ints.ToArray();
                    _ = ints.ToList();
                    _ = listInts.ToArray();
                    _ = ints.ToImmutableArray();
                    _ = nodes.ToDictionary(n => n.Value, n => n.Name);
                    _ = shallowNodes.ToList();
                    _ = nodes.Select(n => n.Value);
                    _ = nodes.Any(ReadNode);
                }

                public ImmutableArray<Node> DangerousQueries(
                    [Const] Node[] nodes,
                    [Const] Node[] otherNodes,
                    [Const] List<Node> listNodes)
                {
                    nodes.First().Value = 1;

                    foreach (var n in nodes.Where(x => x.Value > 0).OrderBy(x => x.Value).Skip(1))
                    {
                        n.Value = 1;
                    }

                    foreach (var n in nodes.Concat(otherNodes))
                    {
                        n.Value = 1;
                    }

                    _ = nodes.ToList();
                    _ = nodes.ToArray();
                    _ = nodes.ToDictionary(n => n.Value);
                    _ = listNodes.ToArray();

                    nodes.ToImmutableArray()[0].Value = 1;

                    _ = nodes.Any(n =>
                    {
                        n.Value = 1;
                        return true;
                    });

                    _ = listNodes.Exists(n =>
                    {
                        n.Value = 1;
                        return true;
                    });

                    _ = nodes.Select(n => n.Child);
                    _ = nodes.Any(MutateNode);

                    return nodes.ToImmutableArray();
                }

                public Node LeakFirst([Const] Node[] nodes) => nodes.First();
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.SOURCE_CALL_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
        ]);
    }

    /// <summary>
    /// 验证 dynamic、空条件运算符与 C# 14 空条件赋值、fixed 指针逃逸、field 关键字与实例/静态事件赋值。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_enforce_const_on_dynamic_null_conditional_fixed_field_and_events()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using System;
            using TedToolkit.Annotations.Const;

            sealed class Node
            {
                public Node? Next;
                public int Value;

                public void Mutate() { Value++; }
            }

            sealed class Sample
            {
                private static event Action? StaticChanged;
                private event Action? Changed;

                public Node? FieldProp
                {
                    [Const]
                    get
                    {
                        field!.Value = 1;
                        field = new();
                        return null;
                    }
                }

                public void DynamicAndNullConditional([Const] Node? node)
                {
                    dynamic d = node!;
                    d.Value = 1;
                    d[0] = 1;
                    d.Mutate();

                    node?.Mutate();
                    var next = node?.Next;
                    next!.Value = 1;
                    node?.Value = 1;
                }

                public unsafe void Pin([Const] int[] numbers)
                {
                    fixed (int* p = numbers)
                    {
                        _ = p;
                    }
                }

                [Const]
                public void MutateInstanceEvent()
                {
                    Changed += () => { };
                }

                [Const]
                public static void MutateStaticEvent()
                {
                    StaticChanged += () => { };
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.EXTERNAL_CALL_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.SOURCE_CALL_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
        ]);
    }

    /// <summary>
    /// 验证契约推断在静态/实例接收者与实参之间偏移正确、生成代码无 TAC 诊断，且 Disabled 模式下不报告 TAC303。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_infer_accurate_shifted_contracts_and_respect_disabled_mode()
    {
        const string source1 = """
            using TedToolkit.Annotations.Const;

            sealed class Node
            {
                public Node Child { get; } = null!;

                [Const(ConstDepth.DEPTH0)]
                public void Read() { }
            }

            sealed class Sample
            {
                static void Inspect(Node node) => node.Read();
            }
            """;
        var fixed1 = await ApplyCodeFixAsync(source1).ConfigureAwait(false);
        await Assert.That(fixed1).Contains("Inspect([Const(ConstDepth.DEPTH1)] Node node)");
        await Assert.That(await ConstAnalyzerTestHelper.AnalyzeAsync(fixed1).ConfigureAwait(false)).IsEmpty();

        const string source2 = """
            using TedToolkit.Annotations.Const;

            sealed class Node
            {
                public Node Child { get; } = null!;

                [Const(ConstDepth.DEPTH0)]
                public void Read() { }
            }

            sealed class Sample
            {
                static void Inspect(Node node) => node.Child.Read();
            }
            """;
        var fixed2 = await ApplyCodeFixAsync(source2).ConfigureAwait(false);
        await Assert.That(fixed2).Contains("Inspect([Const(ConstDepth.DEPTH2)] Node node)");
        await Assert.That(await ConstAnalyzerTestHelper.AnalyzeAsync(fixed2).ConfigureAwait(false)).IsEmpty();

        const string source3 = """
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            static class Helper
            {
                public static void AcceptSample([Const(ConstDepth.DEPTH1)] Sample s) { }
                public static void AcceptNode([Const(ConstDepth.DEPTH1)] Node n) { }
            }

            sealed class Sample
            {
                private readonly Node cache = null!;

                void InspectSelf() => Helper.AcceptSample(this);
                void InspectCache() => Helper.AcceptNode(this.cache);
            }
            """;
        var fixedSelfAndCache = await ApplyAllCodeFixesAsync(source3).ConfigureAwait(false);
        await Assert.That(fixedSelfAndCache).Contains("[Const(ConstDepth.DEPTH0)]\n    void InspectSelf()");
        await Assert.That(fixedSelfAndCache).Contains("[Const(ConstDepth.DEPTH1)]\n    void InspectCache()");
        await Assert.That(await ConstAnalyzerTestHelper.AnalyzeAsync(fixedSelfAndCache).ConfigureAwait(false)).IsEmpty();

        var disabledDiagnostics = await AnalyzeInferenceAsync(source1, ConstAnalysisMode.Disabled).ConfigureAwait(false);
        await Assert.That(disabledDiagnostics).IsEmpty();
    }

    /// <summary>
    /// 验证 TAC308 对 in、ref readonly、C# 14 扩展接收者与多深度组合不误报，以及未标注外层方法中的 Lambda 参数 Const 仍生效。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_exempt_in_ref_readonly_extension_and_multi_depth_from_tac308_and_check_lambda_const_params()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using System;
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            static class NodeExtensions
            {
                extension([Const(ConstDepth.DEPTH0)] Node node)
                {
                    public int ReadValue() => node.Value;
                }
            }

            sealed class Sample
            {
                public void ValidParams(
                    [Const(ConstDepth.DEPTH0)] in Node inNode,
                    [Const(ConstDepth.DEPTH0)] ref readonly Node refReadonlyNode,
                    [Const(ConstDepth.DEPTH0 | ConstDepth.DEPTH1)] Node multiDepth)
                {
                    _ = inNode.Value + refReadonlyNode.Value + multiDepth.Value;
                }

                public void UnannotatedOuter(Node x)
                {
                    Action<Node> a = ([Const] Node n) => n.Value = 1;
                    a(x);
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id))
            .IsEquivalentTo([ConstMutationAnalyzer.DIAGNOSTIC_ID,]);
    }

    private static async Task<string> ApplyCodeFixAsync(string source)
    {
        using var workspace = CreateWorkspace(source, out var documentId);
        var document = workspace.CurrentSolution.GetDocument(documentId)!;
        var diagnostic = (await AnalyzeInferenceAsync(document, ConstAnalysisMode.Balanced).ConfigureAwait(false)).Single(
            candidate => candidate.Id == ConstContractInferenceAnalyzer.DIAGNOSTIC_ID);
        var actions = new List<CodeAction>();
        await new ConstContractCodeFixProvider().RegisterCodeFixesAsync(
            new CodeFixContext(document, diagnostic, (action, _) => actions.Add(action), CancellationToken.None)).ConfigureAwait(false);
        await Assert.That(actions).Count().IsEqualTo(1);

        var operations = await actions[0].GetOperationsAsync(CancellationToken.None).ConfigureAwait(false);
        var updatedDocument = operations.OfType<ApplyChangesOperation>().Single().ChangedSolution.GetDocument(documentId)!;
        return (await updatedDocument.GetTextAsync().ConfigureAwait(false)).ToString().ReplaceLineEndings("\n");
    }

    private static async Task<string> ApplyAllCodeFixesAsync(string source)
    {
        var current = source;
        for (var iteration = 0; iteration < 10; iteration++)
        {
            using var workspace = CreateWorkspace(current, out var documentId);
            var document = workspace.CurrentSolution.GetDocument(documentId)!;
            var diagnostic = (await AnalyzeInferenceAsync(document, ConstAnalysisMode.Balanced).ConfigureAwait(false))
                .FirstOrDefault(candidate => candidate.Id == ConstContractInferenceAnalyzer.DIAGNOSTIC_ID);
            if (diagnostic is null)
            {
                return current.ReplaceLineEndings("\n");
            }

            var actions = new List<CodeAction>();
            await new ConstContractCodeFixProvider().RegisterCodeFixesAsync(
                new CodeFixContext(document, diagnostic, (action, _) => actions.Add(action), CancellationToken.None)).ConfigureAwait(false);
            var operations = await actions[0].GetOperationsAsync(CancellationToken.None).ConfigureAwait(false);
            var updatedDocument = operations.OfType<ApplyChangesOperation>().Single().ChangedSolution.GetDocument(documentId)!;
            current = (await updatedDocument.GetTextAsync().ConfigureAwait(false)).ToString();
        }

        return current.ReplaceLineEndings("\n");
    }

    private static AdhocWorkspace CreateWorkspace(string source, out DocumentId documentId)
    {
        var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();
        documentId = DocumentId.CreateNewId(projectId);
        var solution = workspace.CurrentSolution
            .AddProject(projectId, "ConstFourthPassInference", "ConstFourthPassInference", LanguageNames.CSharp)
            .WithProjectCompilationOptions(projectId, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .WithProjectParseOptions(projectId, new CSharpParseOptions(LanguageVersion.Preview))
            .AddMetadataReferences(projectId, GetMetadataReferences())
            .AddDocument(documentId, "Sample.cs", SourceText.From(source));
        workspace.TryApplyChanges(solution);
        return workspace;
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeInferenceAsync(string source, ConstAnalysisMode mode)
    {
        using var workspace = CreateWorkspace(source, out var documentId);
        return await AnalyzeInferenceAsync(workspace.CurrentSolution.GetDocument(documentId)!, mode).ConfigureAwait(false);
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeInferenceAsync(Document document, ConstAnalysisMode mode)
    {
        var compilation = await document.Project.GetCompilationAsync().ConfigureAwait(false);
        return await compilation!
            .WithAnalyzers(
                ImmutableArray.Create<DiagnosticAnalyzer>(new ConstContractInferenceAnalyzer()),
                ConstAnalyzerTestHelper.CreateAnalyzerOptions(mode))
            .GetAnalyzerDiagnosticsAsync().ConfigureAwait(false);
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