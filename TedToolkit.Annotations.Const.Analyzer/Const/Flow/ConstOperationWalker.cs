// -----------------------------------------------------------------------
// <copyright file="ConstOperationWalker.cs" company="TedToolkit">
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

/// <summary>
/// Applies const mutation checks while advancing the alias state through one CFG block.
/// </summary>
/// <param name="owningSymbol">The method or accessor whose body is being analyzed.</param>
/// <param name="mode">The configured const analysis mode.</param>
/// <param name="state">The input alias state for the CFG block.</param>
/// <param name="reportDiagnostic">The optional diagnostic callback.</param>
/// <param name="anonymousFunctions">Optional collector for nested anonymous functions encountered in the block.</param>
/// <param name="returningSymbol">The symbol whose return contract applies (e.g., an enclosing lambda or local function).</param>
/// <param name="anonymousFunctionBindings">Optional map of inferred element bindings for delegate anonymous functions.</param>
internal sealed partial class ConstOperationWalker(
    ISymbol owningSymbol,
    ConstAnalysisMode mode,
    ConstAliasState state,
    Action<Diagnostic>? reportDiagnostic,
    List<IFlowAnonymousFunctionOperation>? anonymousFunctions = null,
    ISymbol? returningSymbol = null,
    Dictionary<
        IFlowAnonymousFunctionOperation,
        List<(IParameterSymbol Parameter, ImmutableArray<ConstMutationTarget> Targets)>>? anonymousFunctionBindings = null)
    : OperationWalker
{
    private readonly ISymbol _returningSymbol = returningSymbol ?? owningSymbol;

    /// <summary>
    /// Gets the alias state after the operations visited so far.
    /// </summary>
    internal ConstAliasState State { get; } = state;

    /// <inheritdoc />
    public override void VisitFlowAnonymousFunction(IFlowAnonymousFunctionOperation operation)
    {
        anonymousFunctions?.Add(operation);
    }

    /// <inheritdoc />
    public override void VisitVariableDeclarator(IVariableDeclaratorOperation operation)
    {
        base.VisitVariableDeclarator(operation);
        State.SetAliases(operation.Symbol, ImmutableArray<ConstMutationTarget>.Empty);
        State.ClearMemberAliases(operation.Symbol);

        if (operation.Initializer?.Value is not { } initializer)
        {
            return;
        }

        if (initializer is IInvocationOperation invocation && ConstContractResolver.IsConstLocal(invocation.TargetMethod))
        {
            if (TryGetConstLocalDepths(invocation, out var depths))
            {
                State.SetLocalDepths(operation.Symbol, depths);
                var valueArg = GetValueArgument(invocation);
                State.SetAliases(operation.Symbol, ResolveAssignmentTargets(operation.Symbol, valueArg));
                UpdateContainerMemberAliases(operation.Symbol, valueArg);
            }

            return;
        }

        State.SetAliases(operation.Symbol, ResolveAssignmentTargets(operation.Symbol, initializer));
        UpdateContainerMemberAliases(operation.Symbol, initializer);
    }

    /// <inheritdoc />
    public override void VisitFlowCapture(IFlowCaptureOperation operation)
    {
        base.VisitFlowCapture(operation);
        State.SetCapture(operation.Id, ResolveTargets(operation.Value));
        State.SetCaptureVariable(operation.Id, TryGetDirectVariable(operation.Value));
        State.SetCaptureOperation(operation.Id, operation.Value);
    }

    /// <inheritdoc />
    public override void VisitSimpleAssignment(ISimpleAssignmentOperation operation)
    {
        if (operation.IsRef)
        {
            // A ref assignment changes the storage identity itself; treating it as a value copy loses later writes.
            Visit(operation.Target);
            Visit(operation.Value);
            RebindRefAlias(operation);
            return;
        }

        Visit(operation.Target);
        AnalyzePropertyAccessorContract(operation.Target, isSetter: true);
        AnalyzeMutationTarget(operation.Target);
        Visit(operation.Value);
        AnalyzeStorageEscape(operation.Target, operation.Value);
        AnalyzeFixedPointerEscape(operation.Target, operation.Value);
        UpdateVariableAlias(operation.Target, operation.Value);
    }

    /// <inheritdoc />
    public override void VisitCompoundAssignment(ICompoundAssignmentOperation operation)
    {
        base.VisitCompoundAssignment(operation);
        AnalyzePropertyAccessorContract(operation.Target, isSetter: false);
        AnalyzePropertyAccessorContract(operation.Target, isSetter: true);
        AnalyzeMutationTarget(operation.Target);
    }

    /// <inheritdoc />
    public override void VisitCoalesceAssignment(ICoalesceAssignmentOperation operation)
    {
        base.VisitCoalesceAssignment(operation);
        AnalyzePropertyAccessorContract(operation.Target, isSetter: false);
        AnalyzePropertyAccessorContract(operation.Target, isSetter: true);
        AnalyzeMutationTarget(operation.Target);
        AnalyzeStorageEscape(operation.Target, operation.Value);
        MergeVariableAlias(operation.Target, operation.Value);
    }

    /// <inheritdoc />
    public override void VisitDeconstructionAssignment(IDeconstructionAssignmentOperation operation)
    {
        base.VisitDeconstructionAssignment(operation);
        AnalyzeMutationTarget(operation.Target);
        AnalyzeDeconstructionEscape(operation.Target, operation.Value);
        UpdateDeconstructionAliases(operation.Target, operation.Value);
    }

    /// <inheritdoc />
    public override void VisitIncrementOrDecrement(IIncrementOrDecrementOperation operation)
    {
        base.VisitIncrementOrDecrement(operation);
        AnalyzePropertyAccessorContract(operation.Target, isSetter: false);
        AnalyzePropertyAccessorContract(operation.Target, isSetter: true);
        AnalyzeMutationTarget(operation.Target);
    }

    /// <inheritdoc />
    public override void VisitPropertyReference(IPropertyReferenceOperation operation)
    {
        base.VisitPropertyReference(operation);
        if (operation.Parent is IAssignmentOperation { Target: var target, }
            && ReferenceEquals(target, operation))
        {
            return;
        }

        AnalyzePropertyAccessorContract(operation, isSetter: false);
    }

    /// <inheritdoc />
    public override void VisitAddressOf(IAddressOfOperation operation)
    {
        base.VisitAddressOf(operation);
        AnalyzeMutationTarget(operation.Reference);
    }

    /// <inheritdoc />
    public override void VisitEventAssignment(IEventAssignmentOperation operation)
    {
        base.VisitEventAssignment(operation);
        AnalyzeMutationTarget(operation.EventReference);
    }

    /// <inheritdoc />
    public override void VisitArgument(IArgumentOperation operation)
    {
        base.VisitArgument(operation);
        if (!(operation.Parameter?.RefKind is RefKind.Ref or RefKind.Out))
        {
            return;
        }

        AnalyzeMutationTarget(operation.Value);
    }

    /// <inheritdoc />
    public override void VisitIsPattern(IIsPatternOperation operation)
    {
        base.VisitIsPattern(operation);
        BindPatternAliases(operation.Pattern, operation.Value);
    }

    /// <inheritdoc />
    public override void VisitSwitchExpressionArm(ISwitchExpressionArmOperation operation)
    {
        if (operation.Parent is ISwitchExpressionOperation switchExpression)
        {
            BindPatternAliases(operation.Pattern, switchExpression.Value);
        }

        base.VisitSwitchExpressionArm(operation);
    }

    /// <inheritdoc />
    public override void VisitObjectCreation(IObjectCreationOperation operation)
    {
        base.VisitObjectCreation(operation);
        if (operation.IsImplicit || operation.Constructor is null)
        {
            return;
        }

        foreach (var argument in operation.Arguments)
        {
            if (argument.Parameter is not { } parameter
                || parameter.RefKind is RefKind.Ref or RefKind.Out)
            {
                continue;
            }

            AnalyzeCallContract(
                parameter,
                argument.Value,
                argument.Syntax.GetLocation(),
                isReceiver: false,
                operation.Constructor);
        }
    }

    /// <inheritdoc />
    public override void VisitConversion(IConversionOperation operation)
    {
        base.VisitConversion(operation);
        AnalyzeMutableViewConversionEscape(operation);
    }

    /// <inheritdoc />
    public override void VisitArrayCreation(IArrayCreationOperation operation)
    {
        base.VisitArrayCreation(operation);
        if (operation.Initializer is not { } initializer)
        {
            return;
        }

        AnalyzeCollectionElementEscape(
            operation.Type,
            initializer.ElementValues,
            "array",
            GetParamsElementOverrideDepths(operation));
    }

    /// <inheritdoc />
    public override void VisitCollectionExpression(ICollectionExpressionOperation operation)
    {
        base.VisitCollectionExpression(operation);
        if (ConstBuiltInContracts.IsReadOnlySpanOrMemoryType(operation.Type))
        {
            return;
        }

        AnalyzeCollectionElementEscape(
            operation.Type,
            operation.Elements,
            operation.Type?.Name ?? "collection",
            GetParamsElementOverrideDepths(operation));
    }

    /// <inheritdoc />
    public override void VisitFieldInitializer(IFieldInitializerOperation operation)
    {
        base.VisitFieldInitializer(operation);
        foreach (var field in operation.InitializedFields)
        {
            AnalyzeFieldOrPropertyInitializerEscape(field, operation.Value);
        }
    }

    /// <inheritdoc />
    public override void VisitPropertyInitializer(IPropertyInitializerOperation operation)
    {
        base.VisitPropertyInitializer(operation);
        foreach (var property in operation.InitializedProperties)
        {
            AnalyzeFieldOrPropertyInitializerEscape(property, operation.Value);
        }
    }

    /// <inheritdoc />
    public override void VisitImplicitIndexerReference(IImplicitIndexerReferenceOperation operation)
    {
        base.VisitImplicitIndexerReference(operation);
        if (!ConstBuiltInContracts.IsMutableSpanOrMemoryType(operation.Type)
            || IsConvertedToReadOnlyView(operation))
        {
            return;
        }

        AnalyzeMutableSubViewEscape(operation.Instance, operation.Syntax.GetLocation(), operation.Syntax.ToString());
    }

    /// <inheritdoc />
    public override void VisitArrayElementReference(IArrayElementReferenceOperation operation)
    {
        base.VisitArrayElementReference(operation);
        if (!operation.Indices.Any(idx => idx.Type?.ToDisplayString() == "System.Range")
            || IsConvertedToReadOnlyView(operation)
            || operation.Type is not IArrayTypeSymbol rangeArr
            || ConstBuiltInContracts.IsDeeplyImmutableType(rangeArr.ElementType))
        {
            return;
        }

        ReportTargetsEscapeIfDiscarded(
            ResolveTargets(operation.ArrayReference),
            operation.Syntax.GetLocation(),
            operation.Type,
            availableTargetDepths: 3U,
            operation.Syntax.ToString());
    }

    /// <inheritdoc />
    public override void VisitReturn(IReturnOperation operation)
    {
        base.VisitReturn(operation);
        if (operation.ReturnedValue is not { } returnedValue)
        {
            return;
        }

        AnalyzeReturnValue(returnedValue, isYieldReturn: operation.Kind == OperationKind.YieldReturn);
    }

    /// <inheritdoc />
    public override void VisitDynamicInvocation(IDynamicInvocationOperation operation)
    {
        base.VisitDynamicInvocation(operation);
        if (operation.Operation is not IDynamicMemberReferenceOperation { Instance: { } dynInstance, })
        {
            return;
        }

        AnalyzeDynamicInvocationReceiver(dynInstance, operation.Syntax.GetLocation(), operation.Operation.Syntax.ToString());
    }

    /// <inheritdoc />
    public override void VisitInvocation(IInvocationOperation operation)
    {
        base.VisitInvocation(operation);
        if (!ConstContractResolver.IsConstLocal(operation.TargetMethod))
        {
            if (operation.IsImplicit)
            {
                AnalyzeCollectionInitializerAddEscape(operation);
                AnalyzeImplicitSliceOrSubArrayEscape(operation);
                return;
            }

            AnalyzeUnsafeReadOnlyReferences(operation);
            AnalyzeInvocationContracts(operation);
            PropagateReadOnlyLookupOutAliases(operation);
            PropagateElementCallbackContracts(operation);
            return;
        }

        if (IsValidConstLocalInitializer(operation) && TryGetConstLocalDepths(operation, out _))
        {
            return;
        }

        reportDiagnostic?.Invoke(Diagnostic.Create(
            ConstMutationAnalyzer.InvalidLocal,
            operation.Syntax.GetLocation()));
    }

    /// <inheritdoc />
    public override void VisitForEachLoop(IForEachLoopOperation operation)
    {
        Visit(operation.Collection);
        var elementTargets = AddDepth(ResolveTargets(operation.Collection), 1);
        SetForEachAliases(operation.LoopControlVariable, elementTargets);
        Visit(operation.Body);
        foreach (var nextVariable in operation.NextVariables)
        {
            Visit(nextVariable);
        }
    }
}