// -----------------------------------------------------------------------
// <copyright file="LocalLifetimeWalker.Transfers.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using TedToolkit.Annotations.Analyzer.Lifetime.Contracts;
using TedToolkit.Annotations.Analyzer.Lifetime.Model;

namespace TedToolkit.Annotations.Analyzer.Lifetime.Analysis.Local;

/// <summary>
/// Ownership-transfer, <see langword="out"/>/<see langword="ref"/> handling, return, and deconstruction helpers for <see cref="LocalLifetimeWalker"/>.
/// </summary>
internal sealed partial class LocalLifetimeWalker
{
    /// <summary>
    /// Handles a returned expression (including CFG return branch values).
    /// </summary>
    /// <param name="returnedValue">The returned expression.</param>
    /// <param name="returnLocation">The return location.</param>
    /// <param name="alreadyVisited">Whether the expression was already visited.</param>
    internal void HandleReturnValue(IOperation returnedValue, Location returnLocation, bool alreadyVisited = false)
    {
        if (!alreadyVisited)
        {
            Visit(returnedValue);
        }

        if (State.Resolve(returnedValue) is ITupleOperation tupleReturn)
        {
            foreach (var element in tupleReturn.Elements)
            {
                HandleReturnValue(element, element.Syntax.GetLocation(), alreadyVisited: true);
            }

            return;
        }

        State.ObserveAsyncDisposeResult(returnedValue);
        AsyncDisposeTracker.ObserveInlineReturn(State, contract, returnedValue);

        if (LifetimeOperationHelpers.GetReferencedSymbol(State.Resolve(returnedValue)) is { } retSym
            && State.GetBoundObjects(retSym) is { Count: > 1, } multiBound)
        {
            ReturnBoundResources(multiBound, returnedValue, returnLocation);
            return;
        }

        if (!State.TryResolveLifetimeObject(returnedValue, out var resource))
        {
            var multiResolved = new List<LifetimeObject>();
            State.CollectResolvedLifetimeObjects(returnedValue, multiResolved);
            if (multiResolved.Count > 1)
            {
                foreach (var candidate in multiResolved)
                {
                    if (!ShouldReportFor(candidate))
                    {
                        continue;
                    }

                    if (TryReportLocalBorrowEscape(candidate, returnLocation, candidate.Symbol.Name))
                    {
                        continue;
                    }

                    if (candidate.IsUsing)
                    {
                        _diagnostics.ReportReturn(
                            LifetimeTransitionResultType.USING_MANAGED,
                            returnLocation,
                            candidate.Symbol.Name,
                            candidate.CreationLocation);
                    }
                    else if (candidate.HasReleasedState && !candidate.HasMovedState)
                    {
                        _diagnostics.ReportReturn(
                            LifetimeTransitionResultType.RELEASED,
                            returnLocation,
                            candidate.Symbol.Name,
                            candidate.CreationLocation);
                    }
                }

                return;
            }

            if (owningMethod is not null
                && TryCreateFromExpression(owningMethod, returnedValue, returnLocation, isUsing: false, out var tempResource)
                && !TryReportLocalBorrowEscape(tempResource, returnLocation, returnedValue.Syntax.ToString())
                && (tempResource.IsBorrowed || tempResource.IsStaticBorrow)
                && LifetimeContractSemantics.IsReturnOwned(owningMethod, contract))
            {
                _diagnostics.ReportRelease(
                    LifetimeTransitionResultType.BORROWED,
                    returnLocation,
                    returnedValue.Syntax.ToString(),
                    returnLocation);
            }

            return;
        }

        ReturnBoundResources([resource,], returnedValue, returnLocation);
    }

