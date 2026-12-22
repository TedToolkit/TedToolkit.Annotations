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
/// lifetime (NLL) analysis, the host cannot be released, moved, or overwritten.
/// <list type="bullet">
/// <item><description>On a <see langword="class"/>, <see langword="struct"/>, or <see langword="interface"/>, marks every instance of that type as a borrowed view by default when returned, exposed as a property/field, or produced via <see langword="out"/>.</description></item>
/// <item><description>On a parameter, marks that the parameter's lifetime flows into the return value, constructed instance, or <c>[Borrow] out</c> parameter.</description></item>
/// <item><description>On an instance member return, <see langword="out"/> parameter, field, or property without <c>[Borrow]</c> input parameters, defaults to borrowing from <see langword="this"/>.</description></item>
/// <item><description>On a parameterless <see langword="static"/> member or when <see cref="Static"/> is <see langword="true"/>, marks a process-wide static borrow that never dangles.</description></item>
/// <item><description>On a <see langword="static"/> method or constructor with a single candidate host input parameter and no explicit <c>[Borrow]</c> parameters, automatically elides and binds to that parameter.</description></item>
/// </list>
/// </remarks>
[AttributeUsage(
    AttributeTargets.Class
    | AttributeTargets.Struct
    | AttributeTargets.Interface
    | AttributeTargets.ReturnValue
    | AttributeTargets.Property
    | AttributeTargets.Field
    | AttributeTargets.Parameter,
    AllowMultiple = false,
    Inherited = false)]
public class BorrowAttribute : Attribute
{
    /// <summary>
    /// Gets or sets a value indicating whether the borrowed resource has a process-wide static lifetime
    /// that never dangles and must not be released.
    /// </summary>
    public bool Static { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether an instance method return or <see langword="out"/> parameter
    /// also borrows from <see langword="this"/> in addition to any <c>[Borrow]</c> input parameters.
    /// </summary>
    public bool IncludeThis { get; set; }
}