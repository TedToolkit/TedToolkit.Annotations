// -----------------------------------------------------------------------
// <copyright file="BuiltInContractsAndModesTests.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

namespace TedToolkit.Annotations.Lifetime.Tests;

/// <summary>
/// Gets or performs BuiltInContractsAndModesTests.
/// </summary>
internal sealed class BuiltInContractsAndModesTests
{
    /// <summary>
    /// Gets or performs Should_exempt_task_and_handle_stream_reader_leave_open_and_array_pool.
    /// </summary>
    /// <returns>The result.</returns>
    [Test]
    public async Task Should_exempt_task_and_handle_stream_reader_leave_open_and_array_pool()
    {
        const string source = """
            using System.Buffers;
            using System.IO;
            using System.Threading.Tasks;

            public sealed class C
            {
                public Task ReturnTask() => Task.CompletedTask;

                public void StreamReaderLeaveOpen()
                {
                    using var ms = new MemoryStream();
                    using var reader = new StreamReader(ms, leaveOpen: true);
                    _ = reader.ReadToEnd();
                }

                public void ArrayPoolValid()
                {
                    var buf = ArrayPool<byte>.Shared.Rent(128);
                    ArrayPool<byte>.Shared.Return(buf);
                }

                public void ArrayPoolLeak()
                {
                    var buf = ArrayPool<byte>.Shared.Rent(128);
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count).IsEqualTo(1);
        await Assert.That(diagnostics[0].Id).IsEqualTo("TAL004");
    }

    /// <summary>
    /// Gets or performs Should_respect_lifetime_modes.
    /// </summary>
    /// <returns>The result.</returns>
    [Test]
    public async Task Should_respect_lifetime_modes()
    {
        const string source = """
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public sealed class C
            {
                public void UnannotatedLeak()
                {
                    var ms = new MemoryStream();
                }

                public void AnnotatedLeak([Owned] MemoryStream ms)
                {
                }
            }
            """;

        var disabled = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source, mode: "disabled").ConfigureAwait(false);
        await Assert.That(disabled).IsEmpty();

        var annotatedOnly = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source, mode: "annotated_only").ConfigureAwait(false);
        await Assert.That(annotatedOnly.Count).IsEqualTo(1);
        await Assert.That(annotatedOnly[0].Id).IsEqualTo("TAL004");

        var balanced = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source, mode: "balanced").ConfigureAwait(false);
        await Assert.That(balanced.Count).IsEqualTo(2);

        var perFileDisabled = await LifetimeAnalyzerTestHelper.AnalyzeAsync(
            source,
            mode: "disabled",
            usePerFileConfig: true).ConfigureAwait(false);
        await Assert.That(perFileDisabled).IsEmpty();

        var perFileAnnotated = await LifetimeAnalyzerTestHelper.AnalyzeAsync(
            source,
            mode: "annotated_only",
            usePerFileConfig: true).ConfigureAwait(false);
        await Assert.That(perFileAnnotated.Count).IsEqualTo(1);
    }

    /// <summary>
    /// Verifies built-in borrow tracking on <c>CancellationTokenSource.Token</c>.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_track_cancellation_token_source_token_borrow()
    {
        const string source = """
            using System.Threading;

            public sealed class C
            {
                public void Valid()
                {
                    var cts = new CancellationTokenSource();
                    var token = cts.Token;
                    _ = token.IsCancellationRequested;
                    cts.Dispose();
                }

                public void Violation()
                {
                    var cts = new CancellationTokenSource();
                    var token = cts.Token;
                    cts.Dispose();
                    _ = token.IsCancellationRequested;
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count).IsEqualTo(1);
        await Assert.That(diagnostics[0].Id).IsEqualTo("TAL009");
    }
}