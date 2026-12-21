// -----------------------------------------------------------------------
// <copyright file="ContractValidationTests.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

namespace TedToolkit.Annotations.Lifetime.Tests;

/// <summary>
/// Gets or performs ContractValidationTests.
/// </summary>
internal sealed class ContractValidationTests
{
    /// <summary>
    /// Gets or performs Should_allow_borrow_and_owned_on_non_disposable_types.
    /// </summary>
    /// <returns>The result.</returns>
    [Test]
    public async Task Should_allow_borrow_and_owned_on_non_disposable_types()
    {
        const string source = """
            using TedToolkit.Annotations.Lifetime;

            public sealed class Buffer { }
            public sealed class View { }

            public sealed class Pool
            {
                [return: Owned(ReleasedBy = nameof(Return))]
                public Buffer Rent() => new();

                public void Return([Release] Buffer buffer) { }

                [return: Borrow]
                public View Slice([Borrow] Buffer buffer) => new();
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics).IsEmpty();
    }

    /// <summary>
    /// Gets or performs Should_report_TAL014_for_conflicting_attributes_and_invalid_sources.
    /// </summary>
    /// <returns>The result.</returns>
    [Test]
    public async Task Should_report_TAL014_for_conflicting_attributes_and_invalid_sources()
    {
        const string source = """
            using System;
            using TedToolkit.Annotations.Lifetime;

            public sealed class BadContracts
            {
                [return: Owned]
                [return: Borrow(Static = true)]
                public IDisposable? Conflict() => null;

                [return: Borrow]
                public static string StaticBorrowMissingParamSource(string a) => a;

                [return: Borrow(Static = true, IncludeThis = true)]
                public string Contradictory() => string.Empty;

                public void UnusedBorrowParam([Borrow] string a) { }

                public void BadCondition([Owned(true)] string notOut) { }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        var tal014 = diagnostics.Where(d => d.Id == "TAL014").ToList();
        await Assert.That(tal014.Count).IsEqualTo(5);
    }

    /// <summary>
    /// Gets or performs Should_report_TAL015_for_override_contract_conflict.
    /// </summary>
    /// <returns>The result.</returns>
    [Test]
    public async Task Should_report_TAL015_for_override_contract_conflict()
    {
        const string source = """
            using System;
            using TedToolkit.Annotations.Lifetime;

            public interface IStore
            {
                IDisposable Accept([Owned] IDisposable item);
            }

            public sealed class BadStore : IStore
            {
                public IDisposable Accept([Borrow] IDisposable item) => item;
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        await Assert.That(diagnostics.Any(d => d.Id == "TAL015")).IsTrue();
    }

    /// <summary>
    /// Verifies <c>TAL014</c> for invalid <c>[Borrow]</c> flags and conditional <c>[Owned]</c> errors.
    /// </summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task Should_report_TAL014_for_borrow_flag_and_condition_errors()
    {
        const string source = """
            using System.IO;
            using TedToolkit.Annotations.Lifetime;

            public sealed class BadMore
            {
                [return: Borrow(IncludeThis = true)]
                public static Stream StaticIncludeThis(Stream s) => s;

                [return: Borrow(Static = true)]
                public static Stream StaticWithBorrowParam([Borrow] Stream s) => s;

                public void MissingCond([Owned("missing", false)] Stream s) { }

                public void NonBoolCond([Owned(nameof(count), false)] Stream s, int count) { }

                public void OwnedAndRelease([Owned][Release] Stream s) { }
            }
            """;

        var diagnostics = await LifetimeAnalyzerTestHelper.AnalyzeAsync(source).ConfigureAwait(false);
        var tal014 = diagnostics.Where(d => d.Id == "TAL014").ToList();
        await Assert.That(tal014.Count).IsEqualTo(5);
    }
}