// -----------------------------------------------------------------------
// <copyright file="ConstOperationWalker.Escapes.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using TedToolkit.Annotations.Analyzer.Const.Contracts;

namespace TedToolkit.Annotations.Analyzer.Const.Flow;

internal sealed partial class ConstOperationWalker
{
    /// <summary>
    /// Checks whether returning <paramref name="returnedValue"/> by mutable <see langword="ref"/> exposes protected state
    /// or returning by value/reference discards a const contract.
    /// </summary>
    /// <param name="returnedValue">The returned operation.</param>
    /// <param name="isYieldReturn">Whether the operation is a <see langword="yield return"/>.</param>
    internal void AnalyzeReturnValue(IOperation returnedValue, bool isYieldReturn = false)
    {
        if (_returningSymbol is not IMethodSymbol method)
        {
            return;
        }

        if (method.ReturnsByRef)
        {
            AnalyzeMutationTarget(returnedValue);
            return;
        }

        if (method.ReturnsByRefReadonly || method.ReturnsVoid)
        {
            return;
        }

        ITypeSymbol? effectiveReturnType;
        if (isYieldReturn)
        {
            effectiveReturnType = UnwrapYieldReturnType(method.ReturnType, returnedValue.Type);
        }
        else if (method.IsAsync)
        {
            effectiveReturnType = UnwrapAsyncReturnType(method.ReturnType);
        }
        else
        {
            effectiveReturnType = method.ReturnType;
        }

        if (effectiveReturnType is null || ConstBuiltInContracts.IsDeeplyImmutableType(effectiveReturnType))
        {
            return;
        }

        var availableReturnDepths = ConstContractResolver.TryGetReturnConstDepths(method, out var returnDepths)
            ? returnDepths
            : 0U;
        if (ConstBuiltInContracts.IsShallowImmutableContainer(effectiveReturnType))
        {
            availableReturnDepths |= 3U;
        }

        ReportEscapeIfDiscarded(
            returnedValue,
            effectiveReturnType,
            availableReturnDepths,
            method.Name);
    }

    private void AnalyzeDeconstructionEscape(IOperation target, IOperation value)
    {
        target = UnwrapConversion(target);
        value = UnwrapConversion(value);

        if (target is ITupleOperation targetTuple)
        {
            if (value is ITupleOperation valueTuple)
            {
                for (var index = 0; index < Math.Min(targetTuple.Elements.Length, valueTuple.Elements.Length); index++)
                {
                    AnalyzeDeconstructionEscape(targetTuple.Elements[index], valueTuple.Elements[index]);
                }

                return;
            }

            var elementTargets = ResolveDeconstructionElements(value, targetTuple.Elements.Length);
            var location = value.Syntax.GetLocation();
            for (var index = 0; index < targetTuple.Elements.Length; index++)
            {
                AnalyzeDeconstructionTargetsEscape(targetTuple.Elements[index], elementTargets[index], location);
            }

            return;
        }

        AnalyzeStorageEscape(target, value);
    }

    private void AnalyzeDeconstructionTargetsEscape(
        IOperation target,
        in ImmutableArray<ConstMutationTarget> elementTargets,
        Location location)
    {
        target = UnwrapConversion(target);
        if (target is ITupleOperation nestedTuple)
        {
            var nestedTargets = ApplyPath(elementTargets, 1, target.Type?.IsReferenceType == true);
            foreach (var element in nestedTuple.Elements)
            {
                AnalyzeDeconstructionTargetsEscape(element, nestedTargets, location);
            }

            return;
        }

        AnalyzeStorageEscapeTargets(target, elementTargets, location);
    }

    private void AnalyzeStorageEscape(IOperation target, IOperation value)
    {
        AnalyzeStorageEscapeTargets(target, ResolveTargetsWithMemberEscape(value), value.Syntax.GetLocation());
    }

