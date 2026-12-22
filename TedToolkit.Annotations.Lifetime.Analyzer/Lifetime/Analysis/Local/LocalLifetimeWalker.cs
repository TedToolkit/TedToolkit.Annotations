// -----------------------------------------------------------------------
// <copyright file="LocalLifetimeWalker.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using System.Collections.Immutable;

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

        if (!IsUsingStatementExpression(operation.Syntax)
            || LifetimeContractSemantics.GetReferencedSymbol(State.Resolve(operation.Value)) is not { } sym
            || State.GetBoundObjects(sym) is not { Count: > 0, } bound)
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

        if (LifetimeContractSemantics.GetReferencedSymbol(State.Resolve(operation.Value)) is { } sourceSym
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

    /// <summary>
    /// Gets or performs VisitConditional.
    /// </summary>
    /// <param name="operation">The operation.</param>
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

        AssignSymbolTarget(
            operation.Symbol,
            operation.Initializer.Value,
            operation.Symbol.Locations.FirstOrDefault() ?? operation.Syntax.GetLocation(),
            assignmentOp: null,
            checkOverwrite: false);
    }

    /// <summary>
    /// Gets or performs VisitSimpleAssignment.
    /// </summary>
    /// <param name="operation">The operation.</param>
    public override void VisitSimpleAssignment(ISimpleAssignmentOperation operation)
    {
        base.VisitSimpleAssignment(operation);

        CheckMemberOwnershipTransfer(operation);

        if (operation.Target is IDiscardOperation)
        {
            CheckDiscardedResourceCreation(operation.Value);
            return;
        }

        var target = LifetimeContractSemantics.GetReferencedSymbol(State.Resolve(operation.Target));
        if (target is null)
        {
            return;
        }

        if (target is ILocalSymbol targetLocal)
        {
            RegisterAsyncDisposeResult(targetLocal, operation.Value);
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
        CheckOutputs(operation.TargetMethod, operation.Arguments, operation.Instance);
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
        CheckOutputs(operation.Constructor, operation.Arguments, instance: null);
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

        CallbackEscapeChecker.Check(operation.HandlerValue, State, graph, mode, isAnnotatedBoundary: true, _diagnostics);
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

        if (State.Resolve(returnedValue) is ITupleOperation tupleReturn)
        {
            foreach (var element in tupleReturn.Elements)
            {
                HandleReturnValue(element, element.Syntax.GetLocation(), alreadyVisited: true);
            }

            return;
        }

        State.ObserveAsyncDisposeResult(returnedValue);
        ObserveInlineReturnedAsyncDispose(returnedValue);

        if (LifetimeContractSemantics.GetReferencedSymbol(State.Resolve(returnedValue)) is { } retSym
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
            if (isNullBranch && TryResolveBoundResources(store, nullOperand, out var nullResources, out _))
            {
                foreach (var nullResource in nullResources)
                {
                    if (!nullResource.IsBorrowed
                        && !nullResource.IsStaticBorrow
                        && (!store.IsUsingLocal(nullResource.Symbol) || nullResource.IsUsing))
                    {
                        nullResource.Release(allowUsingScopeExit: true);
                    }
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

            var targetSymbol = LifetimeContractSemantics.GetReferencedSymbol(arg.Value);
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

        if (LifetimeContractSemantics.GetReferencedSymbol(store.Resolve(operation)) is { } symbol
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

    private bool ShouldReportFor(LifetimeObject resource, bool isAnnotatedBoundary = false)
    {
        return mode != LifetimeAnalysisMode.AnnotatedOnly || resource.IsFromAnnotatedOrBuiltIn || isAnnotatedBoundary;
    }

    private bool CheckInstanceRelease(IInvocationOperation operation)
    {
        var isSync = contract.IsSynchronousRelease(operation.TargetMethod);
        var isAsync = contract.IsAsynchronousRelease(operation.TargetMethod);
        var isCustomRelease = LifetimeContractSemantics.IsReleaseMethod(operation.TargetMethod);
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
            ReportDirectBorrowedRelease(operation);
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

            if (!isAsync || result != LifetimeTransitionResultType.SUCCEEDED || IsAsyncResultObservedInline(operation))
            {
                continue;
            }

            resource.RegisterPendingAsyncDispose(operation.Syntax.GetLocation());
        }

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
                CallbackEscapeChecker.Check(
                    argument.Value,
                    State,
                    graph,
                    mode,
                    isAnnotatedBoundary: LifetimeContractSemantics.HasOwnedAttribute(param)
                        || BuiltInContracts.IsBuiltInEscapingDelegateParameter(param),
                    _diagnostics);
            }

            // [Release] parameter check (e.g. ArrayPool.Return(arr) or DisposeAndClear(ref s))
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
        var symbol = LifetimeContractSemantics.GetReferencedSymbol(argumentValue);
        var boundResources = symbol is not null ? State.GetBoundObjects(symbol) : Array.Empty<LifetimeObject>();
        if (symbol is null || boundResources.Count == 0)
        {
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

            var targetSymbol = LifetimeContractSemantics.GetReferencedSymbol(argument.Value);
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
        var prop = LifetimeContractSemantics.GetReferencedProperty(operation.Target);
        var field = LifetimeContractSemantics.GetReferencedField(operation.Target);
        var targetInstance = operation.Target switch
        {
            IFieldReferenceOperation fieldRef => fieldRef.Instance,
            IPropertyReferenceOperation propRef => propRef.Instance,
            _ => null,
        };
        var isCurrentInstance = targetInstance is null
            || LifetimeContractSemantics.IsCurrentInstanceReference(targetInstance, owningMethod?.ContainingType);

        var explicitTransfersOwnership = (prop is not null && LifetimeContractSemantics.IsOwnedProperty(prop))
            || (field is not null && LifetimeContractSemantics.IsOwnedField(field));

        var symbol = LifetimeContractSemantics.GetReferencedSymbol(operation.Value);
        var boundResources = symbol is not null ? State.GetBoundObjects(symbol) : Array.Empty<LifetimeObject>();

        var inferredTransfersOwnership = IsImplicitlyOwnedMemberTarget(field, prop, isCurrentInstance)
            && boundResources.Any(r => !r.IsBorrowed && !r.IsStaticBorrow);
        var transfersOwnership = explicitTransfersOwnership || inferredTransfersOwnership;

        if (!transfersOwnership)
        {
            if ((prop is not null || field is not null)
                && TryResolveAssignedBorrow(operation.Value, prop, field, out var escapingBorrow)
                && !escapingBorrow.IsStaticBorrow
                && escapingBorrow.BorrowHosts.FirstOrDefault(h => h.HostIsLocal) is { HostSymbol: not null, } localHost)
            {
                _diagnostics.ReportBorrowViolation(
                    operation.Value.Syntax.GetLocation(),
                    escapingBorrow.Symbol.Name,
                    localHost.HostSymbol.Name,
                    localHost.BorrowLocation);
            }

            return;
        }

        if (symbol is null || boundResources.Count == 0)
        {
            return;
        }

        var isAnnotatedBoundary = explicitTransfersOwnership
            || (field is not null && LifetimeDefaults.HasInstanceReleaseMethod(field.Type))
            || (prop is not null && LifetimeDefaults.HasInstanceReleaseMethod(prop.Type));

        var reportedResults = new HashSet<LifetimeTransitionResultType>();
        foreach (var resource in boundResources)
        {
            if (!ShouldReportFor(resource, isAnnotatedBoundary))
            {
                continue;
            }

            BorrowLifetimeBinder.CheckHostBorrowsBeforeMutation(
                resource,
                operation,
                operation.Value.Syntax.GetLocation(),
                State,
                liveness,
                _diagnostics);
            var result = resource.Move();
            if (reportedResults.Add(result))
            {
                _diagnostics.ReportMove(result, operation.Value.Syntax.GetLocation(), symbol.Name, resource.CreationLocation);
            }
        }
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
                if (BorrowLifetimeBinder.TryCreateLeaveOpenBorrow(targetSymbol, creation, creationLocation, contract, State, out created))
                {
                    return true;
                }

                // Check constructor [Borrow] parameters, elided borrow sources, or type-level [Borrow]
                var ctorBorrowedSources = LifetimeDefaults.ResolveBorrowSourceParameters(creation.Constructor, contract, out _);
                var hasTypeBorrow = LifetimeDefaults.TryGetTypeBorrowSpec(creation.Type, out var typeBorrowSpec);
                if (ctorBorrowedSources.Length > 0 || hasTypeBorrow)
                {
                    var isDisposableWrapper = LifetimeDefaults.IsResourceType(creation.Type, contract);
                    var isExplicitAnnotated = hasTypeBorrow
                        || LifetimeContractSemantics.GetBorrowedInputParameters(creation.Constructor).Length > 0
                        || LifetimeDefaults.HasInstanceReleaseMethod(creation.Type);
                    created = BorrowLifetimeBinder.CreateBorrowObject(
                        targetSymbol,
                        creationLocation,
                        creation.Constructor,
                        hasTypeBorrow ? typeBorrowSpec : default,
                        creation.Constructor,
                        creation.Arguments,
                        instance: null,
                        contract,
                        State,
                        isOwnedWrapper: isDisposableWrapper,
                        isAnnotatedOverride: isExplicitAnnotated);
                    return true;
                }

                if (LifetimeDefaults.IsResourceType(creation.Type, contract))
                {
                    created = State.Create(
                        targetSymbol,
                        creationLocation,
                        isUsing,
                        isBorrowed: false,
                        isStaticBorrow: false,
                        isFromAnnotatedOrBuiltIn: LifetimeDefaults.HasInstanceReleaseMethod(creation.Type));
                    return true;
                }

                break;

            case IInvocationOperation invocation:
                if (LifetimeContractSemantics.TryGetEffectiveBorrowSpec(
                    invocation.TargetMethod,
                    contract,
                    out var returnBorrow,
                    out var isBorrowAnnotated))
                {
                    created = BorrowLifetimeBinder.CreateBorrowObject(
                        targetSymbol,
                        creationLocation,
                        invocation.TargetMethod,
                        returnBorrow,
                        invocation.TargetMethod,
                        invocation.Arguments,
                        invocation.Instance,
                        contract,
                        State,
                        isAnnotatedOverride: isBorrowAnnotated);
                    return true;
                }

                if (LifetimeContractSemantics.IsReturnOwned(invocation.TargetMethod, contract))
                {
                    var borrowedInputs = LifetimeDefaults.ResolveBorrowSourceParameters(invocation.TargetMethod, contract, out _);
                    if (borrowedInputs.Length > 0)
                    {
                        created = BorrowLifetimeBinder.CreateBorrowObject(
                            targetSymbol,
                            creationLocation,
                            invocation.TargetMethod,
                            default,
                            invocation.TargetMethod,
                            invocation.Arguments,
                            invocation.Instance,
                            contract,
                            State,
                            isOwnedWrapper: true);
                        return true;
                    }

                    var releasedBy = LifetimeContractSemantics.TryGetOwnedSpec(invocation.TargetMethod, out var ownedSpec)
                        ? ownedSpec.ReleasedBy
                        : null;
                    var isAnnotated = LifetimeContractSemantics.HasOwnedAttribute(invocation.TargetMethod)
                        || BuiltInContracts.IsBuiltInRentMethod(invocation.TargetMethod)
                        || LifetimeDefaults.HasInstanceReleaseMethod(invocation.TargetMethod.ReturnType);
                    created = State.Create(
                        targetSymbol,
                        creationLocation,
                        isUsing,
                        isBorrowed: false,
                        isStaticBorrow: false,
                        isFromAnnotatedOrBuiltIn: isAnnotated,
                        releasedByMethodName: releasedBy);
                    return true;
                }

                break;

            case IPropertyReferenceOperation propRef:
                if (!ShouldSuppressSelfPropertyBorrow(propRef)
                    && LifetimeContractSemantics.TryGetEffectiveBorrowSpec(
                        propRef.Property,
                        contract,
                        out var propBorrow,
                        out var isPropAnnotated))
                {
                    created = BorrowLifetimeBinder.CreateBorrowObject(
                        targetSymbol,
                        creationLocation,
                        propRef.Property,
                        propBorrow,
                        propRef.Property.GetMethod,
                        [],
                        propRef.Instance,
                        contract,
                        State,
                        isAnnotatedOverride: isPropAnnotated);
                    return true;
                }

                break;

            case IFieldReferenceOperation fieldRef:
                if (LifetimeContractSemantics.TryGetBorrowSpec(fieldRef.Field, out var fieldBorrow))
                {
                    created = BorrowLifetimeBinder.CreateBorrowObject(
                        targetSymbol,
                        creationLocation,
                        fieldRef.Field,
                        fieldBorrow,
                        method: null,
                        [],
                        fieldRef.Instance,
                        contract,
                        State);
                    return true;
                }

                if (ShouldDefaultFieldReadToBorrow(fieldRef)
                    && LifetimeDefaults.TryGetDefaultFieldBorrowSpec(
                        fieldRef.Field,
                        contract,
                        out var defaultFieldBorrow,
                        out var isFieldAnnotated))
                {
                    created = BorrowLifetimeBinder.CreateBorrowObject(
                        targetSymbol,
                        creationLocation,
                        fieldRef.Field,
                        defaultFieldBorrow,
                        method: null,
                        [],
                        fieldRef.Instance,
                        contract,
                        State,
                        isAnnotatedOverride: isFieldAnnotated);
                    return true;
                }

                break;

            case IFlowCaptureReferenceOperation captureRef:
                var origins = State.GetCaptureOrigins(captureRef.Id);
                if (origins.Count > 1)
                {
                    var anyOwned = false;
                    var anyAnnotated = false;
                    foreach (var origin in origins)
                    {
                        if (TryInspectOwnedCreation(origin, out var isOriginAnnotated))
                        {
                            anyOwned = true;
                            anyAnnotated |= isOriginAnnotated;
                        }
                    }

                    if (anyOwned)
                    {
                        created = State.Create(
                            targetSymbol,
                            creationLocation,
                            isUsing,
                            isBorrowed: false,
                            isStaticBorrow: false,
                            isFromAnnotatedOrBuiltIn: anyAnnotated);
                        return true;
                    }
                }

                break;
        }

        created = null!;
        return false;
    }

    private void CheckDiscardedResourceCreation(IOperation expression)
    {
        switch (State.Resolve(expression))
        {
            case IObjectCreationOperation creation when creation.Type is not null
                && LifetimeDefaults.IsResourceType(creation.Type, contract):
                if (mode != LifetimeAnalysisMode.AnnotatedOnly || LifetimeDefaults.HasInstanceReleaseMethod(creation.Type))
                {
                    _diagnostics.ReportUnreleasedLocation(creation.Syntax.GetLocation(), creation.Type.Name);
                }

                break;

            case IInvocationOperation invocation when LifetimeContractSemantics.IsReturnOwned(invocation.TargetMethod, contract):
                if (mode != LifetimeAnalysisMode.AnnotatedOnly
                    || LifetimeContractSemantics.HasOwnedAttribute(invocation.TargetMethod)
                    || BuiltInContracts.IsBuiltInRentMethod(invocation.TargetMethod)
                    || LifetimeDefaults.HasInstanceReleaseMethod(invocation.TargetMethod.ReturnType))
                {
                    _diagnostics.ReportUnreleasedLocation(invocation.Syntax.GetLocation(), invocation.TargetMethod.Name);
                }

                break;
        }
    }

    private bool TryInspectOwnedCreation(IOperation origin, out bool isAnnotated)
    {
        var resolved = State.Resolve(origin);
        if (resolved is IObjectCreationOperation creation
            && creation.Type is not null
            && LifetimeDefaults.IsResourceType(creation.Type, contract))
        {
            isAnnotated = LifetimeDefaults.HasInstanceReleaseMethod(creation.Type);
            return true;
        }

        if (resolved is IInvocationOperation invocation
            && LifetimeContractSemantics.IsReturnOwned(invocation.TargetMethod, contract))
        {
            isAnnotated = LifetimeContractSemantics.HasOwnedAttribute(invocation.TargetMethod)
                || BuiltInContracts.IsBuiltInRentMethod(invocation.TargetMethod)
                || LifetimeDefaults.HasInstanceReleaseMethod(invocation.TargetMethod.ReturnType);
            return true;
        }

        isAnnotated = false;
        return false;
    }

    private void ReportDirectBorrowedRelease(IInvocationOperation operation)
    {
        switch (State.Resolve(operation.Instance))
        {
            case IInvocationOperation inv
                when LifetimeContractSemantics.TryGetEffectiveBorrowSpec(inv.TargetMethod, contract, out _, out var isInvAnnotated)
                    && (mode != LifetimeAnalysisMode.AnnotatedOnly || isInvAnnotated):
                _diagnostics.ReportRelease(
                    LifetimeTransitionResultType.BORROWED,
                    operation.Syntax.GetLocation(),
                    inv.TargetMethod.Name,
                    inv.Syntax.GetLocation());
                break;

            case IPropertyReferenceOperation propRef
                when LifetimeContractSemantics.TryGetBorrowSpec(propRef.Property, out _)
                    || (!LifetimeContractSemantics.IsOwnedProperty(propRef.Property)
                        && !LifetimeContractSemantics.IsCurrentInstanceReference(propRef.Instance, owningMethod?.ContainingType)
                        && LifetimeContractSemantics.TryGetEffectiveBorrowSpec(propRef.Property, contract, out _, out var isPropAnnotated)
                        && (mode != LifetimeAnalysisMode.AnnotatedOnly || isPropAnnotated)):
                _diagnostics.ReportRelease(
                    LifetimeTransitionResultType.BORROWED,
                    operation.Syntax.GetLocation(),
                    propRef.Property.Name,
                    propRef.Syntax.GetLocation());
                break;

            case IFieldReferenceOperation fieldRef
                when LifetimeContractSemantics.IsBorrowedField(fieldRef.Field)
                    || (ShouldDefaultFieldReadToBorrow(fieldRef)
                        && LifetimeDefaults.TryGetDefaultFieldBorrowSpec(fieldRef.Field, contract, out _, out var isFieldAnnotated)
                        && (mode != LifetimeAnalysisMode.AnnotatedOnly || isFieldAnnotated)):
                _diagnostics.ReportRelease(
                    LifetimeTransitionResultType.BORROWED,
                    operation.Syntax.GetLocation(),
                    fieldRef.Field.Name,
                    fieldRef.Syntax.GetLocation());
                break;
        }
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

    private bool ShouldSuppressSelfPropertyBorrow(IPropertyReferenceOperation propRef)
    {
        // Keep internal `this.Prop` reads inside the owning type unborrowed so Dispose() can release owned/auto properties directly.
        return !propRef.Property.IsStatic
            && !LifetimeContractSemantics.HasBorrowAttribute(propRef.Property)
            && !LifetimeDefaults.TryGetTypeBorrowSpec(propRef.Property.Type, out _)
            && LifetimeContractSemantics.IsCurrentInstanceReference(propRef.Instance, owningMethod?.ContainingType)
            && (LifetimeContractSemantics.IsOwnedProperty(propRef.Property) || LifetimeDefaults.IsAutoProperty(propRef.Property));
    }

    private bool ShouldDefaultFieldReadToBorrow(IFieldReferenceOperation fieldRef)
    {
        // Never default `this._field` reads inside the owning type to [Borrow], so patterns like `if (_s is { } s) s.Dispose();` work.
        return fieldRef.Field.IsStatic
            || !LifetimeContractSemantics.IsCurrentInstanceReference(fieldRef.Instance, owningMethod?.ContainingType);
    }

    private bool TryResolveAssignedBorrow(
        IOperation value,
        IPropertySymbol? prop,
        IFieldSymbol? field,
        out LifetimeObject resolved)
    {
        if (State.TryResolveLifetimeObject(value, out resolved))
        {
            return true;
        }

        var targetSym = (ISymbol?)prop ?? field;
        return targetSym is not null
            && TryCreateFromExpression(targetSym, value, value.Syntax.GetLocation(), isUsing: false, out resolved);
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

        var targetSym = LifetimeContractSemantics.GetReferencedSymbol(target);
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
                var wasBound = State.GetBoundObjects(target).Count > 0;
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

            State.Set(target, aliased);
            return;
        }

        var hadOldResource = State.GetBoundObjects(target).Count > 0;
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

    private void ReportReferencedUse(IOperation? operation, Location location)
    {
        if (_isVisitingReturnedValue)
        {
            return;
        }

        var symbol = LifetimeContractSemantics.GetReferencedSymbol(State.Resolve(operation));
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

    private void RegisterAsyncDisposeResult(ILocalSymbol local, IOperation? initializer)
    {
        if (!TryResolveAsyncDisposeTarget(initializer, out var resource))
        {
            return;
        }

        State.SetAsyncDisposeResult(local, resource);
    }

    private void ObserveInlineReturnedAsyncDispose(IOperation returnedValue)
    {
        if (!TryResolveAsyncDisposeTarget(returnedValue, out var resource))
        {
            return;
        }

        resource.ObserveAsyncDispose();
    }

    private bool TryResolveAsyncDisposeTarget(IOperation? expression, out LifetimeObject resource)
    {
        var current = State.Resolve(expression);
        while (current is IInvocationOperation { TargetMethod.Name: "ConfigureAwait" or "AsTask" or "Preserve", Instance: { } inner, })
        {
            current = State.Resolve(inner);
        }

        if (current is IInvocationOperation invocation
            && contract.IsAsynchronousRelease(invocation.TargetMethod)
            && LifetimeContractSemantics.GetReferencedSymbol(invocation.Instance) is { } instanceSym
            && State.TryGet(instanceSym, out resource))
        {
            return true;
        }

        resource = null!;
        return false;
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