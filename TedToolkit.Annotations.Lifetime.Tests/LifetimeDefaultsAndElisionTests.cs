// -----------------------------------------------------------------------
// <copyright file="LifetimeDefaultsAndElisionTests.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

namespace TedToolkit.Annotations.Lifetime.Tests;

/// <summary>
/// Verifies default lifetime contracts, type-level <c>[Borrow]</c>, <c>[Release]</c> resource types, and borrow source elision.
/// </summary>
internal sealed class LifetimeDefaultsAndElisionTests
{
    /// <summary>
    /// Verifies type-level <c>[Borrow]</c> across instance members, static single-input elision,
    /// constructors, <c>TAL009</c>/<c>TAL014</c>, and cross-assembly metadata.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_support_type_level_borrow_and_validation()
    {
        const string libSource = """
            using System;
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            [Borrow]
            public sealed class ReadOnlyView
            {
                public ReadOnlyView(byte[] buffer) { }
                public void Touch() { }
            }

            public sealed class ViewHost : IDisposable
            {
                public ReadOnlyView Current => new([]);
                public ReadOnlyView GetView() => new([]);
                public void Dispose() { }
            }

            public static class Views
            {
                public static ReadOnlyView Slice(byte[] buffer, int start) => new(buffer);
                public static ReadOnlyView Derive(ReadOnlyView view) => view;
            }
            """;

        var libRef = await LifetimeAnalyzerTestHelper.CompileToMetadataReferenceAsync(libSource).ConfigureAwait(false);

        const string callerSource = """
            using System;
            using System.IO;

            public sealed class Caller
            {
                public void Valid()
                {
                    using var host = new ViewHost();
                    var v1 = host.Current;
                    var v2 = host.GetView();
                    v1.Touch();
                    v2.Touch();

                    var buf = new byte[16];
                    var s = Views.Slice(buf, 2);
                    var d = Views.Derive(s);
                    d.Touch();

                    var c = new ReadOnlyView(buf);
                    c.Touch();
                }

                public ReadOnlyView EscapeReturn()
                {
                    using var host = new ViewHost();
                    return host.GetView();
                }

                public void DisposeWhileLive()
                {
                    var host = new ViewHost();
                    var v = host.Current;
                    host.Dispose();
                    v.Touch();
                }
            }
            """;

        var callerDiagnostics = await LifetimeAnalyzerTestHelper
            .AnalyzeAsync(callerSource, additionalReferences: libRef)
            .ConfigureAwait(false);
        await Assert.That(callerDiagnostics.Count).IsEqualTo(2);
        await Assert.That(callerDiagnostics.Count(d => d.Id == "TAL009")).IsEqualTo(2);

        const string invalidSource = """
            using TedToolkit.Annotations.Lifetime;

            [Borrow(IncludeThis = true)]
            public sealed class BadIncludeThis { }

            [Borrow]
            public sealed class View { }

            public static class BadViews
            {
                public static View Ambiguous(byte[] a, byte[] b) => new();
                public static View MissingHost(string key) => new();
            }
            """;

        var invalidDiagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(invalidSource).ConfigureAwait(false);
        await Assert.That(invalidDiagnostics.Count).IsEqualTo(3);
        await Assert.That(invalidDiagnostics.Count(d => d.Id == "TAL014")).IsEqualTo(3);
    }

