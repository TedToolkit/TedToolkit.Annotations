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
    /// <param name="state">The current lifetime object store.</param>
    /// <param name="created">The created lifetime object when matched.</param>
    /// <returns><see langword="true"/> when the construction creates a conditional borrow wrapper.</returns>
    internal static bool TryCreateLeaveOpenBorrow(
        ISymbol targetSymbol,
        IObjectCreationOperation creation,
        Location creationLocation,
        LifetimeObjectStore state,
        out LifetimeObject created)
    {
        if (creation.Constructor is null)
        {
            created = null!;
            return false;
        }

        foreach (var arg in creation.Arguments)
        {
            if (arg.Parameter is null)
            {
                continue;
            }

            if (LifetimeContractSemantics.TryGetOwnedSpec(arg.Parameter, out var ownedSpec)
                && ownedSpec.ConditionParameter is not null
                && !LifetimeContractSemantics.EvaluateParameterCondition(
                    invocation: null,
                    creation,
                    ownedSpec.ConditionParameter,
                    ownedSpec.ExpectedValue,
                    creation.Constructor))
            {
                var borrowSpec = new LifetimeContractSemantics.BorrowSpec([arg.Parameter.Name,]);
                created = CreateBorrowObject(
                    targetSymbol,
                    creationLocation,
                    creation.Constructor,
                    borrowSpec,
                    creation.Constructor,
                    creation.Arguments,
                    instance: null,
                    state,
                    isConditionalBorrow: true,
                    isOwnedWrapper: true);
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
    /// <param name="state">The current lifetime object store.</param>
    /// <param name="isConditionalBorrow">Whether this borrow arises from a conditional <c>leaveOpen</c> contract.</param>
    /// <param name="isOwnedWrapper">Whether the created object itself requires disposal.</param>
    /// <returns>The created <see cref="LifetimeObject"/>.</returns>
    internal static LifetimeObject CreateBorrowObject(
        ISymbol targetSymbol,
        Location borrowLocation,
        ISymbol annotatedSymbol,
        in LifetimeContractSemantics.BorrowSpec spec,
        IMethodSymbol? method,
        in ImmutableArray<IArgumentOperation> arguments,
        IOperation? instance,
        LifetimeObjectStore state,
        bool isConditionalBorrow = false,
        bool isOwnedWrapper = false)
    {
        var isInstanceMember = annotatedSymbol switch
        {
            IMethodSymbol m => !m.IsStatic && m.MethodKind != MethodKind.Constructor,
            IPropertySymbol p => !p.IsStatic,
            IFieldSymbol f => !f.IsStatic,
            _ => false,
        };

        var sources = LifetimeContractSemantics.ResolveBorrowSources(spec, isInstanceMember);
        var isStatic = sources.Contains(LifetimeContractSemantics.STATIC_SOURCE, StringComparer.Ordinal);
        var isAnnotated = isConditionalBorrow
            || LifetimeContractSemantics.HasBorrowAttribute(annotatedSymbol)
            || BuiltInContracts.IsBuiltInThisBorrow(annotatedSymbol)
            || BuiltInContracts.IsStaticSentinelMember(annotatedSymbol);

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

        foreach (var source in sources)
        {
            IOperation? hostOp = null;
            if (string.Equals(source, LifetimeContractSemantics.THIS_SOURCE, StringComparison.Ordinal))
            {
                hostOp = instance;
            }
            else if (method is not null)
            {
                var param = method.Parameters.FirstOrDefault(p => string.Equals(p.Name, source, StringComparison.Ordinal));
                if (param is not null)
                {
                    hostOp = arguments.FirstOrDefault(a => SymbolEqualityComparer.Default.Equals(a.Parameter, param))?.Value;
                }
            }

            if (hostOp is null)
            {
                continue;
            }

            var hostObj = EnsureHostTracked(hostOp, state);
            if (hostObj is null)
            {
                continue;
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

        return borrowObj;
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

        var symbol = LifetimeContractSemantics.GetReferencedSymbol(state.Resolve(hostOp));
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