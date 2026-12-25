// -----------------------------------------------------------------------
// <copyright file="LocalLifetimeWalker.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using TedToolkit.Annotations.Analyzer.Lifetime.Contracts;
using TedToolkit.Annotations.Analyzer.Lifetime.Diagnostics;
using TedToolkit.Annotations.Analyzer.Lifetime.Model;

namespace TedToolkit.Annotations.Analyzer.Lifetime.Analysis.Local;

/// <summary>
/// Walks operations in a control-flow block and applies affine ownership and NLL borrow transitions.
/// </summary>
/// <param name="contract">The compilation's disposal contract.</param>
/// <param name="mode">The active lifetime analysis mode.</param>
/// <param name="reportDiagnostic">The diagnostic sink.</param>
/// <param name="initialState">The initial lifetime state entering the block, if any.</param>
/// <param name="liveness">The NLL borrow liveness analyzer, if available.</param>
/// <param name="localFunctionReleases">Locals definitely released by local functions.</param>
/// <param name="owningMethod">The enclosing method or constructor symbol.</param>
/// <param name="graph">The enclosing control-flow graph, if available.</param>
/// <param name="cancellationToken">The cancellation token.</param>
internal sealed partial class LocalLifetimeWalker(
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

    /// <summary>
    /// Gets the current abstract lifetime store for this walk.
    /// </summary>
    internal LifetimeObjectStore State { get; } = initialState ?? new();

    /// <inheritdoc />
    public override void VisitAnonymousFunction(IAnonymousFunctionOperation operation)
    {
        // Analyzed as its own operation block; captures are checked at escaping call sites.
    }

    /// <inheritdoc />
    public override void VisitFlowCapture(IFlowCaptureOperation operation)
    {
        base.VisitFlowCapture(operation);
        State.SetCaptureOrigin(operation.Id, operation.Value);

        if (!IsUsingStatementExpression(operation.Syntax))
        {
            return;
        }

        var bound = LifetimeOperationHelpers.GetReferencedSymbol(State.Resolve(operation.Value)) is { } sym
            ? State.GetBoundObjects(sym)
            : Array.Empty<LifetimeObject>();
        if (bound.Count == 0)
        {
            var collected = new List<LifetimeObject>();
            State.CollectResolvedLifetimeObjects(operation.Value, collected);
            bound = collected;
        }

        if (bound.Count == 0)
        {
            return;
        }

        State.SetCapturedObjects(operation.Id, bound);
        foreach (var obj in bound)
        {
            if (obj.IsBorrowed || obj.IsStaticBorrow)
            {
                continue;
            }

            obj.MarkUsing();
        }
    }

    /// <inheritdoc />
    public override void VisitIsPattern(IIsPatternOperation operation)
    {
        base.VisitIsPattern(operation);
        if (LifetimeControlFlow.GetPatternDeclaredLocal(operation.Pattern) is not { } declaredLocal)
        {
            return;
        }

        if (LifetimeOperationHelpers.GetReferencedSymbol(State.Resolve(operation.Value)) is { } sourceSym
            && State.GetBoundObjects(sourceSym) is { Count: > 0, } bound)
        {
            State.Remove(declaredLocal);
            foreach (var obj in bound)
            {
                State.AddBinding(declaredLocal, obj);
            }

            return;
        }

        if (!TryCreateFromExpression(
            declaredLocal,
            operation.Value,
            operation.Value.Syntax.GetLocation(),
            isUsing: false,
            out var created))
        {
            return;
        }

        State.Set(declaredLocal, created);
    }

    /// <inheritdoc />
    public override void VisitConditional(IConditionalOperation operation)
    {
        Visit(operation.Condition);
        var branchEntry = State.Clone();

        Visit(operation.WhenTrue);
        ApplyTryConditionToStore(operation.Condition, branchTaken: true, State, contract);
        var whenTrue = State.Clone();

        State.ReplaceWith(branchEntry);
        Visit(operation.WhenFalse);
        ApplyTryConditionToStore(operation.Condition, branchTaken: false, State, contract);
        var whenFalse = State.Clone();

        State.ReplaceWith(LifetimeObjectStore.Merge(whenTrue, whenFalse));
    }

    /// <inheritdoc />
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
            BorrowLifetimeBinder.CheckHostBorrowsBeforeMutation(
                resource,
                operation,
                operation.Syntax.GetLocation(),
                State,
                liveness,
                _diagnostics);
            resource.Release(allowUsingScopeExit: true);
        }
    }

    /// <inheritdoc />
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

    /// <inheritdoc />
    public override void VisitVariableDeclarator(IVariableDeclaratorOperation operation)
    {
        base.VisitVariableDeclarator(operation);
        AsyncDisposeTracker.RegisterResult(State, contract, operation.Symbol, operation.Initializer?.Value);

        if (operation.Initializer?.Value is null)
        {
            return;
        }

        AssignSymbolTarget(
            operation.Symbol,
            operation.Initializer.Value,
            operation.Symbol.Locations.FirstOrDefault() ?? operation.Syntax.GetLocation(),
            assignmentOp: null,
            checkOverwrite: false);
    }

    /// <inheritdoc />
    public override void VisitSimpleAssignment(ISimpleAssignmentOperation operation)
    {
        base.VisitSimpleAssignment(operation);

        CheckMemberOwnershipTransfer(operation);

        if (operation.Target is IDiscardOperation)
        {
            CheckDiscardedResourceCreation(operation.Value);
            return;
        }

        var target = LifetimeOperationHelpers.GetReferencedSymbol(State.Resolve(operation.Target));
        if (target is null)
        {
            return;
        }

        if (target is ILocalSymbol targetLocal)
        {
            AsyncDisposeTracker.RegisterResult(State, contract, targetLocal, operation.Value);
        }

        if (target is IParameterSymbol targetParam
            && targetParam.RefKind == RefKind.Ref
            && LifetimeContractSemantics.IsTransferredInput(targetParam))
        {
            HandleOwnedRefAssignment(targetParam, operation);
            return;
        }

        if (target is IParameterSymbol outParam && outParam.RefKind == RefKind.Out)
        {
            var isBorrowOut = LifetimeContractSemantics.HasBorrowAttribute(outParam);
            if (State.TryResolveLifetimeObject(operation.Value, out var outVal))
            {
                if (TryReportLocalBorrowEscape(outVal, operation.Value.Syntax.GetLocation(), outVal.Symbol.Name))
                {
                    if (!outVal.IsBorrowed)
                    {
                        outVal.Move();
                    }

                    return;
                }

                if (isBorrowOut)
                {
                    if (!outVal.IsBorrowed && !outVal.IsStaticBorrow && outVal.Symbol is ILocalSymbol)
                    {
                        _diagnostics.ReportBorrowViolation(
                            operation.Value.Syntax.GetLocation(),
                            outVal.Symbol.Name,
                            outVal.Symbol.Name,
                            operation.Value.Syntax.GetLocation());
                    }

                    return;
                }

                if (ShouldReportFor(outVal, isAnnotatedBoundary: true))
                {
                    BorrowLifetimeBinder.CheckHostBorrowsBeforeMutation(
                        outVal,
                        operation,
                        operation.Value.Syntax.GetLocation(),
                        State,
                        liveness,
                        _diagnostics);
                    var moveResult = outVal.Move();
                    _diagnostics.ReportMove(
                        moveResult,
                        operation.Value.Syntax.GetLocation(),
                        outVal.Symbol.Name,
                        outVal.CreationLocation);
                }
            }
            else if (TryCreateFromExpression(
                outParam,
                operation.Value,
                operation.Value.Syntax.GetLocation(),
                isUsing: false,
                out var tempOut))
            {
                if (!TryReportLocalBorrowEscape(tempOut, operation.Value.Syntax.GetLocation(), outParam.Name)
                    && !isBorrowOut
                    && (tempOut.IsBorrowed || tempOut.IsStaticBorrow)
                    && LifetimeContractSemantics.IsOutputOwned(outParam, contract))
                {
                    _diagnostics.ReportMove(
                        LifetimeTransitionResultType.BORROWED,
                        operation.Value.Syntax.GetLocation(),
                        outParam.Name,
                        operation.Value.Syntax.GetLocation());
                }
            }

            return;
        }

        AssignSymbolTarget(
            target,
            operation.Value,
            operation.Target.Syntax.GetLocation(),
            operation,
            checkOverwrite: true);
    }

    /// <summary>
    /// Visits a tuple deconstruction assignment and tracks each target element.
    /// </summary>
    /// <param name="operation">The deconstruction assignment operation.</param>
    public override void VisitDeconstructionAssignment(IDeconstructionAssignmentOperation operation)
    {
        base.VisitDeconstructionAssignment(operation);
        ProcessDeconstructionPair(operation.Target, operation.Value, operation);
    }

    /// <summary>
    /// Visits an expression statement and flags discarded or unassigned owned resource creations.
    /// </summary>
    /// <param name="operation">The expression statement operation.</param>
    public override void VisitExpressionStatement(IExpressionStatementOperation operation)
    {
        base.VisitExpressionStatement(operation);
        CheckDiscardedResourceCreation(operation.Operation);
    }

    /// <inheritdoc />
    public override void VisitInvocation(IInvocationOperation operation)
    {
        base.VisitInvocation(operation);

        var extReceiver = LifetimeContractSemantics.GetExtensionReceiverParameter(operation.TargetMethod);
        if (operation.Instance is not null
            && extReceiver is not null
            && LifetimeContractSemantics.IsEscapingDelegateParameter(extReceiver))
        {
            CallbackEscapeChecker.Check(
                operation.Instance,
                State,
                graph,
                mode,
                isAnnotatedBoundary: LifetimeContractSemantics.HasOwnedAttribute(extReceiver),
                _diagnostics);
        }

        if (!CheckInstanceRelease(operation)
            && !TryConsumeExtensionReceiver(operation.TargetMethod, operation.Instance, operation))
        {
            ReportReferencedUse(operation.Instance, operation.Syntax.GetLocation());
        }

        CheckMethodArguments(operation, operation.TargetMethod, operation.Arguments);
        CheckAtomicTransfer(operation);
        CheckOutputs(operation.TargetMethod, operation.Arguments, operation.Instance);
        CheckLocalFunctionRelease(operation);

        if (!(operation.TargetMethod.Name is "GetResult" or "Wait"))
        {
            return;
        }

        State.ObserveAsyncDisposeResult(operation.Instance);
    }

    /// <inheritdoc />
    public override void VisitObjectCreation(IObjectCreationOperation operation)
    {
        base.VisitObjectCreation(operation);
        if (operation.Constructor is null)
        {
            return;
        }

        CheckMethodArguments(operation, operation.Constructor, operation.Arguments);
        CheckOutputs(operation.Constructor, operation.Arguments, instance: null);
    }

    /// <inheritdoc />
    public override void VisitAwait(IAwaitOperation operation)
    {
        base.VisitAwait(operation);
        State.ObserveAsyncDisposeResult(operation.Operation);
    }

    /// <inheritdoc />
    public override void VisitEventAssignment(IEventAssignmentOperation operation)
    {
        base.VisitEventAssignment(operation);
        if (!operation.Adds)
        {
            return;
        }

        CallbackEscapeChecker.Check(operation.HandlerValue, State, graph, mode, isAnnotatedBoundary: true, _diagnostics);
    }

    /// <inheritdoc />
    public override void VisitArgument(IArgumentOperation operation)
    {
        base.VisitArgument(operation);
        if (operation.Parameter is null || operation.Parameter.RefKind == RefKind.Out)
        {
            return;
        }

        if (LifetimeContractSemantics.IsTransferredInput(operation.Parameter)
            || LifetimeContractSemantics.IsReleaseParameter(operation.Parameter)
            || IsAtomicOwnedValueArgument(operation))
        {
            return;
        }

        if (LifetimeContractSemantics.TryGetEffectiveOwnedSpec(operation.Parameter, contract, out var ownedSpec, out _)
            && ownedSpec.ConditionParameter is not null)
        {
            var inv = operation.Parent as IInvocationOperation;
            var crt = operation.Parent as IObjectCreationOperation;
            var targetMethod = inv?.TargetMethod ?? crt?.Constructor;
            if (targetMethod is not null
                && LifetimeContractSemantics.EvaluateParameterCondition(
                    inv,
                    crt,
                    ownedSpec.ConditionParameter,
                    ownedSpec.ExpectedValue,
                    targetMethod))
            {
                return;
            }
        }

        ReportReferencedUse(operation.Value, operation.Syntax.GetLocation());
    }

    /// <inheritdoc />
    public override void VisitPropertyReference(IPropertyReferenceOperation operation)
    {
        base.VisitPropertyReference(operation);
        if (TryHandleExtensionPropertyReceiver(operation))
        {
            return;
        }

        ReportReferencedUse(operation.Instance, operation.Syntax.GetLocation());
    }

    /// <inheritdoc />
    public override void VisitFieldReference(IFieldReferenceOperation operation)
    {
        base.VisitFieldReference(operation);
        ReportReferencedUse(operation.Instance, operation.Syntax.GetLocation());
    }

    /// <inheritdoc />
    public override void VisitReturn(IReturnOperation operation)
    {
        base.VisitReturn(operation);

        if (operation.ReturnedValue is null)
        {
            return;
        }

        HandleReturnValue(operation.ReturnedValue, operation.Syntax.GetLocation(), alreadyVisited: true);
    }

    /// <summary>
    /// Applies a <c>Try*</c> conditional branch outcome to a cloned state.
    /// </summary>
    /// <param name="condition">The branch condition.</param>
    /// <param name="branchTaken">Whether the branch condition evaluated to true.</param>
    /// <param name="state">The state to update.</param>
    /// <param name="contract">The compilation's disposal contract.</param>
    /// <returns>The updated state.</returns>
    internal static LifetimeObjectStore ApplyTryEdge(
        IOperation condition,
        bool branchTaken,
        LifetimeObjectStore state,
        DisposableContract contract)
    {
        var cloned = state.Clone();
        ApplyTryConditionToStore(condition, branchTaken, cloned, contract);
        return cloned;
    }

    /// <summary>
    /// Reports any unreleased resources or unobserved <c>DisposeAsync()</c> calls at scope exit.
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

            _diagnostics.ReportUnreleased(resource);

            if (resource.Symbol is IParameterSymbol { RefKind: RefKind.Ref, } refParam
                && LifetimeContractSemantics.IsTransferredInput(refParam)
                && State.TryGet(refParam, out var currentRef)
                && ReferenceEquals(currentRef, resource)
                && (resource.HasReleasedState || resource.HasMovedState)
                && !resource.HasOwnedState)
            {
                _diagnostics.ReportReturn(
                    resource.HasReleasedState ? LifetimeTransitionResultType.RELEASED : LifetimeTransitionResultType.ALREADY_MOVED,
                    refParam.Locations.FirstOrDefault() ?? resource.CreationLocation,
                    refParam.Name,
                    resource.CreationLocation);
            }

            _diagnostics.ReportUnobservedAsyncDispose(resource);
        }
    }

    private static void ApplyTryConditionToStore(
        IOperation? condition,
        bool branchTaken,
        LifetimeObjectStore store,
        DisposableContract contract)
    {
        var unwrapped = condition;
        var negated = false;
        while (unwrapped is IUnaryOperation { OperatorKind: UnaryOperatorKind.Not, } notOp)
        {
            negated = !negated;
            unwrapped = notOp.Operand;
        }

        if (LifetimeControlFlow.TryGetNullCheckOperand(unwrapped, out var nullOperand, out var trueMeansNull))
        {
            var isNullBranch = (negated ? !branchTaken : branchTaken) == trueMeansNull;
            if (store.TryGetPendingCasTransfer(nullOperand, out var nullCas) && nullCas.ComparandIsNull)
            {
                if (isNullBranch
                    && nullCas.ReplacementObjectIdentity is { } replId
                    && store.TryGetObjectByIdentity(replId, out var replObj))
                {
                    replObj.Move();
                }

                return;
            }

            if (isNullBranch)
            {
                if (TryResolveBoundResources(store, nullOperand, out var nullResources, out _))
                {
                    ReleaseOwnedResources(store, nullResources);
                }

                if (unwrapped is IIsPatternOperation isPattern
                    && LifetimeControlFlow.GetPatternDeclaredLocal(isPattern.Pattern) is { } declaredLocal)
                {
                    ReleaseOwnedResources(store, store.GetBoundObjects(declaredLocal));
                }
            }

            return;
        }

        if (LifetimeControlFlow.TryGetEqualityCheckOperands(unwrapped, out var left, out var right, out var trueMeansEqual))
        {
            if (TryResolveCasEquality(store, left, right, out var casTransfer)
                || TryResolveCasEquality(store, right, left, out casTransfer))
            {
                var casSucceeded = (negated ? !branchTaken : branchTaken) == trueMeansEqual;
                if (casSucceeded)
                {
                    if (casTransfer.ReplacementObjectIdentity is { } replId
                        && store.TryGetObjectByIdentity(replId, out var replObj))
                    {
                        replObj.Move();
                    }

                    if (casTransfer.ReturnObjectIdentity is { } retId
                        && casTransfer.ComparandSymbol is { } compSym
                        && store.GetBoundObjects(compSym).Count == 0
                        && store.TryGetObjectByIdentity(retId, out var retObj))
                    {
                        store.Set(compSym, retObj);
                    }
                }
                else if (casTransfer.ReturnObjectIdentity is { } retId
                    && store.TryGetObjectByIdentity(retId, out var retObj)
                    && !retObj.IsBorrowed
                    && !retObj.IsStaticBorrow)
                {
                    retObj.Release(allowUsingScopeExit: true);
                }
            }

            return;
        }

        if (unwrapped is not IInvocationOperation invocation)
        {
            return;
        }

        var effectiveReturn = negated ? !branchTaken : branchTaken;
        foreach (var arg in invocation.Arguments)
        {
            if (arg.Parameter is not { RefKind: RefKind.Out, } param
                || !LifetimeContractSemantics.TryGetEffectiveOwnedSpec(param, contract, out var spec, out _)
                || !spec.HasReturnCondition
                || spec.ReturnValue == effectiveReturn)
            {
                continue;
            }

            var targetSymbol = LifetimeOperationHelpers.GetReferencedSymbol(arg.Value);
            if (targetSymbol is not null && store.TryGet(targetSymbol, out var resource))
            {
                resource.Release(allowUsingScopeExit: true);
            }
        }
    }

    private static bool IsUsingStatementExpression(SyntaxNode? node)
    {
        while (node?.Parent is ParenthesizedExpressionSyntax parenthesized)
        {
            node = parenthesized;
        }

        return node?.Parent is UsingStatementSyntax usingStatement
            && usingStatement.Expression == node;
    }

    private static bool TryResolveCasEquality(
        LifetimeObjectStore store,
        IOperation casCandidate,
        IOperation comparandCandidate,
        out LifetimeObjectStore.PendingCasTransfer transfer)
    {
        if (!store.TryGetPendingCasTransfer(casCandidate, out transfer)
            || transfer.ComparandIsNull
            || transfer.ComparandSymbol is null)
        {
            transfer = default;
            return false;
        }

        var comparandSym = LifetimeOperationHelpers.GetReferencedSymbol(store.Resolve(comparandCandidate));
        if (comparandSym is not null
            && SymbolEqualityComparer.Default.Equals(comparandSym, transfer.ComparandSymbol))
        {
            return true;
        }

        transfer = default;
        return false;
    }

    private static void ReleaseOwnedResources(LifetimeObjectStore store, IEnumerable<LifetimeObject> resources)
    {
        foreach (var resource in resources)
        {
            if (!resource.IsBorrowed
                && !resource.IsStaticBorrow
                && (!store.IsUsingLocal(resource.Symbol) || resource.IsUsing))
            {
                resource.Release(allowUsingScopeExit: true);
            }
        }
    }

    private bool IsAtomicOwnedValueArgument(IArgumentOperation argument)
    {
        if (argument.Parent is not IInvocationOperation invocation)
        {
            return false;
        }

        var isExchange = LifetimeOperationHelpers.IsInterlockedExchange(invocation);
        var isCompareExchange = LifetimeOperationHelpers.IsInterlockedCompareExchange(invocation);
        var isVolatileWrite = LifetimeOperationHelpers.IsVolatileWrite(invocation);
        if (!isExchange && !isCompareExchange && !isVolatileWrite)
        {
            return false;
        }

        var targetOp = invocation.Arguments[0].Value;
        if (argument.Parameter?.Ordinal == 0
            && (isExchange || isVolatileWrite)
            && LifetimeOperationHelpers.GetReferencedSymbol(targetOp) is not null)
        {
            return true;
        }

        if (argument.Parameter?.Ordinal != 1)
        {
            return false;
        }

        if (LifetimeOperationHelpers.GetReferencedSymbol(targetOp) is not null)
        {
            return true;
        }

        ClassifyInterlockedTarget(targetOp, out var transfersOwnership, out _, out _);
        return transfersOwnership;
    }

    private static bool TryResolveBoundResources(
        LifetimeObjectStore store,
        IOperation? operation,
        out IReadOnlyList<LifetimeObject> resources,
        out string? displayName)
    {
        if (LifetimeControlFlow.UnwrapConversions(operation) is IFlowCaptureReferenceOperation captureRef
            && store.TryGetCapturedObjects(captureRef.Id, out var captured)
            && captured.Count > 0)
        {
            resources = captured;
            displayName = captured[0].Symbol.Name;
            return true;
        }

        if (LifetimeOperationHelpers.GetReferencedSymbol(store.Resolve(operation)) is { } symbol
            && store.GetBoundObjects(symbol) is { Count: > 0, } bound)
        {
            resources = bound;
            displayName = symbol.Name;
            return true;
        }

        resources = Array.Empty<LifetimeObject>();
        displayName = null;
        return false;
    }

    private bool ShouldReportFor(LifetimeObject resource, bool isAnnotatedBoundary = false)
    {
        return mode != LifetimeAnalysisMode.AnnotatedOnly || resource.IsFromAnnotatedOrBuiltIn || isAnnotatedBoundary;
    }

    private bool CheckInstanceRelease(IInvocationOperation operation)
    {
        var isSync = contract.IsSynchronousRelease(operation.TargetMethod);
        var isAsync = contract.IsAsynchronousRelease(operation.TargetMethod);
        var isCustomRelease = LifetimeContractSemantics.IsReleaseMethod(operation.TargetMethod)
            || LifetimeContractSemantics.HasReleaseExtensionReceiver(operation.TargetMethod);
        var hasBound = TryResolveBoundResources(State, operation.Instance, out var boundResources, out var targetName)
            && targetName is not null;
        var isReleasedByMatch = !isSync && !isAsync && !isCustomRelease
            && hasBound
            && boundResources.Any(r => r.ReleasedByMethodName is { } rb
                && string.Equals(operation.TargetMethod.Name, rb, StringComparison.Ordinal));
        if (!isSync && !isAsync && !isCustomRelease && !isReleasedByMatch)
        {
            return false;
        }

        if (!hasBound || targetName is null)
        {
            ReportDirectBorrowedConsumption(operation.Instance, operation.Syntax.GetLocation());
            return true;
        }

        var reportedReleaseResults = new HashSet<LifetimeTransitionResultType>();
        foreach (var resource in boundResources)
        {
            if (!ShouldReportFor(resource, isCustomRelease || isReleasedByMatch))
            {
                continue;
            }

            BorrowLifetimeBinder.CheckHostBorrowsBeforeMutation(
                resource,
                operation,
                operation.Syntax.GetLocation(),
                State,
                liveness,
                _diagnostics);

            var result = resource.Release(allowUsingScopeExit: operation.IsImplicit);
            if ((!operation.IsImplicit
                    || result is LifetimeTransitionResultType.BORROWED or LifetimeTransitionResultType.ALREADY_MOVED)
                && reportedReleaseResults.Add(result))
            {
                _diagnostics.ReportRelease(
                    result,
                    operation.Syntax.GetLocation(),
                    targetName,
                    resource.CreationLocation);
            }

            if (!isAsync || result != LifetimeTransitionResultType.SUCCEEDED || AsyncDisposeTracker.IsObservedInline(operation))
            {
                continue;
            }

            resource.RegisterPendingAsyncDispose(operation.Syntax.GetLocation());
        }

        return true;
    }

    private bool TryHandleExtensionPropertyReceiver(IPropertyReferenceOperation operation)
    {
        if (operation.Instance is null)
        {
            return false;
        }

        if (!LifetimeContractSemantics.HasReleaseExtensionReceiver(operation.Property))
        {
            return TryConsumeExtensionReceiver(operation.Property, operation.Instance, operation);
        }

        ConsumeArgument(
            operation.Instance,
            operation,
            isReleaseSink: true,
            isSwapRef: false,
            isAnnotatedBoundary: true);
        return true;
    }

    private bool TryConsumeExtensionReceiver(ISymbol member, IOperation? instance, IOperation callSite)
    {
        if (instance is null
            || !LifetimeContractSemantics.TryGetTransferredExtensionReceiver(member, out var extReceiver))
        {
            return false;
        }

        ConsumeArgument(
            instance,
            callSite,
            isReleaseSink: false,
            isSwapRef: extReceiver.RefKind == RefKind.Ref,
            isAnnotatedBoundary: true);
        return true;
    }

    private void ReportReferencedUse(IOperation? operation, Location location)
    {
        var symbol = LifetimeOperationHelpers.GetReferencedSymbol(State.Resolve(operation));
        var boundResources = symbol is not null ? State.GetBoundObjects(symbol) : Array.Empty<LifetimeObject>();
        if (symbol is null || boundResources.Count == 0)
        {
            return;
        }

        LifetimeObject? failedResource = null;
        var failedResult = LifetimeTransitionResultType.SUCCEEDED;
        foreach (var resource in boundResources)
        {
            if (!ShouldReportFor(resource))
            {
                return;
            }

            var useResult = resource.Use();
            if (useResult == LifetimeTransitionResultType.SUCCEEDED)
            {
                return;
            }

            failedResource ??= resource;
            failedResult = useResult;
        }

        if (failedResource is null)
        {
            return;
        }

        _diagnostics.ReportUse(failedResult, location, symbol.Name, failedResource.CreationLocation);
    }

    private void ReportOverwrite(LifetimeObject resource, IOperation operation, Location location)
    {
        if (!ShouldReportFor(resource))
        {
            return;
        }

        if (!resource.HasReleasedState && !resource.HasMovedState)
        {
            BorrowLifetimeBinder.CheckHostBorrowsBeforeMutation(resource, operation, location, State, liveness, _diagnostics);
        }

        _diagnostics.ReportOverwrite(resource.Overwrite(), location, resource.Symbol.Name);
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
            if (!State.TryGet(local, out var resource) || !ShouldReportFor(resource))
            {
                continue;
            }

            BorrowLifetimeBinder.CheckHostBorrowsBeforeMutation(
                resource,
                operation,
                operation.Syntax.GetLocation(),
                State,
                liveness,
                _diagnostics);
            var result = resource.Release();
            _diagnostics.ReportRelease(
                result,
                operation.Syntax.GetLocation(),
                local.Name,
                resource.CreationLocation);
        }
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
}