// -----------------------------------------------------------------------
// <copyright file="OwnedMemberTests.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

namespace TedToolkit.Annotations.Lifetime.Tests;

/// <summary>
/// Gets or performs OwnedMemberTests.
/// </summary>
internal sealed class OwnedMemberTests
{
    /// <summary>
    /// Gets or performs Should_recognize_cross_assembly_release_hook.
    /// </summary>
    /// <returns>The result.</returns>
    [Test]
    public async Task Should_recognize_cross_assembly_release_hook()
    {
        const string baseSource = """
            using System;
            using TedToolkit.Annotations.Lifetime;

            public abstract class GuardBase : IDisposable
            {
                public void Dispose() => Exit();

                [Release]
                protected abstract void Exit();
            }
            """;

        var baseRef = await LifetimeAnalyzerTestHelper.CompileToMetadataReferenceAsync(baseSource).ConfigureAwait(false);

        const string derivedSource = """
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public sealed class FileGuard : GuardBase
            {
                [Owned]
                private readonly MemoryStream _stream = new();

                protected override void Exit() => _stream.Dispose();
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(derivedSource, additionalReferences: baseRef).ConfigureAwait(false);
        await Assert.That(diagnostics).IsEmpty();
    }

    /// <summary>
    /// Gets or performs Should_report_TAL012_TAL013_and_TAL006_for_owned_members.
    /// </summary>
    /// <returns>The result.</returns>
    [Test]
    public async Task Should_report_TAL012_TAL013_and_TAL006_for_owned_members()
    {
        const string source = """
            using System;
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public sealed class MissingContract
            {
                [Owned]
                private readonly MemoryStream _stream = new();
            }

            public sealed class UnreleasedMember : IDisposable
            {
                [Owned]
                public MemoryStream? Current { get; set; }

                public void Replace()
                {
                    Current = new MemoryStream();
                }

                public void Dispose() { }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Any(d => d.Id == "TAL012")).IsTrue();
        await Assert.That(diagnostics.Any(d => d.Id == "TAL013")).IsTrue();
        await Assert.That(diagnostics.Any(d => d.Id == "TAL006")).IsTrue();
    }

    /// <summary>
    /// Gets or performs Should_support_non_disposable_owned_field_released_by_release_method.
    /// </summary>
    /// <returns>The result.</returns>
    [Test]
    public async Task Should_support_non_disposable_owned_field_released_by_release_method()
    {
        const string source = """
            using TedToolkit.Annotations.Lifetime;

            public sealed class NativeHandle
            {
                [Release]
                public void Close() { }
            }

            public sealed class Owner
            {
                [Owned]
                private readonly NativeHandle _handle = new();

                [Release]
                public void Shutdown() => _handle.Close();
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics).IsEmpty();
    }

    /// <summary>
    /// Verifies <c>[Borrow]</c> fields require no disposal and double-disposing an <c>[Owned]</c> field reports <c>TAL001</c>.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_allow_borrowed_field_and_detect_owned_field_double_dispose()
    {
        const string source = """
            using System;
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public sealed class BorrowedHolder([Borrow] MemoryStream stream)
            {
                [Borrow]
                private readonly MemoryStream _stream = stream;

                public long Length => _stream.Length;
            }

            public sealed class DoubleDisposeOwner : IDisposable
            {
                [Owned]
                private readonly MemoryStream _stream = new();

                public void Dispose()
                {
                    _stream.Dispose();
                    _stream.Dispose();
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count).IsEqualTo(1);
        await Assert.That(diagnostics[0].Id).IsEqualTo("TAL001");
    }

    /// <summary>
    /// Verifies <c>Dispose(bool)</c>, <c>DisposeAsyncCore()</c>, <c>TAL012</c> sync/async mismatch, and inferred fields.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_support_dispose_bool_async_core_mismatch_and_inferred_fields()
    {
        const string source = """
            using System;
            using System.IO;
            using System.Threading.Tasks;
            using TedToolkit.Annotations.Lifetime;

            public sealed class AsyncOnly : IAsyncDisposable
            {
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }

            public class DisposeBoolOwner : IDisposable
            {
                [Owned]
                private readonly MemoryStream _stream = new();

                public void Dispose()
                {
                    Dispose(true);
                    GC.SuppressFinalize(this);
                }

                protected virtual void Dispose(bool disposing)
                {
                    if (disposing)
                    {
                        _stream.Dispose();
                    }
                }
            }

            public class AsyncCoreOwner : IAsyncDisposable
            {
                [Owned]
                private readonly AsyncOnly _res = new();

                public async ValueTask DisposeAsync()
                {
                    await DisposeAsyncCore().ConfigureAwait(false);
                    GC.SuppressFinalize(this);
                }

                protected virtual ValueTask DisposeAsyncCore() => _res.DisposeAsync();
            }

            public sealed class SyncOwnerWithAsyncField : IDisposable
            {
                [Owned]
                private readonly AsyncOnly _res = new();

                public void Dispose() { }
            }

            public sealed class InferredOwner : IDisposable
            {
                private readonly MemoryStream _inferred;

                public InferredOwner() => _inferred = new();

                public void Dispose() { }
            }
            """;

        var balanced = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(balanced.Count).IsEqualTo(2);
        await Assert.That(balanced.Any(d => d.Id == "TAL012")).IsTrue();
        await Assert.That(balanced.Any(d => d.Id == "TAL013")).IsTrue();

        var annotatedOnly = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source, mode: "annotated_only").ConfigureAwait(false);
        await Assert.That(annotatedOnly.Count).IsEqualTo(1);
        await Assert.That(annotatedOnly[0].Id).IsEqualTo("TAL012");
    }

