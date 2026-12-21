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
}