// -----------------------------------------------------------------------
// <copyright file="LifetimeCodeFixTests.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

namespace TedToolkit.Annotations.Lifetime.Tests;

/// <summary>
/// Gets or performs LifetimeCodeFixTests.
/// </summary>
internal sealed class LifetimeCodeFixTests
{
    /// <summary>
    /// Gets or performs Should_add_using_for_TAL004.
    /// </summary>
    /// <returns>The result.</returns>
    [Test]
    public async Task Should_add_using_for_TAL004()
    {
        const string source = """
            using System.IO;

            public sealed class C
            {
                public void M()
                {
                    var ms = new MemoryStream();
                }
            }
            """;

        var fixedSource = await LifetimeAnalyzerTestHelper.ApplyCodeFixAsync(source, "TAL004").ConfigureAwait(false);
        await Assert.That(fixedSource).Contains("using var ms = new MemoryStream();");
    }

    /// <summary>
    /// Gets or performs Should_add_await_for_TAL007.
    /// </summary>
    /// <returns>The result.</returns>
    [Test]
    public async Task Should_add_await_for_TAL007()
    {
        const string source = """
            using System.IO;
            using System.Threading.Tasks;

            public sealed class C
            {
                public async Task M()
                {
                    var ms = new MemoryStream();
                    ms.DisposeAsync();
                }
            }
            """;

        var fixedSource = await LifetimeAnalyzerTestHelper.ApplyCodeFixAsync(source, "TAL007").ConfigureAwait(false);
        await Assert.That(fixedSource).Contains("await ms.DisposeAsync();");
    }

    /// <summary>
    /// Gets or performs Should_dispose_member_in_release_method_for_TAL013.
    /// </summary>
    /// <returns>The result.</returns>
    [Test]
    public async Task Should_dispose_member_in_release_method_for_TAL013()
    {
        const string source = """
            using System;
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public sealed class Owner : IDisposable
            {
                [Owned]
                private readonly MemoryStream _stream = new();

                public void Dispose()
                {
                }
            }
            """;

        var fixedSource = await LifetimeAnalyzerTestHelper.ApplyCodeFixAsync(source, "TAL013").ConfigureAwait(false);
        await Assert.That(fixedSource).Contains("_stream.Dispose();");
    }

    /// <summary>
    /// Verifies <c>await using</c> for async-only <c>TAL004</c> and no <c>using</c> fix for non-disposable rentals.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_add_await_using_for_async_only_and_skip_non_disposable_rent()
    {
        const string asyncSource = """
            using System;
            using System.Threading.Tasks;

            public sealed class AsyncOnly : IAsyncDisposable
            {
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }

            public sealed class C
            {
                public async Task M()
                {
                    var res = new AsyncOnly();
                }
            }
            """;

        var fixedAsync = await LifetimeAnalyzerTestHelper.ApplyCodeFixAsync(asyncSource, "TAL004").ConfigureAwait(false);
        await Assert.That(fixedAsync).Contains("await using var res = new AsyncOnly();");

        const string rentSource = """
            using System.Buffers;

            public sealed class C
            {
                public void M()
                {
                    var buf = ArrayPool<byte>.Shared.Rent(128);
                }
            }
            """;

        var (_, actions) = await LifetimeAnalyzerTestHelper.GetCodeFixActionsAsync(rentSource, "TAL004").ConfigureAwait(false);
        await Assert.That(actions).IsEmpty();
    }

    /// <summary>
    /// Verifies <c>TAL013</c> inserts async disposal into <c>DisposeAsync</c> for async-only fields even when <c>Dispose</c> exists.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_prefer_async_release_method_for_TAL013_async_only_field()
    {
        const string source = """
            using System;
            using System.Threading.Tasks;
            using TedToolkit.Annotations.Lifetime;

            public sealed class AsyncOnly : IAsyncDisposable
            {
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }

            public sealed class DualOwner : IDisposable, IAsyncDisposable
            {
                [Owned]
                private readonly AsyncOnly _res = new();

                public void Dispose()
                {
                }

                public async ValueTask DisposeAsync()
                {
                }
            }
            """;

        var fixedCode = await LifetimeAnalyzerTestHelper.ApplyCodeFixAsync(source, "TAL013").ConfigureAwait(false);
        await Assert.That(fixedCode).Contains("await _res.DisposeAsync().ConfigureAwait(false);");
    }
}