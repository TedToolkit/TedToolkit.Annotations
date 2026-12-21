// -----------------------------------------------------------------------
// <copyright file="AffineOwnershipTests.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

namespace TedToolkit.Annotations.Lifetime.Tests;

/// <summary>
/// Gets or performs AffineOwnershipTests.
/// </summary>
internal sealed class AffineOwnershipTests
{
    /// <summary>
    /// Gets or performs Should_detect_double_dispose_and_use_after_dispose.
    /// </summary>
    /// <returns>The result.</returns>
    [Test]
    public async Task Should_detect_double_dispose_and_use_after_dispose()
    {
        const string source = """
            using System.IO;

            public sealed class C
            {
                public void M()
                {
                    var ms = new MemoryStream();
                    ms.Dispose();
                    ms.WriteByte(1);
                    ms.Dispose();
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Any(d => d.Id == "TAL002")).IsTrue();
        await Assert.That(diagnostics.Any(d => d.Id == "TAL001")).IsTrue();
    }

    /// <summary>
    /// Gets or performs Should_enforce_affine_move_and_forbid_use_or_double_move.
    /// </summary>
    /// <returns>The result.</returns>
    [Test]
    public async Task Should_enforce_affine_move_and_forbid_use_or_double_move()
    {
        const string source = """
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public sealed class Sink
            {
                public void Take([Owned] Stream s) => s.Dispose();
            }

            public sealed class C
            {
                public void M(Sink sink)
                {
                    var ms = new MemoryStream();
                    sink.Take(ms);
                    ms.WriteByte(1);
                    sink.Take(ms);
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        var tal003 = diagnostics.Where(d => d.Id == "TAL003").ToList();
        await Assert.That(tal003.Count).IsEqualTo(2);
    }

    /// <summary>
    /// Gets or performs Should_forbid_moving_or_returning_using_managed_resource.
    /// </summary>
    /// <returns>The result.</returns>
    [Test]
    public async Task Should_forbid_moving_or_returning_using_managed_resource()
    {
        const string source = """
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public sealed class Sink
            {
                public void Take([Owned] Stream s) => s.Dispose();
            }

            public sealed class C
            {
                public void M(Sink sink)
                {
                    using var ms = new MemoryStream();
                    sink.Take(ms);
                }

                public Stream ReturnUsing()
                {
                    using var ms = new MemoryStream();
                    return ms;
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Any(d => d.Id == "TAL011")).IsTrue();
        await Assert.That(diagnostics.Any(d => d.Id == "TAL005")).IsTrue();
    }

    /// <summary>
    /// Gets or performs Should_support_ref_swap_and_release_ref_without_leaks.
    /// </summary>
    /// <returns>The result.</returns>
    [Test]
    public async Task Should_support_ref_swap_and_release_ref_without_leaks()
    {
        const string source = """
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public sealed class Ops
            {
                public void Swap([Owned] ref MemoryStream s)
                {
                    s.Dispose();
                    s = new MemoryStream();
                }

                public void DisposeAndClear([Release] ref MemoryStream? s)
                {
                    s?.Dispose();
                    s = null;
                }
            }

            public sealed class C
            {
                public void Valid(Ops ops)
                {
                    var s = new MemoryStream();
                    ops.Swap(ref s);
                    ops.DisposeAndClear(ref s);
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics).IsEmpty();
    }

    /// <summary>
    /// Gets or performs Should_support_conditional_try_out_and_leave_open.
    /// </summary>
    /// <returns>The result.</returns>
    [Test]
    public async Task Should_support_conditional_try_out_and_leave_open()
    {
        const string source = """
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public sealed class Factory
            {
                public bool TryCreate([Owned(true)] out MemoryStream? stream)
                {
                    stream = new MemoryStream();
                    return true;
                }
            }

            public sealed class Wrapper : System.IDisposable
            {
                public Wrapper([Owned(nameof(leaveOpen), false)] Stream stream, bool leaveOpen = false) { }
                public void Dispose() { }
            }

            public sealed class C
            {
                public void TryPattern(Factory f)
                {
                    if (!f.TryCreate(out var s))
                    {
                        return;
                    }

                    s!.Dispose();
                }

                public void LeaveOpenTrue()
                {
                    var ms = new MemoryStream();
                    using (var w = new Wrapper(ms, leaveOpen: true))
                    {
                    }
                    ms.Dispose();
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics).IsEmpty();
    }

    /// <summary>
    /// Gets or performs Should_track_non_disposable_rent_and_release_without_false_positive_in_return.
    /// </summary>
    /// <returns>The result.</returns>
    [Test]
    public async Task Should_track_non_disposable_rent_and_release_without_false_positive_in_return()
    {
        const string source = """
            using TedToolkit.Annotations.Lifetime;

            public sealed class Buf { }

            public sealed class Pool
            {
                [return: Owned(ReleasedBy = nameof(Return))]
                public Buf Rent() => new();

                public void Return([Release] Buf buf) { }
            }

            public sealed class C
            {
                public void Valid(Pool pool)
                {
                    var b = pool.Rent();
                    pool.Return(b);
                }

                public void Leak(Pool pool)
                {
                    var b = pool.Rent();
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count).IsEqualTo(1);
        await Assert.That(diagnostics[0].Id).IsEqualTo("TAL004");
    }

    /// <summary>
    /// Gets or performs Should_report_unobserved_async_dispose.
    /// </summary>
    /// <returns>The result.</returns>
    [Test]
    public async Task Should_report_unobserved_async_dispose()
    {
        const string source = """
            using System.IO;
            using System.Threading.Tasks;

            public sealed class C
            {
                public Task M()
                {
                    var ms = new MemoryStream();
                    ms.DisposeAsync();
                    return Task.CompletedTask;
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Any(d => d.Id == "TAL007")).IsTrue();
    }

    /// <summary>
    /// Verifies local overwrite (<c>TAL006</c>), conditional branch leak, and observed <c>DisposeAsync</c>.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_detect_local_overwrite_branch_leak_and_observed_async_dispose()
    {
        const string source = """
            using System.IO;
            using System.Threading.Tasks;

            public sealed class C
            {
                public void OverwriteLocal()
                {
                    var ms = new MemoryStream();
                    ms = new MemoryStream();
                    ms.Dispose();
                }

                public void BranchLeak(bool flag)
                {
                    var ms = new MemoryStream();
                    if (flag)
                    {
                        ms.Dispose();
                    }
                }

                public async Task ObservedAsync()
                {
                    var ms = new MemoryStream();
                    await ms.DisposeAsync().ConfigureAwait(false);
                }

                public ValueTask ReturnedAsync()
                {
                    var ms = new MemoryStream();
                    return ms.DisposeAsync();
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Any(d => d.Id == "TAL006")).IsTrue();
        await Assert.That(diagnostics.Any(d => d.Id == "TAL004")).IsTrue();
        await Assert.That(diagnostics.Any(d => d.Id == "TAL007")).IsFalse();
    }

    /// <summary>
    /// Verifies lambda CFG analysis, local-function <c>using</c>, stored unobserved <c>DisposeAsync()</c>,
    /// discarded creations, multi-branch conditional captures, and aliasing dead resources.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_detect_lambda_discards_local_using_stored_async_conditional_and_dead_alias()
    {
        const string source = """
            using System;
            using System.Buffers;
            using System.IO;
            using System.Threading.Tasks;
            using TedToolkit.Annotations.Lifetime;

            public sealed class Sink
            {
                public void Take([Owned] MemoryStream s) => s.Dispose();
            }

            public sealed class C
            {
                public void LambdaViolations()
                {
                    Action leak = () => { var s = new MemoryStream(); };
                    Action dbl = () =>
                    {
                        var s = new MemoryStream();
                        s.Dispose();
                        s.Dispose();
                    };
                    leak();
                    dbl();
                }

                public void LocalFunctionUsing(Sink sink)
                {
                    MemoryStream Bad()
                    {
                        using var s = new MemoryStream();
                        sink.Take(s);
                        return s;
                    }

                    _ = Bad();
                }

                public async Task StoredAsyncDispose()
                {
                    var unobserved = new MemoryStream();
                    var vt = unobserved.DisposeAsync();

                    var observed = new MemoryStream();
                    var vt2 = observed.DisposeAsync().ConfigureAwait(false);
                    await vt2;
                    _ = vt;
                }

                public void DiscardedCreations()
                {
                    new MemoryStream();
                    _ = new MemoryStream();
                    ArrayPool<byte>.Shared.Rent(16);
                    _ = Task.Run(() => { });
                }

                public MemoryStream ConditionalFlows(bool flag)
                {
                    var condLeak = flag ? new MemoryStream() : new MemoryStream();
                    _ = condLeak.Length;

                    using var a = new MemoryStream();
                    using var b = new MemoryStream();
                    return flag ? a : b;
                }

                public void AliasDead(Sink sink)
                {
                    var s1 = new MemoryStream();
                    s1.Dispose();
                    var alias1 = s1;
                    _ = alias1;

                    var s2 = new MemoryStream();
                    sink.Take(s2);
                    var alias2 = s2;
                    _ = alias2;
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL004")).IsEqualTo(6);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL001")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL011")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL005")).IsEqualTo(3);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL007")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL002")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL003")).IsEqualTo(1);
    }

    /// <summary>
    /// Verifies the full affine state-transition matrix, <c>using (s)</c>, <c>Try*</c> leaks,
    /// <c>StreamReader(stream)</c> short overloads, and no duplicate diagnostics on conditional parameters.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_enforce_affine_matrix_using_statement_try_leak_and_streamreader_overloads()
    {
        const string source = """
            using System;
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public sealed class Factory
            {
                public bool TryCreate([Owned(true)] out MemoryStream? stream)
                {
                    stream = new MemoryStream();
                    return true;
                }
            }

            public sealed class Wrapper : IDisposable
            {
                public Wrapper([Owned(nameof(leaveOpen), false)] Stream stream, bool leaveOpen = false) { }
                public void Dispose() { }
            }

            public sealed class Sink
            {
                public void Take([Owned] MemoryStream s) => s.Dispose();
            }

            public sealed class C
            {
                public void DoubleMove(Sink sink)
                {
                    var s = new MemoryStream();
                    sink.Take(s);
                    sink.Take(s);
                }

                public void DisposeAfterMove(Sink sink)
                {
                    var s = new MemoryStream();
                    sink.Take(s);
                    s.Dispose();
                }

                public void MoveAfterDispose(Sink sink)
                {
                    var s = new MemoryStream();
                    s.Dispose();
                    sink.Take(s);
                }

                public void ConditionalMoveAfterDisposeNoDuplicate()
                {
                    var s = new MemoryStream();
                    s.Dispose();
                    using var w = new Wrapper(s, leaveOpen: false);
                }

                public void UsingStatementMoveAndPostScopeUse(Sink sink)
                {
                    var s1 = new MemoryStream();
                    using (s1)
                    {
                        sink.Take(s1);
                    }

                    var s2 = new MemoryStream();
                    using (s2)
                    {
                    }

                    s2.WriteByte(1);
                }

                public void TryLeakAndFalseBranchClean(Factory f)
                {
                    if (f.TryCreate(out var s1))
                    {
                        _ = s1!.Length;
                    }

                    if (!f.TryCreate(out var s2))
                    {
                        return;
                    }

                    s2!.Dispose();
                }

                public void StreamReaderShortOverload()
                {
                    var msOk = new MemoryStream();
                    using var srOk = new StreamReader(msOk);

                    using var msBad = new MemoryStream();
                    using var srBad = new StreamReader(msBad);
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count).IsEqualTo(8);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL002")).IsEqualTo(3);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL003")).IsEqualTo(2);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL004")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL011")).IsEqualTo(2);
    }
}