// -----------------------------------------------------------------------
// <copyright file="ConstSoundnessAndSaturationTests.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

namespace TedToolkit.Annotations.Analyzer.Tests.Const;

/// <summary>
/// Contains regression tests for depth saturation, CFG termination, soundness, and built-in BCL contracts.
/// </summary>
internal sealed class ConstSoundnessAndSaturationTests
{
    /// <summary>
    /// 验证指针追逐循环在未标注与已标注 Const 的方法中都能收敛终止，并在 DEPTH31+ 报告写入冲突。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_terminate_pointer_chasing_loops_and_enforce_31_plus_saturation()
    {
        var unannotatedDiagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            sealed class Node
            {
                public Node? Next;
                public int Value;
            }

            sealed class Sample
            {
                public void Walk(Node? head)
                {
                    var curr = head;
                    while (curr is not null)
                    {
                        curr.Value = 1;
                        curr = curr.Next;
                    }
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(unannotatedDiagnostics).IsEmpty();

        var annotatedDiagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Node
            {
                public Node? Next;
                public int Value;
            }

            sealed class Sample
            {
                public void Walk([Const(ConstDepth.DEPTH31_OR_GREATER)] Node? head)
                {
                    var curr = head;
                    while (curr is not null)
                    {
                        curr.Value = 1;
                        curr = curr.Next;
                    }
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(annotatedDiagnostics.Select(diagnostic => diagnostic.Id))
            .IsEquivalentTo([ConstMutationAnalyzer.DIAGNOSTIC_ID,]);
    }

    /// <summary>
    /// 验证 DEPTH31_OR_GREATER 与 ALL 在超过 31 层的成员链与调用传递中仍保持饱和保护。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_enforce_mutations_and_calls_beyond_depth_31()
    {
        var chain = string.Concat(Enumerable.Repeat("Next.", 34));
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync($$"""
            using TedToolkit.Annotations.Const;

            sealed class Node
            {
                public Node Next = null!;
                public int Value;
                public void Mutate() { }
            }

            sealed class Sample
            {
                public void Run([Const] Node root)
                {
                    root.{{chain}}Value = 1;
                    root.{{chain}}Mutate();
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.SOURCE_CALL_DIAGNOSTIC_ID,
        ]);
    }

    /// <summary>
    /// 验证通过局部变量别名化 this 以及将 this 作为实参传递时的深度对齐。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_enforce_const_on_this_alias_and_this_argument()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Sample
            {
                public int Value;

                [Const(ConstDepth.DEPTH0)]
                public void Run()
                {
                    var self = this;
                    self.Value = 1;
                    Helper(this);
                }

                private static void Helper(Sample sample) { }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.SOURCE_CALL_DIAGNOSTIC_ID,
        ]);
    }

    /// <summary>
    /// 验证在 Const 方法内部使用对象初始化器不会误报对 this 的修改。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_allow_object_initializers_inside_const_method()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value { get; set; } }

            sealed class Sample
            {
                [Const]
                public Node Create() => new Node { Value = 42, };
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics).IsEmpty();
    }

    /// <summary>
    /// 验证 Lambda 表达式与本地函数内部对捕获的受保护目标的修改会被检测。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_analyze_lambda_and_local_function_bodies()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using System;
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Sample
            {
                public void Run([Const] Node node)
                {
                    Action lambda = () => node.Value = 1;
                    void LocalFunc() => node.Value = 2;
                    lambda();
                    LocalFunc();
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
        ]);
    }

    /// <summary>
    /// 验证空合并赋值、模式匹配、参数重赋值、构造函数、委托与可变 ref 返回检查。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_track_coalesce_patterns_parameter_aliases_ctors_delegates_and_ref_returns()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using System;
            using TedToolkit.Annotations.Const;

            sealed class Node
            {
                public Node? Next;
                public int Value;
            }

            sealed class Consumer
            {
                public Consumer(Node node) { }
            }

            sealed class Sample
            {
                private int _value;

                public void CoalesceAndParamAlias([Const] Node protectedNode, Node? other, Node third)
                {
                    other ??= protectedNode;
                    other.Value = 1;

                    third = protectedNode;
                    third.Value = 2;
                }

                public void PatternAlias(object input, [Const] Node protectedNode)
                {
                    if (input is Node direct && ReferenceEquals(direct, protectedNode))
                    {
                    }

                    if (protectedNode is { Next: { } next, })
                    {
                        next.Value = 3;
                    }
                }

                public void Calls([Const] Node protectedNode, Action<Node> callback)
                {
                    _ = new Consumer(protectedNode);
                    callback(protectedNode);
                }

                [Const(ConstDepth.DEPTH0)]
                public ref int BadRefReturn() => ref _value;

                [Const(ConstDepth.DEPTH0)]
                public ref readonly int GoodRefReadonlyReturn() => ref _value;
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.SOURCE_CALL_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.EXTERNAL_CALL_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
        ]);
    }

    /// <summary>
    /// 验证内建不可变类型、readonly struct 免检以及已知可变 BCL 方法（List.Add / Array.Clear）的检查。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_apply_builtin_immutable_exemptions_and_detect_mutating_bcl_calls()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using System;
            using System.Collections.Generic;
            using TedToolkit.Annotations.Const;

            readonly struct ReadOnlyPoint
            {
                public int X { get; }
                public int Y { get; }
                public ReadOnlyPoint(int x, int y)
                {
                    X = x;
                    Y = y;
                }

                public int Sum() => X + Y;
            }

            sealed class Sample
            {
                public void Allowed([Const] string text, [Const] DateTime time, [Const] ReadOnlyPoint point)
                {
                    _ = text.Trim();
                    _ = time.AddDays(1);
                    _ = point.Sum();
                    ConsumeString(text);
                }

                public void MutatingBcl([Const] List<int> list, [Const] int[] array)
                {
                    list.Add(1);
                    Array.Clear(array);
                }

                private static void ConsumeString(string s) { }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
        ]);
    }
}