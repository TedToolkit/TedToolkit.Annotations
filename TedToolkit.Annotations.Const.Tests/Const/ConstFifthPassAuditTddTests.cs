// -----------------------------------------------------------------------
// <copyright file="ConstFifthPassAuditTddTests.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

namespace TedToolkit.Annotations.Analyzer.Tests.Const;

/// <summary>
/// Fifth-pass TDD regression and coverage tests for memory-view value-copy soundness,
/// mutable slicing / range indexing, ReadOnlySpan collection expressions, delegate callbacks,
/// Array.Copy/CopyTo, yield/async-enumerable, readonly struct methods, indexer parameter inheritance,
/// object initializers, constructor chaining, and local value-tuple field writes.
/// </summary>
internal sealed class ConstFifthPassAuditTddTests
{
    /// <summary>
    /// 验证 Span、Memory 与 ArraySegment 按值复制后仍保持底层缓冲区的 Const 保护，且浅保护视图禁止逃逸。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_preserve_memory_view_const_protection_across_value_copies_and_reject_escapes()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using System;
            using TedToolkit.Annotations.Const;

            sealed class Sample
            {
                public void CopyViews(
                    [Const] Span<int> protectedSpan,
                    Span<int> otherSpan,
                    [Const] Memory<int> protectedMemory,
                    [Const] ArraySegment<int> protectedSegment)
                {
                    var spanCopy = protectedSpan;
                    spanCopy[0] = 1;
                    spanCopy = otherSpan;
                    spanCopy[0] = 2;

                    var memCopy = protectedMemory;
                    memCopy.Span[0] = 1;

                    var segCopy = protectedSegment;
                    segCopy[0] = 1;
                }

                public Span<int> LeakShallow([Const(ConstDepth.DEPTH1)] Span<int> s) => s;