    private void ReturnBoundResources(
        IReadOnlyList<LifetimeObject> resources,
        IOperation returnedValue,
        Location returnLocation)
    {
        var reportedEscape = false;
        var reportedBorrowed = false;
        var reportedReturn = false;
        foreach (var resource in resources)
        {
            if (!ShouldReportFor(resource))
            {
                continue;
            }

            if (resource.IsBorrowed || resource.IsStaticBorrow)
            {
                if (!reportedEscape && TryReportLocalBorrowEscape(resource, returnLocation, resource.Symbol.Name))
                {
                    reportedEscape = true;
                }
                else if (!reportedBorrowed
                    && owningMethod is not null
                    && LifetimeContractSemantics.IsReturnOwned(owningMethod, contract))
                {
                    reportedBorrowed = true;
                    _diagnostics.ReportRelease(
                        LifetimeTransitionResultType.BORROWED,
                        returnLocation,
                        resource.Symbol.Name,
                        resource.CreationLocation);
                }

                continue;
            }

            if (!reportedEscape && TryReportLocalBorrowEscape(resource, returnLocation, resource.Symbol.Name))
            {
                reportedEscape = true;
                resource.Move();
                continue;
            }

            BorrowLifetimeBinder.CheckHostBorrowsBeforeMutation(
                resource,
                returnedValue,
                returnLocation,
                State,
                liveness,
                _diagnostics);

            if (resource.IsUsing)
            {
                if (!reportedReturn)
                {
                    reportedReturn = true;
                    _diagnostics.ReportReturn(
                        LifetimeTransitionResultType.USING_MANAGED,
                        returnLocation,
                        resource.Symbol.Name,
                        resource.CreationLocation);
                }

                continue;
            }

            var moveResult = resource.Move();
            if (!reportedReturn && moveResult != LifetimeTransitionResultType.SUCCEEDED)
            {
                reportedReturn = true;
                _diagnostics.ReportReturn(moveResult, returnLocation, resource.Symbol.Name, resource.CreationLocation);
            }
        }
    }

    private void CheckMethodArguments(
        IOperation callOrCreation,
        IMethodSymbol targetMethod,
        in ImmutableArray<IArgumentOperation> arguments)
    {
        var invocation = callOrCreation as IInvocationOperation;
        var creation = callOrCreation as IObjectCreationOperation;

        foreach (var argument in arguments)
        {
            if (argument.Parameter is null)
            {
                continue;
            }

            var param = argument.Parameter;

            // Escaping callback check (TAL010)
            if (LifetimeContractSemantics.IsEscapingDelegateParameter(param))
            {
                CallbackEscapeChecker.Check(
                    argument.Value,
                    State,
                    graph,
                    mode,
                    isAnnotatedBoundary: LifetimeContractSemantics.HasOwnedAttribute(param)
                        || BuiltInContracts.IsBuiltInEscapingDelegateParameter(param),
                    _diagnostics);
            }

            // [Release] parameter check (e.g., ArrayPool.Return(arr), DisposeAndClear(ref s), or ReleasedBy target)
            if (LifetimeContractSemantics.IsReleaseParameter(param))
            {
                ConsumeArgument(argument.Value, callOrCreation, isReleaseSink: true, isSwapRef: param.RefKind == RefKind.Ref);
                continue;
            }

            // [Owned] parameter check (unconditional or conditional)
            if (LifetimeContractSemantics.TryGetEffectiveOwnedSpec(param, contract, out var ownedSpec, out var isExplicitOrBuiltIn))
            {
                if (ownedSpec.HasReturnCondition)
                {
                    continue;
                }

                var shouldMove = ownedSpec.ConditionParameter is null
                    || LifetimeContractSemantics.EvaluateParameterCondition(
                        invocation,
                        creation,
                        ownedSpec.ConditionParameter,
                        ownedSpec.ExpectedValue,
                        targetMethod);

                if (shouldMove)
                {
                    ConsumeArgument(
                        argument.Value,
                        callOrCreation,
                        isReleaseSink: false,
                        isSwapRef: param.RefKind == RefKind.Ref,
                        isAnnotatedBoundary: isExplicitOrBuiltIn);
                }
            }
        }
    }

