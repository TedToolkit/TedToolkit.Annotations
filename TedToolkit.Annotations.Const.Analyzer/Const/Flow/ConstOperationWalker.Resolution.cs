// -----------------------------------------------------------------------
// <copyright file="ConstOperationWalker.Resolution.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using System.Collections.Immutable;
using System.Globalization;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using TedToolkit.Annotations.Analyzer.Const.Contracts;

namespace TedToolkit.Annotations.Analyzer.Const.Flow;

internal sealed partial class ConstOperationWalker
{
    private void UpdateVariableAlias(IOperation target, IOperation value)
    {
        if (UnwrapConversion(target) is IFieldReferenceOperation tupleFieldRef
            && tupleFieldRef.Field.ContainingType.IsTupleType
            && tupleFieldRef.Instance is { } tupleInstance
            && TryGetDirectVariable(tupleInstance) is { } tupleVar
            && GetRefKind(tupleVar) == RefKind.None)
        {
            var memberName = tupleFieldRef.Field.CorrespondingTupleField?.Name ?? tupleFieldRef.Field.Name;
            State.SetMemberAliases(
                tupleVar,
                memberName,
                ApplyValueCopyBoundary(value.Type, RefKind.None, ResolveTargets(value)));
            return;
        }

        var symbol = TryGetAssignableVariable(target);
        if (symbol is null)
        {
            return;
        }

        State.ClearMemberAliases(symbol);

        if (symbol is ILocalSymbol local
            && value is IInvocationOperation invocation
            && ConstContractResolver.IsConstLocal(invocation.TargetMethod))
        {
            if (TryGetConstLocalDepths(invocation, out var depths))
            {
                State.SetLocalDepths(local, depths);
                var valueArg = GetValueArgument(invocation);
                State.SetAliases(local, ResolveAssignmentTargets(local, local.Type, local.RefKind, valueArg));
                UpdateContainerMemberAliases(local, valueArg);
            }

            return;
        }

        if (GetRefKind(symbol) != RefKind.None)
        {
            PropagateThroughRefAliases(symbol, value);
            return;
        }

        State.SetAliases(symbol, ResolveAssignmentTargets(symbol, value));
        UpdateContainerMemberAliases(symbol, value);
    }

    private void MergeVariableAlias(IOperation target, IOperation value)
    {
        var symbol = TryGetAssignableVariable(target);
        if (symbol is null)
        {
            return;
        }

        if (GetRefKind(symbol) != RefKind.None)
        {
            PropagateThroughRefAliases(symbol, value);
            return;
        }

        State.MergeAliases(symbol, ResolveAssignmentTargets(symbol, value));
    }

    private void PropagateThroughRefAliases(ISymbol refSymbol, IOperation value)
    {
        if (refSymbol is not ILocalSymbol { RefKind: RefKind.Ref, })
        {
            return;
        }

        foreach (var target in State.GetAliases(refSymbol))
        {
            if (target.Depth == 0
                && target.Symbol is ILocalSymbol or IParameterSymbol
                && GetRefKind(target.Symbol) == RefKind.None)
            {
                State.MergeAliases(target.Symbol, ResolveAssignmentTargets(target.Symbol, value));
            }
        }
    }

    private void UpdateDeconstructionAliases(IOperation target, IOperation value)
    {
        target = UnwrapConversion(target);
        value = UnwrapConversion(value);

        if (target is IDeclarationExpressionOperation declaration)
        {
            var declaredValue = declaration.ChildOperations.SingleOrDefault();
            if (declaredValue is not null)
            {
                UpdateDeconstructionAliases(declaredValue, value);
            }

            return;
        }

        if (target is ITupleOperation targetTuple)
        {
            if (value is ITupleOperation valueTuple)
            {
                for (var index = 0; index < Math.Min(targetTuple.Elements.Length, valueTuple.Elements.Length); index++)
                {
                    UpdateDeconstructionAliases(targetTuple.Elements[index], valueTuple.Elements[index]);
                }

                return;
            }

            var elementTargets = ResolveDeconstructionElements(value, targetTuple.Elements.Length);
            for (var index = 0; index < targetTuple.Elements.Length; index++)
            {
                BindDeconstructionTarget(targetTuple.Elements[index], elementTargets[index]);
            }

            return;
        }

        var symbol = TryGetAssignableVariable(target);
        if (symbol is null || GetRefKind(symbol) != RefKind.None)
        {
            return;
        }

        State.ClearMemberAliases(symbol);
        State.SetAliases(symbol, ResolveAssignmentTargets(symbol, value));
    }

