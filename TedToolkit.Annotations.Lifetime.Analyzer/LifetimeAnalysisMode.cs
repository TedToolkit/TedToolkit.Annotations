// -----------------------------------------------------------------------
// <copyright file="LifetimeAnalysisMode.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

namespace TedToolkit.Annotations.Analyzer;

/// <summary>
/// Configures the strictness of lifetime analysis.
/// </summary>
internal enum LifetimeAnalysisMode
{
    /// <summary>
    /// Lifetime diagnostics are disabled.
    /// </summary>
    Disabled = 0,

    /// <summary>
    /// Only resources involving explicit lifetime annotations or built-in contracts are analyzed.
    /// </summary>
    AnnotatedOnly = 1,

    /// <summary>
    /// Default mode: analyzes local and member lifetimes with built-in BCL contracts.
    /// </summary>
    Balanced = 2,

    /// <summary>
    /// Enforces full lifetime analysis without conservative exclusions.
    /// </summary>
    Strict = 3,
}