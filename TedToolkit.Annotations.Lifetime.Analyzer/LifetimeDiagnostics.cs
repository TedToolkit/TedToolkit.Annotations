// -----------------------------------------------------------------------
// <copyright file="LifetimeDiagnostics.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using Microsoft.CodeAnalysis;

namespace TedToolkit.Annotations.Analyzer;

/// <summary>
/// Defines diagnostic descriptors for affine ownership and NLL borrow lifetime analysis.
/// </summary>
internal static class LifetimeDiagnostics
{
    /// <summary>
    /// Gets or performs DOUBLE_RELEASE_ID.
    /// </summary>
    internal const string DOUBLE_RELEASE_ID = "TAL001";

    /// <summary>
    /// Gets or performs USE_AFTER_RELEASE_ID.
    /// </summary>
    internal const string USE_AFTER_RELEASE_ID = "TAL002";

    /// <summary>
    /// Gets or performs USE_AFTER_MOVE_ID.
    /// </summary>
    internal const string USE_AFTER_MOVE_ID = "TAL003";

    /// <summary>
    /// Gets or performs UNRELEASED_RESOURCE_ID.
    /// </summary>
    internal const string UNRELEASED_RESOURCE_ID = "TAL004";

    /// <summary>
    /// Gets or performs RELEASED_RESOURCE_RETURNED_ID.
    /// </summary>
    internal const string RELEASED_RESOURCE_RETURNED_ID = "TAL005";

    /// <summary>
    /// Gets or performs OWNED_RESOURCE_OVERWRITTEN_ID.
    /// </summary>
    internal const string OWNED_RESOURCE_OVERWRITTEN_ID = "TAL006";

    /// <summary>
    /// Gets or performs UNOBSERVED_ASYNC_DISPOSE_ID.
    /// </summary>
    internal const string UNOBSERVED_ASYNC_DISPOSE_ID = "TAL007";

    /// <summary>
    /// Gets or performs BORROWED_RESOURCE_CONSUMED_ID.
    /// </summary>
    internal const string BORROWED_RESOURCE_CONSUMED_ID = "TAL008";

    /// <summary>
    /// Gets or performs BORROW_LIFETIME_VIOLATION_ID.
    /// </summary>
    internal const string BORROW_LIFETIME_VIOLATION_ID = "TAL009";

    /// <summary>
    /// Gets or performs ESCAPING_CALLBACK_CAPTURE_ID.
    /// </summary>
    internal const string ESCAPING_CALLBACK_CAPTURE_ID = "TAL010";

    /// <summary>
    /// Gets or performs MOVE_USING_RESOURCE_ID.
    /// </summary>
    internal const string MOVE_USING_RESOURCE_ID = "TAL011";

    /// <summary>
    /// Gets or performs OWNED_MEMBER_REQUIRES_RELEASE_CONTRACT_ID.
    /// </summary>
    internal const string OWNED_MEMBER_REQUIRES_RELEASE_CONTRACT_ID = "TAL012";

    /// <summary>
    /// Gets or performs OWNED_MEMBER_NOT_RELEASED_ID.
    /// </summary>
    internal const string OWNED_MEMBER_NOT_RELEASED_ID = "TAL013";

    /// <summary>
    /// Gets or performs INVALID_LIFETIME_CONTRACT_ID.
    /// </summary>
    internal const string INVALID_LIFETIME_CONTRACT_ID = "TAL014";

    /// <summary>
    /// Gets or performs CONFLICTING_LIFETIME_CONTRACT_ID.
    /// </summary>
    internal const string CONFLICTING_LIFETIME_CONTRACT_ID = "TAL015";

    /// <summary>
    /// Gets or performs DoubleRelease.
    /// </summary>
    internal static readonly DiagnosticDescriptor DoubleRelease = Create(DOUBLE_RELEASE_ID, DiagnosticSeverity.Error);

    /// <summary>
    /// Gets or performs UseAfterRelease.
    /// </summary>
    internal static readonly DiagnosticDescriptor UseAfterRelease = Create(USE_AFTER_RELEASE_ID, DiagnosticSeverity.Error);