    /// <summary>
    /// Verifies primary-constructor <c>[Owned]</c> captured parameters are checked at the type level.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_check_primary_constructor_owned_parameters()
    {
        const string source = """
            using System;
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public sealed class MissingDispose([Owned] MemoryStream ms)
            {
                public long Length => ms.Length;
            }

            public sealed class UnreleasedPrimary([Owned] MemoryStream ms) : IDisposable
            {
                public long Length => ms.Length;
                public void Dispose() { }
            }

            public sealed class DisposedPrimary([Owned] MemoryStream ms) : IDisposable
            {
                public long Length => ms.Length;
                public void Dispose() => ms.Dispose();
            }

            public sealed class TransferredPrimary([Owned] MemoryStream ms) : IDisposable
            {
                [Owned]
                private readonly MemoryStream _ms = ms;

                public void Dispose() => _ms.Dispose();
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count).IsEqualTo(2);
        await Assert.That(diagnostics.Any(d => d.Id == "TAL012")).IsTrue();
        await Assert.That(diagnostics.Any(d => d.Id == "TAL013")).IsTrue();
    }

    /// <summary>
    /// Verifies double overwrite after member release reports <c>TAL006</c> while null assignment does not.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_detect_double_overwrite_after_member_release()
    {
        const string source = """
            using System;
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public sealed class Owner : IDisposable
            {
                [Owned] private MemoryStream? _s;

                public void DoubleOverwrite()
                {
                    _s?.Dispose();
                    _s = new MemoryStream();
                    _s = new MemoryStream();
                }

                public void DisposeNullThenAssign()
                {
                    _s?.Dispose();
                    _s = null;
                    _s = new MemoryStream();
                }

                public void Dispose() => _s?.Dispose();
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count).IsEqualTo(1);
        await Assert.That(diagnostics[0].Id).IsEqualTo("TAL006");
    }

