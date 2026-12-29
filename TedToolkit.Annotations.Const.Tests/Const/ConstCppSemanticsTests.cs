// -----------------------------------------------------------------------
// <copyright file="ConstCppSemanticsTests.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using Microsoft.CodeAnalysis;

namespace TedToolkit.Annotations.Analyzer.Tests.Const;

/// <summary>
/// Contains tests for C++-inspired Const features: fields, return contracts, escapes, views, [Mutable], TAC307, and TAC308.
/// </summary>
internal sealed class ConstCppSemanticsTests
{
    /// <summary>
    /// 验证字段上的 Const 允许在构造函数中初始化，但禁止其他位置重赋值以及任何位置的深层修改。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_enforce_const_contract_on_fields_while_allowing_constructor_init()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Holder
            {
                [Const]
                private Node _locked;

                [Const(ConstDepth.DEPTH1_OR_GREATER)]
                private Node _rebindable;

                public Holder(Node initial)
                {
                    _locked = new Node();
                    _rebindable = initial;
                    _locked.Value = 1;
                }

                public void MutateOutsideCtor()
                {
                    _locked = new Node();
                    _rebindable = new Node();
                    _rebindable.Value = 2;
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
    /// 验证返回受保护可变对象需要兼容的 [return: Const]，并在调用侧自动传播 Const 契约，而深不可变返回值无需标注。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_enforce_and_propagate_return_const_contracts()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Sample
            {
                private readonly Node _child = new();
                private readonly int _count = 1;

                [Const]
                public int GetCount() => _count;

                [Const]
                public Node BadGetChild() => _child;

                [Const]
                [return: Const]
                public Node GoodGetChild() => _child;

                public void UseChild()
                {
                    var child = GoodGetChild();
                    child.Value = 1;
                    child = new Node();
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
        ]);
    }

    /// <summary>
    /// 验证将受保护引用存入非 Const 字段、属性、数组或对象初始化器会报 TAC306，而存入兼容的 Const 字段则允许。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_report_storage_escape_to_unprotected_fields_properties_and_arrays()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Holder
            {
                public Node? MutableField;
                public Node? MutableProp { get; set; }

                [Const]
                public Node? ConstField;

                public Holder([Const] Node protectedNode, Node[] array)
                {
                    MutableField = protectedNode;
                    MutableProp = protectedNode;
                    array[0] = protectedNode;
                    _ = new Holder(protectedNode, array) { MutableProp = protectedNode, };
                    ConstField = protectedNode;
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
    /// 验证对受保护数组创建 Span/Memory 可变视图会报 TAC306，而 ReadOnlySpan 允许创建并继续跟踪元素写入。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_reject_mutable_span_views_and_preserve_const_through_readonly_span()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using System;
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Sample
            {
                public void BadViews([Const] int[] numbers)
                {
                    _ = numbers.AsSpan();
                    _ = new Span<int>(numbers);
                    _ = new Memory<int>(numbers);
                }

                public void GoodAndTrackedReadOnlyViews([Const] int[] numbers, [Const] Node[] nodes)
                {
                    var roNumbers = new ReadOnlySpan<int>(numbers);
                    _ = roNumbers.Length;

                    var roNodes = new ReadOnlySpan<Node>(nodes);
                    roNodes[0].Value = 1;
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
    /// 验证 [Mutable] 字段在 [Const] 方法中可被修改或调用可变方法，且不能与 [Const] 同时标注在同一字段上。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_exempt_mutable_fields_and_reject_combining_const_with_mutable()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using System.Collections.Generic;
            using TedToolkit.Annotations.Const;

            sealed class Sample
            {
                [Mutable]
                private int _cacheHits;

                [Mutable]
                private readonly List<string> _log = [];

                [Const]
                [Mutable]
                private int _conflicting;

                private int _state;

                [Const]
                public int Read()
                {
                    _cacheHits++;
                    _log.Add("read");
                    _state = 1;
                    return _cacheHits;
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
    /// 验证重写或实现显式削弱基类/接口的 Const 或 return Const 契约会报 TAC307，而省略特性则无冲突静默继承。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_report_tac307_when_override_explicitly_weakens_inherited_const_contract()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            interface IContract
            {
                [Const]
                [return: Const]
                Node GetNode([Const(ConstDepth.DEPTH1_OR_GREATER)] Node input);
            }

            sealed class WeakImpl : IContract
            {
                [Const(ConstDepth.NONE)]
                [return: Const(ConstDepth.NONE)]
                public Node GetNode([Const(ConstDepth.NONE)] Node input) => input;
            }

            sealed class SilentImpl : IContract
            {
                public Node GetNode(Node input) => input;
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
    /// 验证按值参数单独使用 DEPTH0 会产生 TAC308 警告，而 ref 参数与实例方法上的 DEPTH0 不会警告。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_warn_tac308_only_for_by_value_parameter_with_depth_zero_alone()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Sample
            {
                [Const(ConstDepth.DEPTH0)]
                public void Check(
                    [Const(ConstDepth.DEPTH0)] Node byValue,
                    [Const(ConstDepth.DEPTH0)] ref Node byRef)
                {
                }
            }
            """).ConfigureAwait(false);

        var warning = diagnostics.Single();
        await Assert.That(warning.Id).IsEqualTo(ConstMutationAnalyzer.BY_VALUE_DEPTH_ZERO_DIAGNOSTIC_ID);
        await Assert.That(warning.Severity).IsEqualTo(DiagnosticSeverity.Warning);
    }
}