// -----------------------------------------------------------------------
// <copyright file="LifetimeDiagnosticReporter.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using Microsoft.CodeAnalysis;

using TedToolkit.Annotations.Analyzer.Lifetime.Model;

namespace TedToolkit.Annotations.Analyzer.Lifetime.Diagnostics;

/// <summary>
/// Translates lifetime transition results into Roslyn diagnostics with secondary locations.
/// </summary>
/// <param name="reportDiagnostic">The reportDiagnostic.</param>
internal sealed class LifetimeDiagnosticReporter(Action<Diagnostic> reportDiagnostic)
{
    /// <summary>
    /// Gets or performs ReportRelease.
    /// </summary>
    /// <param name="result">The result.</param>
    /// <param name="location">The location.</param>
    /// <param name="name">The name.</param>
    /// <param name="firstReleaseOrCreation">The firstReleaseOrCreation.</param>
    internal void ReportRelease(
        LifetimeTransitionResultType result,
        Location location,
        string name,
        Location? firstReleaseOrCreation = null)
    {
        switch (result)
        {
            case LifetimeTransitionResultType.ALREADY_RELEASED:
                Report(LifetimeDiagnostics.DoubleRelease, location, firstReleaseOrCreation, name);
                break;

            case LifetimeTransitionResultType.ALREADY_MOVED:
                Report(LifetimeDiagnostics.UseAfterMove, location, firstReleaseOrCreation, name);
                break;

            case LifetimeTransitionResultType.BORROWED:
                Report(LifetimeDiagnostics.BorrowedResourceConsumed, location, firstReleaseOrCreation, name);
                break;
        }
    }

    /// <summary>
    /// Gets or performs ReportMove.
    /// </summary>
    /// <param name="result">The result.</param>
    /// <param name="location">The location.</param>
    /// <param name="name">The name.</param>
    /// <param name="priorLocation">The priorLocation.</param>
    internal void ReportMove(
        LifetimeTransitionResultType result,
        Location location,
        string name,
        Location? priorLocation = null)
    {
        switch (result)
        {
            case LifetimeTransitionResultType.USING_MANAGED:
                Report(LifetimeDiagnostics.MoveUsingResource, location, priorLocation, name);
                break;

            case LifetimeTransitionResultType.ALREADY_MOVED:
                Report(LifetimeDiagnostics.UseAfterMove, location, priorLocation, name);
                break;

            case LifetimeTransitionResultType.RELEASED:
                Report(LifetimeDiagnostics.UseAfterRelease, location, priorLocation, name);
                break;

            case LifetimeTransitionResultType.BORROWED:
                Report(LifetimeDiagnostics.BorrowedResourceConsumed, location, priorLocation, name);
                break;
        }
    }

    /// <summary>
    /// Gets or performs ReportUse.
    /// </summary>
    /// <param name="result">The result.</param>
    /// <param name="location">The location.</param>
    /// <param name="name">The name.</param>
    /// <param name="priorLocation">The priorLocation.</param>
    internal void ReportUse(
        LifetimeTransitionResultType result,
        Location location,
        string name,
        Location? priorLocation = null)
    {
        switch (result)
        {
            case LifetimeTransitionResultType.RELEASED:
                Report(LifetimeDiagnostics.UseAfterRelease, location, priorLocation, name);
                break;

            case LifetimeTransitionResultType.ALREADY_MOVED:
                Report(LifetimeDiagnostics.UseAfterMove, location, priorLocation, name);
                break;
        }
    }

    /// <summary>
    /// Gets or performs ReportReturn.
    /// </summary>
    /// <param name="result">The result.</param>
    /// <param name="location">The location.</param>
    /// <param name="name">The name.</param>
    /// <param name="priorLocation">The priorLocation.</param>
    internal void ReportReturn(
        LifetimeTransitionResultType result,
        Location location,
        string name,
        Location? priorLocation = null)
    {
        switch (result)
        {
            case LifetimeTransitionResultType.USING_MANAGED:
            case LifetimeTransitionResultType.RELEASED:
                Report(LifetimeDiagnostics.ReleasedResourceReturned, location, priorLocation, name);
                break;

            case LifetimeTransitionResultType.ALREADY_MOVED:
                Report(LifetimeDiagnostics.UseAfterMove, location, priorLocation, name);
                break;
        }
    }

