// -----------------------------------------------------------------------
// <copyright file="LocalLifetimeWalker.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using TedToolkit.Annotations.Analyzer.Lifetime.Contracts;
using TedToolkit.Annotations.Analyzer.Lifetime.Diagnostics;
using TedToolkit.Annotations.Analyzer.Lifetime.Model;

namespace TedToolkit.Annotations.Analyzer.Lifetime.Analysis.Local;

/// <summary>
/// Walks operations in a control-flow block and applies affine ownership and NLL borrow transitions.
/// </summary>
/// <param name="contract">The contract.</param>
/// <param name="mode">The mode.</param>
/// <param name="reportDiagnostic">The reportDiagnostic.</param>
/// <param name="initialState">The initialState.</param>
/// <param name="liveness">The liveness.</param>
/// <param name="localFunctionReleases">The localFunctionReleases.</param>
/// <param name="owningMethod">The owningMethod.</param>
/// <param name="graph">The control-flow graph.</param>
/// <param name="cancellationToken">The cancellationToken.</param>
internal sealed class LocalLifetimeWalker(
    DisposableContract contract,
    LifetimeAnalysisMode mode,
    Action<Diagnostic> reportDiagnostic,
    LifetimeObjectStore? initialState = null,
    NllBorrowLiveness? liveness = null,
    IReadOnlyDictionary<IMethodSymbol, HashSet<ILocalSymbol>>? localFunctionReleases = null,
    IMethodSymbol? owningMethod = null,
    ControlFlowGraph? graph = null,
    CancellationToken cancellationToken = default) : OperationWalker
{
    private readonly LifetimeDiagnosticReporter _diagnostics = new(reportDiagnostic);

    private bool _isVisitingReturnedValue;

    /// <summary>
    /// Gets or performs State.
    /// </summary>
    internal LifetimeObjectStore State { get; } = initialState ?? new();

    /// <summary>
    /// Gets or performs VisitAnonymousFunction.
    /// </summary>
    /// <param name="operation">The operation.</param>
    public override void VisitAnonymousFunction(IAnonymousFunctionOperation operation)
    {
        // Analyzed as its own operation block; captures are checked at escaping call sites.
    }

    /// <summary>
    /// Gets or performs VisitFlowCapture.
    /// </summary>
    /// <param name="operation">The operation.</param>
    public override void VisitFlowCapture(IFlowCaptureOperation operation)
    {
        base.VisitFlowCapture(operation);
        State.SetCaptureOrigin(operation.Id, operation.Value);
    }

    /// <summary>
    /// Gets or performs VisitConditional.
    /// </summary>
    /// <param name="operation">The operation.</param>
    public override void VisitConditional(IConditionalOperation operation)
    {
        Visit(operation.Condition);
        var branchEntry = State.Clone();

        Visit(operation.WhenTrue);
        ApplyTryConditionToStore(operation.Condition, branchTaken: true, State);
        var whenTrue = State.Clone();

        State.ReplaceWith(branchEntry);
        Visit(operation.WhenFalse);
        ApplyTryConditionToStore(operation.Condition, branchTaken: false, State);
        var whenFalse = State.Clone();

        State.ReplaceWith(LifetimeObjectStore.Merge(whenTrue, whenFalse));
    }

    /// <summary>
    /// Gets or performs VisitUsing.
    /// </summary>
    /// <param name="operation">The operation.</param>
    public override void VisitUsing(IUsingOperation operation)
    {
        Visit(operation.Resources);
        var usingResources = new List<LifetimeObject>();
        CollectDeclaredUsingResources(operation.Resources, usingResources);
        foreach (var resource in usingResources)
        {
            resource.MarkUsing();
        }

        Visit(operation.Body);

        foreach (var resource in usingResources)
        {
            CheckHostBorrowsBeforeMutation(resource, operation, operation.Syntax.GetLocation());
            resource.Release(allowUsingScopeExit: true);
        }
    }

    /// <summary>
    /// Gets or performs VisitUsingDeclaration.
    /// </summary>
    /// <param name="operation">The operation.</param>
    public override void VisitUsingDeclaration(IUsingDeclarationOperation operation)
    {
        base.VisitUsingDeclaration(operation);
        var usingResources = new List<LifetimeObject>();
        CollectDeclaredUsingResources(operation.DeclarationGroup, usingResources);
        foreach (var resource in usingResources)
        {
            resource.MarkUsing();
        }
    }

    /// <summary>
    /// Gets or performs VisitVariableDeclarator.
    /// </summary>
    /// <param name="operation">The operation.</param>
    public override void VisitVariableDeclarator(IVariableDeclaratorOperation operation)
    {
        base.VisitVariableDeclarator(operation);
        RegisterAsyncDisposeResult(operation.Symbol, operation.Initializer?.Value);

        if (operation.Initializer?.Value is null)
        {
            return;
        }

        if (State.TryResolveLifetimeObject(operation.Initializer.Value, out var aliased))
        {
            State.Set(operation.Symbol, aliased);
            return;
        }

        if (!TryCreateFromExpression(
                operation.Symbol,
                operation.Initializer.Value,
                operation.Initializer.Value.Syntax.GetLocation(),
                isUsing: State.IsUsingLocal(operation.Symbol),
                out var created))
        {
            return;
        }

        State.Set(operation.Symbol, created);
    }

    /// <summary>
    /// Gets or performs VisitSimpleAssignment.
    /// </summary>
    /// <param name="operation">The operation.</param>
    public override void VisitSimpleAssignment(ISimpleAssignmentOperation operation)
    {
        base.VisitSimpleAssignment(operation);

        CheckMemberOwnershipTransfer(operation);

        var target = LifetimeContractSemantics.GetReferencedSymbol(operation.Target);
        if (target is null)
        {
            return;
        }

        if (target is ILocalSymbol targetLocal)
        {
            RegisterAsyncDisposeResult(targetLocal, operation.Value);
        }

        if (target is IParameterSymbol targetParam
            && (targetParam.RefKind == RefKind.Out
                || (targetParam.RefKind == RefKind.Ref && LifetimeContractSemantics.IsTransferredInput(targetParam))))
        {
            if (State.TryResolveLifetimeObject(operation.Value, out var outVal)
                && ShouldReportFor(outVal, isAnnotatedBoundary: true))
            {
                CheckHostBorrowsBeforeMutation(outVal, operation, operation.Value.Syntax.GetLocation());
                var moveResult = outVal.Move();
                _diagnostics.ReportMove(moveResult, operation.Value.Syntax.GetLocation(), outVal.Symbol.Name, outVal.CreationLocation);
            }

            return;
        }

        if (State.TryResolveLifetimeObject(operation.Value, out var aliased))
        {
            if (State.TryGet(target, out var replaced) && !ReferenceEquals(replaced, aliased))
            {
                ReportOverwrite(replaced, operation, operation.Target.Syntax.GetLocation());
            }

            State.Set(target, aliased);
            return;
        }

        if (State.TryGet(target, out var oldResource))
        {
            ReportOverwrite(oldResource, operation, operation.Target.Syntax.GetLocation());
        }

        if (TryCreateFromExpression(
                target,
                operation.Value,
                operation.Value.Syntax.GetLocation(),
                isUsing: target is ILocalSymbol local && State.IsUsingLocal(local),
                out var created))
        {
            State.Set(target, created);
        }
        else
        {
            State.Remove(target);
        }
    }

    /// <summary>
    /// Gets or performs VisitInvocation.
    /// </summary>
    /// <param name="operation">The operation.</param>
    public override void VisitInvocation(IInvocationOperation operation)
    {
        base.VisitInvocation(operation);

        if (!CheckInstanceRelease(operation))
        {
            ReportReferencedUse(operation.Instance, operation.Syntax.GetLocation());
        }

        CheckMethodArguments(operation, operation.TargetMethod, operation.Arguments);
        CheckOutputs(operation.TargetMethod, operation.Arguments);
        CheckLocalFunctionRelease(operation);

        if (!(operation.TargetMethod.Name is "GetResult" or "Wait"))
        {
            return;
        }

        State.ObserveAsyncDisposeResult(operation.Instance);
    }

    /// <summary>
    /// Gets or performs VisitObjectCreation.
    /// </summary>
    /// <param name="operation">The operation.</param>
    public override void VisitObjectCreation(IObjectCreationOperation operation)
    {
        base.VisitObjectCreation(operation);
        if (operation.Constructor is null)
        {
            return;
        }

        CheckMethodArguments(operation, operation.Constructor, operation.Arguments);
        CheckOutputs(operation.Constructor, operation.Arguments);
    }

    /// <summary>
    /// Gets or performs VisitAwait.
    /// </summary>
    /// <param name="operation">The operation.</param>
    public override void VisitAwait(IAwaitOperation operation)
    {
        base.VisitAwait(operation);
        State.ObserveAsyncDisposeResult(operation.Operation);
    }

    /// <summary>
    /// Gets or performs VisitEventAssignment.
    /// </summary>
    /// <param name="operation">The operation.</param>
    public override void VisitEventAssignment(IEventAssignmentOperation operation)
    {
        base.VisitEventAssignment(operation);
        if (!operation.Adds)
        {
            return;
        }

        CheckEscapingCallbackArgument(operation.HandlerValue, isAnnotatedBoundary: true);
    }

    /// <summary>
    /// Gets or performs VisitArgument.
    /// </summary>
    /// <param name="operation">The operation.</param>
    public override void VisitArgument(IArgumentOperation operation)
    {
        base.VisitArgument(operation);
        if (operation.Parameter is null || operation.Parameter.RefKind == RefKind.Out)
        {
            return;
        }

        if (LifetimeContractSemantics.IsTransferredInput(operation.Parameter)
            || LifetimeContractSemantics.IsReleaseParameter(operation.Parameter))
        {
            return;
        }

        ReportReferencedUse(operation.Value, operation.Syntax.GetLocation());
    }

    /// <summary>
    /// Gets or performs VisitPropertyReference.
    /// </summary>
    /// <param name="operation">The operation.</param>
    public override void VisitPropertyReference(IPropertyReferenceOperation operation)
    {
        base.VisitPropertyReference(operation);
        ReportReferencedUse(operation.Instance, operation.Syntax.GetLocation());
    }

    /// <summary>
    /// Gets or performs VisitFieldReference.
    /// </summary>
    /// <param name="operation">The operation.</param>
    public override void VisitFieldReference(IFieldReferenceOperation operation)
    {
        base.VisitFieldReference(operation);
        ReportReferencedUse(operation.Instance, operation.Syntax.GetLocation());
    }

    /// <summary>
    /// Gets or performs VisitReturn.
    /// </summary>
    /// <param name="operation">The operation.</param>
    public override void VisitReturn(IReturnOperation operation)
    {
        _isVisitingReturnedValue = true;
        try
        {
            base.VisitReturn(operation);
        }
        finally
        {
            _isVisitingReturnedValue = false;
        }

        if (operation.ReturnedValue is null)
        {
            return;
        }

        HandleReturnValue(operation.ReturnedValue, operation.Syntax.GetLocation(), alreadyVisited: true);
    }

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
            _isVisitingReturnedValue = true;
            try
            {
                Visit(returnedValue);
            }
            finally
            {
                _isVisitingReturnedValue = false;
            }
        }

        State.ObserveAsyncDisposeResult(returnedValue);
        ObserveInlineReturnedAsyncDispose(returnedValue);

        if (!State.TryResolveLifetimeObject(returnedValue, out var resource))
        {
            if (owningMethod is not null
                && TryCreateFromExpression(owningMethod, returnedValue, returnLocation, isUsing: false, out var tempResource)
                && tempResource.IsBorrowed
                && !tempResource.IsStaticBorrow)
            {
                var localHost = tempResource.BorrowHosts.FirstOrDefault(h => h.HostIsLocal);
                if (localHost.HostSymbol is not null)
                {
                    _diagnostics.ReportBorrowViolation(
                        returnLocation,
                        returnedValue.Syntax.ToString(),
                        localHost.HostSymbol.Name,
                        localHost.BorrowLocation);
                }
            }

            return;
        }

        if (!ShouldReportFor(resource))
        {
            return;
        }

        if (resource.IsBorrowed && !resource.IsStaticBorrow)
        {
            var localHost = resource.BorrowHosts.FirstOrDefault(h => h.HostIsLocal);
            if (localHost.HostSymbol is not null)
            {
                _diagnostics.ReportBorrowViolation(
                    returnLocation,
                    resource.Symbol.Name,
                    localHost.HostSymbol.Name,
                    localHost.BorrowLocation);
            }

            return;
        }

        if (resource.IsStaticBorrow)
        {
            return;
        }

        CheckHostBorrowsBeforeMutation(resource, returnedValue, returnLocation);

        if (resource.IsUsing)
        {
            _diagnostics.ReportReturn(
                LifetimeTransitionResultType.USING_MANAGED,
                returnLocation,
                resource.Symbol.Name,
                resource.CreationLocation);
            return;
        }

        var moveResult = resource.Move();
        _diagnostics.ReportReturn(
            moveResult,
            returnLocation,
            resource.Symbol.Name,
            resource.CreationLocation);
    }

    /// <summary>
    /// Applies a <c>Try*</c> conditional branch outcome to a cloned state.
    /// </summary>
    /// <param name="condition">The branch condition.</param>
    /// <param name="branchTaken">Whether the branch condition evaluated to true.</param>
    /// <param name="state">The state to update.</param>
    /// <returns>The updated state.</returns>
    internal static LifetimeObjectStore ApplyTryEdge(
        IOperation condition,
        bool branchTaken,
        LifetimeObjectStore state)
    {
        var cloned = state.Clone();
        ApplyTryConditionToStore(condition, branchTaken, cloned);
        return cloned;
    }

    private static void ApplyTryConditionToStore(
        IOperation? condition,
        bool branchTaken,
        LifetimeObjectStore store)
    {
        var unwrapped = condition;
        var negated = false;
        while (unwrapped is IUnaryOperation { OperatorKind: UnaryOperatorKind.Not, } notOp)
        {
            negated = !negated;
            unwrapped = notOp.Operand;
        }

        if (unwrapped is not IInvocationOperation invocation)
        {
            return;
        }

        var effectiveReturn = negated ? !branchTaken : branchTaken;
        foreach (var arg in invocation.Arguments)
        {
            if (arg.Parameter is not { RefKind: RefKind.Out, } param
                || !LifetimeContractSemantics.TryGetOwnedSpec(param, out var spec)
                || !spec.HasReturnCondition
                || spec.ReturnValue == effectiveReturn)
            {
                continue;
            }

            var targetSymbol = LifetimeContractSemantics.GetReferencedSymbol(arg.Value);
            if (targetSymbol is not null && store.TryGet(targetSymbol, out var resource))
            {
                resource.Release(allowUsingScopeExit: true);
            }
        }
    }

    /// <summary>
    /// Gets or performs ReportEndOfScope.
    /// </summary>
    internal void ReportEndOfScope()
    {
        foreach (var resource in State.GetUniqueObjects())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ShouldReportFor(resource))
            {
                continue;
            }

            if (!State.IsGuaranteedReleased(resource))
            {
                _diagnostics.ReportUnreleased(resource);
            }

            _diagnostics.ReportUnobservedAsyncDispose(resource);
        }
    }

    private bool ShouldReportFor(LifetimeObject resource, bool isAnnotatedBoundary = false)
    {
        return mode != LifetimeAnalysisMode.AnnotatedOnly || resource.IsFromAnnotatedOrBuiltIn || isAnnotatedBoundary;
    }

    private bool CheckInstanceRelease(IInvocationOperation operation)
    {
        var isSync = contract.IsSynchronousRelease(operation.TargetMethod);
        var isAsync = contract.IsAsynchronousRelease(operation.TargetMethod);
        var isCustomRelease = LifetimeContractSemantics.IsReleaseMethod(operation.TargetMethod);
        if (!isSync && !isAsync && !isCustomRelease)
        {
            return false;
        }

        var targetSymbol = LifetimeContractSemantics.GetReferencedSymbol(operation.Instance);
        if (targetSymbol is null || !State.TryGet(targetSymbol, out var resource))
        {
            return true;
        }

        if (!ShouldReportFor(resource, isCustomRelease))
        {
            return true;
        }

        CheckHostBorrowsBeforeMutation(resource, operation, operation.Syntax.GetLocation());

        var result = resource.Release(allowUsingScopeExit: operation.IsImplicit);
        if (!operation.IsImplicit)
        {
            _diagnostics.ReportRelease(
                result,
                operation.Syntax.GetLocation(),
                targetSymbol.Name,
                resource.CreationLocation);
        }

        if (!isAsync || result != LifetimeTransitionResultType.SUCCEEDED)
        {
            return true;
        }

        if (IsAsyncResultObservedInline(operation))
        {
            return true;
        }

        resource.RegisterPendingAsyncDispose(operation.Syntax.GetLocation());
        return true;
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
                CheckEscapingCallbackArgument(
                    argument.Value,
                    isAnnotatedBoundary: LifetimeContractSemantics.HasOwnedAttribute(param)
                        || BuiltInContracts.IsBuiltInEscapingDelegateParameter(param));
            }

            // [Release] parameter check (e.g. ArrayPool.Return(arr) or DisposeAndClear(ref s))
            if (LifetimeContractSemantics.IsReleaseParameter(param))
            {
                ConsumeArgument(argument.Value, callOrCreation, isReleaseSink: true, isSwapRef: param.RefKind == RefKind.Ref);
                continue;
            }

            // [Owned] parameter check (unconditional or conditional)
            if (LifetimeContractSemantics.TryGetOwnedSpec(param, out var ownedSpec))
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
                    ConsumeArgument(argument.Value, callOrCreation, isReleaseSink: false, isSwapRef: param.RefKind == RefKind.Ref);
                }
            }
        }
    }

    private void ConsumeArgument(IOperation argumentValue, IOperation callSite, bool isReleaseSink, bool isSwapRef)
    {
        var symbol = LifetimeContractSemantics.GetReferencedSymbol(argumentValue);
        if (symbol is null || !State.TryGet(symbol, out var resource))
        {
            return;
        }

        if (!ShouldReportFor(resource, isAnnotatedBoundary: true))
        {
            return;
        }

        CheckHostBorrowsBeforeMutation(resource, callSite, argumentValue.Syntax.GetLocation());

        var result = isReleaseSink ? resource.Release() : resource.Move();
        if (isReleaseSink)
        {
            _diagnostics.ReportRelease(result, argumentValue.Syntax.GetLocation(), symbol.Name, resource.CreationLocation);
        }
        else
        {
            _diagnostics.ReportMove(result, argumentValue.Syntax.GetLocation(), symbol.Name, resource.CreationLocation);
        }

        if (!isSwapRef || isReleaseSink)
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

    private void CheckOutputs(IMethodSymbol targetMethod, in ImmutableArray<IArgumentOperation> arguments)
    {
        foreach (var argument in arguments)
        {
            if (argument.Parameter is not { RefKind: RefKind.Out, } param)
            {
                continue;
            }

            var targetSymbol = LifetimeContractSemantics.GetReferencedSymbol(argument.Value);
            if (targetSymbol is null)
            {
                continue;
            }

            if (LifetimeContractSemantics.TryGetBorrowSpec(param, out var borrowSpec))
            {
                var borrow = CreateBorrowObject(
                    targetSymbol,
                    argument.Value.Syntax.GetLocation(),
                    param,
                    borrowSpec,
                    targetMethod,
                    arguments,
                    instance: null);
                State.Set(targetSymbol, borrow);
                continue;
            }

            if (LifetimeContractSemantics.IsOutputOwned(param, contract))
            {
                var isAnnotated = LifetimeContractSemantics.HasOwnedAttribute(param);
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
        var prop = LifetimeContractSemantics.GetReferencedProperty(operation.Target);
        var field = LifetimeContractSemantics.GetReferencedField(operation.Target);

        var transfersOwnership = (prop is not null && LifetimeContractSemantics.IsOwnedProperty(prop))
            || (field is not null
                && (LifetimeContractSemantics.IsOwnedField(field)
                    || (contract.IsDisposable(field.Type)
                        && owningMethod?.MethodKind == MethodKind.Constructor
                        && !LifetimeContractSemantics.IsBorrowedField(field))));

        if (!transfersOwnership)
        {
            return;
        }

        var symbol = LifetimeContractSemantics.GetReferencedSymbol(operation.Value);
        if (symbol is null || !State.TryGet(symbol, out var resource))
        {
            return;
        }

        if (!ShouldReportFor(resource, isAnnotatedBoundary: true))
        {
            return;
        }

        CheckHostBorrowsBeforeMutation(resource, operation, operation.Value.Syntax.GetLocation());
        var result = resource.Move();
        _diagnostics.ReportMove(result, operation.Value.Syntax.GetLocation(), symbol.Name, resource.CreationLocation);
    }

    private bool TryCreateFromExpression(
        ISymbol targetSymbol,
        IOperation expression,
        Location creationLocation,
        bool isUsing,
        out LifetimeObject created)
    {
        switch (State.Resolve(expression))
        {
            case IObjectCreationOperation creation when creation.Constructor is not null:
                // Check leaveOpen == true wrapper borrow
                if (TryCreateLeaveOpenBorrow(targetSymbol, creation, creationLocation, out created))
                {
                    return true;
                }

                // Check constructor [Borrow(nameof(param))]
                if (LifetimeContractSemantics.TryGetBorrowSpec(creation.Constructor, out var ctorBorrow))
                {
                    var isDisposableWrapper = contract.IsDisposable(creation.Type!)
                        && !BuiltInContracts.IsExemptDisposableType(creation.Type);
                    created = CreateBorrowObject(
                        targetSymbol,
                        creationLocation,
                        creation.Constructor,
                        ctorBorrow,
                        creation.Constructor,
                        creation.Arguments,
                        instance: null,
                        isOwnedWrapper: isDisposableWrapper);
                    return true;
                }

                if (contract.IsDisposable(creation.Type!) && !BuiltInContracts.IsExemptDisposableType(creation.Type))
                {
                    created = State.Create(targetSymbol, creationLocation, isUsing, isBorrowed: false);
                    return true;
                }

                break;

            case IInvocationOperation invocation:
                if (LifetimeContractSemantics.TryGetBorrowSpec(invocation.TargetMethod, out var returnBorrow))
                {
                    created = CreateBorrowObject(
                        targetSymbol,
                        creationLocation,
                        invocation.TargetMethod,
                        returnBorrow,
                        invocation.TargetMethod,
                        invocation.Arguments,
                        invocation.Instance);
                    return true;
                }

                if (LifetimeContractSemantics.IsReturnOwned(invocation.TargetMethod, contract))
                {
                    var isAnnotated = LifetimeContractSemantics.HasOwnedAttribute(invocation.TargetMethod)
                        || BuiltInContracts.IsBuiltInRentMethod(invocation.TargetMethod);
                    created = State.Create(
                        targetSymbol,
                        creationLocation,
                        isUsing,
                        isBorrowed: false,
                        isStaticBorrow: false,
                        isFromAnnotatedOrBuiltIn: isAnnotated);
                    return true;
                }

                break;

            case IPropertyReferenceOperation propRef:
                if (LifetimeContractSemantics.TryGetBorrowSpec(propRef.Property, out var propBorrow))
                {
                    created = CreateBorrowObject(
                        targetSymbol,
                        creationLocation,
                        propRef.Property,
                        propBorrow,
                        propRef.Property.GetMethod,
                        [],
                        propRef.Instance);
                    return true;
                }

                if (contract.IsDisposable(propRef.Property.Type) && !BuiltInContracts.IsExemptDisposableType(propRef.Property.Type))
                {
                    created = CreateBorrowObject(
                        targetSymbol,
                        creationLocation,
                        propRef.Property,
                        new LifetimeContractSemantics.BorrowSpec([]),
                        propRef.Property.GetMethod,
                        [],
                        propRef.Instance);
                    return true;
                }

                break;

            case IFieldReferenceOperation fieldRef:
                if (LifetimeContractSemantics.TryGetBorrowSpec(fieldRef.Field, out var fieldBorrow))
                {
                    created = CreateBorrowObject(
                        targetSymbol,
                        creationLocation,
                        fieldRef.Field,
                        fieldBorrow,
                        method: null,
                        [],
                        fieldRef.Instance);
                    return true;
                }

                break;
        }

        created = null!;
        return false;
    }

    private bool TryCreateLeaveOpenBorrow(
        ISymbol targetSymbol,
        IObjectCreationOperation creation,
        Location creationLocation,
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
                    isConditionalBorrow: true,
                    isOwnedWrapper: true);
                return true;
            }
        }

        created = null!;
        return false;
    }

    private LifetimeObject CreateBorrowObject(
        ISymbol targetSymbol,
        Location borrowLocation,
        ISymbol annotatedSymbol,
        in LifetimeContractSemantics.BorrowSpec spec,
        IMethodSymbol? method,
        in ImmutableArray<IArgumentOperation> arguments,
        IOperation? instance,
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

        var borrowObj = State.Create(
            targetSymbol,
            borrowLocation,
            isUsing: isOwnedWrapper && targetSymbol is ILocalSymbol local && State.IsUsingLocal(local),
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

            var hostObj = EnsureHostTracked(hostOp);
            if (hostObj is not null)
            {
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
        }

        return borrowObj;
    }

    private LifetimeObject? EnsureHostTracked(IOperation hostOp)
    {
        if (State.TryResolveLifetimeObject(hostOp, out var existing))
        {
            return existing;
        }

        var symbol = LifetimeContractSemantics.GetReferencedSymbol(State.Resolve(hostOp));
        if (symbol is null)
        {
            return null;
        }

        // Non-disposable hosts (like Buffer) can be borrowed from; track them lazily without requiring release.
        var hostObj = State.Create(
            symbol,
            symbol.Locations.FirstOrDefault() ?? hostOp.Syntax.GetLocation(),
            isUsing: symbol is ILocalSymbol local && State.IsUsingLocal(local),
            isBorrowed: symbol is IParameterSymbol,
            isStaticBorrow: false,
            isFromAnnotatedOrBuiltIn: true,
            requiresRelease: false);
        State.Set(symbol, hostObj);
        return hostObj;
    }

    private void CheckHostBorrowsBeforeMutation(LifetimeObject host, IOperation mutationOp, Location mutationLocation)
    {
        if (liveness is null)
        {
            return;
        }

        foreach (var pair in State.GetBindings())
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
                    _diagnostics.ReportBorrowViolation(
                        mutationLocation,
                        borrowSym.Name,
                        host.Symbol.Name,
                        hostEntry.BorrowLocation,
                        nextUseLocation);
                }
            }
        }
    }

    private void ReportReferencedUse(IOperation? operation, Location location)
    {
        if (_isVisitingReturnedValue)
        {
            return;
        }

        var symbol = LifetimeContractSemantics.GetReferencedSymbol(State.Resolve(operation));
        if (symbol is null || !State.TryGet(symbol, out var resource))
        {
            return;
        }

        if (!ShouldReportFor(resource))
        {
            return;
        }

        _diagnostics.ReportUse(resource.Use(), location, symbol.Name, resource.CreationLocation);
    }

    private void ReportOverwrite(LifetimeObject resource, IOperation operation, Location location)
    {
        if (!ShouldReportFor(resource))
        {
            return;
        }

        CheckHostBorrowsBeforeMutation(resource, operation, location);
        _diagnostics.ReportOverwrite(resource.Overwrite(), location, resource.Symbol.Name);
    }

    private void CheckEscapingCallbackArgument(IOperation argumentValue, bool isAnnotatedBoundary)
    {
        var resolved = State.Resolve(argumentValue);
        if (resolved is IDelegateCreationOperation delegateCreation)
        {
            resolved = State.Resolve(delegateCreation.Target);
        }

        List<(ISymbol Symbol, Location Location)> captured;
        if (resolved is IAnonymousFunctionOperation anonymous)
        {
            var collector = new CaptureChecker(anonymous.Symbol);
            collector.Visit(anonymous.Body);
            captured = collector.Captured;
        }
        else if (resolved is IFlowAnonymousFunctionOperation flowAnonymous && graph is not null)
        {
            var anonGraph = graph.GetAnonymousFunctionControlFlowGraph(flowAnonymous);
            var collector = new CaptureChecker(flowAnonymous.Symbol);
            foreach (var block in anonGraph.Blocks)
            {
                foreach (var op in block.Operations)
                {
                    collector.Visit(op);
                }

                collector.Visit(block.BranchValue);
            }

            captured = collector.Captured;
        }
        else
        {
            return;
        }

        foreach (var (symbol, location) in captured)
        {
            if (!State.TryGet(symbol, out var resource))
            {
                continue;
            }

            if (!ShouldReportFor(resource, isAnnotatedBoundary))
            {
                continue;
            }

            if (resource.IsStaticBorrow)
            {
                continue;
            }

            var isShortLived = !resource.IsBorrowed || resource.BorrowHosts.Any(h => h.HostIsLocal);
            if (isShortLived && !resource.HasReleasedState && !resource.HasMovedState)
            {
                _diagnostics.ReportEscapingCallbackCapture(location, symbol.Name, resource.CreationLocation);
            }
        }
    }

    private void CheckLocalFunctionRelease(IInvocationOperation operation)
    {
        if (localFunctionReleases is null
            || !localFunctionReleases.TryGetValue(operation.TargetMethod, out var releasedLocals))
        {
            return;
        }

        foreach (var local in releasedLocals)
        {
            if (State.TryGet(local, out var resource))
            {
                CheckHostBorrowsBeforeMutation(resource, operation, operation.Syntax.GetLocation());
                resource.Release();
            }
        }
    }

    private void RegisterAsyncDisposeResult(ILocalSymbol local, IOperation? initializer)
    {
        if (initializer is not IInvocationOperation invocation
            || !contract.IsAsynchronousRelease(invocation.TargetMethod)
            || !(LifetimeContractSemantics.GetReferencedSymbol(invocation.Instance) is { } instanceSym)
            || !State.TryGet(instanceSym, out var resource))
        {
            return;
        }

        State.SetAsyncDisposeResult(local, resource);
    }

    private void ObserveInlineReturnedAsyncDispose(IOperation returnedValue)
    {
        var current = State.Resolve(returnedValue);
        while (current is IInvocationOperation { TargetMethod.Name: "ConfigureAwait" or "AsTask" or "Preserve", Instance: { } inner, })
        {
            current = State.Resolve(inner);
        }

        if (current is not IInvocationOperation invocation
            || !contract.IsAsynchronousRelease(invocation.TargetMethod)
            || !(LifetimeContractSemantics.GetReferencedSymbol(invocation.Instance) is { } instanceSym)
            || !State.TryGet(instanceSym, out var resource))
        {
            return;
        }

        resource.ObserveAsyncDispose();
    }

    private static bool IsAsyncResultObservedInline(IInvocationOperation operation)
    {
        for (var current = operation.Parent; current is not null; current = current.Parent)
        {
            switch (current)
            {
                case IAwaitOperation:
                case IReturnOperation:
                    return true;

                case IInvocationOperation { TargetMethod
                    .Name: "ConfigureAwait" or "AsTask" or "Preserve" or "GetAwaiter" or "GetResult" or "Wait", }:
                    continue;

                case IVariableDeclaratorOperation:
                case ISimpleAssignmentOperation:
                    return true; // Tracked via _asyncDisposeResults

                default:
                    return false;
            }
        }

        return false;
    }

    private void CollectDeclaredUsingResources(IOperation? resourcesOp, List<LifetimeObject> result)
    {
        switch (resourcesOp)
        {
            case IVariableDeclarationGroupOperation group:
                foreach (var declarator in group.Declarations.SelectMany(d => d.Declarators))
                {
                    if (State.TryGet(declarator.Symbol, out var r))
                    {
                        result.Add(r);
                    }
                }

                break;

            case IVariableDeclarationOperation declaration:
                foreach (var declarator in declaration.Declarators)
                {
                    if (State.TryGet(declarator.Symbol, out var r))
                    {
                        result.Add(r);
                    }
                }

                break;

            default:
                if (State.TryResolveLifetimeObject(resourcesOp, out var resolved))
                {
                    result.Add(resolved);
                }

                break;
        }
    }

    /// <summary>
    /// Gets or performs CaptureChecker.
    /// </summary>
    /// <param name="lambdaSymbol">The lambdaSymbol.</param>
    private sealed class CaptureChecker(IMethodSymbol lambdaSymbol) : OperationWalker
    {
        /// <summary>
        /// Gets or performs Captured.
        /// </summary>
        internal List<(ISymbol Symbol, Location Location)> Captured { get; } = [];

        /// <summary>
        /// Gets or performs VisitLocalReference.
        /// </summary>
        /// <param name="operation">The operation.</param>
        public override void VisitLocalReference(ILocalReferenceOperation operation)
        {
            if (SymbolEqualityComparer.Default.Equals(operation.Local.ContainingSymbol, lambdaSymbol))
            {
                return;
            }

            Captured.Add((operation.Local, operation.Syntax.GetLocation()));
        }

        /// <summary>
        /// Gets or performs VisitParameterReference.
        /// </summary>
        /// <param name="operation">The operation.</param>
        public override void VisitParameterReference(IParameterReferenceOperation operation)
        {
            if (SymbolEqualityComparer.Default.Equals(operation.Parameter.ContainingSymbol, lambdaSymbol))
            {
                return;
            }

            Captured.Add((operation.Parameter, operation.Syntax.GetLocation()));
        }
    }
}