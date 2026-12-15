// -----------------------------------------------------------------------
// <copyright file="ReleaseMethodAttribute.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

namespace TedToolkit.Annotations.Ownership;

/// <summary>
/// Marks an instance method as a release method invoked by the containing type's disposal lifecycle.
/// Apply this attribute to <see langword="virtual"/> or <see langword="abstract"/> disposal template hooks
/// (such as <c>Exit()</c> or <c>ExitAsync()</c>) so overrides in derived types satisfy owned-member release
/// analysis across assembly boundaries.
/// </summary>
[AttributeUsage(AttributeTargets.Method, Inherited = true, AllowMultiple = false)]
public class ReleaseMethodAttribute : Attribute;