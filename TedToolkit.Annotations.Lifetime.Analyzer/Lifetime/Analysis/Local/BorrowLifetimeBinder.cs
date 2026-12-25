// -----------------------------------------------------------------------
// <copyright file="BorrowLifetimeBinder.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using TedToolkit.Annotations.Analyzer.Lifetime.Contracts;
using TedToolkit.Annotations.Analyzer.Lifetime.Diagnostics;
using TedToolkit.Annotations.Analyzer.Lifetime.Model;

namespace TedToolkit.Annotations.Analyzer.Lifetime.Analysis.Local;

/// <summary>
/// Binds non-owning borrows to their host lifetimes and validates NLL borrow windows before host mutation.
/// </summary>
internal static class BorrowLifetimeBinder
{
    /// <summary>
    /// Attempts to bind a <c>leaveOpen: true</c> wrapper construction as an owned wrapper borrowing its underlying stream.
    /// </summary>
    /// <param name="targetSymbol">The target variable symbol.</param>
    /// <param name="creation">The object creation operation.</param>
    /// <param name="creationLocation">The creation source location.</param>
    /// <param name="contract">The compilation's disposal contract.</param>
    /// <param name="state">The current lifetime object store.</param>
    /// <param name="created">The created lifetime object when matched.</param>
    /// <returns><see langword="true"/> when the construction creates a conditional borrow wrapper.</returns>
    internal static bool TryCreateLeaveOpenBorrow(
        ISymbol targetSymbol,
        IObjectCreationOperation creation,
        Location creationLocation,
        DisposableContract contract,
        LifetimeObjectStore state,
        out LifetimeObject created)
    {
        if (creation.Constructor is null)
        {
            created = null!;
            return false;
        }

        return TryCreateLeaveOpenBorrowCore(
            targetSymbol,
            creation.Constructor,
            creation.Arguments,
            invocation: null,
            creation,
            creationLocation,
            contract,
            state,
            out created);
    }

    /// <summary>
    /// Attempts to bind a <c>leaveOpen: true</c> wrapper factory call as an owned wrapper borrowing its underlying stream.
    /// </summary>
    /// <param name="targetSymbol">The target variable symbol.</param>
    /// <param name="invocation">The factory invocation operation.</param>
    /// <param name="creationLocation">The creation source location.</param>
    /// <param name="contract">The compilation's disposal contract.</param>
    /// <param name="state">The current lifetime object store.</param>
    /// <param name="created">The created lifetime object when matched.</param>
    /// <returns><see langword="true"/> when the invocation creates a conditional borrow wrapper.</returns>
    internal static bool TryCreateLeaveOpenBorrow(
        ISymbol targetSymbol,
        IInvocationOperation invocation,
        Location creationLocation,
        DisposableContract contract,
        LifetimeObjectStore state,
        out LifetimeObject created)
    {
        return TryCreateLeaveOpenBorrowCore(
            targetSymbol,
            invocation.TargetMethod,
            invocation.Arguments,
            invocation,
            creation: null,
            creationLocation,
            contract,
            state,
            out created);
    }

    private static bool TryCreateLeaveOpenBorrowCore(
        ISymbol targetSymbol,
        IMethodSymbol method,
        in ImmutableArray<IArgumentOperation> arguments,
        IInvocationOperation? invocation,
        IObjectCreationOperation? creation,
        Location creationLocation,
        DisposableContract contract,
        LifetimeObjectStore state,
        out LifetimeObject created)
    {
        foreach (var arg in arguments)
        {
            if (arg.Parameter is null)
            {
                continue;
            }

            if (LifetimeContractSemantics.TryGetEffectiveOwnedSpec(arg.Parameter, contract, out var ownedSpec, out var isExplicitOrBuiltIn)
                && ownedSpec.ConditionParameter is not null
                && !LifetimeContractSemantics.EvaluateParameterCondition(
                    invocation,
                    creation,
                    ownedSpec.ConditionParameter,
                    ownedSpec.ExpectedValue,
                    method))
            {
                created = CreateBorrowObject(
                    targetSymbol,
                    creationLocation,
                    method,
                    default,
                    method,
                    arguments,
                    invocation?.Instance,
                    contract,
                    state,
                    isConditionalBorrow: true,
                    isOwnedWrapper: true,
                    explicitSourceParameters: [arg.Parameter,],
                    isAnnotatedOverride: isExplicitOrBuiltIn);
                return true;
            }
        }

        created = null!;
        return false;
    }

