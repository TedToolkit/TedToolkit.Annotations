// -----------------------------------------------------------------------
// <copyright file="Lifetime.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using System.Diagnostics.CodeAnalysis;

namespace TedToolkit.Annotations.Lifetime;

/// <summary>
/// Provides well-known lifetime source identifiers for <see cref="BorrowAttribute"/>.
/// </summary>
[SuppressMessage(
    "Naming",
    "CA1724:Type names should not match namespaces",
    Justification = "Intentional constant container for Lifetime.Static and Lifetime.This.")]
public static class Lifetime
{
    /// <summary>
    /// Identifies a process-wide or externally managed static lifetime that never dangles and must not be released by callers.
    /// </summary>
    public const string Static = "static";

    /// <summary>
    /// Identifies the containing instance (<see langword="this"/>) as the lifetime host of a borrowed value.
    /// </summary>
    public const string This = "this";
}