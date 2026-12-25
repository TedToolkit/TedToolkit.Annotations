// -----------------------------------------------------------------------
// <copyright file="OwnedMemberLifetimeAnalysis.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using System.Collections.Concurrent;
using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using TedToolkit.Annotations.Analyzer.Lifetime.Contracts;

namespace TedToolkit.Annotations.Analyzer.Lifetime.Analysis.Members;

/// <summary>
/// Verifies that owned fields, auto-properties, and primary-constructor parameters are released exactly once by their containing type.
/// </summary>
internal static class OwnedMemberLifetimeAnalysis
{
    /// <summary>
    /// Registers symbol, operation-block, and compilation-end actions for type-level owned member analysis.
    /// </summary>
    /// <param name="context">The compilation start analysis context.</param>
    /// <param name="contract">The compilation's disposal contract.</param>
    internal static void Register(
        CompilationStartAnalysisContext context,
        DisposableContract contract)
    {
        var optionsProvider = context.Options.AnalyzerConfigOptionsProvider;
        var states = new ConcurrentDictionary<INamedTypeSymbol, OwnedMemberTypeState>(SymbolEqualityComparer.Default);
        var hierarchyCalls = new ConcurrentDictionary<IMethodSymbol, ConcurrentBag<IMethodSymbol>>(
            SymbolEqualityComparer.Default);

        context.RegisterSymbolAction(
            symbolContext =>
            {
                if (symbolContext.Symbol is not INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct, } type)
                {
                    return;
                }

                var mode = LifetimeAnalysisOptions.GetMode(optionsProvider, type.Locations.FirstOrDefault()?.SourceTree);
                if (mode == LifetimeAnalysisMode.Disabled)
                {
                    return;
                }

                states.GetOrAdd(type.OriginalDefinition, original => new(original, contract, mode));
            },
            SymbolKind.NamedType);

        context.RegisterOperationBlockAction(blockContext =>
        {
            var containingType = blockContext.OwningSymbol?.ContainingType?.OriginalDefinition;
            if (containingType is not { TypeKind: TypeKind.Class or TypeKind.Struct, })
            {
                return;
            }

            var tree = blockContext.OperationBlocks.FirstOrDefault()?.Syntax.SyntaxTree
                ?? containingType.Locations.FirstOrDefault()?.SourceTree;
            var mode = LifetimeAnalysisOptions.GetMode(optionsProvider, tree);
            if (mode == LifetimeAnalysisMode.Disabled)
            {
                return;
            }

            var state = states.GetOrAdd(containingType, original => new(original, contract, mode));
            state.Analyze(blockContext);

            if (blockContext.OwningSymbol is not IMethodSymbol { IsStatic: false, MethodKind: MethodKind.Ordinary, } method)
            {
                return;
            }

            CollectHierarchyCalls(method, containingType, blockContext.OperationBlocks, hierarchyCalls);
        });

