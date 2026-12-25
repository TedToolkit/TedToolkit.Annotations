// -----------------------------------------------------------------------
// <copyright file="LifetimeIssue35RegressionTests.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

namespace TedToolkit.Annotations.Lifetime.Tests;

/// <summary>
/// Verifies regression fixes for GitHub issue #35 (C# 14 <c>extension(...)</c> blocks) and related edge cases.
/// </summary>
internal sealed class LifetimeIssue35RegressionTests
{
    /// <summary>
    /// Verifies the minimal reproduction from issue #35 does not throw <c>AD0001</c> or report diagnostics.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_not_crash_on_csharp14_static_extension_block_member_invocation()
    {
        const string source = """
            using System;

            public static class ExceptionGuardExtensions
            {
                extension(InvalidOperationException)
                {
                    public static void ThrowIf(bool condition, string message)
                    {
                        if (condition)
                        {
                            throw new InvalidOperationException(message);
                        }
                    }
                }
            }

            public sealed class Example
            {
                public void Check(bool invalid)
                {
                    InvalidOperationException.ThrowIf(invalid, "invalid state");
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics).IsEmpty();
    }

    /// <summary>
    /// Verifies static extension block factories, properties, operators, and generic extension blocks.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_track_static_extension_block_factories_and_properties()
    {
        const string source = """
            using System;
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public static class StreamStaticExtensions
            {
                extension(MemoryStream)
                {
                    public static MemoryStream Create() => new();

                    [Borrow(Static = true)]
                    public static MemoryStream Shared => new();
                }

                extension<T>(T resource) where T : IDisposable
                {
                    [return: Borrow]
                    public static T Identity(T value) => value;
                    public void Touch() { }
                }
            }

            public sealed class Caller
            {
                public void ValidUsage()
                {
                    using var created = MemoryStream.Create();
                    _ = created.Length;

                    var shared = MemoryStream.Shared;
                    _ = shared.Length;

                    using var generic = new MemoryStream();
                    generic.Touch();
                }

                public void LeakAndBadDispose()
                {
                    _ = MemoryStream.Create();
                    MemoryStream.Shared.Dispose();
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL004")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL008")).IsEqualTo(1);
    }