    private void ConsumeArgument(
        IOperation argumentValue,
        IOperation callSite,
        bool isReleaseSink,
        bool isSwapRef,
        bool isAnnotatedBoundary = true)
    {
        var symbol = LifetimeOperationHelpers.GetReferencedSymbol(argumentValue);
        var boundResources = symbol is not null ? State.GetBoundObjects(symbol) : Array.Empty<LifetimeObject>();
        if (symbol is null || boundResources.Count == 0)
        {
            ReportDirectBorrowedConsumption(argumentValue, argumentValue.Syntax.GetLocation());
            return;
        }

        var reportedAny = false;
        var reportedResults = new HashSet<LifetimeTransitionResultType>();
        foreach (var resource in boundResources)
        {
            if (!ShouldReportFor(resource, isAnnotatedBoundary))
            {
                continue;
            }

            reportedAny = true;
            BorrowLifetimeBinder.CheckHostBorrowsBeforeMutation(
                resource,
                callSite,
                argumentValue.Syntax.GetLocation(),
                State,
                liveness,
                _diagnostics);

            var result = isReleaseSink ? resource.Release() : resource.Move();
            if (!reportedResults.Add(result))
            {
                continue;
            }

            if (isReleaseSink)
            {
                _diagnostics.ReportRelease(result, argumentValue.Syntax.GetLocation(), symbol.Name, resource.CreationLocation);
            }
            else
            {
                _diagnostics.ReportMove(result, argumentValue.Syntax.GetLocation(), symbol.Name, resource.CreationLocation);
            }
        }

        if (!reportedAny || !isSwapRef || isReleaseSink)
        {
            return;
        }

        var swapped = State.Create(
            symbol,
            argumentValue.Syntax.GetLocation(),
            isUsing: symbol is ILocalSymbol local && State.IsUsingLocal(local),
            isBorrowed: false,
            isStaticBorrow: false,
            isFromAnnotatedOrBuiltIn: true);
        State.Set(symbol, swapped);
    }

    private void CheckOutputs(IMethodSymbol targetMethod, in ImmutableArray<IArgumentOperation> arguments, IOperation? instance)
    {
        foreach (var argument in arguments)
        {
            if (argument.Parameter is not { RefKind: RefKind.Out, } param)
            {
                continue;
            }

            var targetSymbol = LifetimeOperationHelpers.GetReferencedSymbol(argument.Value);
            if (targetSymbol is null)
            {
                continue;
            }

            if (LifetimeContractSemantics.TryGetEffectiveBorrowSpec(param, contract, out var borrowSpec, out var isBorrowAnnotated))
            {
                var borrow = BorrowLifetimeBinder.CreateBorrowObject(
                    targetSymbol,
                    argument.Value.Syntax.GetLocation(),
                    param,
                    borrowSpec,
                    targetMethod,
                    arguments,
                    instance,
                    contract,
                    State,
                    isAnnotatedOverride: isBorrowAnnotated);
                State.Set(targetSymbol, borrow);
                continue;
            }

            if (LifetimeContractSemantics.IsOutputOwned(param, contract))
            {
                var isAnnotated = LifetimeContractSemantics.HasOwnedAttribute(param)
                    || LifetimeDefaults.HasInstanceReleaseMethod(param.Type);
                var owned = State.Create(
                    targetSymbol,
                    argument.Value.Syntax.GetLocation(),
                    isUsing: targetSymbol is ILocalSymbol local && State.IsUsingLocal(local),
                    isBorrowed: false,
                    isStaticBorrow: false,
                    isFromAnnotatedOrBuiltIn: isAnnotated);
                State.Set(targetSymbol, owned);
            }
        }
    }

    private void CheckMemberOwnershipTransfer(ISimpleAssignmentOperation operation)
    {
        var prop = LifetimeOperationHelpers.GetReferencedProperty(operation.Target);
        var field = LifetimeOperationHelpers.GetReferencedField(operation.Target);
        var targetInstance = operation.Target switch
        {
            IFieldReferenceOperation fieldRef => fieldRef.Instance,
            IPropertyReferenceOperation propRef => propRef.Instance,
            _ => null,
        };
        var isCurrentInstance = targetInstance is null
            || LifetimeOperationHelpers.IsCurrentInstanceReference(targetInstance, owningMethod?.ContainingType);

        var explicitTransfersOwnership = (prop is not null && LifetimeContractSemantics.IsOwnedProperty(prop))
            || (field is not null && LifetimeContractSemantics.IsOwnedField(field));

        var symbol = LifetimeOperationHelpers.GetReferencedSymbol(operation.Value);
        var boundResources = symbol is not null ? State.GetBoundObjects(symbol) : Array.Empty<LifetimeObject>();

        var inferredTransfersOwnership = IsImplicitlyOwnedMemberTarget(field, prop, isCurrentInstance)
            && boundResources.Any(r => !r.IsBorrowed && !r.IsStaticBorrow);
        var transfersOwnership = explicitTransfersOwnership || inferredTransfersOwnership;

        if (!transfersOwnership)
        {
            if (prop is not null || field is not null)
            {
                ReportBorrowedTargetEscape(operation.Value, prop, field);
            }

            return;
        }

        var isAnnotatedBoundary = explicitTransfersOwnership
            || (field is not null && LifetimeDefaults.HasInstanceReleaseMethod(field.Type))
            || (prop is not null && LifetimeDefaults.HasInstanceReleaseMethod(prop.Type));

        MoveResourcesIntoTarget(operation.Value, operation, isAnnotatedBoundary);
    }

