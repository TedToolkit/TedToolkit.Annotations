// -----------------------------------------------------------------------
// <copyright file="ConstThirdPassAuditTddTests.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

namespace TedToolkit.Annotations.Analyzer.Tests.Const;

/// <summary>
/// Third-pass TDD regression and coverage tests for lambda/local-function return contracts,
/// collection spread, implicit view conversions, Span mutators, AsReadOnly, params, foreach,
/// ref ternary, Interlocked/Volatile, named arguments, and local-function parameter contracts.
/// </summary>
internal sealed class ConstThirdPassAuditTddTests
{
    /// <summary>
    /// 验证 Lambda 与本地函数按其自身的返回契约检查逃逸，而不误用外层方法的返回契约。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_check_return_escape_using_lambda_and_local_function_return_contracts()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using System;
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Sample
            {
                private int _value;

                [Mutable]
                private int _other;

                public void Outer([Const] Node node)
                {
                    Func<Node> leak = () => node;
                    Node LocalLeak() => node;

                    [return: Const]
                    Node LocalSafe() => node;

                    _ = leak();
                    _ = LocalLeak();
                    LocalSafe().Value = 1;
                }

                [Const]
                public ref int GetRefWithHelper()
                {
                    Func<int> helper = () => _value;
                    _ = helper();
                    return ref _other;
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
    /// 验证集合表达式展开运算符（spread）对可变元素报 TAC306，对深不可变元素允许通过。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_report_tac306_for_collection_expression_spread_of_mutable_elements_only()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Sample
            {
                public void Run([Const] Node[] protectedNodes, [Const] int[] protectedInts)
                {
                    Node[] leaked = [.. protectedNodes,];
                    int[] safe = [.. protectedInts,];
                    _ = leaked;
                    _ = safe;
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id))
            .IsEquivalentTo([ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,]);
    }

    /// <summary>
    /// 验证数组隐式转换为 Span/Memory/ArraySegment 报 TAC306，而转为 ReadOnlySpan/ReadOnlyMemory 允许并继续跟踪元素写入。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_report_tac306_for_implicit_conversions_to_span_and_memory_but_allow_readonly_views()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using System;
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Sample
            {
                public void Run([Const] int[] numbers, [Const] Node[] nodes)
                {
                    Span<int> badSpan = numbers;
                    Memory<int> badMem = numbers;
                    ArraySegment<int> badSeg = numbers;
                    _ = badSpan.Length + badMem.Length + badSeg.Count;

                    ReadOnlySpan<int> okRoSpan = numbers;
                    ReadOnlyMemory<int> okRoMem = numbers;
                    _ = okRoSpan.Length + okRoMem.Length;

                    ReadOnlySpan<Node> okRoNodes = nodes;
                    okRoNodes[0].Value = 1;
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
        ]);
    }

    /// <summary>
    /// 验证 Span 写入与可变方法、MemoryMarshal.AsBytes 转换以及 AsReadOnly 视图跟踪。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_detect_span_mutators_memory_marshal_as_bytes_and_support_as_readonly()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using System;
            using System.Collections.Generic;
            using System.Runtime.InteropServices;
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Sample
            {
                public void Run(
                    [Const] Span<int> span,
                    [Const] ReadOnlySpan<int> roSpan,
                    [Const] List<int> ints,
                    [Const] List<Node> nodes)
                {
                    span[0] = 1;
                    span.Clear();
                    span.Fill(0);
                    span.Reverse();
                    _ = MemoryMarshal.AsBytes(span);

                    _ = MemoryMarshal.AsBytes(roSpan);
                    _ = ints.AsReadOnly();
                    nodes.AsReadOnly()[0].Value = 1;
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
        ]);
    }

    /// <summary>
    /// 验证带 [Const] 的 params 参数允许传入受保护实参，而未标注的 params 参数会拒绝传入。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_allow_const_params_arguments_and_reject_unannotated_params_arguments()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Sample
            {
                public void Run([Const] Node protectedNode)
                {
                    ReadParams(protectedNode);
                    MutateParams(protectedNode);
                }

                private static void ReadParams([Const] params Node[] nodes) { }

                private static void MutateParams(params Node[] nodes) { }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id))
            .IsEquivalentTo([ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,]);
    }

    /// <summary>
    /// 验证 foreach 遍历 List、Dictionary、ReadOnlySpan 与 ImmutableArray 时保持元素 Const 契约。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_track_foreach_across_list_dictionary_readonly_span_and_immutable_array()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using System;
            using System.Collections.Generic;
            using System.Collections.Immutable;
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Sample
            {
                public void Run(
                    [Const] List<Node> list,
                    [Const] Dictionary<string, Node> dict,
                    [Const] ReadOnlySpan<Node> roSpan,
                    [Const] ImmutableArray<Node> imm)
                {
                    foreach (var n in list)
                    {
                        n.Value = 1;
                    }

                    foreach (var pair in dict)
                    {
                        pair.Value.Value = 1;
                    }

                    foreach (var n in roSpan)
                    {
                        n.Value = 1;
                    }

                    foreach (var n in imm)
                    {
                        n.Value = 1;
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
    /// 验证 ref 三元赋值、Interlocked/Volatile 原子写入以及乱序命名实参的契约检查。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_enforce_const_on_ref_ternary_interlocked_volatile_and_named_arguments()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using System.Threading;
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Sample
            {
                private int _value;

                [Const]
                public void Run(bool flag, [Const] Node a, [Const] Node b)
                {
                    (flag ? ref a.Value : ref b.Value) = 1;
                    Interlocked.Exchange(ref _value, 1);
                    Volatile.Write(ref _value, 1);

                    Take(second: a, first: 1);
                    TakeBad(second: a, first: 1);
                }

                private static void Take(int first, [Const] Node second) { }

                private static void TakeBad(int first, Node second) { }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.SOURCE_CALL_DIAGNOSTIC_ID,
        ]);
    }

    /// <summary>
    /// 验证未标注外层方法中的本地函数声明了 [Const] 参数时仍会被检查。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_enforce_const_parameters_declared_on_local_functions()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Sample
            {
                public void Outer(Node outerNode)
                {
                    void Local([Const] Node n) => n.Value = 1;
                    Local(outerNode);
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id))
            .IsEquivalentTo([ConstMutationAnalyzer.DIAGNOSTIC_ID,]);
    }
}