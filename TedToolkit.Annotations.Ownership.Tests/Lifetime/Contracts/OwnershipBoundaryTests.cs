// -----------------------------------------------------------------------
// <copyright file="OwnershipBoundaryTests.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using TedToolkit.Annotations.Analyzer.Tests.Lifetime;

namespace TedToolkit.Annotations.Analyzer.Tests.Lifetime.Contracts;

/// <summary>
/// Contains tests for ownership boundary.
/// </summary>
internal sealed class OwnershipBoundaryTests
{
    /// <summary>
    /// 验证方法必须释放或继续转移其接收所有权的输入参数。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_report_leak_when_transferred_input_parameter_is_abandoned()
    {
        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(CreateSource("""
            sealed class Sample
            {
                void Consume([Ownership(OwnershipKind.TRANSFERRED)] Resource resource)
                {
                }
            }
            """)).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(["TAO004",]);
    }

    /// <summary>
    /// 验证方法释放其接收所有权的输入参数后不会报告泄漏。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_complete_transferred_input_parameter_when_disposed()
    {
        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(CreateSource("""
            sealed class Sample
            {
                void Consume([Ownership(OwnershipKind.TRANSFERRED)] Resource resource)
                {
                    resource.Dispose();
                }
            }
            """)).ConfigureAwait(false);

        await Assert.That(diagnostics).IsEmpty();
    }

    /// <summary>
    /// 验证借用返回契约不能返回方法中新建的自有资源。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_report_invalid_contract_when_borrowed_return_exposes_owned_resource()
    {
        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(CreateSource("""
            sealed class Sample
            {
                [return: Ownership(OwnershipKind.UNCHANGED)]
                Resource Get()
                {
                    var resource = new Resource();
                    return resource;
                }
            }
            """)).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(["TAO014",]);
    }

    /// <summary>
    /// 验证转移返回契约不能把借用资源声明为调用方所有。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_report_invalid_contract_when_owned_return_exposes_borrowed_resource()
    {
        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(CreateSource("""
            sealed class Holder
            {
                public Resource Resource { get; } = new Resource();
            }

            sealed class Sample
            {
                Resource Get(Holder holder)
                {
                    var resource = holder.Resource;
                    return resource;
                }
            }
            """)).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(["TAO014",]);
    }

    /// <summary>
    /// 验证实现方法与接口继承的所有权契约冲突时会报告错误。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_report_conflict_between_declared_and_inherited_contracts()
    {
        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(CreateSource("""
            interface IReceiver
            {
                void Consume([Ownership(OwnershipKind.TRANSFERRED)] Resource resource);
            }

            sealed class Receiver : IReceiver
            {
                public void Consume([Ownership(OwnershipKind.UNCHANGED)] Resource resource)
                {
                }
            }
            """)).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(["TAO014",]);
    }

    /// <summary>
    /// 验证借用输出契约不能向调用方交付方法中新建的自有资源。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_report_invalid_contract_when_borrowed_output_exposes_owned_resource()
    {
        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(CreateSource("""
            sealed class Sample
            {
                void Create([Ownership(OwnershipKind.UNCHANGED)] out Resource resource)
                {
                    resource = new Resource();
                }
            }
            """)).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(["TAO014",]);
    }