    private bool IsImplicitlyOwnedMemberTarget(IFieldSymbol? field, IPropertySymbol? prop, bool isCurrentInstance)
    {
        if (!isCurrentInstance)
        {
            return false;
        }

        if (field is { IsStatic: false, }
            && !LifetimeContractSemantics.IsBorrowedField(field)
            && LifetimeDefaults.IsResourceType(field.Type, contract))
        {
            return true;
        }

        return prop is { IsStatic: false, }
            && !LifetimeContractSemantics.HasBorrowAttribute(prop)
            && LifetimeDefaults.IsAutoProperty(prop)
            && LifetimeDefaults.IsResourceType(prop.Type, contract);
    }

    private void HandleOwnedRefAssignment(IParameterSymbol targetParam, ISimpleAssignmentOperation operation)
    {
        if (State.TryGet(targetParam, out var oldRef))
        {
            BorrowLifetimeBinder.CheckHostBorrowsBeforeMutation(
                oldRef,
                operation,
                operation.Target.Syntax.GetLocation(),
                State,
                liveness,
                _diagnostics);
            if (oldRef.HasOwnedState && !oldRef.IsUsing)
            {
                _diagnostics.ReportOverwrite(
                    LifetimeTransitionResultType.OWNERSHIP_LOSS,
                    operation.Target.Syntax.GetLocation(),
                    targetParam.Name);
            }
        }

        if (State.TryResolveLifetimeObject(operation.Value, out var rhsObj))
        {
            if (!TryReportLocalBorrowEscape(rhsObj, operation.Value.Syntax.GetLocation(), rhsObj.Symbol.Name))
            {
                if (rhsObj.IsBorrowed || rhsObj.IsStaticBorrow)
                {
                    _diagnostics.ReportMove(
                        LifetimeTransitionResultType.BORROWED,
                        operation.Value.Syntax.GetLocation(),
                        rhsObj.Symbol.Name,
                        rhsObj.CreationLocation);
                }
                else if (ShouldReportFor(rhsObj, isAnnotatedBoundary: true))
                {
                    BorrowLifetimeBinder.CheckHostBorrowsBeforeMutation(
                        rhsObj,
                        operation,
                        operation.Value.Syntax.GetLocation(),
                        State,
                        liveness,
                        _diagnostics);
                    var moveResult = rhsObj.Move();
                    _diagnostics.ReportMove(
                        moveResult,
                        operation.Value.Syntax.GetLocation(),
                        rhsObj.Symbol.Name,
                        rhsObj.CreationLocation);
                }
            }
        }
        else if (TryCreateFromExpression(
            targetParam,
            operation.Value,
            operation.Value.Syntax.GetLocation(),
            isUsing: false,
            out var tempRhs))
        {
            if (!TryReportLocalBorrowEscape(tempRhs, operation.Value.Syntax.GetLocation(), targetParam.Name)
                && (tempRhs.IsBorrowed || tempRhs.IsStaticBorrow))
            {
                _diagnostics.ReportMove(
                    LifetimeTransitionResultType.BORROWED,
                    operation.Value.Syntax.GetLocation(),
                    targetParam.Name,
                    operation.Value.Syntax.GetLocation());
            }
        }

        State.Set(
            targetParam,
            State.Create(
                targetParam,
                operation.Value.Syntax.GetLocation(),
                isUsing: false,
                isBorrowed: false,
                isStaticBorrow: false,
                isFromAnnotatedOrBuiltIn: true,
                requiresRelease: false));
    }

