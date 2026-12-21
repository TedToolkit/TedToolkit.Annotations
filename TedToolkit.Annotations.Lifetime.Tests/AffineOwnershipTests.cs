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

    /// <summary>
    /// Verifies <c>[Owned] ref</c> callee contract enforcement and <c>using (s)</c> reassignment leak detection.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_enforce_owned_ref_callee_contract_and_using_reassignment_leak()
    {
        const string source = """
            using System;
            using System.IO;
            using System.Threading.Tasks;
            using TedToolkit.Annotations.Lifetime;

            public sealed class C
            {
                public void MaybeSwap([Owned] ref MemoryStream s, bool replace)
                {
                    if (!replace)
                    {
                        return;
                    }

                    s.Dispose();
                    s = new MemoryStream();
                }

                public void BadSwapOverwrite([Owned] ref MemoryStream s)
                {
                    s = new MemoryStream();
                }

                public void BadSwapOverwriteThenDispose([Owned] ref MemoryStream s)
                {
                    s = new MemoryStream();
                    s.Dispose();
                }

                public void BadSwapDisposeWithoutReassign([Owned] ref MemoryStream s)
                {
                    s.Dispose();
                }

                public void UsingStatementReassignmentLeak()
                {
                    var s = new MemoryStream();
                    using (s)
                    {
                        s = new MemoryStream();
                    }
                }

                public void ReuseVariableAfterUsingStatement()
                {
                    var s = new MemoryStream();
                    using (s)
                    {
                    }

                    s = new MemoryStream();
                    s.Dispose();
                }

                public async Task AwaitUsingStatementPostScopeUse()
                {
                    var s = new MemoryStream();
                    await using (s)
                    {
                    }

                    s.WriteByte(1);
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count).IsEqualTo(6);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL006")).IsEqualTo(2);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL005")).IsEqualTo(2);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL004")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL002")).IsEqualTo(1);
    }

    /// <summary>
    /// Verifies <c>throw</c>-path resource leak detection while allowing <c>using</c>, <c>try/finally</c>, and <c>try/catch</c>.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_detect_throw_path_leaks_while_allowing_using_try_finally_and_catch()
    {
        const string source = """
            using System;
            using System.IO;

            public sealed class C
            {
                public void ThrowLeak(bool bad)
                {
                    var ms = new MemoryStream();
                    if (bad)
                    {
                        throw new InvalidOperationException();
                    }

                    ms.Dispose();
                }

                public void ThrowSafeUsing(bool bad)
                {
                    using var ms = new MemoryStream();
                    if (bad)
                    {
                        throw new InvalidOperationException();
                    }
                }

                public void ThrowSafeTryFinally(bool bad)
                {
                    var ms = new MemoryStream();
                    try
                    {
                        if (bad)
                        {
                            throw new InvalidOperationException();
                        }
                    }
                    finally
                    {
                        ms.Dispose();
                    }
                }

                public void ThrowBeforeCreate(bool bad)
                {
                    if (bad)
                    {
                        throw new InvalidOperationException();
                    }

                    var ms = new MemoryStream();
                    ms.Dispose();
                }

                public void ThrowSafeTryCatch(bool bad)
                {
                    var ms = new MemoryStream();
                    try
                    {
                        if (bad)
                        {
                            throw new InvalidOperationException();
                        }

                        ms.Dispose();
                    }
                    catch
                    {
                        ms.Dispose();
                        throw;
                    }
                }

                public void ThrowWithOuterDisposedBeforeThrowInsideUsing(bool bad)
                {
                    var outer = new MemoryStream();
                    using (var inner = new MemoryStream())
                    {
                        if (bad)
                        {
                            outer.Dispose();
                            throw new InvalidOperationException();
                        }
                    }

                    outer.Dispose();
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL004")).IsEqualTo(1);
    }

    /// <summary>
    /// Verifies tuple returns and deconstruction assignments track owned and borrowed resources.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_track_tuple_returns_and_deconstruction_assignments()
    {
        const string source = """
            using System;
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public sealed class View { }

            public sealed class Host : IDisposable
            {
                [return: Borrow] public View GetView() => new();
                public void Dispose() { }
            }

            public sealed class C
            {
                public (MemoryStream Stream, int Count) ReturnTupleValid()
                {
                    var ms = new MemoryStream();
                    return (ms, 42);
                }

                public (MemoryStream Stream, int Count) ReturnTupleUsing()
                {
                    using var ms = new MemoryStream();
                    return (ms, 42);
                }

                public (View View, int Count) ReturnTupleLocalBorrow()
                {
                    using var h = new Host();
                    return (h.GetView(), 42);
                }

                public void DeconstructionLeakAndDiscard()
                {
                    var (a, b) = (new MemoryStream(), new MemoryStream());
                    a.Dispose();
                    var (c, _) = (new MemoryStream(), new MemoryStream());
                    c.Dispose();
                }

                public void DeconstructionValidAndOverwrite()
                {
                    var (a, b) = (new MemoryStream(), new MemoryStream());
                    (a, b) = (new MemoryStream(), new MemoryStream());
                    a.Dispose();
                    b.Dispose();
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count).IsEqualTo(6);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL004")).IsEqualTo(2);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL005")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL006")).IsEqualTo(2);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL009")).IsEqualTo(1);
    }

    /// <summary>
    /// Verifies null-conditional disposal (<c>ms?.Dispose()</c>), null-check branches,
    /// null-coalescing assignment (<c>??=</c>), and local-function double release.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_handle_null_conditional_dispose_coalesce_assignment_and_local_function_double_release()
    {
        const string source = """
            using System;
            using System.IO;

            public sealed class C
            {
                public void ConditionalAccessDisposeValid()
                {
                    MemoryStream? ms = new MemoryStream();
                    ms?.Dispose();
                }

                public void ConditionalAccessDoubleDispose()
                {
                    MemoryStream? ms = new MemoryStream();
                    ms?.Dispose();
                    ms?.Dispose();
                }

                public void ConditionalAccessDisposeNullThenAgain()
                {
                    MemoryStream? ms = new MemoryStream();
                    ms?.Dispose();
                    ms = null;
                    ms?.Dispose();
                }

                public void IfNotNullDisposeValid()
                {
                    MemoryStream? ms = new MemoryStream();
                    if (ms is not null)
                    {
                        ms.Dispose();
                    }
                }

                public void IfNotNullEqualsDisposeValid()
                {
                    MemoryStream? ms = new MemoryStream();
                    if (ms != null)
                    {
                        ms.Dispose();
                    }
                }

                public void NullableConditionalInitAndDisposeValid(bool cond)
                {
                    MemoryStream? ms = null;
                    if (cond)
                    {
                        ms = new MemoryStream();
                    }

                    ms?.Dispose();
                }

                public void CoalesceAssignLeak()
                {
                    MemoryStream? ms = null;
                    ms ??= new MemoryStream();
                }

                public void CoalesceAssignValid()
                {
                    MemoryStream? ms = null;
                    ms ??= new MemoryStream();
                    ms.Dispose();
                }

                public void LocalFuncDoubleRelease()
                {
                    var ms = new MemoryStream();
                    void Clean() => ms.Dispose();
                    Clean();
                    Clean();
                }

                public void ConditionalAccessDisposeBorrowed(MemoryStream? borrowed)
                {
                    borrowed?.Dispose();
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count).IsEqualTo(4);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL001")).IsEqualTo(2);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL004")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL008")).IsEqualTo(1);
    }

    /// <summary>
    /// Verifies multi-branch assignments (<c>if/else</c>, <c>switch</c>) and mixed coalesce
    /// (<c>borrowed ?? new()</c>) track all possible resource bindings accurately.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_handle_branch_assigned_resources_and_mixed_coalesce_borrow_owned()
    {
        const string source = """
            using System.IO;

            public sealed class C
            {
                public void BranchAssignThenDispose(bool cond)
                {
                    MemoryStream ms;
                    if (cond)
                    {
                        ms = new MemoryStream();
                    }
                    else
                    {
                        ms = new MemoryStream();
                    }

                    ms.Dispose();
                }

                public void BranchAssignDoubleDispose(bool cond)
                {
                    MemoryStream ms;
                    if (cond)
                    {
                        ms = new MemoryStream();
                    }
                    else
                    {
                        ms = new MemoryStream();
                    }

                    ms.Dispose();
                    ms.Dispose();
                }

                public MemoryStream BranchAssignThenReturn(bool cond)
                {
                    MemoryStream ms;
                    if (cond)
                    {
                        ms = new MemoryStream();
                    }
                    else
                    {
                        ms = new MemoryStream();
                    }

                    return ms;
                }

                public void SwitchAssignThenDispose(int k)
                {
                    MemoryStream ms;
                    switch (k)
                    {
                        case 0:
                            ms = new MemoryStream();
                            break;
                        default:
                            ms = new MemoryStream();
                            break;
                    }

                    ms.Dispose();
                }

                public void CoalesceBorrowedAndOwnedDispose(MemoryStream? existing)
                {
                    var ms = existing ?? new MemoryStream();
                    ms.Dispose();
                }

                public void CoalesceBorrowedAndOwnedLeak(MemoryStream? existing)
                {
                    var ms = existing ?? new MemoryStream();
                    _ = ms.Length;
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count).IsEqualTo(3);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL001")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL004")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL008")).IsEqualTo(1);
    }

    /// <summary>
    /// Verifies pattern-matching alias tracking and branch-scoped <c>using (var)</c> statements.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_handle_pattern_matching_aliases_and_branch_scoped_using_statements()
    {
        const string source = """
            using System;
            using System.IO;

            public sealed class C
            {
                public void ValidEmptyPattern(bool cond)
                {
                    MemoryStream? ms = cond ? new MemoryStream() : null;
                    if (ms is { } s)
                    {
                        s.Dispose();
                    }
                }

                public void ValidTypePattern(bool cond)
                {
                    MemoryStream? ms = cond ? new MemoryStream() : null;
                    if (ms is MemoryStream s)
                    {
                        s.Dispose();
                    }
                }

                public void ValidBranchUsingAndElseDispose(bool flag)
                {
                    var ms = new MemoryStream();
                    if (flag)
                    {
                        using (ms)
                        {
                            ms.WriteByte(1);
                        }
                    }
                    else
                    {
                        ms.Dispose();
                    }
                }

                public void LeakConditionalUsingOnly(bool flag)
                {
                    var ms = new MemoryStream();
                    if (flag)
                    {
                        using (ms)
                        {
                            ms.WriteByte(1);
                        }
                    }
                }

                public void LeakDowncastPattern(bool cond)
                {
                    Stream? s = cond ? new MemoryStream() : null;
                    if (s is MemoryStream ms)
                    {
                        ms.Dispose();
                    }
                }

                public void LeakPatternNotDisposed(bool cond)
                {
                    MemoryStream? ms = cond ? new MemoryStream() : null;
                    if (ms is { } s)
                    {
                        s.WriteByte(1);
                    }
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count).IsEqualTo(3);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL004")).IsEqualTo(3);
    }

    /// <summary>
    /// Verifies parenthesized <c>using ((ms))</c> statements mark the captured resource as using-managed.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_enforce_parenthesized_using_statement_expression()
    {
        const string source = """
            using System;
            using System.IO;

            public sealed class C
            {
                public MemoryStream ReturnParenthesizedUsing()
                {
                    var ms = new MemoryStream();
                    using ((ms))
                    {
                        return ms;
                    }
                }

                public void ValidParenthesizedUsing()
                {
                    var ms = new MemoryStream();
                    using ((ms))
                    {
                        ms.WriteByte(1);
                    }
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count).IsEqualTo(1);
        await Assert.That(diagnostics[0].Id).IsEqualTo("TAL005");
    }
}