    /// <summary>
    /// Verifies <c>Interlocked.Exchange</c> release patterns satisfy member disposal (<c>TAL013</c>).
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_recognize_interlocked_exchange_disposal()
    {
        const string source = """
            using System;
            using System.IO;
            using System.Threading;
            using TedToolkit.Annotations.Lifetime;

            public sealed class InterlockedInline : IDisposable
            {
                [Owned] private MemoryStream? _s = new();
                public void Dispose() => Interlocked.Exchange(ref _s, null)?.Dispose();
            }

            public sealed class InterlockedLocal : IDisposable
            {
                [Owned] private MemoryStream? _s = new();

                public void Dispose()
                {
                    var old = Interlocked.Exchange(ref _s, null);
                    old?.Dispose();
                }
            }

            public sealed class InterlockedSwap : IDisposable
            {
                [Owned] private MemoryStream? _s = new();

                public void Replace() => Interlocked.Exchange(ref _s, new MemoryStream())?.Dispose();
                public void Dispose() => Interlocked.Exchange(ref _s, null)?.Dispose();
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics).IsEmpty();
    }

    /// <summary>
    /// Verifies null-guard member release, pattern-matching member release, conditional <c>?.Dispose()</c> leaks,
    /// and conditional release before overwrite (<c>TAL013</c> and <c>TAL006</c>).
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_handle_member_null_guards_patterns_conditional_dispose_and_conditional_overwrite()
    {
        const string source = """
            using System;
            using System.IO;
            using System.Threading.Tasks;
            using TedToolkit.Annotations.Lifetime;

            public sealed class AsyncOnly : IAsyncDisposable
            {
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }

            public sealed class NullableAsyncIfOwner : IAsyncDisposable
            {
                [Owned] private AsyncOnly? _res = new();

                public async ValueTask DisposeAsync()
                {
                    if (_res is not null)
                    {
                        await _res.DisposeAsync().ConfigureAwait(false);
                    }
                }
            }

            public sealed class EarlyReturnNullGuardOwner : IAsyncDisposable
            {
                [Owned] private AsyncOnly? _res = new();

                public async ValueTask DisposeAsync()
                {
                    if (_res is null)
                    {
                        return;
                    }

                    await _res.DisposeAsync().ConfigureAwait(false);
                }
            }

            public class DisposeBoolNullCheckOwner : IDisposable
            {
                [Owned] private MemoryStream? _s = new();

                protected virtual void Dispose(bool disposing)
                {
                    if (disposing)
                    {
                        if (_s != null)
                        {
                            _s.Dispose();
                        }
                    }
                }

                public void Dispose() => Dispose(true);
            }

            public sealed class PatternMemberDisposeOwner : IDisposable
            {
                [Owned] private MemoryStream? _s = new();

                public void Dispose()
                {
                    if (_s is { } s)
                    {
                        s.Dispose();
                    }
                }
            }

            public sealed class TypePatternMemberDisposeOwner : IDisposable
            {
                [Owned] private MemoryStream? _s = new();

                public void Dispose()
                {
                    if (_s is MemoryStream s)
                    {
                        s.Dispose();
                    }
                }
            }

            public sealed class ConditionalCondAccessDisposeOwner : IDisposable
            {
                private readonly bool _flag;
                [Owned] private MemoryStream? _s = new();

                public ConditionalCondAccessDisposeOwner(bool flag) => _flag = flag;

                public void Dispose()
                {
                    if (_flag)
                    {
                        _s?.Dispose();
                    }
                }
            }

            public sealed class DowncastPatternDisposeOwner : IDisposable
            {
                [Owned] private Stream? _s = new MemoryStream();

                public void Dispose()
                {
                    if (_s is MemoryStream s)
                    {
                        s.Dispose();
                    }
                }
            }

            public sealed class ConditionalReleaseThenOverwriteOwner : IDisposable
            {
                [Owned] private MemoryStream _s = new();

                public void Replace(bool cond)
                {
                    if (cond)
                    {
                        _s.Dispose();
                    }

                    _s = new MemoryStream();
                }

                public void Dispose() => _s.Dispose();
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count).IsEqualTo(3);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL013")).IsEqualTo(2);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL006")).IsEqualTo(1);
    }

    /// <summary>
    /// Verifies canonical idempotent <c>Dispose()</c> guards and <c>record</c> primary constructor <c>[Owned]</c> parameters.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_support_idempotent_dispose_guards_and_record_primary_owned_parameters()
    {
        const string source = """
            using System;
            using System.IO;
            using System.Threading;
            using TedToolkit.Annotations.Lifetime;

            public sealed class GuardedBoolEarlyReturn : IDisposable
            {
                private bool _disposed;
                [Owned] private MemoryStream _s = new();

                public void Dispose()
                {
                    if (_disposed)
                    {
                        return;
                    }

                    _disposed = true;
                    _s.Dispose();
                }
            }

            public sealed class GuardedBoolBlock : IDisposable
            {
                private bool _disposed;
                [Owned] private MemoryStream _s = new();

                public void Dispose()
                {
                    if (!_disposed)
                    {
                        _disposed = true;
                        _s.Dispose();
                    }
                }
            }

            public sealed class GuardedInterlockedExchange : IDisposable
            {
                private int _disposed;
                [Owned] private MemoryStream _s = new();

                public void Dispose()
                {
                    if (Interlocked.Exchange(ref _disposed, 1) != 0)
                    {
                        return;
                    }

                    _s.Dispose();
                }
            }

            public sealed class GuardedInterlockedCompareExchange : IDisposable
            {
                private int _disposed;
                [Owned] private MemoryStream _s = new();

                public void Dispose()
                {
                    if (Interlocked.CompareExchange(ref _disposed, 1, 0) == 0)
                    {
                        _s.Dispose();
                    }
                }
            }

            public class GuardedDisposeBool : IDisposable
            {
                private bool _disposed;
                [Owned] private MemoryStream _s = new();

                protected virtual void Dispose(bool disposing)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    _disposed = true;
                    if (disposing)
                    {
                        _s.Dispose();
                    }
                }

                public void Dispose() => Dispose(true);
            }

            public sealed record RecordOwner([Owned] MemoryStream Stream) : IDisposable
            {
                public void Dispose() => Stream.Dispose();
            }

            public record struct RecordStructOwner([Owned] MemoryStream Stream) : IDisposable
            {
                public void Dispose() => Stream.Dispose();
            }

            public sealed class GuardedButForgotDispose : IDisposable
            {
                private bool _disposed;
                [Owned] private MemoryStream _s = new();

                public void Dispose()
                {
                    if (_disposed)
                    {
                        return;
                    }

                    _disposed = true;
                }
            }

            public sealed record LeakyRecordOwner([Owned] MemoryStream Stream);

            public sealed record ForgotDisposeRecordOwner([Owned] MemoryStream Stream) : IDisposable
            {
                public void Dispose() { }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count).IsEqualTo(3);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL013")).IsEqualTo(2);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL012")).IsEqualTo(1);
    }

    /// <summary>
    /// Gets or performs Should_allow_clearing_released_generic_and_struct_owned_members_with_default.
    /// </summary>
    /// <returns>The result.</returns>
    [Test]
    public async Task Should_allow_clearing_released_generic_and_struct_owned_members_with_default()
    {
        const string validSource = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using TedToolkit.Annotations.Lifetime;

            public sealed class SyncGuard<T>([Owned] T disposable) : IDisposable where T : IDisposable
            {
                [Owned] private T _disposable = disposable;
                public void Dispose() { _disposable.Dispose(); _disposable = default!; }
            }

            public sealed class AsyncGuard<T>([Owned] T disposable) : IAsyncDisposable where T : IAsyncDisposable
            {
                [Owned] private T _disposable = disposable;
                public async ValueTask DisposeAsync() { await _disposable.DisposeAsync(); _disposable = default!; }
            }

            public sealed class StructOwner([Owned] CancellationTokenRegistration reg) : IDisposable
            {
                [Owned] private CancellationTokenRegistration _reg = reg;
                public void Dispose() { _reg.Dispose(); _reg = default; }
            }
            """;

        var validDiagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(validSource).ConfigureAwait(false);
        await Assert.That(validDiagnostics).IsEmpty();

        const string invalidSource = """
            using System;
            using TedToolkit.Annotations.Lifetime;

            public sealed class ClearedWithoutRelease<T>([Owned] T d) : IDisposable where T : IDisposable
            {
                [Owned] private T _d = d;
                public void Dispose() => _d = default!;
            }

            public sealed class ReplacedAfterRelease<T>([Owned] T d, T next) : IDisposable where T : IDisposable
            {
                [Owned] private T _d = d;
                public void Dispose() { _d.Dispose(); _d = next; }
            }
            """;

        var invalidDiagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(invalidSource).ConfigureAwait(false);
        await Assert.That(invalidDiagnostics.Count(d => d.Id == "TAL013")).IsEqualTo(2);
    }
}