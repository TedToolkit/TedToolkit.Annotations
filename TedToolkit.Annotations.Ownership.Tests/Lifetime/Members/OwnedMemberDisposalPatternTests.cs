// -----------------------------------------------------------------------
// <copyright file="OwnedMemberDisposalPatternTests.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using TedToolkit.Annotations.Analyzer.Tests.Lifetime;

namespace TedToolkit.Annotations.Analyzer.Tests.Lifetime.Members;

/// <summary>
/// Contains tests for owned member disposal pattern.
/// </summary>
internal sealed class OwnedMemberDisposalPatternTests
{
    /// <summary>
    /// 验证 Dispose 委托给 DisposeCore 时会识别辅助方法释放的字段。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_recognize_owned_field_release_in_dispose_helper()
    {
        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(CreateSource("""
            sealed class Owner : IDisposable
            {
                [Ownership(OwnershipKind.TRANSFERRED)]
                private readonly Resource? _resource = new Resource();

                public void Dispose() => DisposeCore();

                private void DisposeCore() => _resource?.Dispose();
            }
            """)).ConfigureAwait(false);

        await Assert.That(diagnostics).IsEmpty();
    }

    /// <summary>
    /// 验证 DisposeAsync 委托给 DisposeAsyncCore 时会识别辅助方法释放的字段。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_recognize_owned_field_release_in_dispose_async_helper()
    {
        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(CreateSource("""
            sealed class AsyncResource : IAsyncDisposable
            {
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }

            sealed class Owner : IAsyncDisposable
            {
                [Ownership(OwnershipKind.TRANSFERRED)]
                private readonly AsyncResource _resource = new AsyncResource();

                public ValueTask DisposeAsync() => DisposeAsyncCore();

                private ValueTask DisposeAsyncCore() => _resource.DisposeAsync();
            }
            """)).ConfigureAwait(false);

        await Assert.That(diagnostics).IsEmpty();
    }

    /// <summary>
    /// 验证空值条件释放拥有属性时不会报告未释放。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_recognize_null_conditional_release_of_owned_property()
    {
        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(CreateSource("""
            sealed class Owner : IDisposable
            {
                [Ownership(OwnershipKind.TRANSFERRED, OwnershipFlow.INPUT)]
                private Resource? Resource { get; set; } = new Resource();

                public void Dispose() => Resource?.Dispose();
            }
            """)).ConfigureAwait(false);

        await Assert.That(diagnostics).IsEmpty();
    }

    /// <summary>
    /// 验证跨程序集基类使用 ReleaseMethod 标注模板钩子时，派生类释放并重置自有字段不会误报。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_recognize_cross_assembly_release_method_hooks_for_sync_and_async_guards()
    {
        var libraryReference = await LifetimeAnalyzerTestHelper.CompileToMetadataReferenceAsync("""
            using System;
            using System.Threading.Tasks;
            using TedToolkit.Annotations.Ownership;

            public abstract class GuardBase : IDisposable
            {
                public void Dispose() => Exit();

                [ReleaseMethod]
                protected abstract void Exit();
            }

            public abstract class AsyncGuardBase : IAsyncDisposable
            {
                public ValueTask DisposeAsync() => ExitAsync();

                [ReleaseMethod]
                protected abstract ValueTask ExitAsync();
            }
            """).ConfigureAwait(false);

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(
            """
            #nullable enable
            using System;
            using System.Threading.Tasks;
            using TedToolkit.Annotations.Ownership;

            internal sealed class DisposableGuard<T> : GuardBase
                where T : IDisposable
            {
                [Ownership(OwnershipKind.TRANSFERRED)]
                private T _disposable;

                internal DisposableGuard([Ownership(OwnershipKind.TRANSFERRED)] T disposable)
                    => _disposable = disposable;

                protected override void Exit()
                {
                    _disposable.Dispose();
                    _disposable = default!;
                }
            }

            internal sealed class NullableDisposableGuard : GuardBase
            {
                [Ownership(OwnershipKind.TRANSFERRED)]
                private IDisposable? _disposable;

                internal NullableDisposableGuard([Ownership(OwnershipKind.TRANSFERRED)] IDisposable disposable)
                    => _disposable = disposable;

                protected override void Exit()
                {
                    _disposable?.Dispose();
                    _disposable = null;
                }
            }

            internal sealed class AsyncDisposableGuard<T> : AsyncGuardBase
                where T : IAsyncDisposable
            {
                [Ownership(OwnershipKind.TRANSFERRED)]
                private T _disposable;

                internal AsyncDisposableGuard([Ownership(OwnershipKind.TRANSFERRED)] T disposable)
                    => _disposable = disposable;

                protected override async ValueTask ExitAsync()
                {
                    await _disposable.DisposeAsync().ConfigureAwait(false);
                    _disposable = default!;
                }
            }
            """,
            libraryReference).ConfigureAwait(false);

        await Assert.That(diagnostics).IsEmpty();
    }