    /// <summary>
    /// Creates a borrowed (or owned-wrapper) <see cref="LifetimeObject"/> bound to its resolved host sources.
    /// </summary>
    /// <param name="targetSymbol">The target variable symbol.</param>
    /// <param name="borrowLocation">The borrow creation location.</param>
    /// <param name="annotatedSymbol">The invoked method, constructor, property, or field.</param>
    /// <param name="spec">The parsed borrow specification.</param>
    /// <param name="method">The method or constructor supplying named parameters, if any.</param>
    /// <param name="arguments">The call arguments.</param>
    /// <param name="instance">The receiver instance expression, if any.</param>
    /// <param name="contract">The compilation's disposal contract.</param>
    /// <param name="state">The current lifetime object store.</param>
    /// <param name="isConditionalBorrow">Whether this borrow arises from a conditional <c>leaveOpen</c> contract.</param>
    /// <param name="isOwnedWrapper">Whether the created object itself requires disposal.</param>
    /// <param name="explicitSourceParameters">Optional explicit source parameters (e.g., for conditional <c>leaveOpen</c>).</param>
    /// <param name="isAnnotatedOverride">Optional override for whether the borrow counts as annotated in <c>annotated_only</c> mode.</param>
    /// <returns>The created <see cref="LifetimeObject"/>.</returns>
    internal static LifetimeObject CreateBorrowObject(
        ISymbol targetSymbol,
        Location borrowLocation,
        ISymbol annotatedSymbol,
        in LifetimeContractSemantics.BorrowSpec spec,
        IMethodSymbol? method,
        in ImmutableArray<IArgumentOperation> arguments,
        IOperation? instance,
        DisposableContract contract,
        LifetimeObjectStore state,
        bool isConditionalBorrow = false,
        bool isOwnedWrapper = false,
        in ImmutableArray<IParameterSymbol> explicitSourceParameters = default,
        bool? isAnnotatedOverride = null)
    {
        var borrowedParams = explicitSourceParameters;
        if (borrowedParams.IsDefault)
        {
            borrowedParams = method is not null
                ? LifetimeDefaults.ResolveBorrowSourceParameters(method, contract, out _)
                : ImmutableArray<IParameterSymbol>.Empty;
        }

        var isInstanceMember = annotatedSymbol switch
        {
            IMethodSymbol m => !m.IsStatic && m.MethodKind != MethodKind.Constructor,
            IPropertySymbol p => !p.IsStatic,
            IFieldSymbol f => !f.IsStatic,
            IParameterSymbol => method is { IsStatic: false, MethodKind: not MethodKind.Constructor, },
            _ => false,
        };

        var isStatic = spec.IsStatic
            || annotatedSymbol is IPropertySymbol { IsStatic: true, }
            || annotatedSymbol is IFieldSymbol { IsStatic: true, }
            || (annotatedSymbol is IMethodSymbol { IsStatic: true, } staticMethod
                && !staticMethod.Parameters.Any(p => p.RefKind != RefKind.Out))
            || (annotatedSymbol is IParameterSymbol { RefKind: RefKind.Out, }
                && method is { IsStatic: true, }
                && method.Parameters.All(p => p.RefKind == RefKind.Out));

        var isAnnotated = isAnnotatedOverride
            ?? (isConditionalBorrow
                || borrowedParams.Length > 0
                || LifetimeContractSemantics.HasBorrowAttribute(annotatedSymbol)
                || BuiltInContracts.IsBuiltInThisBorrow(annotatedSymbol)
                || BuiltInContracts.IsStaticSentinelMember(annotatedSymbol));

        var borrowObj = state.Create(
            targetSymbol,
            borrowLocation,
            isUsing: isOwnedWrapper && targetSymbol is ILocalSymbol local && state.IsUsingLocal(local),
            isBorrowed: !isStatic && !isOwnedWrapper,
            isStaticBorrow: isStatic,
            isFromAnnotatedOrBuiltIn: isAnnotated);

        if (isStatic)
        {
            return borrowObj;
        }

        var hasBorrowedExtensionReceiver = LifetimeContractSemantics.HasBorrowedExtensionReceiver(annotatedSymbol)
            || (method is not null && LifetimeContractSemantics.HasBorrowedExtensionReceiver(method));

        if (isInstanceMember && (spec.IncludeThis || hasBorrowedExtensionReceiver || borrowedParams.Length == 0) && instance is not null)
        {
            BindHostOperation(instance, borrowObj, borrowLocation, state);
        }

        foreach (var param in borrowedParams)
        {
            var hostOp = arguments.FirstOrDefault(a => SymbolEqualityComparer.Default.Equals(a.Parameter, param))?.Value;
            if (hostOp is not null)
            {
                BindHostOperation(hostOp, borrowObj, borrowLocation, state);
            }
        }

        return borrowObj;
    }