    private void ProcessDeconstructionPair(IOperation target, IOperation value, IOperation assignmentOp)
    {
        if (target is IDeclarationExpressionOperation decl)
        {
            target = decl.Expression;
        }

        var resolvedValue = State.Resolve(value);
        if (target is ITupleOperation targetTuple && resolvedValue is ITupleOperation valueTuple)
        {
            var count = Math.Min(targetTuple.Elements.Length, valueTuple.Elements.Length);
            for (var i = 0; i < count; i++)
            {
                ProcessDeconstructionPair(targetTuple.Elements[i], valueTuple.Elements[i], assignmentOp);
            }

            return;
        }

        if (target is IDiscardOperation)
        {
            CheckDiscardedResourceCreation(value);
            return;
        }

        var targetSym = LifetimeOperationHelpers.GetReferencedSymbol(target);
        if (targetSym is null)
        {
            return;
        }

        AssignSymbolTarget(targetSym, value, target.Syntax.GetLocation(), assignmentOp, checkOverwrite: true);
    }

    private void AssignSymbolTarget(
        ISymbol target,
        IOperation value,
        Location targetLocation,
        IOperation? assignmentOp,
        bool checkOverwrite)
    {
        if (LifetimeControlFlow.UnwrapConversions(value) is not IInvocationOperation casOp
            || !LifetimeOperationHelpers.IsInterlockedCompareExchange(casOp))
        {
            State.RemovePendingCasTransfer(target);
        }

        if (State.Resolve(value) is IFlowCaptureReferenceOperation captureRef
            && State.GetCaptureOrigins(captureRef.Id) is { Count: > 1, } origins)
        {
            var originObjects = new List<LifetimeObject>();
            var anyOwnedCreation = false;
            var anyAnnotated = false;
            foreach (var origin in origins)
            {
                State.CollectResolvedLifetimeObjects(origin, originObjects);
                if (TryInspectOwnedCreation(origin, out var isOriginAnnotated))
                {
                    anyOwnedCreation = true;
                    anyAnnotated |= isOriginAnnotated;
                }
            }

            if (originObjects.Count > 0 || anyOwnedCreation)
            {
                if (checkOverwrite && assignmentOp is not null)
                {
                    foreach (var existing in State.GetBoundObjects(target))
                    {
                        ReportOverwrite(existing, assignmentOp, targetLocation);
                    }
                }

                State.Remove(target);
                foreach (var originObj in originObjects)
                {
                    State.AddBinding(target, originObj);
                }

                if (anyOwnedCreation)
                {
                    var createdMulti = State.Create(
                        target,
                        value.Syntax.GetLocation(),
                        isUsing: State.IsUsingLocal(target),
                        isBorrowed: false,
                        isStaticBorrow: false,
                        isFromAnnotatedOrBuiltIn: anyAnnotated);
                    State.AddBinding(target, createdMulti);
                }

                return;
            }
        }

        if (State.TryResolveLifetimeObject(value, out var aliased))
        {
            if (ShouldReportFor(aliased))
            {
                _diagnostics.ReportUse(
                    aliased.Use(),
                    value.Syntax.GetLocation(),
                    aliased.Symbol.Name,
                    aliased.CreationLocation);
            }

            if (checkOverwrite && assignmentOp is not null)
            {
                foreach (var replaced in State.GetBoundObjects(target))
                {
                    if (!ReferenceEquals(replaced, aliased))
                    {
                        ReportOverwrite(replaced, assignmentOp, targetLocation);
                    }
                }
            }

            if (State.IsUsingLocal(target) && !aliased.IsBorrowed && !aliased.IsStaticBorrow)
            {
                aliased.MarkUsing();
            }

            State.Set(target, aliased);
            return;
        }

        if (checkOverwrite && assignmentOp is not null)
        {
            foreach (var oldResource in State.GetBoundObjects(target))
            {
                ReportOverwrite(oldResource, assignmentOp, targetLocation);
            }
        }

        if (TryCreateFromExpression(
            target,
            value,
            value.Syntax.GetLocation(),
            isUsing: State.IsUsingLocal(target),
            out var created))
        {
            State.Set(target, created);
        }
        else if (checkOverwrite)
        {
            State.Remove(target);
        }
    }

    private bool TryReportLocalBorrowEscape(LifetimeObject resource, Location reportLocation, string displayName)
    {
        if (resource.IsStaticBorrow
            || !(resource.BorrowHosts.FirstOrDefault(h => h.HostIsLocal) is { HostSymbol: not null, } localHost))
        {
            return false;
        }

        _diagnostics.ReportBorrowViolation(
            reportLocation,
            displayName,
            localHost.HostSymbol.Name,
            localHost.BorrowLocation);
        return true;
    }

