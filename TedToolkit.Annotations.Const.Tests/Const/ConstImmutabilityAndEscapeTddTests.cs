// -----------------------------------------------------------------------
// <copyright file="ConstImmutabilityAndEscapeTddTests.cs" company="TedToolkit">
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
/// TDD regression tests for immutability detection, escape prevention, and analyzer soundness.
/// </summary>
internal sealed class ConstImmutabilityAndEscapeTddTests
{
    /// <summary>
    /// 验证向 [Mutable] 字段存入受保护引用会报 TAC306，而在 [Const] 方法内新建实例写入 [Mutable] 字段则允许。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_report_tac306_when_storing_const_value_into_mutable_field()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Sample
            {
                [Mutable]
                private Node? _cache;

                public void Leak([Const] Node node)
                {
                    _cache = node;
                }

                [Const]
                public void Refresh()
                {
                    _cache = new Node();
                    _cache.Value = 1;
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id))
            .IsEquivalentTo([ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,]);
    }

    /// <summary>
    /// 验证 C# 12 主构造函数捕获的 [Const] 参数在成员方法中受保护。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_enforce_const_on_primary_constructor_captured_parameter()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Holder([Const] Node node)
            {
                public void Mutate() => node.Value = 1;
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id))
            .IsEquivalentTo([ConstMutationAnalyzer.DIAGNOSTIC_ID,]);
    }

    /// <summary>
    /// 验证字段和属性初始化器中将静态 [Const] 字段赋给非 [Const] 成员会报 TAC306。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_report_escape_in_field_and_property_initializers()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Sample
            {
                [Const]
                public static readonly Node Protected = new();

                public Node LeakedField = Protected;

                public Node LeakedProp { get; } = Protected;

                [Const]
                public Node SafeField = Protected;
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
        ]);
    }

    /// <summary>
    /// 验证将受保护引用放入数组、集合表达式、集合初始化器及可变容器时会报 TAC306，而深不可变元素允许。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_report_escape_for_arrays_collection_expressions_collection_initializers_and_mutable_containers()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using System.Collections.Generic;
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Sample
            {
                public void Run(
                    [Const] Node protectedNode,
                    List<Node> existingList,
                    [Const] string protectedText,
                    [Const] int protectedInt)
                {
                    _ = new[] { protectedNode, };
                    Node[] col = [protectedNode,];
                    _ = col;
                    _ = new List<Node> { protectedNode, };
                    existingList.Add(protectedNode);

                    string[] safeNames = [protectedText,];
                    _ = safeNames;
                    _ = new List<int> { protectedInt, };
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
        ]);
    }

    /// <summary>
    /// 验证元组、匿名对象与 record with 浅拷贝表达式仍正确跟踪受保护的引用成员。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_track_const_through_tuples_anonymous_objects_and_record_with_expressions()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed record Box(int Id, Node Child)
            {
                public int Tag { get; set; }
            }

            sealed class Sample
            {
                public void Run([Const] Node protectedNode, Node mutableNode, [Const] Box box)
                {
                    var pair = (protectedNode, mutableNode);
                    pair.protectedNode.Value = 1;
                    pair.mutableNode.Value = 2;

                    var anon = new { A = protectedNode, B = mutableNode, };
                    anon.A.Value = 1;
                    anon.B.Value = 2;

                    var copy = box with { Id = 2, };
                    copy.Tag = 3;
                    copy.Child.Value = 1;
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
        ]);
    }

    /// <summary>
    /// 验证 async Task/ValueTask 返回的逃逸检查与 await 后 [return: Const] 契约传播。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_propagate_const_across_async_await_and_value_task_returns()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using System.Threading.Tasks;
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Sample
            {
                private readonly Node _child = new();

                [Const]
                public async Task<Node> BadTaskAsync()
                {
                    await Task.Yield();
                    return _child;
                }

                [Const(ConstDepth.DEPTH1)]
                public async ValueTask<Node> BadValueTaskAsync()
                {
                    await Task.Yield();
                    return _child;
                }

                [Const]
                [return: Const]
                public async Task<Node> GoodTaskAsync()
                {
                    await Task.Yield();
                    return _child;
                }

                public async Task UseAsync()
                {
                    var child = await GoodTaskAsync();
                    child.Value = 1;
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
        ]);
    }

    /// <summary>
    /// 验证 sealed 不可变 record/类被识别为深不可变类型，而含可变成员或非 sealed 的类型仍需返回契约。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_treat_sealed_immutable_records_and_classes_as_deeply_immutable()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            public sealed class Node { public int Value; }

            public sealed record Point(int X, int Y);

            public sealed class ImmutableConfig
            {
                public string Name { get; }

                public Point Origin { get; }

                public ImmutableConfig(string name, Point origin)
                {
                    Name = name;
                    Origin = origin;
                }
            }

            public sealed record MutableHolder(Node Child);

            public record OpenPoint(int X, int Y);

            sealed class Sample
            {
                [Const]
                public Point ReturnPoint([Const] Point point)
                {
                    _ = point.ToString();
                    _ = point.Equals(point);
                    Consume(point);
                    return point;
                }

                [Const]
                public ImmutableConfig ReturnConfig([Const] ImmutableConfig config) => config;

                [Const]
                public MutableHolder ReturnMutableHolder([Const] MutableHolder holder) => holder;

                [Const]
                public OpenPoint ReturnOpenPoint([Const] OpenPoint point) => point;

                private static void Consume(Point p) { }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
        ]);
    }

    /// <summary>
    /// 验证 AsSpan 隐式转为 ReadOnlySpan 允许通过，且 ReadOnlySpan.Slice 与 ReadOnlyMemory.Span 继续跟踪元素写入。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_allow_implicit_as_span_to_readonly_span_and_track_slice_and_memory_span()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using System;
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Sample
            {
                public void Run([Const] int[] numbers, [Const] Node[] nodes)
                {
                    ReadOnlySpan<int> ro = numbers.AsSpan();
                    _ = ro.Length;

                    Span<int> mut = numbers.AsSpan();
                    _ = mut.Length;

                    var slice = new ReadOnlySpan<Node>(nodes).Slice(1);
                    slice[0].Value = 1;

                    var memSpan = new ReadOnlyMemory<Node>(nodes).Span;
                    memSpan[0].Value = 1;
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
        ]);
    }

    /// <summary>
    /// 验证 Frozen/ReadOnly 集合与只读查询方法免报 TAC305，且 TryGetValue 的 out 参数继承字典的 Const 契约。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_support_frozen_and_readonly_collections_and_track_try_get_value_out_param()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using System.Collections.Frozen;
            using System.Collections.Generic;
            using System.Collections.ObjectModel;
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Sample
            {
                public void Run(
                    [Const] FrozenDictionary<string, int> frozenDict,
                    [Const] FrozenSet<int> frozenSet,
                    [Const] ReadOnlyCollection<int> roCollection,
                    [Const] List<int> list,
                    [Const] IReadOnlyDictionary<string, Node> roDict)
                {
                    _ = frozenDict.ContainsKey("a");
                    _ = frozenSet.Contains(1);
                    _ = roCollection.Contains(1);
                    _ = list.Contains(1);
                    _ = list.IndexOf(1);

                    if (roDict.TryGetValue("k", out var node))
                    {
                        node.Value = 1;
                    }
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id))
            .IsEquivalentTo([ConstMutationAnalyzer.DIAGNOSTIC_ID,]);
    }

    /// <summary>
    /// 验证 MemoryMarshal.GetArrayDataReference 对受保护数组获取可写引用时报告 TAC306。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_report_tac306_for_memory_marshal_get_array_data_reference()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using System.Runtime.InteropServices;
            using TedToolkit.Annotations.Const;

            sealed class Sample
            {
                public void Run([Const] int[] numbers)
                {
                    ref var first = ref MemoryMarshal.GetArrayDataReference(numbers);
                    _ = first;
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id))
            .IsEquivalentTo([ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,]);
    }

    /// <summary>
    /// 验证 TAC303 契约推断在方法修改 [Mutable] 字段时不会错误抑制建议。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_ignore_mutable_field_writes_in_tac303_contract_inference()
    {
        const string source = """
            using TedToolkit.Annotations.Const;

            sealed class Sample
            {
                [Mutable]
                private int _hits;

                [Const(ConstDepth.DEPTH0)]
                private void Read() { }

                private void Inspect()
                {
                    _hits++;
                    Read();
                }
            }
            """;

        var trustedPlatformAssemblies = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        var references = trustedPlatformAssemblies!
            .Split(Path.PathSeparator)
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .Append(MetadataReference.CreateFromFile(typeof(ConstAttribute).Assembly.Location))
            .ToImmutableArray();
        var compilation = CSharpCompilation.Create(
            "InferenceTddTests",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview)),],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var diagnostics = await compilation
            .WithAnalyzers(
                ImmutableArray.Create<DiagnosticAnalyzer>(new ConstContractInferenceAnalyzer()),
                ConstAnalyzerTestHelper.CreateAnalyzerOptions(ConstAnalysisMode.Balanced))
            .GetAnalyzerDiagnosticsAsync().ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id))
            .IsEquivalentTo([ConstContractInferenceAnalyzer.DIAGNOSTIC_ID,]);
    }
}