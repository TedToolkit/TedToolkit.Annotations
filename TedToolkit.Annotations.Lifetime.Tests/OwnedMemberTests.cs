// -----------------------------------------------------------------------
// <copyright file="OwnedMemberTests.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

namespace TedToolkit.Annotations.Lifetime.Tests;

/// <summary>
/// Gets or performs OwnedMemberTests.
/// </summary>
internal sealed class OwnedMemberTests
{
    /// <summary>
    /// Gets or performs Should_recognize_cross_assembly_release_hook.
    /// </summary>
    /// <returns>The result.</returns>
    [Test]
    public async Task Should_recognize_cross_assembly_release_hook()
    {
        const string baseSource = """
            using System;
            using TedToolkit.Annotations.Lifetime;

            public abstract class GuardBase : IDisposable
            {
                public void Dispose() => Exit();

                [Release]
                protected abstract void Exit();
            }
            """;

        var baseRef = await LifetimeAnalyzerTestHelper.CompileToMetadataReferenceAsync(baseSource).ConfigureAwait(false);

        const string derivedSource = """
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public sealed class FileGuard : GuardBase
            {
                [Owned]
                private readonly MemoryStream _stream = new();

                protected override void Exit() => _stream.Dispose();
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(derivedSource, additionalReferences: baseRef).ConfigureAwait(false);
        await Assert.That(diagnostics).IsEmpty();
    }

    /// <summary>
    /// Gets or performs Should_report_TAL012_TAL013_and_TAL006_for_owned_members.
    /// </summary>
    /// <returns>The result.</returns>
    [Test]
    public async Task Should_report_TAL012_TAL013_and_TAL006_for_owned_members()
    {
        const string source = """
            using System;
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public sealed class MissingContract
            {
                [Owned]
                private readonly MemoryStream _stream = new();
            }

            public sealed class UnreleasedMember : IDisposable
            {
                [Owned]
                public MemoryStream? Current { get; set; }

                public void Replace()
                {
                    Current = new MemoryStream();
                }

                public void Dispose() { }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Any(d => d.Id == "TAL012")).IsTrue();
        await Assert.That(diagnostics.Any(d => d.Id == "TAL013")).IsTrue();
        await Assert.That(diagnostics.Any(d => d.Id == "TAL006")).IsTrue();
    }

    /// <summary>
    /// Gets or performs Should_support_non_disposable_owned_field_released_by_release_method.
    /// </summary>
    /// <returns>The result.</returns>
    [Test]
    public async Task Should_support_non_disposable_owned_field_released_by_release_method()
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
                [Owned]
                private readonly NativeHandle _handle = new();

                [Release]
                public void Shutdown() => _handle.Close();
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics).IsEmpty();
    }
}