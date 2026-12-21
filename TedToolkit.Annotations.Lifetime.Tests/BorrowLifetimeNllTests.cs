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

                [return: Borrow(Lifetime.Static)]
                public static MemoryStream GetShared() => _shared;
            }

            public sealed class C
            {
                public MemoryStream ReturnStatic() => Provider.GetShared();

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
                [return: Borrow(nameof(stream))]
                public static View FromStream(Stream stream) => new();

                [return: Borrow(nameof(view))]
                public static View Derive(View view) => view;

                [return: Borrow(nameof(buffer))]
                public static View Slice(Buffer buffer) => new();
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

            public sealed class DisposableReader : IDisposable
            {
                [Borrow(nameof(stream))]
                public DisposableReader(Stream stream) { }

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
                [return: Borrow(nameof(a), nameof(b))]
                public static MemoryStream Pick(MemoryStream a, MemoryStream b) => a;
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
}