    private void CheckAtomicTransfer(IInvocationOperation operation)
    {
        var isExchange = LifetimeOperationHelpers.IsInterlockedExchange(operation);
        var isCompareExchange = LifetimeOperationHelpers.IsInterlockedCompareExchange(operation);
        var isVolatileWrite = LifetimeOperationHelpers.IsVolatileWrite(operation);
        if (!isExchange && !isCompareExchange && !isVolatileWrite)
        {
            return;
        }

        var targetOp = operation.Arguments[0].Value;
        var valueOp = operation.Arguments[1].Value;

        if (LifetimeOperationHelpers.GetReferencedSymbol(targetOp) is { } targetSym)
        {
            if (targetSym is IParameterSymbol { RefKind: RefKind.Ref, } refParam
                && LifetimeContractSemantics.IsTransferredInput(refParam))
            {
                if (!isCompareExchange)
                {
                    if (!LifetimeOperationHelpers.IsNullOrDefaultOperation(valueOp))
                    {
                        MoveResourcesIntoTarget(valueOp, operation, isAnnotatedBoundary: true);
                    }

                    State.Set(
                        refParam,
                        State.Create(
                            refParam,
                            valueOp.Syntax.GetLocation(),
                            isUsing: false,
                            isBorrowed: false,
                            isStaticBorrow: false,
                            isFromAnnotatedOrBuiltIn: true,
                            requiresRelease: false));
                }

                return;
            }

            if (targetSym is ILocalSymbol targetLocal)
            {
                if (isVolatileWrite)
                {
                    AssignSymbolTarget(targetLocal, valueOp, targetOp.Syntax.GetLocation(), operation, checkOverwrite: true);
                    return;
                }

                if (isExchange)
                {
                    MoveResourcesIntoTarget(targetOp, operation, isAnnotatedBoundary: false);
                    if (LifetimeOperationHelpers.IsNullOrDefaultOperation(valueOp))
                    {
                        State.Remove(targetLocal);
                        return;
                    }

                    var replacementSym = LifetimeOperationHelpers.GetReferencedSymbol(valueOp);
                    if (replacementSym is not null && State.GetBoundObjects(replacementSym).Count > 0)
                    {
                        if (MoveResourcesIntoTarget(valueOp, operation, isAnnotatedBoundary: false))
                        {
                            State.Set(
                                targetLocal,
                                State.Create(
                                    targetLocal,
                                    valueOp.Syntax.GetLocation(),
                                    isUsing: State.IsUsingLocal(targetLocal),
                                    isBorrowed: false,
                                    isStaticBorrow: false,
                                    isFromAnnotatedOrBuiltIn: false));
                        }
                        else
                        {
                            State.Remove(targetLocal);
                        }
                    }
                    else if (TryCreateFromExpression(
                        targetLocal,
                        valueOp,
                        valueOp.Syntax.GetLocation(),
                        State.IsUsingLocal(targetLocal),
                        out var created))
                    {
                        State.Set(targetLocal, created);
                    }
                    else
                    {
                        State.Remove(targetLocal);
                    }
                }

                return;
            }
        }

        ClassifyInterlockedTarget(
            targetOp,
            out var transfersOwnership,
            out var isBorrowedTarget,
            out var isAnnotatedBoundary);

        if (!transfersOwnership)
        {
            if (isBorrowedTarget)
            {
                ReportBorrowedTargetEscape(valueOp, prop: null, field: null);
            }

            return;
        }

        if (isExchange || isVolatileWrite)
        {
            MoveResourcesIntoTarget(valueOp, operation, isAnnotatedBoundary);
            return;
        }

        int? replacementIdentity = null;
        var valueSymbol = LifetimeOperationHelpers.GetReferencedSymbol(valueOp);
        var boundResources = valueSymbol is not null ? State.GetBoundObjects(valueSymbol) : Array.Empty<LifetimeObject>();
        if (valueSymbol is not null && boundResources.Count > 0)
        {
            var reported = new HashSet<LifetimeTransitionResultType>();
            foreach (var resource in boundResources)
            {
                if (!ShouldReportFor(resource, isAnnotatedBoundary))
                {
                    continue;
                }

                var validation = resource.ValidateMove();
                if (validation != LifetimeTransitionResultType.SUCCEEDED)
                {
                    if (reported.Add(validation))
                    {
                        _diagnostics.ReportMove(
                            validation,
                            valueOp.Syntax.GetLocation(),
                            valueSymbol.Name,
                            resource.CreationLocation);
                    }

                    continue;
                }

                BorrowLifetimeBinder.CheckHostBorrowsBeforeMutation(
                    resource,
                    operation,
                    valueOp.Syntax.GetLocation(),
                    State,
                    liveness,
                    _diagnostics);
                replacementIdentity ??= resource.Identity;
            }
        }

        var comparandOp = operation.Arguments[2].Value;
        var comparandIsNull = LifetimeOperationHelpers.IsNullOrDefaultOperation(comparandOp);
        var comparandSymbol = comparandIsNull ? null : LifetimeOperationHelpers.GetReferencedSymbol(State.Resolve(comparandOp));
        State.SetPendingCasTransfer(
            operation,
            new LifetimeObjectStore.PendingCasTransfer(
                replacementIdentity,
                returnObjectIdentity: null,
                comparandIsNull,
                comparandSymbol));
    }