    /// <summary>
    /// 验证属性 getter 默认借用语义、自有属性 INPUT 语义与工厂属性 OUTPUT 语义互不冲突。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_enforce_unified_property_ownership_semantics()
    {
        var sharedGetter = await LifetimeAnalyzerTestHelper.AnalyzeAsync(CreateSource("""
            sealed class Holder : IDisposable
            {
                [Ownership(OwnershipKind.TRANSFERRED)]
                private readonly Resource _shared = new Resource();

                public Resource Shared => _shared;

                public void Dispose() => _shared.Dispose();
            }
            """)).ConfigureAwait(false);
        await Assert.That(sharedGetter).IsEmpty();

        var invalidUnannotatedGetter = await LifetimeAnalyzerTestHelper.AnalyzeAsync(CreateSource("""
            sealed class Factory
            {
                public Resource Bad => new Resource();
            }
            """)).ConfigureAwait(false);
        await Assert.That(invalidUnannotatedGetter.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(["TAO014",]);

        var ownedPropertyRequiresDisposable = await LifetimeAnalyzerTestHelper.AnalyzeAsync(CreateSource("""
            sealed class MissingDispose
            {
                [Ownership(OwnershipKind.TRANSFERRED, OwnershipFlow.INPUT)]
                public Resource? Owned { get; set; }
            }
            """)).ConfigureAwait(false);
        await Assert.That(ownedPropertyRequiresDisposable.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(["TAO008",]);

        var ownedPropertyNotReleased = await LifetimeAnalyzerTestHelper.AnalyzeAsync(CreateSource("""
            sealed class Unreleased : IDisposable
            {
                [Ownership(OwnershipKind.TRANSFERRED, OwnershipFlow.INPUT)]
                public Resource? Owned { get; set; }

                public void Dispose() { }
            }
            """)).ConfigureAwait(false);
        await Assert.That(ownedPropertyNotReleased.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(["TAO009",]);

        var ownedPropertyValidAndCallerRules = await LifetimeAnalyzerTestHelper.AnalyzeAsync(CreateSource("""
            sealed class Owner : IDisposable
            {
                [Ownership(OwnershipKind.TRANSFERRED, OwnershipFlow.INPUT)]
                public Resource? Owned { get; set; }

                public void Dispose() => Owned?.Dispose();
            }

            sealed class Caller
            {
                void Execute()
                {
                    using var owner = new Owner();
                    var resource = new Resource();
                    owner.Owned = resource;
                    resource.Dispose();
                }

                void DisposeGetter()
                {
                    using var owner = new Owner();
                    owner.Owned?.Dispose();
                }
            }
            """)).ConfigureAwait(false);
        await Assert.That(ownedPropertyValidAndCallerRules.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(["TAO003", "TAO006",]);

        var factoryProperty = await LifetimeAnalyzerTestHelper.AnalyzeAsync(CreateSource("""
            sealed class Factory
            {
                [Ownership(OwnershipKind.TRANSFERRED)]
                public Resource Create => new Resource();
            }

            sealed class Caller
            {
                void Execute()
                {
                    var resource = new Factory().Create;
                }
            }
            """)).ConfigureAwait(false);
        await Assert.That(factoryProperty.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(["TAO004",]);
    }

    /// <summary>
    /// 验证读取自有字段不会误报局部泄漏，且不能直接通过默认转移返回契约返回自有字段。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_allow_reading_owned_field_without_leak_and_require_unchanged_return()
    {
        var validDiagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(CreateSource("""
            sealed class Owner : IDisposable
            {
                [Ownership(OwnershipKind.TRANSFERRED)]
                private readonly Resource _owned = new Resource();

                public void UseLocalAlias()
                {
                    var r = _owned;
                    r.ToString();
                }

                [return: Ownership(OwnershipKind.UNCHANGED)]
                public Resource GetBorrowed() => _owned;

                public void Dispose() => _owned.Dispose();
            }
            """)).ConfigureAwait(false);
        await Assert.That(validDiagnostics).IsEmpty();

        var invalidReturn = await LifetimeAnalyzerTestHelper.AnalyzeAsync(CreateSource("""
            sealed class Owner : IDisposable
            {
                [Ownership(OwnershipKind.TRANSFERRED)]
                private readonly Resource _owned = new Resource();

                public Resource GetInvalid() => _owned;

                public void Dispose() => _owned.Dispose();
            }
            """)).ConfigureAwait(false);
        await Assert.That(invalidReturn.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(["TAO014",]);
    }

    /// <summary>
    /// 验证被调方法体内不得释放或默认转移借用参数，且在构造函数中保存借用参数不会误报转移。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_enforce_borrowed_parameter_contract_inside_callee_body()
    {
        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(CreateSource("""
            sealed class Sample
            {
                [Ownership(OwnershipKind.UNCHANGED)]
                private readonly Resource _borrowed;

                public Sample(Resource borrowed)
                {
                    _borrowed = borrowed;
                    borrowed.ToString();
                }

                void DisposeImplicit(Resource resource) => resource.Dispose();

                void DisposeExplicit([Ownership(OwnershipKind.UNCHANGED)] Resource resource) => resource.Dispose();

                Resource ReturnAsOwned(Resource resource) => resource;

                [return: Ownership(OwnershipKind.UNCHANGED)]
                Resource ReturnAsBorrowed(Resource resource) => resource;
            }
            """)).ConfigureAwait(false);

        await Assert.That(diagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(["TAO006", "TAO006", "TAO014",]);
    }

    /// <summary>
    /// 验证在类型内部读取或按借用契约返回自有属性、以及借用参数进入 using/in/转移参数时的边界行为。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_handle_owned_property_reads_and_borrowed_parameter_edge_cases()
    {
        var ownedPropertyReads = await LifetimeAnalyzerTestHelper.AnalyzeAsync(CreateSource("""
            #nullable enable
            sealed class Owner : IDisposable
            {
                [Ownership(OwnershipKind.TRANSFERRED, OwnershipFlow.INPUT)]
                public Resource? Owned { get; set; } = new Resource();

                public void UseAlias()
                {
                    var r = Owned;
                    r?.ToString();
                }

                [return: Ownership(OwnershipKind.UNCHANGED)]
                public Resource? GetBorrowed() => Owned;

                public Resource? GetInvalid() => Owned;

                public void Dispose() => Owned?.Dispose();
            }
            """)).ConfigureAwait(false);
        await Assert.That(ownedPropertyReads.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(["TAO014",]);

        var borrowedParameterCases = await LifetimeAnalyzerTestHelper.AnalyzeAsync(CreateSource("""
            sealed class Consumer
            {
                public void Take([Ownership(OwnershipKind.TRANSFERRED)] Resource resource) => resource.Dispose();
            }

            sealed class Sample
            {
                void UsingBorrowed(Resource resource)
                {
                    using var alias = resource;
                }

                void DisposeIn(in Resource resource) => resource.Dispose();

                void PassBorrowedToTransferred(Resource resource, Consumer consumer)
                {
                    consumer.Take(resource);
                    resource.ToString();
                }
            }
            """)).ConfigureAwait(false);
        await Assert.That(borrowedParameterCases.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(["TAO006", "TAO006",]);
    }

    private static string CreateSource(string members)
    {
        return $$"""
            using System;
            using TedToolkit.Annotations.Ownership;

            sealed class Resource : IDisposable
            {
                public void Dispose() { }
            }

            {{members}}
            """;
    }
}