    private void BindDeconstructionTarget(IOperation target, in ImmutableArray<ConstMutationTarget> elementTargets)
    {
        target = UnwrapConversion(target);
        if (target is IDeclarationExpressionOperation declaration)
        {
            var declaredValue = declaration.ChildOperations.SingleOrDefault();
            if (declaredValue is not null)
            {
                BindDeconstructionTarget(declaredValue, elementTargets);
            }

            return;
        }

        if (target is ITupleOperation nestedTuple)
        {
            var nestedTargets = ApplyPath(elementTargets, 1, crossedReferenceBoundary: target.Type?.IsReferenceType == true);
            foreach (var element in nestedTuple.Elements)
            {
                BindDeconstructionTarget(element, nestedTargets);
            }

            return;
        }

        var symbol = TryGetAssignableVariable(target);
        if (symbol is null || GetRefKind(symbol) != RefKind.None)
        {
            return;
        }

        State.ClearMemberAliases(symbol);
        var bound = ApplyValueCopyBoundary(target.Type, RefKind.None, elementTargets)
            .Where(candidate => !SymbolEqualityComparer.Default.Equals(candidate.Symbol, symbol))
            .ToImmutableArray();
        State.SetAliases(symbol, bound);
    }

    private ImmutableArray<ConstMutationTarget>[] ResolveDeconstructionElements(IOperation value, int elementCount)
    {
        var result = new ImmutableArray<ConstMutationTarget>[elementCount];
        var fallback = ApplyPath(ResolveTargets(value), 1, value.Type?.IsReferenceType == true);
        var container = TryGetDirectVariable(value);

        for (var index = 0; index < elementCount; index++)
        {
            if (container is not null)
            {
                var memberAliases = State.GetMemberAliases(
                    container,
                    $"Item{(index + 1).ToString(CultureInfo.InvariantCulture)}");
                if (!memberAliases.IsEmpty)
                {
                    result[index] = memberAliases;
                    continue;
                }
            }

            result[index] = fallback;
        }

        return result;
    }

    private void UpdateContainerMemberAliases(ISymbol container, IOperation? value)
    {
        if (value is null || GetRefKind(container) != RefKind.None)
        {
            return;
        }

        switch (UnwrapConversion(value))
        {
            case ITupleOperation tuple:
                for (var index = 0; index < tuple.Elements.Length; index++)
                {
                    var element = tuple.Elements[index];
                    var targets = ApplyValueCopyBoundary(element.Type, RefKind.None, ResolveTargets(element));
                    State.SetMemberAliases(
                        container,
                        $"Item{(index + 1).ToString(CultureInfo.InvariantCulture)}",
                        targets);
                }

                break;

            case IAnonymousObjectCreationOperation anonymous:
                foreach (var assignment in anonymous.Initializers.OfType<ISimpleAssignmentOperation>())
                {
                    if (assignment.Target is IPropertyReferenceOperation propertyReference)
                    {
                        var targets = ApplyValueCopyBoundary(
                            assignment.Value.Type,
                            RefKind.None,
                            ResolveTargets(assignment.Value));
                        State.SetMemberAliases(container, propertyReference.Property.Name, targets);
                    }
                }

                break;
        }
    }

    private void BindPatternAliases(IPatternOperation pattern, IOperation value)
    {
        var targets = ResolveTargets(value);
        if (targets.IsEmpty && TryGetDirectVariable(value) is not { } container)
        {
            return;
        }

        BindPatternTargets(pattern, targets, value.Type, value);
    }

    private void BindPatternTargets(
        IPatternOperation pattern,
        in ImmutableArray<ConstMutationTarget> targets,
        ITypeSymbol? valueType,
        IOperation? sourceOperation = null)
    {
        switch (pattern)
        {
            case IDeclarationPatternOperation { DeclaredSymbol: ILocalSymbol declaredLocal, }:
                State.MergeAliases(declaredLocal, ApplyValueCopyBoundary(declaredLocal.Type, declaredLocal.RefKind, targets));
                break;

            case IRecursivePatternOperation recursive:
                if (recursive.DeclaredSymbol is ILocalSymbol recursiveLocal)
                {
                    State.MergeAliases(
                        recursiveLocal,
                        ApplyValueCopyBoundary(recursiveLocal.Type, recursiveLocal.RefKind, targets));
                }

                var subTargets = ApplyPath(targets, 1, valueType?.IsReferenceType == true);
                foreach (var subpattern in recursive.PropertySubpatterns)
                {
                    BindPatternTargets(subpattern.Pattern, subTargets, subpattern.Member?.Type);
                }

                var container = sourceOperation is not null ? TryGetDirectVariable(sourceOperation) : null;
                for (var index = 0; index < recursive.DeconstructionSubpatterns.Length; index++)
                {
                    var subpattern = recursive.DeconstructionSubpatterns[index];
                    var elementTargets = subTargets;
                    if (container is not null)
                    {
                        var memberAliases = State.GetMemberAliases(
                            container,
                            $"Item{(index + 1).ToString(CultureInfo.InvariantCulture)}");
                        if (!memberAliases.IsEmpty)
                        {
                            elementTargets = memberAliases;
                        }
                    }

                    BindPatternTargets(subpattern, elementTargets, subpattern.InputType);
                }

                break;

            case IBinaryPatternOperation binary:
                BindPatternTargets(binary.LeftPattern, targets, valueType, sourceOperation);
                BindPatternTargets(binary.RightPattern, targets, valueType, sourceOperation);
                break;

            case IListPatternOperation listPattern:
                var elementTargetsForList = ApplyPath(targets, 1, valueType?.IsReferenceType == true);
                foreach (var subpattern in listPattern.Patterns)
                {
                    if (subpattern is ISlicePatternOperation { Pattern: { } sliceTarget, })
                    {
                        BindPatternTargets(sliceTarget, targets, valueType);
                    }
                    else
                    {
                        BindPatternTargets(subpattern, elementTargetsForList, subpattern.InputType);
                    }
                }

                break;
        }
    }

