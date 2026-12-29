// -----------------------------------------------------------------------
// <copyright file="ConstDiagnostics.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using Microsoft.CodeAnalysis;

namespace TedToolkit.Annotations.Analyzer.Const;

/// <summary>
/// Defines diagnostics for const contracts and mutations.
/// </summary>
internal static class ConstDiagnostics
{
    /// <summary>
    /// Reports a write that reaches a protected object-graph depth.
    /// </summary>
    internal static readonly DiagnosticDescriptor MutationNotAllowed = Create(
        ConstMutationAnalyzer.DIAGNOSTIC_ID,
        DiagnosticSeverity.Error);

    /// <summary>
    /// Reports a const attribute applied to an out parameter.
    /// </summary>
    internal static readonly DiagnosticDescriptor OutParameterNotAllowed = Create(
        ConstMutationAnalyzer.OUT_PARAMETER_DIAGNOSTIC_ID,
        DiagnosticSeverity.Error);

    /// <summary>
    /// Reports an invalid use of <c>AsConst.Local</c>.
    /// </summary>
    internal static readonly DiagnosticDescriptor InvalidLocal = Create(
        ConstMutationAnalyzer.INVALID_LOCAL_DIAGNOSTIC_ID,
        DiagnosticSeverity.Error);

    /// <summary>
    /// Offers generation of a const contract inferred from annotated invocations.
    /// </summary>
    internal static readonly DiagnosticDescriptor ContractCanBeGenerated = Create(
        ConstContractInferenceAnalyzer.DIAGNOSTIC_ID,
        DiagnosticSeverity.Hidden);

    /// <summary>
    /// Reports an incompatible call to a source method.
    /// </summary>
    internal static readonly DiagnosticDescriptor SourceCallRequiresConst = Create(
        ConstMutationAnalyzer.SOURCE_CALL_DIAGNOSTIC_ID,
        DiagnosticSeverity.Error);

    /// <summary>
    /// Reports an unverifiable call to an external method.
    /// </summary>
    internal static readonly DiagnosticDescriptor ExternalCallRequiresConst = Create(
        ConstMutationAnalyzer.EXTERNAL_CALL_DIAGNOSTIC_ID,
        DiagnosticSeverity.Info);

    /// <summary>
    /// Reports an assignment, return, or mutable view that discards a const contract.
    /// </summary>
    internal static readonly DiagnosticDescriptor ConstEscapeNotAllowed = Create(
        ConstMutationAnalyzer.ESCAPE_DIAGNOSTIC_ID,
        DiagnosticSeverity.Error);

    /// <summary>
    /// Reports a const contract that weakens an inherited contract or conflicts with <c>[Mutable]</c>.
    /// </summary>
    internal static readonly DiagnosticDescriptor ConflictingConstContract = Create(
        ConstMutationAnalyzer.CONFLICTING_CONTRACT_DIAGNOSTIC_ID,
        DiagnosticSeverity.Error);

    /// <summary>
    /// Warns when <c>ConstDepth.DEPTH0</c> alone is applied to a by-value parameter.
    /// </summary>
    internal static readonly DiagnosticDescriptor DepthZeroOnByValueParameter = Create(
        ConstMutationAnalyzer.BY_VALUE_DEPTH_ZERO_DIAGNOSTIC_ID,
        DiagnosticSeverity.Warning);

    private static DiagnosticDescriptor Create(string id, DiagnosticSeverity severity)
    {
        return new(
            id,
            DiagnosticResources.Get($"{id}Title"),
            DiagnosticResources.Get($"{id}Message"),
            "Const",
            severity,
            isEnabledByDefault: true);
    }
}