    /// <summary>
    /// Gets or performs UseAfterMove.
    /// </summary>
    internal static readonly DiagnosticDescriptor UseAfterMove = Create(USE_AFTER_MOVE_ID, DiagnosticSeverity.Error);

    /// <summary>
    /// Gets or performs UnreleasedResource.
    /// </summary>
    internal static readonly DiagnosticDescriptor UnreleasedResource = Create(UNRELEASED_RESOURCE_ID, DiagnosticSeverity.Warning);

    /// <summary>
    /// Gets or performs ReleasedResourceReturned.
    /// </summary>
    internal static readonly DiagnosticDescriptor ReleasedResourceReturned = Create(
        RELEASED_RESOURCE_RETURNED_ID,
        DiagnosticSeverity.Error);

    /// <summary>
    /// Gets or performs OwnedResourceOverwritten.
    /// </summary>
    internal static readonly DiagnosticDescriptor OwnedResourceOverwritten = Create(
        OWNED_RESOURCE_OVERWRITTEN_ID,
        DiagnosticSeverity.Warning);

    /// <summary>
    /// Gets or performs UnobservedAsyncDispose.
    /// </summary>
    internal static readonly DiagnosticDescriptor UnobservedAsyncDispose = Create(UNOBSERVED_ASYNC_DISPOSE_ID, DiagnosticSeverity.Warning);

    /// <summary>
    /// Gets or performs BorrowedResourceConsumed.
    /// </summary>
    internal static readonly DiagnosticDescriptor BorrowedResourceConsumed = Create(
        BORROWED_RESOURCE_CONSUMED_ID,
        DiagnosticSeverity.Error);

    /// <summary>
    /// Gets or performs BorrowLifetimeViolation.
    /// </summary>
    internal static readonly DiagnosticDescriptor BorrowLifetimeViolation = Create(BORROW_LIFETIME_VIOLATION_ID, DiagnosticSeverity.Error);

    /// <summary>
    /// Gets or performs EscapingCallbackCapture.
    /// </summary>
    internal static readonly DiagnosticDescriptor EscapingCallbackCapture = Create(ESCAPING_CALLBACK_CAPTURE_ID, DiagnosticSeverity.Error);

    /// <summary>
    /// Gets or performs MoveUsingResource.
    /// </summary>
    internal static readonly DiagnosticDescriptor MoveUsingResource = Create(MOVE_USING_RESOURCE_ID, DiagnosticSeverity.Error);

    /// <summary>
    /// Gets or performs OwnedMemberRequiresReleaseContract.
    /// </summary>
    internal static readonly DiagnosticDescriptor OwnedMemberRequiresReleaseContract = Create(
        OWNED_MEMBER_REQUIRES_RELEASE_CONTRACT_ID,
        DiagnosticSeverity.Warning);

    /// <summary>
    /// Gets or performs OwnedMemberNotReleased.
    /// </summary>
    internal static readonly DiagnosticDescriptor OwnedMemberNotReleased = Create(OWNED_MEMBER_NOT_RELEASED_ID, DiagnosticSeverity.Warning);

    /// <summary>
    /// Gets or performs InvalidLifetimeContract.
    /// </summary>
    internal static readonly DiagnosticDescriptor InvalidLifetimeContract = Create(INVALID_LIFETIME_CONTRACT_ID, DiagnosticSeverity.Error);

    /// <summary>
    /// Gets or performs ConflictingLifetimeContract.
    /// </summary>
    internal static readonly DiagnosticDescriptor ConflictingLifetimeContract = Create(
        CONFLICTING_LIFETIME_CONTRACT_ID,
        DiagnosticSeverity.Error);

    private static DiagnosticDescriptor Create(string id, DiagnosticSeverity severity)
    {
        return new(
            id: id,
            title: DiagnosticResources.Get($"{id}Title"),
            messageFormat: DiagnosticResources.Get($"{id}Message"),
            category: "Lifetime",
            defaultSeverity: severity,
            isEnabledByDefault: true);
    }
}