    private ImmutableArray<ConstMutationTarget> ResolveTargets(IOperation? operation, int depth = 0)
    {
        return ResolveTargets(
            operation,
            depth,
            crossedReferenceBoundary: false,
            new HashSet<ISymbol>(SymbolEqualityComparer.Default));
    }

    private ImmutableArray<ConstMutationTarget> ResolveTargets(
        IOperation? operation,
        int depth,
        bool crossedReferenceBoundary,
        HashSet<ISymbol> visitedSymbols)
    {
        switch (operation)
        {
            case null:
                return ImmutableArray<ConstMutationTarget>.Empty;

            case IConversionOperation conversion:
                return ResolveTargets(conversion.Operand, depth, crossedReferenceBoundary, visitedSymbols);

            case IParenthesizedOperation parenthesized:
                return ResolveTargets(parenthesized.Operand, depth, crossedReferenceBoundary, visitedSymbols);

            case IAwaitOperation awaitOperation:
                return ResolveTargets(awaitOperation.Operation, depth, crossedReferenceBoundary, visitedSymbols);

            case IWithOperation withOperation:
                return WithReferenceBoundary(
                    ResolveTargets(withOperation.Operand, depth, crossedReferenceBoundary, visitedSymbols),
                    crossedReferenceBoundary);

            case IInvocationOperation { TargetMethod.Name: "<Clone>$", Instance: { } cloneSource, }:
                return WithReferenceBoundary(
                    ResolveTargets(cloneSource, depth, crossedReferenceBoundary, visitedSymbols),
                    crossedReferenceBoundary);

            case IDynamicMemberReferenceOperation dynamicMember when dynamicMember.Instance is not null:
                return ResolveTargets(
                    dynamicMember.Instance,
                    depth + 1,
                    crossedReferenceBoundary: true,
                    visitedSymbols);

            case IDynamicIndexerAccessOperation dynamicIndexer:
                return ResolveTargets(
                    dynamicIndexer.Operation,
                    depth + 1,
                    crossedReferenceBoundary: true,
                    visitedSymbols);

            case IImplicitIndexerReferenceOperation implicitIndexer:
                if (ConstBuiltInContracts.IsMemoryViewType(implicitIndexer.Type))
                {
                    return ResolveTargets(
                        implicitIndexer.Instance,
                        depth,
                        crossedReferenceBoundary,
                        visitedSymbols);
                }

                return ResolveTargets(
                    implicitIndexer.Instance,
                    depth + 1,
                    crossedReferenceBoundary || (depth > 0 && implicitIndexer.Type?.IsReferenceType == true),
                    visitedSymbols);

            case IArrayElementReferenceOperation arrayElement:
                if (arrayElement.Indices.Any(idx => idx.Type?.ToDisplayString() == "System.Range"))
                {
                    if (arrayElement.Type is IArrayTypeSymbol rangeArr
                        && ConstBuiltInContracts.IsDeeplyImmutableType(rangeArr.ElementType))
                    {
                        return ImmutableArray<ConstMutationTarget>.Empty;
                    }

                    return WithReferenceBoundary(
                        ResolveTargets(
                            arrayElement.ArrayReference,
                            depth,
                            crossedReferenceBoundary,
                            visitedSymbols),
                        crossedReferenceBoundary);
                }

                return ResolveTargets(
                    arrayElement.ArrayReference,
                    depth + 1,
                    crossedReferenceBoundary || (depth > 0 && arrayElement.Type?.IsReferenceType == true),
                    visitedSymbols);

            case IFieldReferenceOperation fieldReference when ConstContractResolver.IsMutableField(fieldReference.Field):
                return ImmutableArray<ConstMutationTarget>.Empty;

            case IPropertyReferenceOperation { Property.Name: "Span", Instance: { } memoryInstance, }
                when ConstBuiltInContracts.IsMemoryViewType(memoryInstance.Type):
                return ResolveTargets(memoryInstance, depth, crossedReferenceBoundary, visitedSymbols);

            case IPropertyReferenceOperation { Property.IsStatic: true, } propertyReference:
                return CombinePropertyReturnTargets(
                    IsStaticMemberOfOwningType(propertyReference.Property)
                        ? ImmutableArray.Create(new ConstMutationTarget(owningSymbol, depth))
                        : ImmutableArray<ConstMutationTarget>.Empty,
                    propertyReference.Property,
                    depth);

            case IFieldReferenceOperation { Field.IsStatic: true, } fieldReference:
                return CombineFieldTargets(
                    IsStaticMemberOfOwningType(fieldReference.Field)
                        ? ImmutableArray.Create(new ConstMutationTarget(owningSymbol, depth))
                        : ImmutableArray<ConstMutationTarget>.Empty,
                    fieldReference.Field,
                    depth);

            case IEventReferenceOperation { Event.IsStatic: true, } eventReference
                when IsStaticMemberOfOwningType(eventReference.Event):
                return ImmutableArray.Create(new ConstMutationTarget(owningSymbol, depth));

            case IPropertyReferenceOperation propertyReference when propertyReference.Instance is not null:
                if (TryResolveMemberAlias(
                        propertyReference.Instance,
                        propertyReference.Property.Name,
                        depth,
                        crossedReferenceBoundary,
                        out var propMemberAliases))
                {
                    return propMemberAliases;
                }

                return CombinePropertyReturnTargets(
                    ResolveTargets(
                        propertyReference.Instance,
                        depth + 1,
                        crossedReferenceBoundary || (depth > 0 && propertyReference.Type?.IsReferenceType == true),
                        visitedSymbols),
                    propertyReference.Property,
                    depth);

            case IFieldReferenceOperation fieldReference when fieldReference.Instance is not null:
                var fieldMemberName = fieldReference.Field.CorrespondingTupleField?.Name ?? fieldReference.Field.Name;
                if (TryResolveMemberAlias(
                        fieldReference.Instance,
                        fieldMemberName,
                        depth,
                        crossedReferenceBoundary,
                        out var fieldMemberAliases))
                {
                    return fieldMemberAliases;
                }

                return CombineFieldTargets(
                    ResolveTargets(
                        fieldReference.Instance,
                        depth + 1,
                        crossedReferenceBoundary || (depth > 0 && fieldReference.Type?.IsReferenceType == true),
                        visitedSymbols),
                    fieldReference.Field,
                    depth);

            case IEventReferenceOperation eventReference when eventReference.Instance is not null:
                return ResolveTargets(
                    eventReference.Instance,
                    depth + 1,
                    crossedReferenceBoundary || (depth > 0 && eventReference.Type?.IsReferenceType == true),
                    visitedSymbols);

            case IConditionalOperation conditional:
                return ConstAliasState.Union(
                    ResolveTargets(
                        conditional.WhenTrue,
                        depth,
                        crossedReferenceBoundary,
                        new(visitedSymbols, SymbolEqualityComparer.Default)),
                    ResolveTargets(
                        conditional.WhenFalse,
                        depth,
                        crossedReferenceBoundary,
                        new(visitedSymbols, SymbolEqualityComparer.Default)));

            case ICoalesceOperation coalesce:
                return ConstAliasState.Union(
                    ResolveTargets(
                        coalesce.Value,
                        depth,
                        crossedReferenceBoundary,
                        new(visitedSymbols, SymbolEqualityComparer.Default)),
                    ResolveTargets(
                        coalesce.WhenNull,
                        depth,
                        crossedReferenceBoundary,
                        new(visitedSymbols, SymbolEqualityComparer.Default)));

            case IInvocationOperation
            {
                IsImplicit: true,
                TargetMethod.Name: "GetEnumerator" or "GetAsyncEnumerator",
                Instance: { } instance,
            }:
                return ResolveTargets(instance, depth, crossedReferenceBoundary, visitedSymbols);

            case IInvocationOperation invocation
                when ConstBuiltInContracts.IsRuntimeHelpersGetSubArray(invocation.TargetMethod):
                if (invocation.Type is IArrayTypeSymbol subArr
                    && ConstBuiltInContracts.IsDeeplyImmutableType(subArr.ElementType))
                {
                    return ImmutableArray<ConstMutationTarget>.Empty;
                }

                return invocation.Arguments.FirstOrDefault(arg => arg.Parameter?.Ordinal == 0)?.Value is { } subArraySource
                    ? WithReferenceBoundary(
                        ResolveTargets(subArraySource, depth, crossedReferenceBoundary, visitedSymbols),
                        crossedReferenceBoundary)
                    : ImmutableArray<ConstMutationTarget>.Empty;

            case IInvocationOperation invocation
                when ConstBuiltInContracts.IsMutableViewSliceOrSpanAccessor(invocation.TargetMethod)
                && invocation.Instance is { } mutableSliceInstance:
                return ResolveTargets(mutableSliceInstance, depth, crossedReferenceBoundary, visitedSymbols);

            case IInvocationOperation invocation
                when ConstBuiltInContracts.IsReadOnlyViewTransform(invocation.TargetMethod)
                && invocation.Instance is { } viewInstance:
                return ResolveTargets(viewInstance, depth, crossedReferenceBoundary, visitedSymbols);

            case IInvocationOperation invocation
                when ConstBuiltInContracts.IsElementReturningReceiverMethod(invocation.TargetMethod)
                && invocation.Instance is { } elementMethodInstance:
                return ResolveTargets(
                    elementMethodInstance,
                    depth + 1,
                    crossedReferenceBoundary || (depth > 0 && invocation.Type?.IsReferenceType == true),
                    visitedSymbols);

            case ICollectionExpressionOperation collectionExpr
                when ConstBuiltInContracts.IsReadOnlySpanOrMemoryType(collectionExpr.Type):
                var collectionTargets = ImmutableArray<ConstMutationTarget>.Empty;
                foreach (var element in collectionExpr.Elements)
                {
                    var elementTargets = element is ISpreadOperation spread
                        ? ResolveTargets(
                            spread.Operand,
                            depth,
                            crossedReferenceBoundary,
                            new(visitedSymbols, SymbolEqualityComparer.Default))
                        : ResolveTargets(
                            element,
                            depth - 1,
                            crossedReferenceBoundary,
                            new(visitedSymbols, SymbolEqualityComparer.Default));
                    collectionTargets = ConstAliasState.Union(collectionTargets, elementTargets);
                }

                return collectionTargets;

            case IInvocationOperation invocation
                when ConstBuiltInContracts.IsReadOnlyViewFactory(invocation.TargetMethod)
                || (ConstBuiltInContracts.IsMutableViewFactory(invocation.TargetMethod)
                    && IsConvertedToReadOnlyView(invocation)):
                return invocation.Arguments.FirstOrDefault(arg => arg.Parameter?.Ordinal == 0)?.Value is { } viewSource
                    ? ResolveTargets(viewSource, depth, crossedReferenceBoundary, visitedSymbols)
                    : ImmutableArray<ConstMutationTarget>.Empty;

            case IInvocationOperation invocation
                when ConstBuiltInContracts.IsLinqElementReturning(invocation.TargetMethod):
                return invocation.Arguments.FirstOrDefault(arg => arg.Parameter?.Ordinal == 0)?.Value is { } linqElementSource
                    ? ResolveTargets(
                        linqElementSource,
                        depth + 1,
                        crossedReferenceBoundary || (depth > 0 && invocation.Type?.IsReferenceType == true),
                        visitedSymbols)
                    : ImmutableArray<ConstMutationTarget>.Empty;

            case IInvocationOperation invocation
                when ConstBuiltInContracts.IsLinqSequencePreserving(invocation.TargetMethod):
                var firstSeq = invocation.Arguments.FirstOrDefault(arg => arg.Parameter?.Ordinal == 0)?.Value is { } seqSource0
                    ? ResolveTargets(seqSource0, depth, crossedReferenceBoundary, visitedSymbols)
                    : ImmutableArray<ConstMutationTarget>.Empty;
                if (invocation.TargetMethod.Name is "Concat" or "Union" or "UnionBy"
                    && invocation.Arguments.FirstOrDefault(arg => arg.Parameter?.Ordinal == 1)?.Value is { } seqSource1)
                {
                    var secondSeq = ResolveTargets(
                        seqSource1,
                        depth,
                        crossedReferenceBoundary,
                        new(visitedSymbols, SymbolEqualityComparer.Default));
                    return ConstAliasState.Union(firstSeq, secondSeq);
                }

                return firstSeq;

            case IInvocationOperation invocation
                when ConstContractResolver.TryGetReturnConstDepths(invocation.TargetMethod, out var returnDepths)
                && (returnDepths & ~1U) != 0:
                return ImmutableArray.Create(new ConstMutationTarget(invocation.TargetMethod, depth, isReturnValue: true));

            case IObjectCreationOperation creation
                when creation.Constructor is not null
                && ConstBuiltInContracts.IsReadOnlyViewFactory(creation.Constructor):
                return creation.Arguments.FirstOrDefault(arg => arg.Parameter?.Ordinal == 0)?.Value is { } createdViewSource
                    ? ResolveTargets(createdViewSource, depth, crossedReferenceBoundary, visitedSymbols)
                    : ImmutableArray<ConstMutationTarget>.Empty;

            case IFlowCaptureReferenceOperation captureReference:
                return ApplyPath(State.GetCapture(captureReference.Id), depth, crossedReferenceBoundary);

            case IParameterReferenceOperation parameterReference:
                return ResolveSymbol(parameterReference.Parameter, depth, crossedReferenceBoundary, visitedSymbols);

            case ILocalReferenceOperation localReference:
                return ResolveSymbol(localReference.Local, depth, crossedReferenceBoundary, visitedSymbols);

            case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance, }:
                return ImmutableArray.Create(new ConstMutationTarget(owningSymbol, depth - 1));

            default:
                return ImmutableArray<ConstMutationTarget>.Empty;
        }
    }

    private bool TryResolveMemberAlias(
        IOperation instance,
        string memberName,
        int depth,
        bool crossedReferenceBoundary,
        out ImmutableArray<ConstMutationTarget> resolved)
    {
        if (TryGetDirectVariable(instance) is { } containerSymbol)
        {
            var memberAliases = State.GetMemberAliases(containerSymbol, memberName);
            if (!memberAliases.IsEmpty)
            {
                resolved = ApplyPath(memberAliases, depth, crossedReferenceBoundary);
                return true;
            }
        }

        resolved = ImmutableArray<ConstMutationTarget>.Empty;
        return false;
    }

    private bool IsStaticMemberOfOwningType(ISymbol member)
    {
        return owningSymbol.IsStatic
               && SymbolEqualityComparer.Default.Equals(member.ContainingType, owningSymbol.ContainingType);
    }

    private ImmutableArray<ConstMutationTarget> ResolveSymbol(
        ISymbol symbol,
        int depth,
        bool crossedReferenceBoundary,
        HashSet<ISymbol> visitedSymbols)
    {
        var aliases = State.GetAliases(symbol);
        var targets = ApplyPath(aliases, depth, crossedReferenceBoundary);
        if ((symbol is ILocalSymbol local && State.TryGetLocalDepths(local, out _))
            || (symbol is IParameterSymbol parameter && TryGetProtectedDepths(parameter, out _)))
        {
            targets = ConstAliasState.Union(
                targets,
                ImmutableArray.Create(new ConstMutationTarget(symbol, depth)));
        }

        if (!visitedSymbols.Add(symbol))
        {
            return targets;
        }

        return targets.IsEmpty
            ? ImmutableArray.Create(new ConstMutationTarget(symbol, depth))
            : targets;
    }

    private static ImmutableArray<ConstMutationTarget> CombineFieldTargets(
        in ImmutableArray<ConstMutationTarget> parentTargets,
        IFieldSymbol field,
        int depth)
    {
        if (!ConstContractResolver.TryGetConstDepths(field, out _))
        {
            return parentTargets;
        }

        return ConstAliasState.Union(
            parentTargets,
            ImmutableArray.Create(new ConstMutationTarget(field, depth)));
    }

    private static ImmutableArray<ConstMutationTarget> CombinePropertyReturnTargets(
        in ImmutableArray<ConstMutationTarget> parentTargets,
        IPropertySymbol property,
        int depth)
    {
        if (property.GetMethod is not { } getter
            || !ConstContractResolver.TryGetReturnConstDepths(getter, out var returnDepths)
            || (returnDepths & ~1U) == 0)
        {
            return parentTargets;
        }

        return ConstAliasState.Union(
            parentTargets,
            ImmutableArray.Create(new ConstMutationTarget(getter, depth, isReturnValue: true)));
    }

    private bool TryGetProtectedDepths(in ConstMutationTarget target, out uint depths)
    {
        if (target.IsReturnValue)
        {
            if (target.Symbol is IMethodSymbol method
                && ConstContractResolver.TryGetReturnConstDepths(method, out depths))
            {
                depths &= ~1U;
                return depths != 0;
            }

            depths = 0;
            return false;
        }

        return TryGetProtectedDepths(target.Symbol, out depths);
    }

    private bool TryGetProtectedDepths(ISymbol symbol, out uint depths)
    {
        if (symbol is ILocalSymbol local)
        {
            if (State.TryGetLocalDepths(local, out depths))
            {
                return true;
            }

            return ConstContractResolver.TryGetValueTypeDefaultConstDepths(local.Type, out depths);
        }

        if (symbol is IParameterSymbol { RefKind: RefKind.Out, })
        {
            depths = default;
            return false;
        }

        if (TryGetAccessorDepths(symbol, includeDefaultPropertyContracts: mode == ConstAnalysisMode.Strict, out depths))
        {
            return true;
        }

        var found = ConstContractResolver.TryGetConstDepths(symbol, out depths);
        if (symbol is IParameterSymbol parameter)
        {
            if (mode != ConstAnalysisMode.AnnotatedOnly
                && parameter.RefKind is RefKind.In or RefKind.RefReadOnlyParameter
                && !ConstContractResolver.HasDirectConstAttribute(parameter)
                && !ConstContractResolver.IsMarkedMutable(parameter))
            {
                depths = uint.MaxValue;
                found = true;
            }

            if (IsOwningExtensionReceiver(parameter)
                && TryGetProtectedDepths(owningSymbol, out var ownerDepths))
            {
                depths |= ConstDepthMask.ShiftLeftSaturating(ownerDepths, 1);
                found = true;
            }
        }
        else if (mode == ConstAnalysisMode.Strict
                 && symbol is IMethodSymbol method
                 && ConstBuiltInContracts.IsStandardReadOnlyObjectMethod(method)
                 && !ConstContractResolver.HasDirectConstAttribute(method)
                 && !ConstContractResolver.IsMarkedMutable(method))
        {
            depths = uint.MaxValue;
            found = true;
        }

        return found;
    }

    private bool IsOwningExtensionReceiver(IParameterSymbol parameter)
    {
        return ConstContractResolver.GetExtensionReceiverParameter(owningSymbol) is { } extReceiver
            && SymbolEqualityComparer.Default.Equals(extReceiver, parameter);
    }

    private static bool TryGetAccessorDepths(
        ISymbol symbol,
        bool includeDefaultPropertyContracts,
        out uint depths)
    {
        if (symbol is not IMethodSymbol accessor
            || accessor.MethodKind is not (MethodKind.PropertyGet or MethodKind.PropertySet)
            || accessor.AssociatedSymbol is not IPropertySymbol property)
        {
            depths = default;
            return false;
        }

        if (ConstContractResolver.TryGetAccessorDepths(accessor, out depths))
        {
            return true;
        }

        if (ConstContractResolver.IsMarkedMutable(accessor)
            || (!ConstContractResolver.HasDirectConstAttribute(accessor) && ConstContractResolver.IsMarkedMutable(property)))
        {
            depths = 0;
            return true;
        }

        if (!includeDefaultPropertyContracts)
        {
            depths = default;
            return false;
        }

        depths = accessor.MethodKind == MethodKind.PropertyGet
            ? uint.MaxValue
            : (uint.MaxValue << 1);
        return true;
    }

    private static ImmutableArray<ConstMutationTarget> WithReferenceBoundary(
        in ImmutableArray<ConstMutationTarget> targets,
        bool crossedReferenceBoundary)
    {
        return targets
            .Select(target => new ConstMutationTarget(
                target.Symbol,
                target.Depth,
                requiresReferenceBoundary: !crossedReferenceBoundary || target.RequiresReferenceBoundary,
                isReturnValue: target.IsReturnValue))
            .ToImmutableArray();
    }

    private static IOperation UnwrapConversion(IOperation operation)
    {
        while (operation is IConversionOperation conversion)
        {
            operation = conversion.Operand;
        }

        return operation;
    }

    private ISymbol? TryGetAssignableVariable(IOperation target)
    {
        return target switch
        {
            ILocalReferenceOperation localReference => localReference.Local,
            IParameterReferenceOperation parameterReference => parameterReference.Parameter,
            IFlowCaptureReferenceOperation captureReference => State.GetCaptureVariable(captureReference.Id),
            _ => null,
        };
    }

    private static ISymbol? TryGetDirectVariable(IOperation target)
    {
        return UnwrapConversion(target) switch
        {
            ILocalReferenceOperation localReference => localReference.Local,
            IParameterReferenceOperation parameterReference => parameterReference.Parameter,
            _ => null,
        };
    }

    private static RefKind GetRefKind(ISymbol symbol)
    {
        return symbol switch
        {
            ILocalSymbol local => local.RefKind,
            IParameterSymbol parameter => parameter.RefKind,
            _ => RefKind.None,
        };
    }

    private static bool IsValidConstLocalInitializer(IInvocationOperation invocation)
    {
        return invocation.Parent is IVariableInitializerOperation
        {
            Parent: IVariableDeclaratorOperation,
        }

               || (invocation.Parent is ISimpleAssignmentOperation
               {
                   Target: ILocalReferenceOperation,
               }

               && IsDirectInitializerSyntax(invocation.Syntax));
    }

    private static bool IsDirectInitializerSyntax(SyntaxNode invocationSyntax)
    {
        var valueSyntax = invocationSyntax;
        if (valueSyntax.Parent is RefExpressionSyntax refExpression)
        {
            valueSyntax = refExpression;
        }

        if (valueSyntax.Parent is not EqualsValueClauseSyntax equalsValue
            || equalsValue.Parent is not VariableDeclaratorSyntax)
        {
            return false;
        }

        return equalsValue.Value == valueSyntax;
    }

    private static bool TryGetConstLocalDepths(IInvocationOperation invocation, out uint depths)
    {
        var depthArgument = invocation.Arguments.FirstOrDefault(argument => argument.Parameter?.Ordinal == 1);
        if (depthArgument is null)
        {
            depths = uint.MaxValue;
            return true;
        }

        if (depthArgument.Value.ConstantValue.Value is uint value)
        {
            depths = value;
            return true;
        }

        depths = default;
        return false;
    }

    private static ImmutableArray<ConstMutationTarget> AddDepth(
        in ImmutableArray<ConstMutationTarget> targets,
        int depth)
    {
        if (depth == 0 || targets.IsEmpty)
        {
            return targets;
        }

        return targets
            .Select(target => new ConstMutationTarget(
                target.Symbol,
                target.Depth + depth,
                target.RequiresReferenceBoundary,
                target.IsReturnValue))
            .ToImmutableArray();
    }

    private static ImmutableArray<ConstMutationTarget> ApplyPath(
        in ImmutableArray<ConstMutationTarget> targets,
        int depth,
        bool crossedReferenceBoundary)
    {
        if (!crossedReferenceBoundary)
        {
            return AddDepth(targets, depth);
        }

        return targets
            .Select(target => new ConstMutationTarget(
                target.Symbol,
                target.Depth + depth,
                isReturnValue: target.IsReturnValue))
            .ToImmutableArray();
    }

    private ImmutableArray<ConstMutationTarget> ResolveAssignmentTargets(ISymbol symbol, IOperation? value)
    {
        var type = symbol switch
        {
            ILocalSymbol local => local.Type,
            IParameterSymbol parameter => parameter.Type,
            _ => null,
        };
        return ResolveAssignmentTargets(symbol, type, GetRefKind(symbol), value);
    }

    private ImmutableArray<ConstMutationTarget> ResolveAssignmentTargets(
        ISymbol symbol,
        ITypeSymbol? type,
        RefKind refKind,
        IOperation? value)
    {
        var targets = ResolveTargets(value)
            .Where(target => !SymbolEqualityComparer.Default.Equals(target.Symbol, symbol))
            .ToImmutableArray();
        return ApplyValueCopyBoundary(type, refKind, targets);
    }

    private static ImmutableArray<ConstMutationTarget> ApplyValueCopyBoundary(
        ITypeSymbol? type,
        RefKind refKind,
        in ImmutableArray<ConstMutationTarget> targets)
    {
        if (refKind != RefKind.None || type is null)
        {
            return targets;
        }

        if (type.IsValueType && !ConstBuiltInContracts.IsMemoryViewType(type))
        {
            return targets
                .Select(target => new ConstMutationTarget(
                    target.Symbol,
                    target.Depth,
                    requiresReferenceBoundary: true,
                    isReturnValue: target.IsReturnValue))
                .ToImmutableArray();
        }

        if (type.IsReferenceType)
        {
            return targets
                .Select(target => target.Depth > 0 && target.RequiresReferenceBoundary
                    ? new ConstMutationTarget(
                        target.Symbol,
                        target.Depth,
                        requiresReferenceBoundary: false,
                        isReturnValue: target.IsReturnValue)
                    : target)
                .ToImmutableArray();
        }

        return targets;
    }

    private static IOperation? GetValueArgument(IInvocationOperation invocation)
    {
        return invocation.Arguments.FirstOrDefault(argument => argument.Parameter?.Ordinal == 0)?.Value;
    }

    private void RebindRefAlias(ISimpleAssignmentOperation operation)
    {
        if (operation.Target is not ILocalReferenceOperation { Local.RefKind: not RefKind.None, } localReference)
        {
            return;
        }

        if (operation.Value is IInvocationOperation invocation
            && ConstContractResolver.IsConstLocal(invocation.TargetMethod)
            && TryGetConstLocalDepths(invocation, out var depths))
        {
            State.SetLocalDepths(localReference.Local, depths);
            State.SetAliases(localReference.Local, ResolveTargets(GetValueArgument(invocation)));
            return;
        }

        State.SetAliases(localReference.Local, ResolveTargets(operation.Value));
    }

    private void SetForEachAliases(IOperation loopControlVariable, in ImmutableArray<ConstMutationTarget> targets)
    {
        switch (loopControlVariable)
        {
            case IVariableDeclaratorOperation declarator:
                State.SetAliases(
                    declarator.Symbol,
                    ApplyValueCopyBoundary(declarator.Symbol.Type, declarator.Symbol.RefKind, targets));
                break;

            case ILocalReferenceOperation localReference:
                State.SetAliases(
                    localReference.Local,
                    ApplyValueCopyBoundary(localReference.Local.Type, localReference.Local.RefKind, targets));
                break;

            case ITupleOperation tuple:
                var elementTargets = AddDepth(targets, 1);
                foreach (var element in tuple.Elements)
                {
                    SetForEachAliases(element, elementTargets);
                }

                break;

            case IDeclarationExpressionOperation declaration:
                foreach (var child in declaration.ChildOperations)
                {
                    SetForEachAliases(child, targets);
                }

                break;
        }
    }
}