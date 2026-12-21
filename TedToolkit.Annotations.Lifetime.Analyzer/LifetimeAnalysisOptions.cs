// -----------------------------------------------------------------------
// <copyright file="LifetimeAnalysisOptions.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace TedToolkit.Annotations.Analyzer;

/// <summary>
/// Reads lifetime analyzer configuration from <c>.editorconfig</c> or MSBuild properties.
/// </summary>
internal static class LifetimeAnalysisOptions
{
    /// <summary>
    /// Gets or performs EDITORCONFIG_MODE_KEY.
    /// </summary>
    internal const string EDITORCONFIG_MODE_KEY = "tedtoolkit_lifetime_mode";

    /// <summary>
    /// Gets or performs MSBUILD_MODE_KEY.
    /// </summary>
    internal const string MSBUILD_MODE_KEY = "build_property.TedToolkitLifetimeMode";

    /// <summary>
    /// Gets the configured <see cref="LifetimeAnalysisMode"/> for <paramref name="tree"/>.
    /// Defaults to <see cref="LifetimeAnalysisMode.Balanced"/>.
    /// </summary>
    /// <param name="optionsProvider">The analyzer config options provider.</param>
    /// <param name="tree">An optional syntax tree for per-file <c>.editorconfig</c> overrides.</param>
    /// <returns>The effective analysis mode.</returns>
    internal static LifetimeAnalysisMode GetMode(AnalyzerConfigOptionsProvider optionsProvider, SyntaxTree? tree = null)
    {
        if (tree is not null
            && optionsProvider.GetOptions(tree).TryGetValue(EDITORCONFIG_MODE_KEY, out var treeValue)
            && TryParseMode(treeValue, out var treeMode))
        {
            return treeMode;
        }

        var global = optionsProvider.GlobalOptions;
        if (global.TryGetValue(EDITORCONFIG_MODE_KEY, out var value)
            && TryParseMode(value, out var mode))
        {
            return mode;
        }

        if (global.TryGetValue(MSBUILD_MODE_KEY, out value)
            && TryParseMode(value, out mode))
        {
            return mode;
        }

        return LifetimeAnalysisMode.Balanced;
    }

    private static bool TryParseMode(string? value, out LifetimeAnalysisMode mode)
    {
        switch (value?.Trim().ToUpperInvariant())
        {
            case "DISABLED":
                mode = LifetimeAnalysisMode.Disabled;
                return true;

            case "ANNOTATED_ONLY":
                mode = LifetimeAnalysisMode.AnnotatedOnly;
                return true;

            case "BALANCED":
                mode = LifetimeAnalysisMode.Balanced;
                return true;

            case "STRICT":
                mode = LifetimeAnalysisMode.Strict;
                return true;

            default:
                mode = LifetimeAnalysisMode.Balanced;
                return false;
        }
    }
}