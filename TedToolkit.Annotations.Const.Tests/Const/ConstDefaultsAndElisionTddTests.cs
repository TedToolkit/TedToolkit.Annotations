// -----------------------------------------------------------------------
// <copyright file="ConstDefaultsAndElisionTddTests.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

namespace TedToolkit.Annotations.Analyzer.Tests.Const;

/// <summary>
/// Tests for type-level <c>[Const]</c>, <c>[Mutable]</c> opt-out/conflicts,
/// <see langword="in"/>/<see langword="ref readonly"/> defaults, and standard .NET read-only contract methods.
/// </summary>
internal sealed class ConstDefaultsAndElisionTddTests
{
    /// <summary>
    /// 验证类型级 [Const] 会保护实例成员与值传递深度，同时放行构造器、init 访问器与静态成员。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_enforce_type_level_const_on_members_and_values()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            [Const]
            sealed class Snapshot
            {
                public int Value;
                public Node Child { get; init; } = new();

                [Mutable]
                private int _reads;

                public Snapshot(int value) => Value = value;

                public int ReadAndCount()
                {
                    _reads++;
                    return Value;
                }

                public void BadMutate() => Value = 2;

                public static void StaticOp(Snapshot other)
                {
                    other = new(1);
                    _ = other.ReadAndCount();
                }
            }

            sealed class Sample
            {
                private static Snapshot GetSnapshot() => new(1);

                public Snapshot UseSnapshot(Snapshot s, Snapshot other)
                {
                    s.Value = 1;
                    s.Child.Value = 1;

                    var local = new Snapshot(1) { Child = new(), };
                    local.Value = 2;

                    GetSnapshot().Value = 1;

                    s = other;
                    return s;
                }

                public Node LeakChild(Snapshot s) => s.Child;
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
        ]);
    }

    /// <summary>
    /// 验证接口上的类型级 [Const] 会继承到实现类成员，且实现成员不能用 [Mutable] 削弱。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_inherit_type_level_const_from_interfaces_and_reject_weakening()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            [Const]
            interface IReadOnlyConfig
            {
                int Read();
            }

            sealed class BadConfig : IReadOnlyConfig
            {
                private int _x;

                public int Read()
                {
                    _x = 1;
                    return _x;
                }
            }

            sealed class WeakConfig : IReadOnlyConfig
            {
                [Mutable]
                public int Read() => 0;
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.CONFLICTING_CONTRACT_DIAGNOSTIC_ID,
        ]);
    }

    /// <summary>
    /// 验证 [Mutable] 可退出类型级默认 [Const]，但与 [Const] 同用或削弱继承契约会报 TAC307。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_support_mutable_opt_out_and_report_tac307_on_conflicts_or_weakening()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            [Const]
            sealed class Config
            {
                public int Value;

                [Mutable]
                public void Mutate() => Value = 1;

                public void BadCall() => Mutate();
            }

            interface IContract
            {
                [Const]
                int Read([Const] Node node);

                [Const]
                int Prop { get; }

                [return: Const]
                Node GetNode();
            }

            sealed class WeakImpl : IContract
            {
                [Mutable]
                public int Read([Mutable] Node node) => 0;

                [Mutable]
                public int Prop => 0;

                [return: Mutable]
                public Node GetNode() => new();
            }

            sealed class Conflict
            {
                [Const, Mutable]
                private int _field;

                [Const, Mutable]
                public int Prop { get; }

                [Const, Mutable]
                [return: Const, Mutable]
                public int Method([Const, Mutable] int value) => value;
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.SOURCE_CALL_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.CONFLICTING_CONTRACT_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.CONFLICTING_CONTRACT_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.CONFLICTING_CONTRACT_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.CONFLICTING_CONTRACT_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.CONFLICTING_CONTRACT_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.CONFLICTING_CONTRACT_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.CONFLICTING_CONTRACT_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.CONFLICTING_CONTRACT_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.CONFLICTING_CONTRACT_DIAGNOSTIC_ID,
        ]);
    }

    /// <summary>
    /// 验证 Balanced 模式下 in 与 ref readonly 参数默认受 Const 保护，支持 [Mutable] 退出，且 AnnotatedOnly 模式不强制检查。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_default_in_and_ref_readonly_parameters_to_const_in_balanced_mode()
    {
        const string source = """
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Sample
            {
                public static void BadIn(in Node n) => n.Value = 1;

                public static void BadRefRo(ref readonly Node n) => n.Value = 1;

                public static void GoodIn(in Node n) => _ = n.Value;

                public static void OptOut([Mutable] in Node n) => n.Value = 1;

                public static void Caller([Const] Node protectedNode)
                {
                    GoodIn(in protectedNode);
                    OptOut(in protectedNode);
                }
            }
            """;

        var balancedDiagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync(source, ConstAnalysisMode.Balanced).ConfigureAwait(false);
        await Assert.That(balancedDiagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.SOURCE_CALL_DIAGNOSTIC_ID,
        ]);

        var annotatedOnlyDiagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync(
            """
            sealed class Node { public int Value; }

            sealed class Sample
            {
                public static void BadIn(in Node n) => n.Value = 1;
            }
            """,
            ConstAnalysisMode.AnnotatedOnly).ConfigureAwait(false);
        await Assert.That(annotatedOnlyDiagnostics).IsEmpty();
    }

    /// <summary>
    /// 验证 Equals/GetHashCode/ToString/CompareTo 在 Balanced 调用点默认视为只读，在 Strict 实现体默认检查（支持 [Mutable]）。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_treat_standard_object_contract_methods_as_const_by_default()
    {
        const string source = """
            using System;
            using TedToolkit.Annotations.Const;

            sealed class Node : IComparable<Node>
            {
                private int _value;

                [Mutable]
                private int _cache;

                public override string ToString()
                {
                    _value = 1;
                    return _value.ToString();
                }

                public override int GetHashCode()
                {
                    _cache++;
                    return _value;
                }

                public override bool Equals(object? obj) => obj is Node other && other._value == _value;

                public int CompareTo(Node? other) => _value.CompareTo(other?._value ?? 0);
            }

            sealed class MutableToStringNode
            {
                [Mutable]
                public override string ToString() => "mut";
            }

            sealed class Sample
            {
                public void Inspect([Const] Node a, [Const] Node b, [Const] MutableToStringNode mut)
                {
                    _ = a.ToString();
                    _ = a.GetHashCode();
                    _ = a.Equals(b);
                    _ = object.Equals(a, b);
                    _ = a.CompareTo(b);
                    _ = mut.ToString();
                }
            }
            """;

        var balancedDiagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync(source, ConstAnalysisMode.Balanced).ConfigureAwait(false);
        await Assert.That(balancedDiagnostics.Select(diagnostic => diagnostic.Id))
            .IsEquivalentTo([ConstMutationAnalyzer.SOURCE_CALL_DIAGNOSTIC_ID,]);

        var strictDiagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync(source, ConstAnalysisMode.Strict).ConfigureAwait(false);
        await Assert.That(strictDiagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.SOURCE_CALL_DIAGNOSTIC_ID,
        ]);
    }
}