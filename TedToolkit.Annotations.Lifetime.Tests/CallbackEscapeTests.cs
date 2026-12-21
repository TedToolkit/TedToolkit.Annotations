// -----------------------------------------------------------------------
// <copyright file="CallbackEscapeTests.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

namespace TedToolkit.Annotations.Lifetime.Tests;

/// <summary>
/// Gets or performs CallbackEscapeTests.
/// </summary>
internal sealed class CallbackEscapeTests
{
    /// <summary>
    /// Gets or performs Should_allow_scoped_callback_and_reject_escaping_callback_capturing_local_resource.
    /// </summary>
    /// <returns>The result.</returns>
    [Test]
    public async Task Should_allow_scoped_callback_and_reject_escaping_callback_capturing_local_resource()
    {
        const string source = """
            using System;
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public sealed class Runner
            {
                public void RunScoped([Borrow] Action action) => action();
                public void Subscribe([Owned] Action action) { }
            }

            public sealed class C
            {
                public void M(Runner runner)
                {
                    using var ms = new MemoryStream();
                    runner.RunScoped(() => ms.WriteByte(1));
                    runner.Subscribe(() => ms.WriteByte(2));
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count).IsEqualTo(1);
        await Assert.That(diagnostics[0].Id).IsEqualTo("TAL010");
    }

    /// <summary>
    /// Gets or performs Should_report_TAL010_for_event_subscription_and_task_run.
    /// </summary>
    /// <returns>The result.</returns>
    [Test]
    public async Task Should_report_TAL010_for_event_subscription_and_task_run()
    {
        const string source = """
            using System;
            using System.IO;
            using System.Threading.Tasks;

            public sealed class C
            {
                public event Action? OnTick;

                public void M()
                {
                    using var ms = new MemoryStream();
                    OnTick += () => ms.WriteByte(1);
                    _ = Task.Run(() => ms.WriteByte(2));
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        var tal010 = diagnostics.Where(d => d.Id == "TAL010").ToList();
        await Assert.That(tal010.Count).IsEqualTo(2);
    }
}