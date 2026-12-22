// -----------------------------------------------------------------------
// <copyright file="AsyncDisposeTracker.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using TedToolkit.Annotations.Analyzer.Lifetime.Contracts;
using TedToolkit.Annotations.Analyzer.Lifetime.Model;

namespace TedToolkit.Annotations.Analyzer.Lifetime.Analysis.Local;

/// <summary>
/// Tracks whether <c>DisposeAsync()</c> results (<c>ValueTask</c>) are awaited, waited on, or returned (<c>TAL007</c>).
/// </summary>
internal static class AsyncDisposeTracker
{
    /// <summary>
    /// Associates a local variable with a pending <c>DisposeAsync()</c> call if <paramref name="initializer"/> originates from one.
    /// </summary>
    /// <param name="state">The current lifetime object store.</param>
    /// <param name="contract">The compilation's disposal contract.</param>
    /// <param name="local">The local variable receiving the result.</param>
    /// <param name="initializer">The assigned expression.</param>
    internal static void RegisterResult(
        LifetimeObjectStore state,
        DisposableContract contract,
        ILocalSymbol local,
        IOperation? initializer)
    {
        if (!TryResolveTarget(state, contract, initializer, out var resource))
        {
            return;
        }

        state.SetAsyncDisposeResult(local, resource);
    }

    /// <summary>
    /// Marks a pending <c>DisposeAsync()</c> call as observed when returned directly from a method.
    /// </summary>
    /// <param name="state">The current lifetime object store.</param>
    /// <param name="contract">The compilation's disposal contract.</param>
    /// <param name="returnedValue">The returned expression.</param>
    internal static void ObserveInlineReturn(
        LifetimeObjectStore state,
        DisposableContract contract,
        IOperation returnedValue)
    {
        if (!TryResolveTarget(state, contract, returnedValue, out var resource))
        {
            return;
        }

        resource.ObserveAsyncDispose();
    }

    /// <summary>
    /// Determines whether an asynchronous disposal invocation is immediately awaited, returned, or waited on inline.
    /// </summary>
    /// <param name="operation">The <c>DisposeAsync()</c> invocation.</param>
    /// <returns><see langword="true"/> if the result is observed inline.</returns>
    internal static bool IsObservedInline(IInvocationOperation operation)
    {
        for (var current = operation.Parent; current is not null; current = current.Parent)
        {
            switch (current)
            {
                case IAwaitOperation:
                case IReturnOperation:
                    return true;

                case IInvocationOperation { TargetMethod.Name: "GetResult" or "Wait", }:
                    return true;

                case IInvocationOperation { TargetMethod.Name: "ConfigureAwait" or "AsTask" or "Preserve" or "GetAwaiter", }:
                    continue;

                default:
                    return false;
            }
        }

        return false;
    }

    private static bool TryResolveTarget(
        LifetimeObjectStore state,
        DisposableContract contract,
        IOperation? expression,
        out LifetimeObject resource)
    {
        var current = state.Resolve(expression);
        while (current is IInvocationOperation
            {
                TargetMethod.Name: "ConfigureAwait" or "AsTask" or "Preserve",
                Instance: { } inner,
            })
        {
            current = state.Resolve(inner);
        }

        if (current is IInvocationOperation invocation
            && contract.IsAsynchronousRelease(invocation.TargetMethod)
            && LifetimeOperationHelpers.GetReferencedSymbol(invocation.Instance) is { } instanceSym
            && state.TryGet(instanceSym, out resource))
        {
            return true;
        }

        resource = null!;
        return false;
    }
}