        context.RegisterCompilationEndAction(compilationEndContext =>
        {
            foreach (var state in states.Values)
            {
                state.Report(compilationEndContext.ReportDiagnostic, hierarchyCalls);
            }
        });
    }

    /// <summary>
    /// Resolves a field, property, or constructor parameter belonging to the current instance of <paramref name="ownerType"/>.
    /// </summary>
    /// <param name="operation">The operation to inspect.</param>
    /// <param name="ownerType">The owning type.</param>
    /// <param name="member">The resolved member symbol when matched.</param>
    /// <returns><see langword="true"/> if <paramref name="operation"/> references a current-instance member.</returns>
    internal static bool TryGetCurrentInstanceMember(
        IOperation? operation,
        INamedTypeSymbol ownerType,
        out ISymbol? member)
    {
        switch (operation)
        {
            case IFieldReferenceOperation fieldReference when
                LifetimeOperationHelpers.IsCurrentInstanceReference(fieldReference.Instance, ownerType):
                member = fieldReference.Field;
                return true;

            case IPropertyReferenceOperation propertyReference when
                LifetimeOperationHelpers.IsCurrentInstanceReference(propertyReference.Instance, ownerType):
                member = propertyReference.Property;
                return true;

            case IParameterReferenceOperation parameterReference when
                parameterReference.Parameter.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.Constructor, } ctor
                && SymbolEqualityComparer.Default.Equals(ctor.ContainingType.OriginalDefinition, ownerType):
                member = parameterReference.Parameter;
                return true;

            case IConditionalAccessInstanceOperation conditionalAccess:
                return TryGetCurrentInstanceMember(
                    LifetimeOperationHelpers.GetConditionalAccessReceiver(conditionalAccess),
                    ownerType,
                    out member);

            case IInvocationOperation invocation when
                (LifetimeOperationHelpers.IsInterlockedExchange(invocation)
                    && LifetimeOperationHelpers.IsNullOrDefaultOperation(invocation.Arguments[1].Value))
                || LifetimeOperationHelpers.IsVolatileRead(invocation):
                return TryGetCurrentInstanceMember(invocation.Arguments[0].Value, ownerType, out member);

            case IInvocationOperation invocation when
                LifetimeOperationHelpers.TryUnwrapConfiguredAsyncDisposable(invocation, out var asyncDisposableSource):
                return TryGetCurrentInstanceMember(asyncDisposableSource, ownerType, out member);

            case IConversionOperation conversion:
                return TryGetCurrentInstanceMember(conversion.Operand, ownerType, out member);

            default:
                member = null;
                return false;
        }
    }

    /// <summary>
    /// Determines whether <paramref name="method"/> releases an owned member (sync/async dispose or <c>[Release]</c>).
    /// </summary>
    /// <param name="method">The invoked method.</param>
    /// <param name="contract">The disposal contract.</param>
    /// <returns><see langword="true"/> if the method acts as a release call.</returns>
    internal static bool IsReleaseInvocation(IMethodSymbol method, DisposableContract contract)
    {
        return contract.IsSynchronousRelease(method)
            || contract.IsAsynchronousRelease(method)
            || LifetimeContractSemantics.IsReleaseMethod(method)
            || LifetimeContractSemantics.HasReleaseExtensionReceiver(method)
            || LifetimeContractSemantics.TryGetTransferredExtensionReceiver(method, out _);
    }

    /// <summary>
    /// Determines whether accessing <paramref name="property"/> releases an owned extension receiver.
    /// </summary>
    /// <param name="property">The accessed property.</param>
    /// <returns><see langword="true"/> if the property acts as a release call.</returns>
    internal static bool IsReleaseProperty(IPropertySymbol property)
    {
        return LifetimeContractSemantics.HasReleaseExtensionReceiver(property)
            || LifetimeContractSemantics.TryGetTransferredExtensionReceiver(property, out _);
    }

    /// <summary>
    /// Returns all call arguments whose parameter transfers or releases ownership.
    /// </summary>
    /// <param name="operation">The invocation operation.</param>
    /// <returns>The releasing arguments.</returns>
    internal static IEnumerable<IArgumentOperation> GetReleasedArguments(IInvocationOperation operation)
    {
        return operation.Arguments.Where(arg =>
            arg.Parameter is not null
            && (LifetimeContractSemantics.IsTransferredInput(arg.Parameter)
                || LifetimeContractSemantics.IsReleaseParameter(arg.Parameter)));
    }

    /// <summary>
    /// Determines whether <paramref name="derivedType"/> derives from or equals <paramref name="baseType"/>.
    /// </summary>
    /// <param name="derivedType">The candidate derived type.</param>
    /// <param name="baseType">The base type.</param>
    /// <returns><see langword="true"/> if <paramref name="baseType"/> is in the base-type chain of <paramref name="derivedType"/>.</returns>
    internal static bool IsInTypeHierarchy(INamedTypeSymbol? derivedType, INamedTypeSymbol? baseType)
    {
        for (var current = derivedType?.OriginalDefinition; current is not null; current = current.BaseType?.OriginalDefinition)
        {
            if (SymbolEqualityComparer.Default.Equals(current, baseType?.OriginalDefinition))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Maps a synthesized record primary-constructor property back to its underlying primary-constructor parameter.
    /// </summary>
    /// <param name="member">The member symbol.</param>
    /// <param name="recordParameterProperties">The mapping from record properties to primary parameters.</param>
    /// <returns>The normalized member symbol.</returns>
    internal static ISymbol NormalizeRecordMember(
        ISymbol member,
        IReadOnlyDictionary<IPropertySymbol, IParameterSymbol> recordParameterProperties)
    {
        return member is IPropertySymbol prop && recordParameterProperties.TryGetValue(prop, out var primaryParam)
            ? primaryParam
            : member;
    }

    /// <summary>
    /// Resolves a tracked candidate member from an expression, including flow captures and local aliases.
    /// </summary>
    /// <param name="value">The expression operation.</param>
    /// <param name="state">The current release tracking state.</param>
    /// <param name="candidateMembers">The candidate owned members on the type.</param>
    /// <param name="recordParameterProperties">The record property-to-parameter map.</param>
    /// <param name="ownerType">The owning type.</param>
    /// <returns>The resolved candidate member, or <see langword="null"/>.</returns>
    internal static ISymbol? ResolveMember(
        IOperation? value,
        ReleasedMemberSet state,
        HashSet<ISymbol> candidateMembers,
        IReadOnlyDictionary<IPropertySymbol, IParameterSymbol> recordParameterProperties,
        INamedTypeSymbol ownerType)
    {
        value = LifetimeControlFlow.UnwrapConversions(value);

        if (value is IFlowCaptureReferenceOperation captureRef
            && state.FlowCaptures.TryGetValue(captureRef.Id, out var captured))
        {
            return captured;
        }

        if (TryGetCurrentInstanceMember(value, ownerType, out var member) && member is not null)
        {
            member = NormalizeRecordMember(member, recordParameterProperties);
            if (candidateMembers.Contains(member))
            {
                return member;
            }
        }

        if (LifetimeOperationHelpers.GetReferencedLocal(value) is not { } local
            || !state.MemberAliases.TryGetValue(local, out var aliased))
        {
            return null;
        }

        return aliased;
    }

    private static void CollectHierarchyCalls(
        IMethodSymbol method,
        INamedTypeSymbol containingType,
        in ImmutableArray<IOperation> operationBlocks,
        ConcurrentDictionary<IMethodSymbol, ConcurrentBag<IMethodSymbol>> hierarchyCalls)
    {
        var collector = new MemberHierarchyCallCollector(containingType);
        foreach (var block in operationBlocks)
        {
            collector.Visit(block);
        }

        if (collector.CalledMethods.Count == 0)
        {
            return;
        }

        var targets = hierarchyCalls.GetOrAdd(method.OriginalDefinition, _ => []);
        foreach (var called in collector.CalledMethods)
        {
            targets.Add(called.OriginalDefinition);
        }
    }
}