    /// <summary>
    /// 验证跨程序集 ReleaseMethod 的多层继承、泛型基类以及未释放/部分释放仍会报告 TAO009。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_validate_cross_assembly_release_method_inheritance_and_missing_releases()
    {
        var libraryReference = await LifetimeAnalyzerTestHelper.CompileToMetadataReferenceAsync("""
            using System;
            using TedToolkit.Annotations.Ownership;

            public abstract class GenericGuardBase<TState> : IDisposable
            {
                public void Dispose() => Exit();

                [ReleaseMethod]
                protected virtual void Exit() { }
            }
            """).ConfigureAwait(false);

        var validMultiLevel = await LifetimeAnalyzerTestHelper.AnalyzeAsync(
            """
            using System;
            using TedToolkit.Annotations.Ownership;

            sealed class Resource : IDisposable
            {
                public void Dispose() { }
            }

            class MidGuard : GenericGuardBase<int>
            {
                protected override void Exit() => base.Exit();
            }

            sealed class LeafGuard : MidGuard
            {
                [Ownership(OwnershipKind.TRANSFERRED)]
                private readonly Resource _resource = new Resource();

                protected override void Exit()
                {
                    _resource.Dispose();
                    base.Exit();
                }
            }
            """,
            libraryReference).ConfigureAwait(false);
        await Assert.That(validMultiLevel).IsEmpty();

        var missingRelease = await LifetimeAnalyzerTestHelper.AnalyzeAsync(
            """
            using System;
            using TedToolkit.Annotations.Ownership;

            sealed class Resource : IDisposable
            {
                public void Dispose() { }
            }

            sealed class MissingReleaseGuard : GenericGuardBase<int>
            {
                [Ownership(OwnershipKind.TRANSFERRED)]
                private readonly Resource _resource = new Resource();

                protected override void Exit() { }
            }
            """,
            libraryReference).ConfigureAwait(false);
        await Assert.That(missingRelease.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(["TAO009",]);

        var partialRelease = await LifetimeAnalyzerTestHelper.AnalyzeAsync(
            """
            using System;
            using TedToolkit.Annotations.Ownership;

            sealed class Resource : IDisposable
            {
                public void Dispose() { }
            }

            sealed class PartialReleaseGuard : GenericGuardBase<int>
            {
                [Ownership(OwnershipKind.TRANSFERRED)]
                private readonly Resource _resource = new Resource();

                private readonly bool _flag;

                protected override void Exit()
                {
                    if (_flag)
                    {
                        _resource.Dispose();
                    }
                }
            }
            """,
            libraryReference).ConfigureAwait(false);
        await Assert.That(partialRelease.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(["TAO009",]);
    }

    /// <summary>
    /// 验证同程序集内基类 Dispose/DisposeAsync 模板方法（含幂等守卫和辅助方法）可自动追踪到派生类释放钩子。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_trace_same_assembly_base_class_template_disposal_methods()
    {
        var validDiagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(CreateSource("""
            public abstract class GuardBase : IDisposable
            {
                private bool _disposed;

                public void Dispose()
                {
                    if (_disposed)
                    {
                        return;
                    }

                    _disposed = true;
                    DisposeCore();
                }

                private void DisposeCore() => Exit();

                protected abstract void Exit();
            }

            internal sealed class DisposableGuard<T> : GuardBase
                where T : IDisposable
            {
                [Ownership(OwnershipKind.TRANSFERRED)]
                private T _disposable;

                internal DisposableGuard([Ownership(OwnershipKind.TRANSFERRED)] T disposable)
                    => _disposable = disposable;

                protected override void Exit()
                {
                    _disposable.Dispose();
                    _disposable = default!;
                }
            }

            public abstract class AsyncGuardBase : IAsyncDisposable
            {
                public ValueTask DisposeAsync() => ExitAsync();

                protected abstract ValueTask ExitAsync();
            }

            sealed class AsyncResource : IAsyncDisposable
            {
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }

            internal sealed class AsyncDisposableGuard : AsyncGuardBase
            {
                [Ownership(OwnershipKind.TRANSFERRED)]
                private readonly AsyncResource _resource = new AsyncResource();

                protected override ValueTask ExitAsync() => _resource.DisposeAsync();
            }
            """)).ConfigureAwait(false);
        await Assert.That(validDiagnostics).IsEmpty();

        var missingDiagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(CreateSource("""
            public abstract class GuardBase : IDisposable
            {
                public void Dispose() => Exit();

                protected abstract void Exit();
            }

            internal sealed class BrokenGuard : GuardBase
            {
                [Ownership(OwnershipKind.TRANSFERRED)]
                private readonly Resource _resource = new Resource();

                protected override void Exit() { }
            }
            """)).ConfigureAwait(false);
        await Assert.That(missingDiagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(["TAO009",]);
    }

    /// <summary>
    /// 验证标准 BCL 释放钩子（Dispose(bool)、DisposeAsyncCore、SafeHandle.ReleaseHandle）及其分支语义。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_recognize_standard_bcl_disposal_hooks()
    {
        var validDisposeBool = await LifetimeAnalyzerTestHelper.AnalyzeAsync(CreateSource("""
            class BaseDisposable : IDisposable
            {
                public void Dispose()
                {
                    Dispose(true);
                    GC.SuppressFinalize(this);
                }

                protected virtual void Dispose(bool disposing) { }
            }

            sealed class DerivedDisposable : BaseDisposable
            {
                [Ownership(OwnershipKind.TRANSFERRED)]
                private readonly Resource _resource = new Resource();

                protected override void Dispose(bool disposing)
                {
                    if (disposing)
                    {
                        _resource.Dispose();
                    }

                    base.Dispose(disposing);
                }
            }

            sealed class EarlyReturnDisposable : BaseDisposable
            {
                [Ownership(OwnershipKind.TRANSFERRED)]
                private readonly Resource _resource = new Resource();

                protected override void Dispose(bool disposing)
                {
                    if (!disposing)
                    {
                        return;
                    }

                    _resource.Dispose();
                    base.Dispose(disposing);
                }
            }
            """)).ConfigureAwait(false);
        await Assert.That(validDisposeBool).IsEmpty();

        var wrongBranchDisposeBool = await LifetimeAnalyzerTestHelper.AnalyzeAsync(CreateSource("""
            class BaseDisposable : IDisposable
            {
                public void Dispose() => Dispose(true);

                protected virtual void Dispose(bool disposing) { }
            }

            sealed class WrongBranchDisposable : BaseDisposable
            {
                [Ownership(OwnershipKind.TRANSFERRED)]
                private readonly Resource _resource = new Resource();

                protected override void Dispose(bool disposing)
                {
                    if (!disposing)
                    {
                        _resource.Dispose();
                    }
                }
            }
            """)).ConfigureAwait(false);
        await Assert.That(wrongBranchDisposeBool.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(["TAO009",]);

        var partialManagedDisposeBool = await LifetimeAnalyzerTestHelper.AnalyzeAsync(CreateSource("""
            class BaseDisposable : IDisposable
            {
                public void Dispose() => Dispose(true);

                protected virtual void Dispose(bool disposing) { }
            }

            sealed class PartialManagedDisposable : BaseDisposable
            {
                [Ownership(OwnershipKind.TRANSFERRED)]
                private readonly Resource _resource = new Resource();

                private readonly bool _flag;

                protected override void Dispose(bool disposing)
                {
                    if (disposing)
                    {
                        if (_flag)
                        {
                            _resource.Dispose();
                        }
                    }
                }
            }
            """)).ConfigureAwait(false);
        await Assert.That(partialManagedDisposeBool.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(["TAO009",]);

        var disposeAsyncCore = await LifetimeAnalyzerTestHelper.AnalyzeAsync("""
            using System;
            using System.Threading.Tasks;
            using TedToolkit.Annotations.Ownership;

            sealed class AsyncResource : IAsyncDisposable
            {
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }

            class AsyncBase : IAsyncDisposable
            {
                public ValueTask DisposeAsync() => DisposeAsyncCore();

                protected virtual ValueTask DisposeAsyncCore() => ValueTask.CompletedTask;
            }

            sealed class ValidAsyncDerived : AsyncBase
            {
                [Ownership(OwnershipKind.TRANSFERRED)]
                private readonly AsyncResource _resource = new AsyncResource();

                protected override ValueTask DisposeAsyncCore() => _resource.DisposeAsync();
            }

            sealed class BrokenAsyncDerived : AsyncBase
            {
                [Ownership(OwnershipKind.TRANSFERRED)]
                private readonly AsyncResource _resource = new AsyncResource();

                protected override ValueTask DisposeAsyncCore() => ValueTask.CompletedTask;
            }
            """).ConfigureAwait(false);
        await Assert.That(disposeAsyncCore.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(["TAO009",]);

        var safeHandleDiagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync("""
            using System;
            using System.Runtime.InteropServices;
            using TedToolkit.Annotations.Ownership;

            sealed class Resource : IDisposable
            {
                public void Dispose() { }
            }

            sealed class CustomSafeHandle : SafeHandle
            {
                [Ownership(OwnershipKind.TRANSFERRED)]
                private readonly Resource _resource = new Resource();

                public CustomSafeHandle() : base(IntPtr.Zero, true) { }

                public override bool IsInvalid => false;

                protected override bool ReleaseHandle()
                {
                    _resource.Dispose();
                    return true;
                }
            }
            """).ConfigureAwait(false);
        await Assert.That(safeHandleDiagnostics).IsEmpty();
    }

    /// <summary>
    /// 验证 ReleaseMethod 边界条件：非可释放类型仍报 TAO008、静态 ReleaseMethod 不生效、释放钩子内重复释放报 TAO001、自有属性释放与重置不误报、泛型约束传递与同程序集泛型基类正常追踪、Dispose(bool) 比较表达式与 SafeHandle 未释放检测。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_enforce_release_method_and_bcl_hook_edge_cases()
    {
        var nonDisposableDiagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(CreateSource("""
            class NotDisposable
            {
                [Ownership(OwnershipKind.TRANSFERRED)]
                private readonly Resource _resource = new Resource();

                [ReleaseMethod]
                protected virtual void Exit() => _resource.Dispose();
            }
            """)).ConfigureAwait(false);
        await Assert.That(nonDisposableDiagnostics.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(["TAO008",]);

        var staticReleaseMethod = await LifetimeAnalyzerTestHelper.AnalyzeAsync(CreateSource("""
            sealed class StaticHookOwner : IDisposable
            {
                [Ownership(OwnershipKind.TRANSFERRED)]
                private readonly Resource _resource = new Resource();

                public void Dispose() { }

                [ReleaseMethod]
                private static void Exit() { }
            }
            """)).ConfigureAwait(false);
        await Assert.That(staticReleaseMethod.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(["TAO009",]);

        var doubleDisposeInHook = await LifetimeAnalyzerTestHelper.AnalyzeAsync(CreateSource("""
            abstract class GuardBase : IDisposable
            {
                public void Dispose() => Exit();

                [ReleaseMethod]
                protected abstract void Exit();
            }

            sealed class DoubleDisposeGuard : GuardBase
            {
                [Ownership(OwnershipKind.TRANSFERRED)]
                private readonly Resource _resource = new Resource();

                protected override void Exit()
                {
                    _resource.Dispose();
                    _resource.Dispose();
                }
            }
            """)).ConfigureAwait(false);
        await Assert.That(doubleDisposeInHook.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(["TAO001",]);

        var libraryReference = await LifetimeAnalyzerTestHelper.CompileToMetadataReferenceAsync("""
            using System;
            using TedToolkit.Annotations.Ownership;

            public abstract class GuardBase : IDisposable
            {
                public void Dispose() => Exit();

                [ReleaseMethod]
                protected abstract void Exit();
            }
            """).ConfigureAwait(false);

        var ownedPropertyReset = await LifetimeAnalyzerTestHelper.AnalyzeAsync(
            """
            #nullable enable
            using System;
            using TedToolkit.Annotations.Ownership;

            sealed class Resource : IDisposable
            {
                public void Dispose() { }
            }

            sealed class PropertyGuard : GuardBase
            {
                [Ownership(OwnershipKind.TRANSFERRED, OwnershipFlow.INPUT)]
                public Resource? Owned { get; set; } = new Resource();

                protected override void Exit()
                {
                    Owned?.Dispose();
                    Owned = null;
                }
            }
            """,
            libraryReference).ConfigureAwait(false);
        await Assert.That(ownedPropertyReset).IsEmpty();

        var sameAssemblyGenericBase = await LifetimeAnalyzerTestHelper.AnalyzeAsync("""
            #nullable enable
            using System;
            using System.IO;
            using TedToolkit.Annotations.Ownership;

            public abstract class GuardBase<TState> : IDisposable
            {
                public void Dispose() => Exit();

                protected abstract void Exit();
            }

            sealed class StreamGuard<T> : GuardBase<int>
                where T : Stream
            {
                [Ownership(OwnershipKind.TRANSFERRED)]
                private T? _stream;

                public StreamGuard([Ownership(OwnershipKind.TRANSFERRED)] T stream) => _stream = stream;

                protected override void Exit()
                {
                    _stream?.Dispose();
                    _stream = null;
                }
            }

            sealed class BrokenGenericGuard<T> : GuardBase<int>
                where T : IDisposable
            {
                [Ownership(OwnershipKind.TRANSFERRED)]
                private readonly T _disposable;

                public BrokenGenericGuard([Ownership(OwnershipKind.TRANSFERRED)] T disposable) => _disposable = disposable;

                protected override void Exit() { }
            }
            """).ConfigureAwait(false);
        await Assert.That(sameAssemblyGenericBase.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(["TAO009",]);

        var bclEdgeCases = await LifetimeAnalyzerTestHelper.AnalyzeAsync("""
            using System;
            using System.Runtime.InteropServices;
            using TedToolkit.Annotations.Ownership;

            sealed class Resource : IDisposable
            {
                public void Dispose() { }
            }

            class BaseDisposable : IDisposable
            {
                public void Dispose() => Dispose(true);

                protected virtual void Dispose(bool disposing) { }
            }

            sealed class EqualsTrueDisposable : BaseDisposable
            {
                [Ownership(OwnershipKind.TRANSFERRED)]
                private readonly Resource _resource = new Resource();

                protected override void Dispose(bool disposing)
                {
                    if (disposing == true)
                    {
                        _resource.Dispose();
                    }
                }
            }

            sealed class NotFalseDisposable : BaseDisposable
            {
                [Ownership(OwnershipKind.TRANSFERRED)]
                private readonly Resource _resource = new Resource();

                protected override void Dispose(bool disposing)
                {
                    if (false != disposing)
                    {
                        _resource.Dispose();
                    }
                }
            }

            sealed class BrokenSafeHandle : SafeHandle
            {
                [Ownership(OwnershipKind.TRANSFERRED)]
                private readonly Resource _resource = new Resource();

                public BrokenSafeHandle() : base(IntPtr.Zero, true) { }

                public override bool IsInvalid => false;

                protected override bool ReleaseHandle() => true;
            }
            """).ConfigureAwait(false);
        await Assert.That(bclEdgeCases.Select(diagnostic => diagnostic.Id)).IsEquivalentTo(["TAO009",]);
    }

    private static string CreateSource(string owner)
    {
        return $$"""
            #nullable enable
            using System;
            using System.Threading.Tasks;
            using TedToolkit.Annotations.Ownership;

            sealed class Resource : IDisposable
            {
                public void Dispose() { }
            }

            {{owner}}
            """;
    }
}