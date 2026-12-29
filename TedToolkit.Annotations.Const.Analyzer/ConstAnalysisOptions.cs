// -----------------------------------------------------------------------
// <copyright file="ConstAnalysisOptions.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace TedToolkit.Annotations.Analyzer;

/// <summary>
/// Reads const analyzer configuration from <c>.editorconfig</c> or MSBuild properties.
/// </summary>
internal static class ConstAnalysisOptions
{
    /// <summary>
    /// Defines the <c>.editorconfig</c> key for configuring const analysis mode.
    /// </summary>
    internal const string EDITORCONFIG_MODE_KEY = "tedtoolkit_const_mode";

    /// <summary>
    /// Defines the MSBuild property key for configuring const analysis mode.
    /// </summary>
    internal const string MSBUILD_MODE_KEY = "build_property.TedToolkitConstMode";

    /// <summary>
    /// Defines the legacy MSBuild property name for enabling or disabling const analysis.
    /// </summary>
    internal const string ENABLE_CONST_ANALYSIS_PROPERTY_NAME = "build_property.TedToolkitEnableConstAnalysis";

    /// <summary>
    /// Gets the configured <see cref="ConstAnalysisMode"/> for <paramref name="tree"/>.
    /// Defaults to <see cref="ConstAnalysisMode.Balanced"/>.
    /// </summary>
    /// <param name="optionsProvider">The analyzer config options provider.</param>
    /// <param name="tree">An optional syntax tree for per-file <c>.editorconfig</c> overrides.</param>
    /// <returns>The effective analysis mode.</returns>
    internal static ConstAnalysisMode GetMode(AnalyzerConfigOptionsProvider optionsProvider, SyntaxTree? tree = null)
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

        if (global.TryGetValue(ENABLE_CONST_ANALYSIS_PROPERTY_NAME, out value)
            && bool.TryParse(value, out var enabled))
        {
            return enabled ? ConstAnalysisMode.Strict : ConstAnalysisMode.Disabled;
        }

        return ConstAnalysisMode.Balanced;
    }

    private static bool TryParseMode(string? value, out ConstAnalysisMode mode)
    {
        switch (value?.Trim().ToUpperInvariant())
        {
            case "DISABLED":
                mode = ConstAnalysisMode.Disabled;
                return true;

            case "ANNOTATED_ONLY":
            case "ANNOTATEDONLY":
                mode = ConstAnalysisMode.AnnotatedOnly;
                return true;

            case "BALANCED":
                mode = ConstAnalysisMode.Balanced;
                return true;

            case "STRICT":
                mode = ConstAnalysisMode.Strict;
                return true;

            default:
                mode = ConstAnalysisMode.Balanced;
                return false;
        }
    }
}