    private static void BindHostOperation(
        IOperation hostOp,
        LifetimeObject borrowObj,
        Location borrowLocation,
        LifetimeObjectStore state)
    {
        var hostObj = EnsureHostTracked(hostOp, state);
        if (hostObj is null)
        {
            return;
        }

        borrowObj.AddBorrowHost(
            hostObj.Identity,
            hostObj.Symbol,
            hostObj.Symbol is ILocalSymbol,
            borrowLocation);
        foreach (var transitiveHost in hostObj.BorrowHosts)
        {
            borrowObj.AddBorrowHost(
                transitiveHost.HostIdentity,
                transitiveHost.HostSymbol,
                transitiveHost.HostIsLocal,
                borrowLocation);
        }
    }

    /// <summary>
    /// Verifies that no live borrow of <paramref name="host"/> outlives <paramref name="mutationOp"/>.
    /// </summary>
    /// <param name="host">The host being released, moved, or overwritten.</param>
    /// <param name="mutationOp">The mutating operation.</param>
    /// <param name="mutationLocation">The source location to report.</param>
    /// <param name="state">The current lifetime object store.</param>
    /// <param name="liveness">The NLL liveness analyzer.</param>
    /// <param name="diagnostics">The diagnostic reporter.</param>
    internal static void CheckHostBorrowsBeforeMutation(
        LifetimeObject host,
        IOperation mutationOp,
        Location mutationLocation,
        LifetimeObjectStore state,
        NllBorrowLiveness? liveness,
        LifetimeDiagnosticReporter diagnostics)
    {
        if (liveness is null)
        {
            return;
        }

        foreach (var pair in state.GetBindings())
        {
            var borrowSym = pair.Key;
            var borrowObj = pair.Value;
            if (borrowObj.IsStaticBorrow)
            {
                continue;
            }

            foreach (var hostEntry in borrowObj.BorrowHosts)
            {
                if (hostEntry.HostIdentity != host.Identity)
                {
                    continue;
                }

                if (liveness.TryGetLiveUseAfter(mutationOp, borrowSym, out var nextUseLocation))
                {
                    diagnostics.ReportBorrowViolation(
                        mutationLocation,
                        borrowSym.Name,
                        host.Symbol.Name,
                        hostEntry.BorrowLocation,
                        nextUseLocation);
                }
            }
        }
    }

    private static LifetimeObject? EnsureHostTracked(IOperation hostOp, LifetimeObjectStore state)
    {
        if (state.TryResolveLifetimeObject(hostOp, out var existing))
        {
            return existing;
        }

        var resolvedHost = state.Resolve(hostOp);
        if (resolvedHost is IPropertyReferenceOperation { Property.IsStatic: false, Instance: { } propInstance, }
            && state.TryResolveLifetimeObject(propInstance, out var instanceHost))
        {
            return instanceHost;
        }

        var symbol = LifetimeOperationHelpers.GetReferencedSymbol(resolvedHost);
        if (symbol is null)
        {
            return null;
        }

        // Non-disposable hosts (like Buffer) can be borrowed from; track them lazily without requiring release.
        var hostObj = state.Create(
            symbol,
            symbol.Locations.FirstOrDefault() ?? hostOp.Syntax.GetLocation(),
            isUsing: symbol is ILocalSymbol local && state.IsUsingLocal(local),
            isBorrowed: symbol is IParameterSymbol,
            isStaticBorrow: false,
            isFromAnnotatedOrBuiltIn: true,
            requiresRelease: false);
        state.Set(symbol, hostObj);
        return hostObj;
    }
}