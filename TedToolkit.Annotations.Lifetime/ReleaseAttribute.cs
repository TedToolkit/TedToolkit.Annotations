// -----------------------------------------------------------------------
// <copyright file="ReleaseAttribute.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

namespace TedToolkit.Annotations.Lifetime;

/// <summary>
/// Marks a method as a disposal/release hook or a parameter as a terminal release sink.
/// </summary>
/// <remarks>
/// Apply to <see langword="virtual"/> or <see langword="abstract"/> template hooks invoked by
/// <c>Dispose</c>/<c>DisposeAsync</c> (such as <c>Exit()</c> or <c>ExitAsync()</c>), to non-disposable instance
/// release methods (such as <c>Close()</c>), or to parameters that finalize rented resources.
/// Placing <see cref="ReleaseAttribute"/> on an instance method makes the declaring type a managed resource type
/// that follows the same ownership and borrowing defaults as <see cref="System.IDisposable"/>.
/// </remarks>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Parameter, AllowMultiple = false, Inherited = true)]
public class ReleaseAttribute : Attribute;