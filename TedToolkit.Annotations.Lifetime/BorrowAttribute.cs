// -----------------------------------------------------------------------
// <copyright file="BorrowAttribute.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

namespace TedToolkit.Annotations.Lifetime;

/// <summary>
/// Declares a non-owning borrow whose lifetime is bound to one or more host sources.
/// </summary>
/// <remarks>
/// Multiple simultaneous borrows of the same host are permitted. While any borrow remains live under non-lexical
/// lifetime (NLL) analysis, the host cannot be released, moved, or overwritten. When applied to an instance
/// member return or property without explicit sources, the borrow defaults to <see cref="Lifetime.This"/>.
/// </remarks>
[AttributeUsage(
    AttributeTargets.ReturnValue
    | AttributeTargets.Property
    | AttributeTargets.Field
    | AttributeTargets.Parameter
    | AttributeTargets.Constructor,
    AllowMultiple = false,
    Inherited = false)]
public class BorrowAttribute : Attribute
{
    /// <summary>
    /// Initializes a new instance of the <see cref="BorrowAttribute"/> class with no explicit source names.
    /// </summary>
    public BorrowAttribute()
    {
        Sources = Array.Empty<string>();
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="BorrowAttribute"/> class bound to the specified host sources.
    /// </summary>
    /// <param name="sources">
    /// One or more parameter names, <see cref="Lifetime.This"/>, or <see cref="Lifetime.Static"/>.
    /// </param>
    public BorrowAttribute(params string[] sources)
    {
        Sources = sources ?? Array.Empty<string>();
    }

    /// <summary>
    /// Gets the host source identifiers that bound the borrowed value's lifetime.
    /// </summary>
    public IReadOnlyList<string> Sources { get; }
}