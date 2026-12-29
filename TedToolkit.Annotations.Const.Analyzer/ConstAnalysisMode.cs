// -----------------------------------------------------------------------
// <copyright file="ConstAnalysisMode.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

namespace TedToolkit.Annotations.Analyzer;

/// <summary>
/// Configures the strictness of const analysis.
/// </summary>
internal enum ConstAnalysisMode
{
    /// <summary>
    /// Const diagnostics are disabled.
    /// </summary>
    Disabled = 0,

    /// <summary>
    /// Only explicit or inherited const contracts and local contracts are enforced; unverifiable external calls are not reported.
    /// </summary>
    AnnotatedOnly = 1,

    /// <summary>
    /// Default mode: enforces explicit or inherited const contracts, local contracts, and reports unverifiable external calls.
    /// Unannotated property bodies are not checked unless explicitly annotated.
    /// </summary>
    Balanced = 2,

    /// <summary>
    /// Enforces full const analysis including default contracts on unannotated property accessors.
    /// </summary>
    Strict = 3,
}