    private bool MoveResourcesIntoTarget(IOperation valueOp, IOperation siteOp, bool isAnnotatedBoundary)
    {
        var symbol = LifetimeOperationHelpers.GetReferencedSymbol(valueOp);
        var boundResources = symbol is not null ? State.GetBoundObjects(symbol) : Array.Empty<LifetimeObject>();
        if (symbol is null || boundResources.Count == 0)
        {
            return false;
        }

        var movedAny = false;
        var reportedResults = new HashSet<LifetimeTransitionResultType>();
        foreach (var resource in boundResources)
        {
            if (!ShouldReportFor(resource, isAnnotatedBoundary))
            {
                continue;
            }

            BorrowLifetimeBinder.CheckHostBorrowsBeforeMutation(
                resource,
                siteOp,
                valueOp.Syntax.GetLocation(),
                State,
                liveness,
                _diagnostics);
            var result = resource.Move();
            if (result == LifetimeTransitionResultType.SUCCEEDED)
            {
                movedAny = true;
            }

            if (reportedResults.Add(result))
            {
                _diagnostics.ReportMove(result, valueOp.Syntax.GetLocation(), symbol.Name, resource.CreationLocation);
            }
        }

        return movedAny;
    }

    private void ReportBorrowedTargetEscape(IOperation valueOp, IPropertySymbol? prop, IFieldSymbol? field)
    {
        if (!TryResolveAssignedBorrow(valueOp, prop, field, out var escapingBorrow)
            || escapingBorrow.IsStaticBorrow
            || !(escapingBorrow.BorrowHosts.FirstOrDefault(h => h.HostIsLocal) is { HostSymbol: not null, } localHost))
        {
            return;
        }

        _diagnostics.ReportBorrowViolation(
            valueOp.Syntax.GetLocation(),
            escapingBorrow.Symbol.Name,
            localHost.HostSymbol.Name,
            localHost.BorrowLocation);
    }

    private void ClassifyInterlockedTarget(
        IOperation targetOp,
        out bool transfersOwnership,
        out bool isBorrowedTarget,
        out bool isAnnotatedBoundary)
    {
        if (LifetimeControlFlow.UnwrapConversions(targetOp) is IFieldReferenceOperation fieldRef)
        {
            var field = fieldRef.Field;
            var explicitOwned = LifetimeContractSemantics.IsOwnedField(field);
            isBorrowedTarget = LifetimeContractSemantics.IsBorrowedField(field);
            var isCurrentInstance = !field.IsStatic
                && LifetimeOperationHelpers.IsCurrentInstanceReference(fieldRef.Instance, owningMethod?.ContainingType);
            var implicitOwned = IsImplicitlyOwnedMemberTarget(field, prop: null, isCurrentInstance);
            transfersOwnership = explicitOwned || implicitOwned;
            isAnnotatedBoundary = explicitOwned || LifetimeDefaults.HasInstanceReleaseMethod(field.Type);
            return;
        }

        transfersOwnership = false;
        isBorrowedTarget = false;
        isAnnotatedBoundary = false;
    }
}