    private void AnalyzeStorageEscapeTargets(
        IOperation target,
        in ImmutableArray<ConstMutationTarget> sourceTargets,
        Location location)
    {
        var assignable = TryGetAssignableVariable(target);
        if ((assignable is not null && GetRefKind(assignable) == RefKind.None)
            || IsProtectedMutationTarget(target)
            || ConstBuiltInContracts.IsDeeplyImmutableType(target.Type))
        {
            return;
        }

        uint availableTargetDepths;
        string targetName;
        switch (UnwrapConversion(target))
        {
            case IFlowCaptureReferenceOperation captureRef:
                foreach (var capturedOp in State.GetCaptureOperations(captureRef.Id))
                {
                    AnalyzeStorageEscapeTargets(capturedOp, sourceTargets, location);
                }

                return;

            case IConditionalOperation { IsRef: true, } refConditional:
                if (refConditional.WhenTrue is { } whenTrue)
                {
                    AnalyzeStorageEscapeTargets(whenTrue, sourceTargets, location);
                }

                if (refConditional.WhenFalse is { } whenFalse)
                {
                    AnalyzeStorageEscapeTargets(whenFalse, sourceTargets, location);
                }

                return;

            case IParameterReferenceOperation { Parameter: { RefKind: RefKind.Out or RefKind.Ref, } refParam, }:
                availableTargetDepths = refParam.RefKind != RefKind.Out
                                        && ConstContractResolver.TryGetConstDepths(refParam, out var refParamDepths)
                    ? refParamDepths
                    : 0U;
                targetName = refParam.Name;
                break;

            case ILocalReferenceOperation { Local: { RefKind: RefKind.Ref, } refLocal, }:
                var refAliases = State.GetAliases(refLocal);
                if (!refAliases.IsEmpty
                    && refAliases.All(alias =>
                        alias.Depth == 0
                        && alias.Symbol is ILocalSymbol or IParameterSymbol
                        && GetRefKind(alias.Symbol) == RefKind.None))
                {
                    return;
                }

                availableTargetDepths = 0U;
                if (refAliases.Length == 1
                    && refAliases[0].Depth == 0
                    && refAliases[0].Symbol is IParameterSymbol { RefKind: RefKind.Ref, } aliasedRefParam
                    && ConstContractResolver.TryGetConstDepths(aliasedRefParam, out var aliasedParamDepths))
                {
                    availableTargetDepths = aliasedParamDepths;
                }

                targetName = refLocal.Name;
                break;

            case IInvocationOperation { TargetMethod: { ReturnsByRef: true, } refMethod, }:
                availableTargetDepths = 0U;
                targetName = refMethod.Name;
                break;

            case IFieldReferenceOperation fieldRef:
                if (fieldRef.Field.ContainingType.IsTupleType
                    && fieldRef.Instance is not null
                    && TryGetDirectVariable(fieldRef.Instance) is { } tupleVar
                    && GetRefKind(tupleVar) == RefKind.None)
                {
                    return;
                }

                if (fieldRef.Field.IsImplicitlyDeclared
                    && fieldRef.Field.AssociatedSymbol is IPropertySymbol associatedProperty)
                {
                    if (SymbolEqualityComparer.Default.Equals(owningSymbol, associatedProperty))
                    {
                        return;
                    }

                    availableTargetDepths = ConstContractResolver.TryGetReturnConstDepths(associatedProperty, out var propReturnDepths)
                        ? propReturnDepths
                        : 0U;
                    targetName = associatedProperty.Name;
                    break;
                }

                availableTargetDepths = ConstContractResolver.TryGetConstDepths(fieldRef.Field, out var fieldDepths)
                    ? fieldDepths
                    : 0U;
                targetName = fieldRef.Field.Name;
                break;

            case IPropertyReferenceOperation propRef
                when propRef.Property.ContainingType?.IsAnonymousType != true:
                if (SymbolEqualityComparer.Default.Equals(owningSymbol, propRef.Property))
                {
                    availableTargetDepths = ConstContractResolver.TryGetReturnConstDepths(propRef.Property, out var initReturnDepths)
                        ? initReturnDepths
                        : 0U;
                    targetName = propRef.Property.Name;
                    break;
                }

                var valueParameter = propRef.Property.SetMethod?.Parameters.LastOrDefault();
                if (valueParameter is not null && ConstContractResolver.TryGetConstDepths(valueParameter, out var paramDepths))
                {
                    availableTargetDepths = paramDepths;
                }
                else if (IsAutoPropertySetter(propRef.Property)
                         && ConstContractResolver.TryGetReturnConstDepths(propRef.Property, out var autoPropDepths))
                {
                    availableTargetDepths = autoPropDepths;
                }
                else
                {
                    availableTargetDepths = 0U;
                }

                targetName = propRef.Property.Name;
                break;

            case IArrayElementReferenceOperation arrayElem:
                availableTargetDepths = 0U;
                targetName = arrayElem.ArrayReference.Syntax.ToString();
                break;

            default:
                return;
        }

        if (ConstBuiltInContracts.IsShallowImmutableContainer(target.Type))
        {
            availableTargetDepths |= 3U;
        }

        ReportTargetsEscapeIfDiscarded(sourceTargets, location, target.Type, availableTargetDepths, targetName);
    }

