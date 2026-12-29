// -----------------------------------------------------------------------
// <copyright file="ConstEdgeCasesAndCoverageTddTests.cs" company="TedToolkit">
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
/// TDD regression and coverage tests for IDE resilience, property initializers, inline tuples,
/// shallow-copy member extraction, indexers, iterators, overrides, closures, static fields, and switch expressions.
/// </summary>
internal sealed class ConstEdgeCasesAndCoverageTddTests
{
    /// <summary>
    /// 验证存在未解析的 Const 特性参数等编译错误时不会抛出 AD0001 异常。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_not_crash_on_malformed_const_attribute_argument()
    {
        const string source = """
            using TedToolkit.Annotations.Const;

            sealed class Sample
            {
                [Const(UnknownDepth)]
                public void Run([Const(UnknownDepth)] object value) { }
            }
            """;

        var trustedPlatformAssemblies = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        var references = trustedPlatformAssemblies!
            .Split(Path.PathSeparator)
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .Append(MetadataReference.CreateFromFile(typeof(ConstAttribute).Assembly.Location))
            .ToImmutableArray();
        var compilation = CSharpCompilation.Create(
            "MalformedConstTests",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview)),],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var diagnostics = await compilation
            .WithAnalyzers(
                ImmutableArray.Create<DiagnosticAnalyzer>(new ConstMutationAnalyzer()),
                ConstAnalyzerTestHelper.CreateAnalyzerOptions(ConstAnalysisMode.Balanced))
            .GetAnalyzerDiagnosticsAsync().ConfigureAwait(false);

        await Assert.That(diagnostics.Where(d => d.Id == "AD0001")).IsEmpty();
    }

    /// <summary>
    /// 验证属性初始化器要求 [return: Const] 而不是访问器上的 [Const]，并向调用方传播返回契约。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_require_return_const_on_property_initializer_not_accessor_const()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Sample
            {
                [Const]
                public static readonly Node Protected = new();

                [Const]
                public Node Leaked { get; } = Protected;

                public Node Safe
                {
                    [return: Const]
                    get;
                } = Protected;

                public static void Use(Sample sample)
                {
                    sample.Safe.Value = 1;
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
    /// 验证内联元组、匿名对象以及含受保护成员的局部元组在返回或传参时会报告逃逸或契约冲突。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_report_escape_and_call_violations_for_inline_and_local_tuples_and_anonymous_objects()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Sample
            {
                private readonly Node _child = new();

                [Const]
                public (Node, int) BadTupleReturn() => (_child, 1);

                [Const]
                public object BadAnonymousReturn() => new { Child = _child, };

                public void CallWithTuples([Const] Node protectedNode)
                {
                    Consume((protectedNode, 1));
                    var pair = (protectedNode, 1);
                    Consume(pair);
                }

                private static void Consume((Node, int) pair) { }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.SOURCE_CALL_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.SOURCE_CALL_DIAGNOSTIC_ID,
        ]);
    }

    /// <summary>
    /// 验证从结构体拷贝或 record with 拷贝中提取引用成员到局部变量后仍追踪受保护写入。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_track_reference_member_extracted_into_local_from_struct_and_record_with_copy()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            struct Wrapper
            {
                public int Value;
                public Node Node;
            }

            sealed record Box(int Id, Node Child)
            {
                public int Tag { get; set; }
            }

            sealed class Sample
            {
                public void Run([Const] Wrapper wrapper, [Const] Box box)
                {
                    var copy = wrapper;
                    var n = copy.Node;
                    n.Value = 1;

                    var boxCopy = box with { Id = 2, };
                    var c = boxCopy.Child;
                    c.Value = 1;

                    var boxCopy2 = boxCopy;
                    boxCopy2.Tag = 3;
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
    /// 验证索引器元素的写入与逃逸检查。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_check_indexer_mutations_and_indexer_storage_escapes()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using System.Collections.Generic;
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Sample
            {
                public void Run(
                    [Const] List<Node> constList,
                    [Const] Node protectedNode,
                    List<Node> mutableList,
                    Dictionary<string, Node> mutableDict)
                {
                    constList[0].Value = 1;
                    constList[0] = new Node();
                    mutableList[0] = protectedNode;
                    mutableDict["k"] = protectedNode;
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(
        [
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
            ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
        ]);
    }

    /// <summary>
    /// 验证 yield return 迭代器的返回逃逸检查与调用侧契约传播。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_enforce_and_propagate_return_const_for_yield_return_iterators()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using System.Collections.Generic;
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Sample
            {
                private readonly Node _child = new();

                [Const]
                public IEnumerable<Node> BadYield()
                {
                    yield return _child;
                }

                [Const]
                [return: Const]
                public IEnumerable<Node> GoodYield()
                {
                    yield return _child;
                }

                public void Use()
                {
                    foreach (var node in GoodYield())
                    {
                        node.Value = 1;
                    }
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
    /// 验证基类虚属性重写削弱报 TAC307，且虚方法继承的 [return: Const] 在子类调用中仍生效。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_check_override_property_weakening_and_inherited_return_const()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            class Base
            {
                [Const]
                public virtual int Value => 0;

                [Const]
                [return: Const]
                public virtual Node GetNode() => new();
            }

            sealed class Derived : Base
            {
                [Const(ConstDepth.NONE)]
                public override int Value => 1;

                public override Node GetNode() => new();

                public void Use()
                {
                    var node = GetNode();
                    node.Value = 1;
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
    /// 验证多层嵌套闭包在捕获后被重新赋值时仍跟踪受保护目标。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_track_nested_closures_with_capture_before_reassignment()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using System;
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            sealed class Sample
            {
                public void Run([Const] Node protectedNode, Node other)
                {
                    var alias = other;
                    Action outer = () =>
                    {
                        Action inner = () => alias.Value = 1;
                        inner();
                    };
                    alias = protectedNode;
                    outer();
                }
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id))
            .IsEquivalentTo([ConstMutationAnalyzer.DIAGNOSTIC_ID,]);
    }

    /// <summary>
    /// 验证静态 [Const] 字段的初始化与写入限制以及静态 [Mutable] 字段豁免。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_enforce_static_const_field_and_exempt_static_mutable_field()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Node { public int Value; }

            static class Sample
            {
                [Const]
                private static Node _shared;

                [Mutable]
                private static int _hits;

                static Sample()
                {
                    _shared = new Node();
                }

                [Const]
                public static void Inspect()
                {
                    _hits++;
                    _shared = new Node();
                    _shared.Value = 1;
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
    /// 验证 switch 表达式属性模式绑定的变量继承受保护契约。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_track_switch_expression_property_pattern_bindings()
    {
        var diagnostics = await ConstAnalyzerTestHelper.AnalyzeAsync("""
            using TedToolkit.Annotations.Const;

            sealed class Node { public Node? Next; }

            sealed class Sample
            {
                public int Run([Const] Node protectedNode)
                {
                    return protectedNode switch
                    {
                        { Next: { } n, } => ReadUnannotated(n),
                        _ => 0,
                    };
                }

                private static int ReadUnannotated(Node node) => 1;
            }
            """).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id))
            .IsEquivalentTo([ConstMutationAnalyzer.SOURCE_CALL_DIAGNOSTIC_ID,]);
    }
}