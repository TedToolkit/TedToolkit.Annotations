// -----------------------------------------------------------------------
// <copyright file="LifetimeIssue29RegressionTests.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

namespace TedToolkit.Annotations.Lifetime.Tests;

/// <summary>
/// Verifies regression fixes for GitHub issue #29 and related lifetime analyzer bugs.
/// </summary>
internal sealed class LifetimeIssue29RegressionTests
{
    /// <summary>
    /// Verifies nested lambdas inside <c>await using (x.ConfigureAwait(false))</c> and <c>try/catch</c>
    /// do not crash in <c>ExecuteFinallyRegion</c> and respect child CFG region boundaries.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_not_crash_in_execute_finally_region_for_nested_lambdas_inside_await_using()
    {
        const string source = """
            using System;
            using System.IO;
            using System.Threading.Tasks;

            public sealed class Lease : IDisposable
            {
                public int Value => 1;
                public void Dispose() { }
            }

            public sealed class AsyncResource : IAsyncDisposable
            {
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }

            public sealed class AsyncHost
            {
                public event Action? Changed;

                public AsyncResource Open() => new();
                public IAsyncDisposable OpenFailing() => throw new InvalidOperationException("fail");
                public AsyncResource OpenSecond() => new();
                public Lease Rent() => new();
                public void Raise() => Changed?.Invoke();
            }

            public sealed class C
            {
                private static void ExpectThrows(Func<IAsyncDisposable> action)
                {
                    try
                    {
                        var disposable = action();
                        disposable.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    }
                    catch (InvalidOperationException)
                    {
                    }
                }

                public async Task ExampleAsync()
                {
                    var host = new AsyncHost();
                    var first = host.Open();
                    await using (first.ConfigureAwait(false))
                    {
                        ExpectThrows(() => host.OpenFailing());
                        using (var lease = host.Rent())
                        {
                            _ = lease.Value;
                        }

                        var failNext = true;
                        host.Changed += () =>
                        {
                            if (!failNext)
                            {
                                return;
                            }

                            failNext = false;
                            throw new InvalidOperationException("boom");
                        };

                        ExpectThrows(() => host.OpenSecond());
                        using (var lease = host.Rent())
                        {
                            _ = lease.Value;
                        }
                    }
                }

                public void LambdaThrowInsideOuterTryCatch()
                {
                    try
                    {
                        Action a = () =>
                        {
                            var ms = new MemoryStream();
                            throw new InvalidOperationException();
                        };
                        a();
                    }
                    catch (InvalidOperationException)
                    {
                    }
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count).IsEqualTo(1);
        await Assert.That(diagnostics[0].Id).IsEqualTo("TAL004");
    }

    /// <summary>
    /// Verifies <c>await using (x.ConfigureAwait(false))</c> releases <c>x</c>, enforces using-lock rules,
    /// supports <c>await using var</c> aliasing, and satisfies owned member disposal.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_handle_configured_async_disposable_in_await_using()
    {
        const string source = """
            using System;
            using System.IO;
            using System.Threading;
            using System.Threading.Tasks;
            using TedToolkit.Annotations.Lifetime;

            public sealed class Sink
            {
                public void Take([Owned] MemoryStream stream) => stream.Dispose();
            }

            public sealed class MemberHolder : IAsyncDisposable
            {
                [Owned] private readonly MemoryStream _stream = new();

                public async ValueTask DisposeAsync()
                {
                    await using (_stream.ConfigureAwait(false))
                    {
                    }
                }
            }

            public sealed class C
            {
                public async Task CopyAsync(Stream input, CancellationToken ct)
                {
                    var buffer = new MemoryStream();
                    await using (buffer.ConfigureAwait(false))
                    {
                        await input.CopyToAsync(buffer, ct).ConfigureAwait(false);
                    }
                }

                public async Task AliasUsingVarAsync()
                {
                    var buffer = new MemoryStream();
                    await using var guard = buffer.ConfigureAwait(false);
                    _ = buffer.Length;
                }

                public async Task RejectMoveDuringConfiguredUsing(Sink sink)
                {
                    var buffer = new MemoryStream();
                    await using (buffer.ConfigureAwait(false))
                    {
                        sink.Take(buffer);
                    }
                }

                public async Task<MemoryStream> RejectReturnDuringConfiguredUsing()
                {
                    var buffer = new MemoryStream();
                    await using (buffer.ConfigureAwait(false))
                    {
                        return buffer;
                    }
                }

                public async Task RejectPostScopeUse()
                {
                    var buffer = new MemoryStream();
                    await using (buffer.ConfigureAwait(false))
                    {
                    }

                    _ = buffer.Length;
                }

                public async Task RejectConfiguredUsingOnBorrow(MemoryStream borrowed)
                {
                    await using (borrowed.ConfigureAwait(false))
                    {
                    }
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count).IsEqualTo(4);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL011")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL005")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL002")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL008")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL004")).IsEqualTo(0);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL013")).IsEqualTo(0);
    }

    /// <summary>
    /// Verifies non-disposable / non-<c>[Borrow]</c> constructors and owned-returning static factories do not report <c>TAL009</c>.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_not_report_TAL009_for_non_borrow_constructors_or_owned_factories()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.IO;

            public sealed class Binder
            {
                public IReadOnlyList<string> Items { get; }

                private Binder(IReadOnlyList<string> items) => Items = items;

                public static Binder Create()
                {
                    var items = new List<string> { "a", };
                    return new Binder(items);
                }
            }

            public sealed class DisposableFromList : IDisposable
            {
                public DisposableFromList(IReadOnlyList<string> items) { }
                public void Dispose() { }
            }

            public static class Factories
            {
                public static MemoryStream CreateFromList(IReadOnlyList<string> items) => new();
                public static MemoryStream Copy(MemoryStream source) => new();
            }

            public sealed class C
            {
                public Exception WrapChain(Exception root)
                {
                    var current = root;
                    for (var i = 0; i < 20; i++)
                    {
                        current = new InvalidOperationException($"level-{i}", current);
                    }

                    return current;
                }

                public DisposableFromList BuildDisposable()
                {
                    var items = new List<string> { "a", };
                    return new DisposableFromList(items);
                }

                public MemoryStream BuildFromLocalList()
                {
                    var items = new List<string> { "a", };
                    return Factories.CreateFromList(items);
                }

                public MemoryStream CopyAndDisposeSource()
                {
                    using var src = new MemoryStream();
                    return Factories.Copy(src);
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics).IsEmpty();
    }

    /// <summary>
    /// Verifies <c>WeakReference&lt;T&gt;.TryGetTarget</c> and related BCL non-owning <c>Try*</c> lookups default to <c>[Borrow]</c>.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_default_weak_reference_try_get_target_and_bcl_lookups_to_borrow()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.IO;
            using System.Runtime.CompilerServices;

            public sealed class C
            {
                public void InspectWeakReference(WeakReference<MemoryStream> weakStream)
                {
                    if (weakStream.TryGetTarget(out var stream))
                    {
                        _ = stream.Length;
                    }
                }

                public void BadDisposeWeakReference(WeakReference<MemoryStream> weakStream)
                {
                    if (weakStream.TryGetTarget(out var stream))
                    {
                        stream.Dispose();
                    }
                }

                public void ConditionalWeakTableAndPriorityQueue(
                    ConditionalWeakTable<object, MemoryStream> table,
                    object key,
                    HashSet<MemoryStream> set,
                    MemoryStream probe,
                    PriorityQueue<MemoryStream, int> queue)
                {
                    if (table.TryGetValue(key, out var fromTable))
                    {
                        _ = fromTable.Length;
                    }

                    if (set.TryGetValue(probe, out var fromSet))
                    {
                        _ = fromSet.Length;
                    }

                    if (queue.TryPeek(out var peeked, out _))
                    {
                        _ = peeked.Length;
                    }
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count).IsEqualTo(1);
        await Assert.That(diagnostics[0].Id).IsEqualTo("TAL008");
    }

    /// <summary>
    /// Verifies <c>Interlocked.Exchange</c> and <c>Interlocked.CompareExchange</c> ownership transfers
    /// and pattern-declared local null-branch handling.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_support_interlocked_exchange_compare_exchange_and_pattern_null_branches()
    {
        const string source = """
            using System;
            using System.IO;
            using System.Threading;
            using System.Threading.Tasks;
            using TedToolkit.Annotations.Lifetime;

            public sealed class Holder : IAsyncDisposable
            {
                [Owned]
                private MemoryStream? _current;

                public async Task RotateAsync()
                {
                    var candidate = new MemoryStream();
                    var previous = Interlocked.Exchange(ref _current, candidate);
                    if (previous is not null)
                    {
                        await previous.DisposeAsync().ConfigureAwait(false);
                    }
                }

                public async Task RotateTwiceAsync()
                {
                    var first = Interlocked.Exchange(ref _current, new MemoryStream());
                    if (first is { } f)
                    {
                        await f.DisposeAsync().ConfigureAwait(false);
                    }

                    var second = Interlocked.Exchange(ref _current, new MemoryStream());
                    if (second is { } s)
                    {
                        await s.DisposeAsync().ConfigureAwait(false);
                    }
                }

                public async ValueTask DisposeAsync()
                {
                    if (Interlocked.Exchange(ref _current, null) is { } current)
                    {
                        await current.DisposeAsync().ConfigureAwait(false);
                    }
                }
            }

            public sealed class LazyInitOwner : IDisposable
            {
                [Owned]
                private MemoryStream? _cached;

                public long GetOrCreateValid()
                {
                    var candidate = new MemoryStream();
                    var existing = Interlocked.CompareExchange(ref _cached, candidate, null);
                    if (existing is not null)
                    {
                        candidate.Dispose();
                        return existing.Length;
                    }

                    return _cached?.Length ?? 0;
                }

                public long GetOrCreatePatternValid()
                {
                    var candidate = new MemoryStream();
                    if (Interlocked.CompareExchange(ref _cached, candidate, null) is { } existing)
                    {
                        candidate.Dispose();
                        return existing.Length;
                    }

                    return _cached?.Length ?? 0;
                }

                public void ConditionalDrain(MemoryStream expected)
                {
                    var previous = Interlocked.CompareExchange(ref _cached, null, expected);
                    if (ReferenceEquals(previous, expected))
                    {
                        previous.Dispose();
                    }
                }

                public void Dispose() => Interlocked.Exchange(ref _cached, null)?.Dispose();
            }

            public sealed class BorrowFieldHolder
            {
                [Borrow]
                private MemoryStream? _borrowed;

                public void SwapBorrow([Borrow] MemoryStream next)
                {
                    var old = Interlocked.Exchange(ref _borrowed, next);
                    _ = old?.Length;
                }
            }

            public sealed class InferredLeakyHolder
            {
                private MemoryStream? _inferred;

                public void Rotate()
                {
                    var next = new MemoryStream();
                    Interlocked.Exchange(ref _inferred, next)?.Dispose();
                }
            }

            public sealed class CasViolations : IDisposable
            {
                [Owned]
                private MemoryStream? _cached;

                public void LazyInitLeakOnFail()
                {
                    var candidate = new MemoryStream();
                    if (Interlocked.CompareExchange(ref _cached, candidate, null) is not null)
                    {
                        _ = candidate.Length;
                    }
                }

                public void BadDisposeExisting()
                {
                    var candidate = new MemoryStream();
                    var existing = Interlocked.CompareExchange(ref _cached, candidate, null);
                    if (existing is not null)
                    {
                        candidate.Dispose();
                        existing.Dispose();
                    }
                }

                public void Dispose() => Interlocked.Exchange(ref _cached, null)?.Dispose();
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL012")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL004")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL008")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL001")).IsEqualTo(0);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL003")).IsEqualTo(0);
    }

    /// <summary>
    /// Verifies return-expression uses (<c>TAL002</c>/<c>TAL003</c>), empty <c>if</c> branches,
    /// <c>finally</c> conditional exception paths, <c>Volatile.Read</c>/<c>Write</c>,
    /// local/<c>ref</c> <c>Interlocked.Exchange</c>, <c>[Borrow]</c> field hosts,
    /// <c>IServiceProvider</c> borrows, and multi-branch <c>await using</c>.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_cover_follow_up_bug_fixes()
    {
        const string source = """
            using System;
            using System.IO;
            using System.Threading;
            using System.Threading.Tasks;
            using TedToolkit.Annotations.Lifetime;

            namespace Microsoft.Extensions.DependencyInjection
            {
                public interface IServiceScope : IDisposable
                {
                    IServiceProvider ServiceProvider { get; }
                }

                public static class ServiceProviderServiceExtensions
                {
                    public static T GetRequiredService<T>(this IServiceProvider provider) where T : notnull
                        => throw new NotSupportedException();
                }
            }

            public sealed class Sink
            {
                public void Take([Owned] MemoryStream stream) => stream.Dispose();
            }

            public sealed class BorrowHost : IDisposable
            {
                [Borrow]
                public MemoryStream? BorrowedField;

                public void Dispose() { }
            }

            public sealed class VolatileHolder : IDisposable
            {
                [Owned]
                private MemoryStream? _current;

                public void Rotate()
                {
                    var candidate = new MemoryStream();
                    Volatile.Read(ref _current)?.Dispose();
                    Volatile.Write(ref _current, candidate);
                }

                public void OverwriteWithoutDispose()
                {
                    Volatile.Write(ref _current, new MemoryStream());
                }

                public long PeekLength()
                {
                    var current = Volatile.Read(ref _current);
                    return current?.Length ?? 0;
                }

                public void Dispose() => Volatile.Read(ref _current)?.Dispose();
            }

            public sealed class EmptyIfMemberOwner : IDisposable
            {
                [Owned]
                private MemoryStream? _s = new();

                public void Dispose()
                {
                    if (_s is null)
                    {
                    }
                }
            }

            public sealed class StaticBorrowInterlockedHolder
            {
                [Borrow]
                private static MemoryStream? _shared;

                [return: Borrow]
                public MemoryStream? SwapStatic([Borrow] MemoryStream? next)
                {
                    var prev = Interlocked.Exchange(ref _shared, next);
                    _ = Task.Run(() => _ = prev?.Length);
                    return prev;
                }
            }

            public sealed class CasEmptyIfLeak : IDisposable
            {
                [Owned]
                private MemoryStream? _cached;

                public void EmptyIfBodyLeak()
                {
                    var candidate = new MemoryStream();
                    if (Interlocked.CompareExchange(ref _cached, candidate, null) is not null)
                    {
                    }
                }

                public void Dispose() => Interlocked.Exchange(ref _cached, null)?.Dispose();
            }

            public sealed class C
            {
                public long ReturnUseAfterDispose()
                {
                    var ms = new MemoryStream();
                    ms.Dispose();
                    return ms.Length;
                }

                public long ReturnUseAfterMove(Sink sink)
                {
                    var ms = new MemoryStream();
                    sink.Take(ms);
                    return ms.Length;
                }

                public void EmptyIfNullLeak()
                {
                    var ms = new MemoryStream();
                    if (ms is null)
                    {
                    }
                }

                public void FinallyConditionalOnThrow(bool bad, bool flag)
                {
                    var ok = new MemoryStream();
                    try
                    {
                        if (bad)
                        {
                            throw new InvalidOperationException();
                        }
                    }
                    finally
                    {
                        if (ok is not null)
                        {
                            ok.Dispose();
                        }
                    }

                    var okNullCond = new MemoryStream();
                    try
                    {
                        if (bad)
                        {
                            throw new InvalidOperationException();
                        }
                    }
                    finally
                    {
                        okNullCond?.Dispose();
                    }

                    var leaky = new MemoryStream();
                    try
                    {
                        if (bad)
                        {
                            throw new InvalidOperationException();
                        }
                    }
                    finally
                    {
                        if (flag)
                        {
                            leaky.Dispose();
                        }
                    }
                }

                public void InterlockedLocalAndRef([Owned] ref MemoryStream ownedRef)
                {
                    var local = new MemoryStream();
                    var next = new MemoryStream();
                    var prev = Interlocked.Exchange(ref local, next);
                    prev.Dispose();
                    Interlocked.Exchange(ref local, null)?.Dispose();

                    var replacement = new MemoryStream();
                    var oldRef = Interlocked.Exchange(ref ownedRef, replacement);
                    oldRef.Dispose();

                    using var lockedNext = new MemoryStream();
                    Interlocked.Exchange(ref local, lockedNext)?.Dispose();
                }

                public void InterlockedExternalBorrowFieldHostViolation()
                {
                    using var directDisposeHost = new BorrowHost();
                    Volatile.Read(ref directDisposeHost.BorrowedField)?.Dispose();

                    var holder = new BorrowHost();
                    var borrowed = Interlocked.Exchange(ref holder.BorrowedField, null);
                    holder.Dispose();
                    _ = borrowed?.Length;
                }

                public void ServiceProviderResolution(
                    IServiceProvider provider,
                    [Owned] Microsoft.Extensions.DependencyInjection.IServiceScope scope)
                {
                    var ok = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
                        .GetRequiredService<MemoryStream>(provider);
                    _ = ok.Length;

                    var badDispose = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
                        .GetRequiredService<MemoryStream>(provider);
                    badDispose.Dispose();

                    MemoryStream escaped;
                    using (scope)
                    {
                        escaped = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
                            .GetRequiredService<MemoryStream>(scope.ServiceProvider);
                    }

                    _ = escaped.Length;
                }

                public async Task MultiBranchAwaitUsingAsync(bool flag)
                {
                    var a = new MemoryStream();
                    var b = new MemoryStream();
                    await using ((flag ? a : b).ConfigureAwait(false))
                    {
                    }
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL002")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL003")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL004")).IsEqualTo(3);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL006")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL008")).IsEqualTo(2);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL009")).IsEqualTo(2);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL010")).IsEqualTo(0);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL011")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL013")).IsEqualTo(1);
    }

    /// <summary>
    /// Verifies lock-free CAS rotation loops, standalone pattern-matched nullable factories,
    /// <c>is var</c> non-null-check behavior, inferred <c>Volatile.Write</c> fields, and ternary <c>Volatile.Read</c>.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_cover_cas_loop_pattern_factories_and_inferred_volatile_fields()
    {
        const string source = """
            using System;
            using System.IO;
            using System.Threading;
            using TedToolkit.Annotations.Lifetime;

            public sealed class CasLoopOwner : IDisposable
            {
                [Owned]
                private MemoryStream? _current;

                public void RotateLoop()
                {
                    var candidate = new MemoryStream();
                    while (true)
                    {
                        var cur = Volatile.Read(ref _current);
                        var prev = Interlocked.CompareExchange(ref _current, candidate, cur);
                        if (ReferenceEquals(prev, cur))
                        {
                            prev?.Dispose();
                            break;
                        }
                    }
                }

                public void Dispose() => Interlocked.Exchange(ref _current, null)?.Dispose();
            }

            public sealed class VolatileInferredNoDispose
            {
                private MemoryStream? _inferred;

                public VolatileInferredNoDispose() => Volatile.Write(ref _inferred, new MemoryStream());
            }

            public sealed class TernaryVolatileReadOwner : IDisposable
            {
                [Owned]
                private MemoryStream? _a = new();

                [Owned]
                private MemoryStream? _b = new();

                public long ReadEither(bool flag)
                {
                    var chosen = flag ? Volatile.Read(ref _a) : Volatile.Read(ref _b);
                    return chosen?.Length ?? 0;
                }

                public void Dispose()
                {
                    _a?.Dispose();
                    _b?.Dispose();
                }
            }

            public sealed class PatternFactoryC
            {
                private static MemoryStream? TryMake(bool create) => create ? new MemoryStream() : null;

                public void PatternValid(bool create)
                {
                    if (TryMake(create) is { } s)
                    {
                        s.Dispose();
                    }
                }

                public void IsVarDoesNotRelease(bool create)
                {
                    if (TryMake(create) is var x)
                    {
                        _ = x;
                    }
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL012")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL004")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL003")).IsEqualTo(0);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL006")).IsEqualTo(0);
    }
}