// -----------------------------------------------------------------------
// <copyright file="BorrowLifetimeNllTests.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using System.IO;

namespace TedToolkit.Annotations.Lifetime.Tests;

/// <summary>
/// Gets or performs BorrowLifetimeNllTests.
/// </summary>
internal sealed class BorrowLifetimeNllTests
{
    /// <summary>
    /// Gets or performs Should_allow_multiple_simultaneous_borrows_and_nll_dispose_after_last_use.
    /// </summary>
    /// <returns>The result.</returns>
    [Test]
    public async Task Should_allow_multiple_simultaneous_borrows_and_nll_dispose_after_last_use()
    {
        const string source = """
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public sealed class Guard : System.IDisposable
            {
                [Owned] private readonly MemoryStream _s = new();
                [Borrow] public MemoryStream Value => _s;
                public void Dispose() => _s.Dispose();
            }

            public sealed class C
            {
                public void M()
                {
                    var guard = new Guard();
                    var b1 = guard.Value;
                    var b2 = guard.Value;
                    b1.WriteByte(1);
                    b2.WriteByte(2);
                    guard.Dispose();
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics).IsEmpty();
    }

    /// <summary>
    /// Gets or performs Should_report_TAL009_when_host_disposed_while_borrow_is_still_live.
    /// </summary>
    /// <returns>The result.</returns>
    [Test]
    public async Task Should_report_TAL009_when_host_disposed_while_borrow_is_still_live()
    {
        const string source = """
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public sealed class Guard : System.IDisposable
            {
                [Owned] private readonly MemoryStream _s = new();
                [Borrow] public MemoryStream Value => _s;
                public void Dispose() => _s.Dispose();
            }

            public sealed class C
            {
                public void M()
                {
                    var guard = new Guard();
                    var stream = guard.Value;
                    guard.Dispose();
                    stream.WriteByte(1);
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        var violation = diagnostics.Single(d => d.Id == "TAL009");
        await Assert.That(violation.AdditionalLocations.Count).IsEqualTo(2);
    }

    /// <summary>
    /// Gets or performs Should_report_TAL009_when_borrow_outlives_using_block_or_escapes_return.
    /// </summary>
    /// <returns>The result.</returns>
    [Test]
    public async Task Should_report_TAL009_when_borrow_outlives_using_block_or_escapes_return()
    {
        const string source = """
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public sealed class View { public void Touch() { } }

            public sealed class Host : System.IDisposable
            {
                [return: Borrow] public View GetView() => new();
                public void Dispose() { }
            }

            public sealed class C
            {
                public void EscapeUsing()
                {
                    View v;
                    using (var h = new Host())
                    {
                        v = h.GetView();
                    }
                    v.Touch();
                }

                public View EscapeReturn()
                {
                    using var h = new Host();
                    return h.GetView();
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        var tal009 = diagnostics.Where(d => d.Id == "TAL009").ToList();
        await Assert.That(tal009.Count).IsEqualTo(2);
    }

    /// <summary>
    /// Gets or performs Should_allow_static_borrow_to_outlive_scope_and_forbid_disposing_borrow.
    /// </summary>
    /// <returns>The result.</returns>
    [Test]
    public async Task Should_allow_static_borrow_to_outlive_scope_and_forbid_disposing_borrow()
    {
        const string source = """
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public sealed class Provider
            {
                private static readonly MemoryStream _shared = new();

                [return: Borrow]
                public static MemoryStream GetShared() => _shared;

                [return: Borrow(Static = true)]
                public static MemoryStream GetCached(string key) => _shared;
            }

            public sealed class C
            {
                public MemoryStream ReturnStatic() => Provider.GetShared();

                public MemoryStream ReturnCached() => Provider.GetCached("k");

                public void BadDispose()
                {
                    var s = Provider.GetShared();
                    s.Dispose();
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count).IsEqualTo(1);
        await Assert.That(diagnostics[0].Id).IsEqualTo("TAL008");
    }

    /// <summary>
    /// Verifies transitive borrows propagate host lifetime constraints under NLL.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_enforce_transitive_borrows_and_allow_non_disposable_local_host()
    {
        const string source = """
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public sealed class View { public void Touch() { } }
            public sealed class Buffer { }

            public static class Views
            {
                [return: Borrow]
                public static View FromStream([Borrow] Stream stream) => new();

                [return: Borrow]
                public static View Derive([Borrow] View view) => view;

                [return: Borrow]
                public static View Slice([Borrow] Buffer buffer) => new();
            }

            public sealed class C
            {
                public void TransitiveViolation()
                {
                    var ms = new MemoryStream();
                    var v1 = Views.FromStream(ms);
                    var v2 = Views.Derive(v1);
                    ms.Dispose();
                    v2.Touch();
                }

                public void TransitiveValidNll()
                {
                    var ms = new MemoryStream();
                    var v1 = Views.FromStream(ms);
                    var v2 = Views.Derive(v1);
                    v2.Touch();
                    ms.Dispose();
                }

                public void NonDisposableLocalHost()
                {
                    var buf = new Buffer();
                    var view = Views.Slice(buf);
                    view.Touch();
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count).IsEqualTo(1);
        await Assert.That(diagnostics[0].Id).IsEqualTo("TAL009");
    }

    /// <summary>
    /// Verifies disposable constructor borrow wrappers, direct property returns, and multi-source borrows.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_support_disposable_borrow_constructor_direct_property_return_and_multi_source()
    {
        const string source = """
            using System;
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public sealed class DisposableReader([Borrow] Stream stream) : IDisposable
            {
                public void Read() { }
                public void Dispose() { }
            }

            public sealed class Holder : IDisposable
            {
                [Owned] private readonly MemoryStream _s = new();
                [Borrow] public MemoryStream Value => _s;
                public void Dispose() => _s.Dispose();
            }

            public static class Picker
            {
                [return: Borrow]
                public static MemoryStream Pick([Borrow] MemoryStream a, [Borrow] MemoryStream b) => a;
            }

            public sealed class C
            {
                public void ValidWrapper()
                {
                    using var ms = new MemoryStream();
                    using var reader = new DisposableReader(ms);
                    reader.Read();
                }

                public void HostDisposedWhileWrapperLive()
                {
                    var ms = new MemoryStream();
                    using var reader = new DisposableReader(ms);
                    ms.Dispose();
                    reader.Read();
                }

                public MemoryStream DirectPropertyEscape()
                {
                    using var h = new Holder();
                    return h.Value;
                }

                public void MultiSourceViolation()
                {
                    using var a = new MemoryStream();
                    var b = new MemoryStream();
                    var picked = Picker.Pick(a, b);
                    b.Dispose();
                    _ = picked.Length;
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        var tal009 = diagnostics.Where(d => d.Id == "TAL009").ToList();
        await Assert.That(tal009.Count).IsEqualTo(3);
    }

    /// <summary>
    /// Verifies moving or overwriting a host while a borrow is still live reports <c>TAL009</c>.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_report_TAL009_when_host_is_moved_or_overwritten_while_borrow_is_live()
    {
        const string source = """
            using System;
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public sealed class Holder : IDisposable
            {
                [Owned] private readonly MemoryStream _s = new();
                [Borrow] public MemoryStream Value => _s;
                public void Dispose() => _s.Dispose();
            }

            public sealed class Sink
            {
                public void Take([Owned] Holder h) => h.Dispose();
            }

            public sealed class C
            {
                public void MoveWhileBorrowed(Sink sink)
                {
                    var h = new Holder();
                    var v = h.Value;
                    sink.Take(h);
                    v.WriteByte(1);
                }

                public void OverwriteWhileBorrowed()
                {
                    var h = new Holder();
                    var v = h.Value;
                    h = new Holder();
                    v.WriteByte(1);
                    h.Dispose();
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        var tal009 = diagnostics.Where(d => d.Id == "TAL009").ToList();
        await Assert.That(tal009.Count).IsEqualTo(2);
        await Assert.That(diagnostics.Any(d => d.Id == "TAL006")).IsTrue();
    }

    /// <summary>
    /// Verifies owned wrapper factories, <c>IncludeThis = true</c>, and <c>[Borrow] out</c> parameter binding.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_support_owned_wrapper_factory_include_this_and_out_borrows()
    {
        const string source = """
            using System;
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public sealed class DisposableReader([Borrow] Stream stream) : IDisposable
            {
                public void Read() { }
                public void Dispose() { }
            }

            public sealed class PairHost : IDisposable
            {
                [Owned] private readonly MemoryStream _first = new();

                [return: Borrow(IncludeThis = true)]
                public MemoryStream BorrowWith([Borrow] MemoryStream other) => _first;

                public bool TryPeek([Borrow] out MemoryStream value)
                {
                    value = _first;
                    return true;
                }

                public void Dispose() => _first.Dispose();
            }

            public static class Factory
            {
                public static DisposableReader CreateReader([Borrow] Stream stream) => new(stream);

                public static bool TryPick([Borrow] MemoryStream a, [Borrow] out MemoryStream picked)
                {
                    picked = a;
                    return true;
                }
            }

            public sealed class C
            {
                public void WrapperFactoryLeakAndHostDispose()
                {
                    var ms = new MemoryStream();
                    var reader = Factory.CreateReader(ms);
                    ms.Dispose();
                    reader.Read();
                }

                public void IncludeThisDisposeSelf()
                {
                    var h = new PairHost();
                    using var other = new MemoryStream();
                    var b = h.BorrowWith(other);
                    h.Dispose();
                    _ = b.Length;
                }

                public void IncludeThisDisposeParam()
                {
                    using var h = new PairHost();
                    var other = new MemoryStream();
                    var b = h.BorrowWith(other);
                    other.Dispose();
                    _ = b.Length;
                }

                public void OutBorrowFromThisAndParam()
                {
                    var h = new PairHost();
                    _ = h.TryPeek(out var fromThis);
                    h.Dispose();
                    _ = fromThis.Length;

                    var ms = new MemoryStream();
                    _ = Factory.TryPick(ms, out var fromParam);
                    ms.Dispose();
                    _ = fromParam.Length;
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL004")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL009")).IsEqualTo(5);
    }
}