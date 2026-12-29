// -----------------------------------------------------------------------
// <copyright file="ConstAttribute.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

namespace TedToolkit.Annotations.Const;

/// <summary>
/// Declares that the annotated type, parameter, method, property, field, or return value does not mutate selected depths of an object graph.
/// </summary>
/// <param name="depths">The depths protected from mutation. Defaults to all 32 depths.</param>
/// <remarks>
/// <para>
/// Applied to a <see langword="class"/>, <see langword="struct"/>, <see langword="record"/>, or <see langword="interface"/>,
/// this contract applies by default to all instance methods and properties of that type (excluding constructors,
/// <see langword="init"/> accessors, and members marked <see cref="MutableAttribute"/>), and values of that type
/// inherit the contract at <see cref="ConstDepth.DEPTH1"/> and deeper unless opted out with <see cref="MutableAttribute"/>.
/// </para>
/// <para>
/// Applied to a parameter, <see cref="ConstDepth.DEPTH0"/> prevents reassignment of the parameter variable itself.
/// Each following depth protects one further field or property access: <see cref="ConstDepth.DEPTH1"/> protects a
/// direct member, and <see cref="ConstDepth.DEPTH2"/> protects a direct member's member.
/// </para>
/// <para>
/// Applied to an instance method, depths are relative to the current instance. <see cref="ConstDepth.DEPTH0"/>
/// protects direct fields and properties of <see langword="this"/>; <see cref="ConstDepth.DEPTH1"/> protects their
/// fields and properties; and each following depth adds one member access.
/// </para>
/// <para>
/// Applied to a static method or property, depths are relative to the static state of its declaring type.
/// <see cref="ConstDepth.DEPTH0"/> protects its direct static fields and properties, and each following depth
/// protects one further member access.
/// </para>
/// <para>
/// Applied to a property, this contract applies to both accessors unless an accessor has its own
/// <see cref="ConstAttribute"/>. In <c>strict</c> mode, an unannotated getter protects all depths and an unannotated
/// setter protects <see cref="ConstDepth.DEPTH1_OR_GREATER"/> (in the default <c>balanced</c> mode, unannotated getters
/// are treated as read-only at call sites without enforcing contracts on unannotated property bodies).
/// </para>
/// <para>
/// Applied to a field, this contract protects the object graph reachable through that field (use
/// <see cref="MutableAttribute"/> on a field to opt out of enclosing <c>[Const]</c> protection for caches or locks).
/// Applied to a return value (<c>[return: Const]</c>), callers inherit the const contract on the returned object and
/// methods returning protected mutable references must declare a compatible return contract.
/// </para>
/// <para>
/// Use <see cref="ConstDepth.DEPTH0_OR_GREATER"/> through <see cref="ConstDepth.DEPTH31_OR_GREATER"/> to protect a
/// depth and every deeper depth. Depth 31 (<see cref="ConstDepth.DEPTH31"/> /
/// <see cref="ConstDepth.DEPTH31_OR_GREATER"/>) represents depth 31 and all greater object-graph depths (<c>31+</c>),
/// so <see cref="ConstDepth.ALL"/> and <c>DEPTHn_OR_GREATER</c> protect unbounded object-graph depth. The bundled
/// analyzer reports writes to protected depths, rejects discarding const contracts when storing or returning protected
/// values, and requires compatible const contracts when protected receivers or values are passed to methods.
/// Incompatible source calls are errors; unverifiable external calls are informational diagnostics. Do not apply this
/// attribute to an <see langword="out"/> parameter because its value originates in the method rather than with the
/// caller. Static members may also be annotated. Overrides and interface implementations combine const contracts
/// declared by their base or interface members and parameters without weakening them.
/// </para>
/// <para>
/// In <c>balanced</c> and <c>strict</c> modes, <see langword="in"/> and <see langword="ref readonly"/> parameters default to
/// <c>[Const]</c> and standard read-only contract methods (<see cref="object.Equals(object?)"/>,
/// <see cref="object.GetHashCode"/>, <see cref="object.ToString"/>, and <c>CompareTo</c>) are treated as read-only at
/// call sites unless marked <see cref="MutableAttribute"/>.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [Const(ConstDepth.DEPTH0_OR_GREATER)]
/// public void Inspect([Const] Node node)
/// {
///     // node.Value = 1; // TAC300: parameter depth 1 is protected.
///     // Value = 1;      // TAC300: method depth 0 is protected.
/// }
/// </code>
/// </example>
[AttributeUsage(
    AttributeTargets.Class
    | AttributeTargets.Struct
    | AttributeTargets.Interface
    | AttributeTargets.Method
    | AttributeTargets.Property
    | AttributeTargets.Parameter
    | AttributeTargets.Field
    | AttributeTargets.ReturnValue,
    Inherited = false)]
public sealed class ConstAttribute(ConstDepth depths = ConstDepth.ALL) : Attribute
{
    /// <summary>
    /// Gets the object-graph depths protected from mutation.
    /// </summary>
    public ConstDepth Depths { get; } = depths;
}