    private void AnalyzeFieldOrPropertyInitializerEscape(ISymbol initializedSymbol, IOperation value)
    {
        ITypeSymbol? memberType;
        uint availableDepths;
        switch (initializedSymbol)
        {
            case IFieldSymbol field:
                memberType = field.Type;
                availableDepths = ConstContractResolver.TryGetConstDepths(field, out var fieldDepths) ? fieldDepths : 0U;
                break;

            case IPropertySymbol property:
                memberType = property.Type;
                availableDepths = ConstContractResolver.TryGetReturnConstDepths(property, out var returnDepths)
                    ? returnDepths
                    : 0U;
                break;

            default:
                return;
        }

        if (ConstBuiltInContracts.IsDeeplyImmutableType(memberType))
        {
            return;
        }

        if (ConstBuiltInContracts.IsShallowImmutableContainer(memberType))
        {
            availableDepths |= 3U;
        }

        ReportEscapeIfDiscarded(value, memberType, availableDepths, initializedSymbol.Name);
    }

    private void AnalyzeFixedPointerEscape(IOperation target, IOperation value)
    {
        if (target.Type?.TypeKind != TypeKind.Pointer || value.Kind != OperationKind.None)
        {
            return;
        }

        var targetName = target.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        foreach (var child in value.ChildOperations)
        {
            if (child.Type?.TypeKind == TypeKind.Pointer)
            {
                continue;
            }

            ReportPointerEscape(child, child.Syntax.GetLocation(), targetName);
        }
    }

    private void ReportPointerEscape(IOperation operand, Location location, string targetName)
    {
        foreach (var target in ResolveTargets(operand).Distinct())
        {
            if (!TryGetProtectedDepths(in target, out var protectedDepths))
            {
                continue;
            }

            var requiredDepths = GetRequiredCallDepths(protectedDepths, in target, isReceiver: false);
            if ((requiredDepths & 2U) == 0)
            {
                continue;
            }

            reportDiagnostic?.Invoke(Diagnostic.Create(
                ConstMutationAnalyzer.ConstEscapeNotAllowed,
                location,
                target.Symbol.Name,
                targetName));
        }
    }