    /// <summary>
    /// Verifies instance extension block <c>ref struct</c> views borrow the receiver and enforce NLL lifetime rules.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_bind_instance_extension_ref_struct_views_to_receiver()
    {
        const string source = """
            using System;
            using System.IO;

            public static class StreamViewExtensions
            {
                extension(MemoryStream stream)
                {
                    public ReadOnlySpan<byte> View => default;
                    public ReadOnlySpan<byte> GetView() => default;
                }

                extension<T>(T resource) where T : IDisposable
                {
                    public ReadOnlySpan<byte> GetGenericView() => default;
                }
            }

            public sealed class Caller
            {
                public void ValidUseBeforeDispose()
                {
                    using var ms = new MemoryStream();
                    var v1 = ms.View;
                    var v2 = ms.GetView();
                    var v3 = ms.GetGenericView();
                    _ = v1.Length + v2.Length + v3.Length;
                }

                public void InvalidPropertyViewOutlivesReceiver()
                {
                    var ms = new MemoryStream();
                    var view = ms.View;
                    ms.Dispose();
                    _ = view.Length;
                }

                public void InvalidMethodViewOutlivesReceiver()
                {
                    var ms = new MemoryStream();
                    var view = ms.GetView();
                    ms.Dispose();
                    _ = view.Length;
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL009")).IsEqualTo(2);
    }

    /// <summary>
    /// Verifies <c>[Release]</c>, <c>[Owned]</c>, and unannotated instance extension receivers behave consistently
    /// inside extension bodies, at call sites, and for owned member release tracking.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_enforce_release_and_owned_contracts_on_extension_receivers()
    {
        const string source = """
            using System;
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public static class StreamReceiverExtensions
            {
                extension(MemoryStream stream)
                {
                    public void BorrowedCannotDispose() => stream.Dispose();

                    [Release]
                    public void CloseMe() => stream.Dispose();
                }

                extension([Release] MemoryStream stream)
                {
                    public void Drop() => stream.Dispose();
                }

                extension([Owned] MemoryStream stream)
                {
                    public void Take() => stream.Dispose();
                    public void Leak() { _ = stream.Length; }
                }
            }

            public sealed class MemberReleasedByExtension : IDisposable
            {
                [Owned]
                private readonly MemoryStream _a = new();

                [Owned]
                private readonly MemoryStream _b = new();

                [Owned]
                private readonly MemoryStream _c = new();

                public void Dispose()
                {
                    _a.CloseMe();
                    _b.Drop();
                    _c.Take();
                }
            }

            public sealed class Caller
            {
                public void ValidReleases()
                {
                    var a = new MemoryStream();
                    a.CloseMe();

                    var b = new MemoryStream();
                    b.Drop();

                    var c = new MemoryStream();
                    c.Take();
                }

                public void DoubleReleaseAndUseAfterRelease()
                {
                    var a = new MemoryStream();
                    a.CloseMe();
                    a.CloseMe();
                    _ = a.Length;
                }

                public void BorrowedCannotCallReleaseOrOwned(MemoryStream borrowed)
                {
                    borrowed.CloseMe();
                    borrowed.Drop();
                    borrowed.Take();
                }

                public void UseAfterMoveAndMoveUsing()
                {
                    var moved = new MemoryStream();
                    moved.Take();
                    _ = moved.Length;

                    using var locked = new MemoryStream();
                    locked.Take();
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL001")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL002")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL003")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL004")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL008")).IsEqualTo(4);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL011")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL013")).IsEqualTo(0);
    }

    /// <summary>
    /// Verifies <c>[Borrow]</c> extension receivers bind alongside other <c>[Borrow]</c> inputs and
    /// <c>ReleasedBy</c> pairs inside an extension block work without crashing.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_support_borrow_extension_receiver_and_released_by_in_extension_block()
    {
        const string source = """
            using System;
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public sealed class Handle
            {
                public int Id => 1;
            }

            public static class CombinedExtensions
            {
                extension([Borrow] MemoryStream host)
                {
                    public string Combine([Borrow] MemoryStream secondary) => $"{host.Length}:{secondary.Length}";
                }

                extension(InvalidOperationException)
                {
                    [return: Owned(ReleasedBy = nameof(ReturnHandle))]
                    public static Handle RentHandle() => new();

                    public static void ReturnHandle(Handle handle) { }
                }
            }

            public sealed class Caller
            {
                public void ValidRentReturn()
                {
                    var h = InvalidOperationException.RentHandle();
                    InvalidOperationException.ReturnHandle(h);
                }

                public void LeakRent()
                {
                    _ = InvalidOperationException.RentHandle();
                }

                public void BorrowHostOutlived()
                {
                    var primary = new MemoryStream();
                    var secondary = new MemoryStream();
                    var combined = primary.Combine(secondary);
                    primary.Dispose();
                    _ = combined.Length;
                    secondary.Dispose();
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL004")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL009")).IsEqualTo(1);
    }

    /// <summary>
    /// Verifies nullable structs, nullable references, extension blocks over nullable types, and unsafe pointer types
    /// do not crash <c>UnwrapNullable</c> or <c>IsNullCheckEquivalentType</c>.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_safely_unwrap_nullable_and_non_annotatable_types()
    {
        const string source = """
            #nullable enable
            using System;
            using System.IO;

            public static class NullableExtensions
            {
                extension(MemoryStream? stream)
                {
                    public long SafeLength() => stream is { } s ? s.Length : 0;
                }
            }

            public unsafe sealed class PointerAndPatternCaller
            {
                public int Check(int? maybeInt, MemoryStream? maybeStream, int* ptr, delegate*<void> fnPtr, dynamic? dyn)
                {
                    if (maybeStream is MemoryStream ms)
                    {
                        _ = ms.SafeLength();
                    }

                    if (dyn is string s)
                    {
                        _ = s.Length;
                    }

                    return maybeInt is int v ? v : 0;
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(
            source,
            mode: null,
            usePerFileConfig: false,
            allowUnsafe: true).ConfigureAwait(false);
        await Assert.That(diagnostics).IsEmpty();
    }

    /// <summary>
    /// Verifies <c>[Borrow]</c> extension properties, owned-returning methods in <c>[Borrow]</c> extension blocks,
    /// <c>[Owned]</c>/<c>[Release]</c> extension properties, and direct borrowed expression consumption.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_handle_extension_properties_borrowed_wrappers_and_direct_borrowed_consumption()
    {
        const string source = """
            using System;
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public sealed class Sink
            {
                public void Take([Owned] MemoryStream stream) => stream.Dispose();
            }

            public static class ExtendedContractExtensions
            {
                extension([Borrow] MemoryStream host)
                {
                    public string Label => host.Length.ToString();
                    public StreamReader OpenBorrowedReader() => new(host, leaveOpen: true);
                }

                extension([Owned] MemoryStream stream)
                {
                    public void Take() => stream.Dispose();

                    public long ConsumeViaProp
                    {
                        get
                        {
                            var len = stream.Length;
                            stream.Dispose();
                            return len;
                        }
                    }
                }

                extension([Release] MemoryStream stream)
                {
                    public long DropViaProp
                    {
                        get
                        {
                            var len = stream.Length;
                            stream.Dispose();
                            return len;
                        }
                    }
                }

                extension(MemoryStream)
                {
                    [Borrow(Static = true)]
                    public static MemoryStream Shared => new();
                }
            }

            public sealed class MemberReleasedByExtensionProperty : IDisposable
            {
                [Owned]
                private readonly MemoryStream _owned = new();

                [Owned]
                private readonly MemoryStream _released = new();

                public void Dispose()
                {
                    _ = _owned.ConsumeViaProp;
                    _ = _released.DropViaProp;
                }
            }

            public sealed class Caller
            {
                public void BorrowedExtensionPropertyAndWrapperOutliveHost()
                {
                    var host1 = new MemoryStream();
                    var label = host1.Label;
                    host1.Dispose();
                    _ = label.Length;

                    var host2 = new MemoryStream();
                    using var reader = host2.OpenBorrowedReader();
                    host2.Dispose();
                    _ = reader.EndOfStream;
                }

                public void OwnedAndReleaseExtensionProperties(MemoryStream borrowed)
                {
                    var owned = new MemoryStream();
                    _ = owned.ConsumeViaProp;
                    _ = owned.Length;

                    var rel = new MemoryStream();
                    _ = rel.DropViaProp;

                    _ = borrowed.ConsumeViaProp;
                    _ = borrowed.DropViaProp;
                }

                public void DirectBorrowedExpressionsCannotBeConsumed(Sink sink)
                {
                    MemoryStream.Shared.Take();
                    sink.Take(MemoryStream.Shared);
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL003")).IsEqualTo(1);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL004")).IsEqualTo(0);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL008")).IsEqualTo(4);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL009")).IsEqualTo(2);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL013")).IsEqualTo(0);
    }

    /// <summary>
    /// Verifies direct borrowed property disposal (<c>TAL008</c>), local-function extension-property release,
    /// and primary-constructor parameter release via extension property.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_cover_direct_property_borrow_and_extension_property_release_paths()
    {
        const string source = """
            using System;
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public static class PropReleaseExtensions
            {
                extension([Release] MemoryStream stream)
                {
                    public int DropProp
                    {
                        get
                        {
                            stream.Dispose();
                            return 0;
                        }
                    }
                }

                extension(Owner holder)
                {
                    public MemoryStream ExtensionProp => holder.OwnedProp;
                }
            }

            public sealed class Owner : IDisposable
            {
                [Owned]
                public MemoryStream OwnedProp { get; } = new();

                public MemoryStream ComputedProp => OwnedProp;

                public void BadDirectDisposals(Owner other)
                {
                    this.ExtensionProp.Dispose();
                    this.ComputedProp.Dispose();
                    other.OwnedProp.Dispose();
                }

                public void Dispose()
                {
                    this.OwnedProp.Dispose();
                }
            }

            public sealed class PrimaryHolder([Owned] MemoryStream stream)
            {
                private readonly int _released = stream.DropProp;
            }

            public sealed class LocalFuncCaller
            {
                public void ReleaseViaLocalFunction()
                {
                    var ms = new MemoryStream();
                    void Clean() => _ = ms.DropProp;
                    Clean();
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL004")).IsEqualTo(0);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL008")).IsEqualTo(3);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL012")).IsEqualTo(0);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL013")).IsEqualTo(0);
    }
}