                public Span<int> LeakMemorySpan([Const] Memory<int> m) => m.Span;
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
        ]);
    }

    /// <summary>
    /// 验证可变 Slice 与数组区间切片会报告逃逸（除非转为只读视图或元素深不可变），并追踪索引器/元素写入。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_enforce_const_on_mutable_slicing_and_range_index_operations()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using System;
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Sample
            {
                public void Run(
                    [Const] Span<int> protectedSpan,
                    [Const] Memory<int> protectedMemory,
                    [Const] Node[] protectedNodes,
                    [Const] int[] protectedInts)
                {
                    var sub = protectedSpan.Slice(0, 1);
                    var sub2 = protectedSpan[1..3];
                    var memSub = protectedMemory.Slice(0, 1);
                    _ = sub.Length + sub2.Length + memSub.Length;

                    ReadOnlySpan<int> okRo = protectedSpan.Slice(0, 1);
                    _ = okRo.Length;

                    ReadOnlySpan<Node> okRoNodes = protectedNodes[1..3];
                    okRoNodes[0].Value = 1;

                    var slice = protectedNodes[1..3];
                    slice[0].Value = 1;

                    var intSlice = protectedInts[1..3];
                    intSlice[0] = 99;

                    protectedNodes[^1].Value = 1;
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
        ]);
    }

    /// <summary>
    /// 验证 ReadOnlySpan 集合表达式允许借用并继续追踪元素修改及返回逃逸。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_track_readonly_span_collection_expressions_and_return_escapes()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using System;
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Sample
            {
                public void Borrow([Const] Node protectedNode, [Const] Node[] protectedNodes)
                {
                    ReadOnlySpan<Node> safe = [protectedNode,];
                    _ = safe[0].Value;

                    ReadOnlySpan<Node> mut = [protectedNode,];
                    mut[0].Value = 1;

                    ReadOnlySpan<Node> spread = [.. protectedNodes,];
                    spread[0].Value = 1;
                }

                public System.Collections.Immutable.ImmutableArray<Node> Leak([Const] Node n) => [n,];

                public ReadOnlySpan<Node> SafeBorrow([Const] Node n)
                {
                    ReadOnlySpan<Node> ro = [n,];
                    return ReadOnlySpan<Node>.Empty;
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
        ]);
    }

    /// <summary>
    /// 验证委托变量传入 LINQ/List 回调时检查兼容性，并支持 List.Find/FindAll/ForEach。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_validate_delegate_variables_and_list_find_and_foreach_callbacks()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using TedToolkit.Annotations.Const;

            sealed class Node
            {
                public int Value;

                [Const]
                public void Read() { }

                public void Mutate() { Value++; }
            }

            sealed class Sample
            {
                private static void ReadNode([Const] Node n) => n.Read();
                private static void MutateNode(Node n) => n.Mutate();

                public List<Node>? Run(
                    [Const] Node[] nodes,
                    [Const] int[] ints,
                    [Const] List<Node> listNodes,
                    [Const] List<int> listInts,
                    Func<Node, bool> funcPred,
                    Predicate<Node> pred,
                    Action<Node> act,
                    Func<int, bool> intFuncPred)
                {
                    _ = nodes.Any(funcPred);
                    _ = listNodes.Exists(pred);
                    listNodes.ForEach(act);
                    _ = ints.Any(intFuncPred);

                    listNodes.ForEach(n => _ = n.Value);
                    listNodes.ForEach(n => n.Value = 1);
                    listNodes.ForEach(MutateNode);
                    listNodes.ForEach(ReadNode);

                    listNodes.Find(n => n.Value == 1)!.Value = 1;
                    _ = listNodes.FindAll(n => n.Value > 0);
                    _ = listInts.FindAll(x => x > 0);

                    return new() { listNodes.Find(n => n.Value == 1)!, };
                }

                public Node? LeakFind([Const] List<Node> listNodes) => listNodes.Find(n => n.Value == 1);
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.EXTERNAL_CALL_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.EXTERNAL_CALL_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.EXTERNAL_CALL_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.SOURCE_CALL_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
        ]);
    }

    /// <summary>
    /// 验证 Array.Copy 与 CopyTo 在深不可变元素时放行、在可变元素时报告逃逸，并对写入受保护目标报 TAC300。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_enforce_const_on_array_copy_and_copy_to_for_sources_and_destinations()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using System;
            using System.Collections.Generic;
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Sample
            {
                public void Run(
                    [Const] int[] protectedInts,
                    int[] otherInts,
                    int[] destInts,
                    [Const] List<int> protectedListInts,
                    [Const] ReadOnlySpan<int> protectedRoSpanInts,
                    [Const] Span<int> protectedSpanInts,
                    Span<int> otherSpanInts,
                    [Const] Node[] protectedNodes,
                    Node[] destNodes,
                    [Const] List<Node> protectedListNodes,
                    [Const] ReadOnlySpan<Node> protectedRoSpanNodes,
                    Span<Node> destSpanNodes)
                {
                    Array.Copy(protectedInts, destInts, 1);
                    protectedInts.CopyTo(destInts, 0);
                    protectedListInts.CopyTo(destInts);
                    protectedRoSpanInts.CopyTo(destInts);

                    Array.Copy(protectedNodes, destNodes, 1);
                    protectedNodes.CopyTo(destNodes, 0);
                    protectedListNodes.CopyTo(destNodes);
                    protectedRoSpanNodes.CopyTo(destSpanNodes);

                    Array.Copy(otherInts, protectedInts, 1);
                    otherInts.CopyTo(protectedInts, 0);
                    otherSpanInts.CopyTo(protectedSpanInts);
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
        ]);
    }

    /// <summary>
    /// 验证 yield return、async IAsyncEnumerable 与 await foreach 的元素 Const 保护与逃逸检查。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_enforce_const_on_yield_return_and_async_enumerable_await_foreach()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using System.Collections.Generic;
            using System.Threading.Tasks;
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Sample
            {
                public IEnumerable<int> SafeYield([Const] int[] nums)
                {
                    yield return nums[0];
                }

                public IEnumerable<Node> LeakYield([Const] Node n)
                {
                    yield return n;
                }

                public async IAsyncEnumerable<int> SafeAsyncYield([Const] int[] nums)
                {
                    await Task.Yield();
                    yield return nums[0];
                }

                public async IAsyncEnumerable<Node> LeakAsyncYield([Const] Node n)
                {
                    await Task.Yield();
                    yield return n;
                }

                public async Task MutateAsync([Const] IAsyncEnumerable<Node> nodes)
                {
                    await foreach (var n in nodes)
                    {
                        n.Value = 1;
                    }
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
    /// 验证可变结构体上的 readonly 方法在仅含深不可变字段时视为深不可变，含可变引用字段时仍检查。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_distinguish_readonly_struct_methods_with_immutable_vs_mutable_reference_fields()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            struct Counter
            {
                public int Value;
                public readonly int Read() => Value;
            }

            struct RefBox
            {
                public Node Child;
                public readonly void Bad() => Child.Value = 1;
            }

            sealed class Holder
            {
                public Counter Counter;
                public RefBox RefBox = new() { Child = new(), };

                [Const]
                public int Inspect()
                {
                    RefBox.Bad();
                    return Counter.Read();
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id))
            .IsEquivalentTo([ConstMutationAnalyzer.SOURCE_CALL_DIAGNOSTIC_ID,]);
    }

    /// <summary>
    /// 验证索引器参数上的 [Const] 契约继承与削弱会触发 TAC307 且仍执行方法体检查。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_enforce_indexer_parameter_const_inheritance()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            interface IMap
            {
                int this[[Const] Node key] { get; }
            }

            sealed class WeakMap : IMap
            {
                public int this[[Const(ConstDepth.NONE)] Node key]
                {
                    get
                    {
                        key.Value = 1;
                        return 0;
                    }
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.CONFLICTING_CONTRACT_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
        ]);
    }

    /// <summary>
    /// 验证对象初始化器、带 [return: Const] 的自动 init 属性、基类构造函数链与本地值元组字段写入。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_enforce_const_on_object_initializers_constructor_chaining_and_local_tuple_fields()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Holder
            {
                public Node? Child;
                public Node? Prop { get; set; }
            }

            sealed class SafeHolder
            {
                [Const]
                public Node? SafeField;

                public Node? SafeInitProp
                {
                    [return: Const]
                    get;
                    init;
                }
            }

            class Base
            {
                public Base(Node n) { n.Value = 1; }
            }

            sealed class Derived1 : Base
            {
                public Derived1([Const] Node n) : base(n) { }
            }

            sealed class Derived2([Const] Node n) : Base(n);

            sealed class Sample
            {
                public (Node, int) Run([Const] Node protectedNode)
                {
                    _ = new Holder { Child = protectedNode, Prop = protectedNode, };
                    _ = new SafeHolder { SafeField = protectedNode, SafeInitProp = protectedNode, };

                    var pair = (new Node(), 1);
                    pair.Item1 = protectedNode;
                    pair.Item1.Value = 1;
                    return pair;
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.SOURCE_CALL_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.SOURCE_CALL_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
        ]);
    }
}