    /// <summary>
    /// Gets or performs ReportOverwrite.
    /// </summary>
    /// <param name="result">The result.</param>
    /// <param name="location">The location.</param>
    /// <param name="name">The name.</param>
    internal void ReportOverwrite(LifetimeTransitionResultType result, Location location, string name)
    {
        if (result != LifetimeTransitionResultType.OWNERSHIP_LOSS)
        {
            return;
        }

        Report(LifetimeDiagnostics.OwnedResourceOverwritten, location, null, name);
    }

    /// <summary>
    /// Gets or performs ReportUnreleased.
    /// </summary>
    /// <param name="resource">The resource.</param>
    internal void ReportUnreleased(LifetimeObject resource)
    {
        if (resource.CompleteScope() != LifetimeTransitionResultType.OWNERSHIP_LOSS)
        {
            return;
        }

        Report(LifetimeDiagnostics.UnreleasedResource, resource.CreationLocation, null, resource.Symbol.Name);
    }

    /// <summary>
    /// Reports an unreleased temporary or discarded resource at <paramref name="location"/>.
    /// </summary>
    /// <param name="location">The creation location.</param>
    /// <param name="name">The type or factory name.</param>
    internal void ReportUnreleasedLocation(Location location, string name)
    {
        Report(LifetimeDiagnostics.UnreleasedResource, location, null, name);
    }

    /// <summary>
    /// Gets or performs ReportUnobservedAsyncDispose.
    /// </summary>
    /// <param name="resource">The resource.</param>
    internal void ReportUnobservedAsyncDispose(LifetimeObject resource)
    {
        if (!(resource.PendingAsyncDisposeLocation is { } location))
        {
            return;
        }

        Report(LifetimeDiagnostics.UnobservedAsyncDispose, location, null, resource.Symbol.Name);
    }

    /// <summary>
    /// Gets or performs ReportBorrowViolation.
    /// </summary>
    /// <param name="violationLocation">The violationLocation.</param>
    /// <param name="borrowName">The borrowName.</param>
    /// <param name="hostName">The hostName.</param>
    /// <param name="borrowCreationLocation">The borrowCreationLocation.</param>
    /// <param name="nextUseLocation">The nextUseLocation.</param>
    internal void ReportBorrowViolation(
        Location violationLocation,
        string borrowName,
        string hostName,
        Location? borrowCreationLocation = null,
        Location? nextUseLocation = null)
    {
        var additional = new List<Location>();
        if (borrowCreationLocation is not null)
        {
            additional.Add(borrowCreationLocation);
        }

        if (nextUseLocation is not null)
        {
            additional.Add(nextUseLocation);
        }

        reportDiagnostic(Diagnostic.Create(
            LifetimeDiagnostics.BorrowLifetimeViolation,
            violationLocation,
            additional,
            borrowName,
            hostName));
    }

    /// <summary>
    /// Gets or performs ReportEscapingCallbackCapture.
    /// </summary>
    /// <param name="location">The location.</param>
    /// <param name="resourceName">The resourceName.</param>
    /// <param name="resourceCreationLocation">The resourceCreationLocation.</param>
    internal void ReportEscapingCallbackCapture(Location location, string resourceName, Location? resourceCreationLocation = null)
    {
        Report(LifetimeDiagnostics.EscapingCallbackCapture, location, resourceCreationLocation, resourceName);
    }

    private void Report(DiagnosticDescriptor descriptor, Location location, Location? secondaryLocation, params object[] args)
    {
        var additional = secondaryLocation is not null ? new[] { secondaryLocation, } : [];
        reportDiagnostic(Diagnostic.Create(descriptor, location, additional, args));
    }
}