    private void AnalyzeMutableViewConversionEscape(IConversionOperation operation)
    {
        var isMutableView = ConstBuiltInContracts.IsMutableSpanOrMemoryType(operation.Type);
        var isPointerPin = operation.Type?.TypeKind == TypeKind.Pointer
                           && operation.Operand.Type?.TypeKind != TypeKind.Pointer;
        if ((!isMutableView && !isPointerPin)
            || IsConvertedToReadOnlyView(operation)
            || (UnwrapConversion(operation.Operand) is IInvocationOperation inv
                && ConstBuiltInContracts.IsMutableViewFactory(inv.TargetMethod)))
        {
            return;
        }

        ReportPointerEscape(
            operation.Operand,
            operation.Syntax.GetLocation(),
            operation.Type?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) ?? "Span");
    }

    private static uint? GetParamsElementOverrideDepths(IOperation collectionOperation)
    {
        if (!collectionOperation.IsImplicit
            || collectionOperation.Parent is not IArgumentOperation { Parameter: { IsParams: true, } parameter, })
        {
            return null;
        }

        return ConstContractResolver.TryGetConstDepths(parameter, out var paramDepths)
            ? ConstDepthMask.ShiftRightSaturating(paramDepths, 1)
            : 0U;
    }

    private void AnalyzeCollectionElementEscape(
        ITypeSymbol? collectionType,
        in ImmutableArray<IOperation> elements,
        string targetName,
        uint? overrideAvailableDepths = null)
    {
        var availableDepths = overrideAvailableDepths
                              ?? (ConstBuiltInContracts.IsShallowImmutableContainer(collectionType) ? 3U : 0U);
        foreach (var element in elements)
        {
            if (element is ISpreadOperation spread)
            {
                var spreadElementType = GetCollectionElementType(spread.Operand.Type);
                if (spreadElementType is not null && ConstBuiltInContracts.IsDeeplyImmutableType(spreadElementType))
                {
                    continue;
                }

                var spreadTargets = AddDepth(ResolveTargets(spread.Operand), 1);
                ReportTargetsEscapeIfDiscarded(
                    spreadTargets,
                    spread.Syntax.GetLocation(),
                    spreadElementType,
                    availableDepths,
                    targetName);
                continue;
            }

            if (ConstBuiltInContracts.IsDeeplyImmutableType(element.Type))
            {
                continue;
            }

            ReportEscapeIfDiscarded(element, element.Type, availableDepths, targetName);
        }
    }

    private static ITypeSymbol? GetCollectionElementType(ITypeSymbol? collectionType)
    {
        return collectionType switch
        {
            IArrayTypeSymbol arrayType => arrayType.ElementType,
            INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1, } named => named.TypeArguments[0],
            _ => null,
        };
    }

    private void AnalyzeImplicitSliceOrSubArrayEscape(IInvocationOperation invocation)
    {
        if (ConstBuiltInContracts.IsRuntimeHelpersGetSubArray(invocation.TargetMethod))
        {
            if (IsConvertedToReadOnlyView(invocation)
                || invocation.Type is not IArrayTypeSymbol arr
                || ConstBuiltInContracts.IsDeeplyImmutableType(arr.ElementType)
                || invocation.Arguments.FirstOrDefault(arg => arg.Parameter?.Ordinal == 0)?.Value is not { } subArraySource)
            {
                return;
            }

            ReportTargetsEscapeIfDiscarded(
                ResolveTargets(subArraySource),
                invocation.Syntax.GetLocation(),
                invocation.Type,
                availableTargetDepths: 3U,
                invocation.TargetMethod.Name);
            return;
        }

        if (!ConstBuiltInContracts.IsMutableViewSliceOrSpanAccessor(invocation.TargetMethod)
            || IsConvertedToReadOnlyView(invocation)
            || invocation.Instance is not { } sliceInstance)
        {
            return;
        }

        AnalyzeMutableSubViewEscape(sliceInstance, invocation.Syntax.GetLocation(), invocation.TargetMethod.Name);
    }

    private void AnalyzeMutableSubViewEscape(IOperation instance, Location location, string targetName)
    {
        foreach (var target in ResolveTargets(instance).Distinct())
        {
            if (!TryGetProtectedDepths(in target, out var protectedDepths))
            {
                continue;
            }

            var requiredDepths = GetRequiredCallDepths(protectedDepths, in target, isReceiver: true);
            if (requiredDepths == 0)
            {
                continue;
            }

            reportDiagnostic?.Invoke(Diagnostic.Create(
                ConstMutationAnalyzer.ConstEscapeNotAllowed,
                location,
                target.Symbol.Name,
                targetName));
        }
    }

    private static bool IsAutoPropertySetter(IPropertySymbol property)
    {
        return property.ContainingType?.GetMembers()
                   .OfType<IFieldSymbol>()
                   .Any(field => field.IsImplicitlyDeclared && SymbolEqualityComparer.Default.Equals(field.AssociatedSymbol, property))
               == true;
    }

    private static ITypeSymbol? UnwrapYieldReturnType(ITypeSymbol returnType, ITypeSymbol? yieldedType)
    {
        if (returnType is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1, } namedType)
        {
            var ns = namedType.ContainingNamespace?.ToDisplayString();
            if (ns == "System.Collections.Generic"
                && namedType.MetadataName is "IEnumerable`1" or "IEnumerator`1" or "IAsyncEnumerable`1" or "IAsyncEnumerator`1")
            {
                return namedType.TypeArguments[0];
            }
        }

        return yieldedType;
    }

    private void AnalyzeCollectionInitializerAddEscape(IInvocationOperation invocation)
    {
        foreach (var argument in invocation.Arguments)
        {
            if (argument.Parameter is not { } parameter
                || parameter.RefKind is RefKind.Ref or RefKind.Out
                || !ConstBuiltInContracts.IsKnownContainerElementInsertion(invocation.TargetMethod, parameter)
                || ConstBuiltInContracts.IsDeeplyImmutableType(argument.Value.Type))
            {
                continue;
            }

            ReportEscapeIfDiscarded(
                argument.Value,
                argument.Value.Type,
                availableTargetDepths: 0U,
                invocation.TargetMethod.ContainingType?.Name ?? invocation.TargetMethod.Name);
        }
    }

    private void ReportEscapeIfDiscarded(
        IOperation value,
        ITypeSymbol? destinationType,
        uint availableTargetDepths,
        string targetName)
    {
        ReportTargetsEscapeIfDiscarded(
            ResolveTargetsWithMemberEscape(value),
            value.Syntax.GetLocation(),
            destinationType,
            availableTargetDepths,
            targetName);
    }

    private void ReportTargetsEscapeIfDiscarded(
        in ImmutableArray<ConstMutationTarget> sourceTargets,
        Location location,
        ITypeSymbol? destinationType,
        uint availableTargetDepths,
        string targetName)
    {
        foreach (var sourceTarget in sourceTargets.Distinct())
        {
            if (!TryGetProtectedDepths(in sourceTarget, out var protectedDepths))
            {
                continue;
            }

            var effectiveTarget = destinationType?.IsValueType == true
                                  && !ConstBuiltInContracts.IsMemoryViewType(destinationType)
                ? new ConstMutationTarget(
                    sourceTarget.Symbol,
                    sourceTarget.Depth,
                    requiresReferenceBoundary: true,
                    isReturnValue: sourceTarget.IsReturnValue)
                : sourceTarget;
            var requiredDepths = GetRequiredCallDepths(protectedDepths, in effectiveTarget, isReceiver: false);
            if (requiredDepths == 0 || (availableTargetDepths & requiredDepths) == requiredDepths)
            {
                continue;
            }

            reportDiagnostic?.Invoke(Diagnostic.Create(
                ConstMutationAnalyzer.ConstEscapeNotAllowed,
                location,
                sourceTarget.Symbol.Name,
                targetName));
        }
    }

    private ImmutableArray<ConstMutationTarget> ResolveTargetsWithMemberEscape(IOperation value)
    {
        var targets = ResolveTargets(value);
        var unwrapped = UnwrapConversion(value);
        while (unwrapped is IParenthesizedOperation parenthesized)
        {
            unwrapped = UnwrapConversion(parenthesized.Operand);
        }

        if (TryGetDirectVariable(unwrapped) is { } container)
        {
            var memberAliases = State.GetAllMemberAliases(container);
            return memberAliases.IsEmpty ? targets : ConstAliasState.Union(targets, memberAliases);
        }

        if (!targets.IsEmpty)
        {
            return targets;
        }

        if (unwrapped is ITupleOperation tuple)
        {
            var result = ImmutableArray<ConstMutationTarget>.Empty;
            foreach (var element in tuple.Elements)
            {
                var elementTargets = ApplyValueCopyBoundary(
                    element.Type,
                    RefKind.None,
                    ResolveTargetsWithMemberEscape(element));
                result = ConstAliasState.Union(result, elementTargets);
            }

            return result;
        }

        if (unwrapped is IAnonymousObjectCreationOperation anonymous)
        {
            var result = ImmutableArray<ConstMutationTarget>.Empty;
            foreach (var assignment in anonymous.Initializers.OfType<ISimpleAssignmentOperation>())
            {
                var memberTargets = ApplyValueCopyBoundary(
                    assignment.Value.Type,
                    RefKind.None,
                    ResolveTargetsWithMemberEscape(assignment.Value));
                result = ConstAliasState.Union(result, memberTargets);
            }

            return result;
        }

        return ImmutableArray<ConstMutationTarget>.Empty;
    }

    private static ITypeSymbol? UnwrapAsyncReturnType(ITypeSymbol returnType)
    {
        if (returnType is not INamedTypeSymbol namedType || !namedType.IsGenericType || namedType.TypeArguments.Length != 1)
        {
            return null;
        }

        var ns = namedType.ContainingNamespace?.ToDisplayString();
        if (ns == "System.Threading.Tasks" && namedType.MetadataName is "Task`1" or "ValueTask`1")
        {
            return namedType.TypeArguments[0];
        }

        return returnType;
    }
}