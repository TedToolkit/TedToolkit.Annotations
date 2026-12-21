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

    /// <summary>
    /// Verifies method-group escapes, local borrow captures, and static borrow exemptions.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_detect_method_group_and_borrowed_capture_while_allowing_static_borrow()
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

            public sealed class Runner
            {
                private static readonly MemoryStream _shared = new();

                [return: Borrow]
                public static MemoryStream GetShared() => _shared;

                public event Action? OnTick;
                public void Subscribe([Owned] Action action) { }
            }

            public sealed class C
            {
                public void MethodGroupEscape(Runner runner)
                {
                    using var ms = new MemoryStream();
                    runner.Subscribe(ms.Flush);
                    runner.OnTick += ms.Flush;
                }

                public void LocalBorrowCapture(Runner runner)
                {
                    using var h = new Holder();
                    var v = h.Value;
                    runner.Subscribe(() => v.WriteByte(1));
                }

                public void StaticBorrowAllowed(Runner runner)
                {
                    var shared = Runner.GetShared();
                    runner.Subscribe(() => shared.WriteByte(1));
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        var tal010 = diagnostics.Where(d => d.Id == "TAL010").ToList();
        await Assert.That(tal010.Count).IsEqualTo(3);
    }

    /// <summary>
    /// Verifies escaping local-function delegates capturing short-lived local resources report <c>TAL010</c>.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_detect_TAL010_when_local_function_capturing_resource_escapes()
    {
        const string source = """
            using System;
            using System.IO;
            using System.Threading.Tasks;
            using TedToolkit.Annotations.Lifetime;

            public sealed class Runner
            {
                public void Subscribe([Owned] Action action) { }
            }

            public sealed class C
            {
                public void EscapingLocalFunc(Runner runner)
                {
                    using var ms = new MemoryStream();
                    void Local() => ms.WriteByte(1);
                    void Safe() { }

                    runner.Subscribe(Local);
                    _ = Task.Run(Local);
                    runner.Subscribe(Safe);
                }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Count).IsEqualTo(2);
        await Assert.That(diagnostics.Count(d => d.Id == "TAL010")).IsEqualTo(2);
    }
}