    /// <summary>
    /// Verifies Rust-style single-input elision on explicit <c>[return: Borrow]</c> and <c>[Borrow] out</c> static methods.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_elide_single_borrow_source_on_static_methods_and_out_params()
    {
        const string source = """
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public sealed class SliceView { public void Touch() { } }

            public static class Ops
            {
                [return: Borrow]
                public static SliceView FromStream(Stream stream, int offset, bool flag, string tag) => new();

                public static bool TrySlice(Stream stream, int offset, [Borrow] out SliceView view)
                {
                    view = new();
                    return true;
                }

                [return: Borrow]
                public static SliceView Ambiguous(Stream a, Stream b) => new();

                [return: Borrow]
                public static SliceView StringOnly(string key) => new();
            }

            public sealed class C
            {
                public void Valid()
                {
                    using var ms = new MemoryStream();
                    var v = Ops.FromStream(ms, 0, true, "ok");
                    v.Touch();

                    _ = Ops.TrySlice(ms, 0, out var v2);
                    v2.Touch();
                }

                public void Violation()
                {
                    var ms = new MemoryStream();
                    var v = Ops.FromStream(ms, 0, true, "bad");
                    ms.Dispose();
                    v.Touch();
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL014")).IsEqualTo(2);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL009")).IsEqualTo(1);
    }

    /// <summary>
    /// Verifies types with an instance <c>[Release]</c> method get full resource defaults without <c>IDisposable</c>.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_treat_release_method_types_as_first_class_resource_types()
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
                private readonly NativeHandle _handle = new();

                public NativeHandle Handle => _handle;

                public static NativeHandle Open() => new();

                [Release]
                public void Shutdown() => _handle.Close();
            }

            public sealed class MissingShutdown
            {
                private readonly NativeHandle _handle = new();
            }

            public sealed class C
            {
                public void Valid()
                {
                    var h = Owner.Open();
                    h.Close();
                }

                public void Leak()
                {
                    var h = Owner.Open();
                }

                public void CloseBorrowedParam(NativeHandle borrowed)
                {
                    borrowed.Close();
                }

                public void CloseBorrowedProperty(Owner owner)
                {
                    owner.Handle.Close();
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL012")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL004")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL008")).IsEqualTo(2);
    }

    /// <summary>
    /// Verifies <c>ReleasedBy</c> automatically treats the target method parameter (or instance method) as a release sink.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_link_released_by_automatically_as_release_sink()
    {
        const string libSource = """
            using TedToolkit.Annotations.Lifetime;

            public sealed class Buf { }

            public sealed class Pool
            {
                [return: Owned(ReleasedBy = nameof(Return))]
                public Buf Rent() => new();

                public void Return(Buf buf) { }
            }

            public sealed class Handle
            {
                public void Close() { }
            }

            public static class HandleFactory
            {
                [return: Owned(ReleasedBy = nameof(Handle.Close))]
                public static Handle Open() => new();
            }
            """;

        var libRef = await LifetimeAnalyzerTestHelper.CompileToMetadataReferenceAsync(libSource).ConfigureAwait(false);

        const string callerSource = """
            public sealed class C
            {
                public void Valid(Pool pool)
                {
                    var buf = pool.Rent();
                    pool.Return(buf);

                    var h = HandleFactory.Open();
                    h.Close();
                }

                public void Violations(Pool pool)
                {
                    var leak = pool.Rent();

                    var dbl = pool.Rent();
                    pool.Return(dbl);
                    pool.Return(dbl);
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(callerSource, additionalReferences: libRef).ConfigureAwait(false);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL004")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL001")).IsEqualTo(1);
    }

