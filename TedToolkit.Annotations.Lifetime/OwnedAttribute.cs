// -----------------------------------------------------------------------
// <copyright file="OwnedAttribute.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

namespace TedToolkit.Annotations.Lifetime;

/// <summary>
/// Declares affine ownership or ownership transfer across a parameter, return value, field, or property boundary.
/// </summary>
/// <remarks>
/// An owned value must be released or transferred exactly once. Moving an owned value into an
/// <see cref="OwnedAttribute"/> target invalidates the previous owner. On delegate parameters,
/// <see cref="OwnedAttribute"/> indicates that the callback escapes the call and cannot capture short-lived locals.
/// <para>
/// By default (without explicit attributes), method returns and non-<c>Try*</c> <see langword="out"/> parameters
/// of managed resource types transfer ownership (<c>[return: Owned]</c> / <c>[Owned]</c>), <see langword="out"/>
/// parameters of <see cref="bool"/>-returning <c>Try*</c> or <c>[NotNullWhen(true)]</c> methods default to
/// <c>[Owned(true)]</c>, a single resource parameter paired with a <c>bool leaveOpen</c> parameter defaults to
/// <c>[Owned(nameof(leaveOpen), false)]</c>, and <see cref="ReleasedBy"/> automatically links the matching
/// release method parameter as a <see cref="ReleaseAttribute"/> sink.
/// </para>
/// </remarks>
[AttributeUsage(
    AttributeTargets.Parameter | AttributeTargets.ReturnValue | AttributeTargets.Field | AttributeTargets.Property,
    AllowMultiple = false,
    Inherited = false)]
public class OwnedAttribute : Attribute
{
    /// <summary>
    /// Initializes a new instance of the <see cref="OwnedAttribute"/> class for unconditional ownership or transfer.
    /// </summary>
    public OwnedAttribute()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="OwnedAttribute"/> class for an <see langword="out"/> parameter
    /// that transfers ownership only when the enclosing <see cref="bool"/>-returning method returns
    /// <paramref name="returnValue"/>.
    /// </summary>
    /// <param name="returnValue">The return value under which the <see langword="out"/> parameter receives ownership.</param>
    public OwnedAttribute(bool returnValue)
    {
        HasReturnCondition = true;
        ReturnValue = returnValue;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="OwnedAttribute"/> class for a parameter whose ownership transfer
    /// is controlled by another <see cref="bool"/> parameter (such as <c>leaveOpen</c>).
    /// </summary>
    /// <param name="conditionParameter">The name of the <see cref="bool"/> parameter controlling ownership transfer.</param>
    /// <param name="expectedValue">The value of <paramref name="conditionParameter"/> under which ownership transfers.</param>
    public OwnedAttribute(string conditionParameter, bool expectedValue)
    {
        ConditionParameter = conditionParameter;
        ExpectedValue = expectedValue;
    }

    /// <summary>
    /// Gets or sets an optional release method name for non-disposable rented resources.
    /// </summary>
    public string? ReleasedBy { get; set; }

    /// <summary>
    /// Gets a value indicating whether ownership depends on the method's <see cref="bool"/> return value.
    /// </summary>
    public bool HasReturnCondition { get; }

    /// <summary>
    /// Gets the <see cref="bool"/> return value that activates ownership transfer when
    /// <see cref="HasReturnCondition"/> is <see langword="true"/>.
    /// </summary>
    public bool ReturnValue { get; }

    /// <summary>
    /// Gets the name of the <see cref="bool"/> parameter that controls conditional ownership transfer, if any.
    /// </summary>
    public string? ConditionParameter { get; }

    /// <summary>
    /// Gets the expected value of <see cref="ConditionParameter"/> that activates ownership transfer.
    /// </summary>
    public bool ExpectedValue { get; }
}