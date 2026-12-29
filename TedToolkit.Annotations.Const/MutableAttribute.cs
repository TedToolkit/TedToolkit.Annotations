// -----------------------------------------------------------------------
// <copyright file="MutableAttribute.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

namespace TedToolkit.Annotations.Const;

/// <summary>
/// Marks a field as logically mutable (like C++ <c>mutable</c>), or explicitly opts a member, parameter, or return value out of default <see cref="ConstAttribute"/> protection.
/// </summary>
/// <remarks>
/// Use this attribute on internal auxiliary fields such as lazy caches, synchronization locks, or read counters that
/// may be mutated inside logically read-only <see cref="ConstAttribute"/> methods without violating logical constness.
/// When applied to a method, property, parameter, or return value, it acts as an explicit opt-out from type-level
/// <see cref="ConstAttribute"/> or default read-only conventions (such as <see langword="in"/> /
/// <see langword="ref readonly"/> parameters or <c>ToString</c>/<c>Equals</c>/<c>GetHashCode</c>/<c>CompareTo</c>).
/// Do not combine <see cref="MutableAttribute"/> with <see cref="ConstAttribute"/> on the same declaration, and do not
/// weaken an inherited <see cref="ConstAttribute"/> contract.
/// </remarks>
[AttributeUsage(
    AttributeTargets.Method
    | AttributeTargets.Property
    | AttributeTargets.Parameter
    | AttributeTargets.Field
    | AttributeTargets.ReturnValue,
    Inherited = false)]
public sealed class MutableAttribute : Attribute;