    /// <summary>
    /// Verifies <c>Try*</c> and <c>[NotNullWhen(true)]</c> <see langword="out"/> parameters default to <c>[Owned(true)]</c>,
    /// while dictionary <c>TryGetValue</c> defaults to borrowing.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_default_try_out_to_owned_true_and_dictionary_try_get_value_to_borrow()
    {
        const string source = """
            using System.Collections.Generic;
            using System.Diagnostics.CodeAnalysis;
            using System.IO;

            public sealed class Factory
            {
                public bool TryOpen(out MemoryStream? stream)
                {
                    stream = new MemoryStream();
                    return true;
                }

                public bool OpenIfReady([NotNullWhen(true)] out MemoryStream? stream)
                {
                    stream = new MemoryStream();
                    return true;
                }
            }

            public sealed class C
            {
                public void ValidTry(Factory f)
                {
                    if (!f.TryOpen(out var s1))
                    {
                        return;
                    }

                    s1!.Dispose();

                    if (!f.OpenIfReady(out var s2))
                    {
                        return;
                    }

                    s2!.Dispose();
                }

                public void TryLeak(Factory f)
                {
                    if (f.TryOpen(out var s))
                    {
                        _ = s!.Length;
                    }
                }

                public void DictionaryLookupValidAndBadDispose(Dictionary<string, MemoryStream> map)
                {
                    if (map.TryGetValue("ok", out var borrowed))
                    {
                        _ = borrowed.Length;
                    }

                    if (map.TryGetValue("bad", out var bad))
                    {
                        bad.Dispose();
                    }
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL004")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL008")).IsEqualTo(1);
    }

    /// <summary>
    /// Verifies custom constructors and factory methods with <c>bool leaveOpen</c> follow the <c>leaveOpen</c> convention by default.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_default_leave_open_convention_for_custom_wrappers()
    {
        const string libSource = """
            using System;
            using System.IO;

            public sealed class CustomWrapper(Stream stream, bool leaveOpen = false) : IDisposable
            {
                public void Touch() { }
                public void Dispose() { }
            }
            """;

        var libRef = await LifetimeAnalyzerTestHelper.CompileToMetadataReferenceAsync(libSource).ConfigureAwait(false);

        const string callerSource = """
            using System.IO;

            public sealed class C
            {
                public void TransferDefault()
                {
                    var ms = new MemoryStream();
                    using var w = new CustomWrapper(ms);
                    w.Touch();
                }

                public void LeaveOpenBorrowValid()
                {
                    var ms = new MemoryStream();
                    using (var w = new CustomWrapper(ms, leaveOpen: true))
                    {
                        w.Touch();
                    }

                    ms.Dispose();
                }

                public void LeaveOpenBorrowViolation()
                {
                    var ms = new MemoryStream();
                    using var w = new CustomWrapper(ms, leaveOpen: true);
                    ms.Dispose();
                    w.Touch();
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(callerSource, additionalReferences: libRef).ConfigureAwait(false);
        await Assert.That(diagnostics.Count).IsEqualTo(1);
        await Assert.That(diagnostics[0].Id).IsEqualTo("TAL009");
    }

    /// <summary>
    /// Verifies lazy-initialized fields, auto-properties, DI fields, and external/static field read borrows.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_infer_lazy_fields_auto_properties_and_field_read_borrows()
    {
        const string source = """
            using System;
            using System.IO;

            public sealed class LazyOwner : IDisposable
            {
                private MemoryStream? _lazy;

                public void Open()
                {
                    _lazy?.Dispose();
                    var ms = new MemoryStream();
                    _lazy = ms;
                }

                public void OverwriteWithoutDispose()
                {
                    _lazy = new MemoryStream();
                }

                public void Dispose() => _lazy?.Dispose();
            }

            public sealed class AutoPropertyLeak : IDisposable
            {
                public MemoryStream Stream { get; } = new();
                public void Dispose() { }
            }

            public sealed class DiService(Stream shared)
            {
                private readonly Stream _shared = shared;
                public long Length => _shared.Length;
            }

            public sealed class FieldHolder : IDisposable
            {
                public static readonly MemoryStream Shared = new();
                public readonly MemoryStream Inner = new();
                public void Dispose() => Inner.Dispose();
            }

            public sealed class C
            {
                public void FieldReadBorrows()
                {
                    var s = FieldHolder.Shared;
                    s.Dispose();

                    var holder = new FieldHolder();
                    var inner = holder.Inner;
                    holder.Dispose();
                    _ = inner.Length;
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL006")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL013")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL008")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL009")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL004")).IsEqualTo(0);
    }

    /// <summary>
    /// Verifies non-resource <see langword="ref struct"/> returns/properties on resource types default to borrowing <see langword="this"/>.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_borrow_this_for_ref_struct_views_on_resource_types()
    {
        const string source = """
            using System;

            public sealed class NativeBuffer : IDisposable
            {
                private readonly byte[] _data = new byte[16];
                public Span<byte> AsSpan() => _data.AsSpan();
                public ReadOnlySpan<byte> View => _data.AsSpan();
                public void Dispose() { }
            }

            public sealed class C
            {
                public void Valid()
                {
                    var buf = new NativeBuffer();
                    var span = buf.AsSpan();
                    _ = span.Length;
                    buf.Dispose();

                    var raw = new byte[8];
                    _ = raw.AsSpan().Length;
                }

                public void Violation()
                {
                    var buf = new NativeBuffer();
                    var span = buf.AsSpan();
                    buf.Dispose();
                    _ = span.Length;
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count).IsEqualTo(1);
        await Assert.That(diagnostics[0].Id).IsEqualTo("TAL009");
    }

    /// <summary>
    /// Verifies explicit redundant attributes are accepted without warnings and <c>annotated_only</c> ignores unannotated defaults.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_allow_redundant_attributes_and_keep_annotated_only_clean()
    {
        const string source = """
            using System;
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public sealed class Redundant : IDisposable
            {
                [Owned] private readonly MemoryStream _ms = new();

                [Borrow]
                public MemoryStream Value => _ms;

                [return: Owned]
                public static MemoryStream Create() => new();

                public bool TryCreate([Owned(true)] out MemoryStream? ms)
                {
                    ms = new();
                    return true;
                }

                public void Dispose() => _ms.Dispose();
            }

            public sealed class UnannotatedDefaults
            {
                public bool TryOpen(out MemoryStream? ms)
                {
                    ms = new();
                    return true;
                }

                public void UnannotatedLeak()
                {
                    if (TryOpen(out var ms))
                    {
                        _ = ms!.Length;
                    }
                }
            }
            """;

        var balanced = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source, mode: "balanced").ConfigureAwait(false);
        await Assert.That(balanced.Count).IsEqualTo(1);
        await Assert.That(balanced[0].Id).IsEqualTo("TAL004");

        var annotatedOnly = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source, mode: "annotated_only").ConfigureAwait(false);
        await Assert.That(annotatedOnly).IsEmpty();
    }
}