// -----------------------------------------------------------------------
// <copyright file="LifetimeControlFlow.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace TedToolkit.Annotations.Analyzer.Lifetime.Analysis;

/// <summary>
/// Provides shared control-flow graph creation, successor construction, and fixed-point worklist execution.
/// </summary>
internal static class LifetimeControlFlow
{
    /// <summary>
    /// Unwraps implicit/explicit conversions and parentheses around an operation.
    /// </summary>
    /// <param name="operation">The operation.</param>
    /// <returns>The unwrapped operation.</returns>
    internal static IOperation? UnwrapConversions(IOperation? operation)
    {
        while (operation is IConversionOperation or IParenthesizedOperation)
        {
            operation = operation is IConversionOperation conversion
                ? conversion.Operand
                : ((IParenthesizedOperation)operation).Operand;
        }

        return operation;
    }

    /// <summary>
    /// Resolves whether the conditional branch of <paramref name="block"/> was taken for <paramref name="successor"/>.
    /// </summary>
    /// <param name="block">The source basic block.</param>
    /// <param name="successor">The target successor ordinal.</param>
    /// <param name="branchTaken">Whether the branch condition evaluated to true along the edge.</param>
    /// <returns><see langword="true"/> if <paramref name="block"/> branches on a condition toward <paramref name="successor"/>.</returns>
    internal static bool TryGetBranchTaken(BasicBlock block, int successor, out bool branchTaken)
    {
        if (block.BranchValue is null || block.ConditionalSuccessor is null)
        {
            branchTaken = false;
            return false;
        }

        if (block.ConditionalSuccessor.Destination?.Ordinal == block.FallThroughSuccessor?.Destination?.Ordinal)
        {
            branchTaken = false;
            return false;
        }

        if (block.ConditionalSuccessor.Destination?.Ordinal == successor)
        {
            branchTaken = block.ConditionKind == ControlFlowConditionKind.WhenTrue;
            return true;
        }

        if (block.FallThroughSuccessor?.Destination?.Ordinal == successor)
        {
            branchTaken = block.ConditionKind == ControlFlowConditionKind.WhenFalse;
            return true;
        }

        branchTaken = false;
        return false;
    }

    /// <summary>
    /// Gets or performs GetRoot.
    /// </summary>
    /// <param name="operation">The operation.</param>
    /// <returns>The result.</returns>
    internal static IOperation GetRoot(IOperation operation)
    {
        while (operation.Parent is { } parent)
        {
            operation = parent;
        }

        return operation;
    }

    /// <summary>
    /// Gets or performs TryCreateGraph.
    /// </summary>
    /// <param name="root">The root.</param>
    /// <param name="cancellationToken">The cancellationToken.</param>
    /// <returns>The result.</returns>
    internal static ControlFlowGraph? TryCreateGraph(IOperation root, CancellationToken cancellationToken)
    {
        return root switch
        {
            IBlockOperation block => ControlFlowGraph.Create(block, cancellationToken),
            IMethodBodyOperation methodBody => ControlFlowGraph.Create(methodBody, cancellationToken),
            IConstructorBodyOperation constructorBody => ControlFlowGraph.Create(constructorBody, cancellationToken),
            IFieldInitializerOperation fieldInitializer => ControlFlowGraph.Create(fieldInitializer, cancellationToken),
            IPropertyInitializerOperation propertyInitializer => ControlFlowGraph.Create(propertyInitializer, cancellationToken),
            IParameterInitializerOperation parameterInitializer => ControlFlowGraph.Create(parameterInitializer, cancellationToken),
            _ => null,
        };
    }

    /// <summary>
    /// Gets or performs BuildSuccessors.
    /// </summary>
    /// <param name="graph">The graph.</param>
    /// <param name="assumedTrueParameter">The assumedTrueParameter.</param>
    /// <param name="tryEvaluateBranch">Optional predicate evaluating constant-like branch guards.</param>
    /// <returns>The result.</returns>
    internal static HashSet<int>[] BuildSuccessors(
        ControlFlowGraph graph,
        IParameterSymbol? assumedTrueParameter = null,
        Func<IOperation?, bool?>? tryEvaluateBranch = null)
    {
        var successors = Enumerable.Range(0, graph.Blocks.Length).Select(_ => new HashSet<int>()).ToArray();
        foreach (var block in graph.Blocks)
        {
            if (block.ConditionalSuccessor is not null)
            {
                bool? evaluated = null;
                if (assumedTrueParameter is not null
                    && TryEvaluateAssumingTrue(block.BranchValue, assumedTrueParameter, out var assumedValue))
                {
                    evaluated = assumedValue;
                }
                else if (tryEvaluateBranch is not null)
                {
                    evaluated = tryEvaluateBranch(block.BranchValue);
                }

                if (evaluated is null
                    && block.BranchValue?.ConstantValue is { HasValue: true, Value: bool constantBranch, })
                {
                    evaluated = constantBranch;
                }

                if (evaluated is { } branchValue)
                {
                    var takeConditional = (block.ConditionKind == ControlFlowConditionKind.WhenTrue && branchValue)
                        || (block.ConditionKind == ControlFlowConditionKind.WhenFalse && !branchValue);
                    AddBranch(takeConditional ? block.ConditionalSuccessor : block.FallThroughSuccessor, successors);
                    continue;
                }
            }

            AddBranch(block.FallThroughSuccessor, successors);
            AddBranch(block.ConditionalSuccessor, successors);
        }

        return successors;
    }

    /// <summary>
    /// Gets or performs RunWorklist.
    /// </summary>
    /// <typeparam name="TState">The abstract state type.</typeparam>
    /// <param name="graph">The graph.</param>
    /// <param name="successors">The successors.</param>
    /// <param name="initialState">The initialState.</param>
    /// <param name="clone">The clone.</param>
    /// <param name="join">The join.</param>
    /// <param name="equals">The equals.</param>
    /// <param name="processBlock">The processBlock.</param>
    /// <param name="cancellationToken">The cancellationToken.</param>
    /// <param name="onEdge">Optional edge transfer.</param>
    /// <returns>The result.</returns>
    internal static TState?[] RunWorklist<TState>(
        ControlFlowGraph graph,
        HashSet<int>[] successors,
        TState initialState,
        Func<TState, TState> clone,
        Func<TState, TState, TState> join,
        Func<TState, TState, bool> equals,
        Func<BasicBlock, TState, TState> processBlock,
        CancellationToken cancellationToken,
        Func<BasicBlock, int, TState, TState>? onEdge = null)
        where TState : class
    {
        var inputs = new TState?[graph.Blocks.Length];
        inputs[0] = initialState;
        var pending = new Queue<BasicBlock>();
        pending.Enqueue(graph.Blocks[0]);
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var block = pending.Dequeue();
            if (inputs[block.Ordinal] is not { } input)
            {
                continue;
            }

            var output = processBlock(block, input);
            foreach (var successor in successors[block.Ordinal])
            {
                var edgeOutput = onEdge is null ? output : onEdge(block, successor, output);
                var current = inputs[successor];
                var merged = current is null ? clone(edgeOutput) : join(current, edgeOutput);
                if (current is not null && equals(current, merged))
                {
                    continue;
                }

                inputs[successor] = merged;
                pending.Enqueue(graph.Blocks[successor]);
            }
        }

        return inputs;
    }

    private static void AddBranch(ControlFlowBranch? branch, HashSet<int>[] successors)
    {
        if (branch?.Destination is not { } destination)
        {
            return;
        }

        var source = branch.Source.Ordinal;
        foreach (var region in branch.FinallyRegions)
        {
            successors[source].Add(region.FirstBlockOrdinal);
            source = region.LastBlockOrdinal;
        }

        successors[source].Add(destination.Ordinal);
    }

    private static bool TryEvaluateAssumingTrue(IOperation? operation, IParameterSymbol parameter, out bool result)
    {
        switch (operation)
        {
            case IParameterReferenceOperation parameterReference
                when SymbolEqualityComparer.Default.Equals(parameterReference.Parameter, parameter):
                result = true;
                return true;

            case IUnaryOperation { OperatorKind: UnaryOperatorKind.Not, } unary:
                if (TryEvaluateAssumingTrue(unary.Operand, parameter, out var inner))
                {
                    result = !inner;
                    return true;
                }

                break;

            case IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals, } binary:
                var isEquals = binary.OperatorKind == BinaryOperatorKind.Equals;
                return TryEvaluateBinary(binary.LeftOperand, binary.RightOperand, parameter, isEquals, out result)
                    || TryEvaluateBinary(binary.RightOperand, binary.LeftOperand, parameter, isEquals, out result);

            case IConversionOperation conversion:
                return TryEvaluateAssumingTrue(conversion.Operand, parameter, out result);

            case IParenthesizedOperation parenthesized:
                return TryEvaluateAssumingTrue(parenthesized.Operand, parameter, out result);
        }

        result = false;
        return false;
    }

    private static bool TryEvaluateBinary(
        IOperation expression,
        IOperation constant,
        IParameterSymbol parameter,
        bool isEquals,
        out bool result)
    {
        if (constant.ConstantValue is not { HasValue: true, Value: bool constantValue, }
            || !TryEvaluateAssumingTrue(expression, parameter, out var evaluated))
        {
            result = false;
            return false;
        }

        var equal = evaluated == constantValue;
        result = isEquals ? equal : !equal;
        return true;
    }

    /// <summary>
    /// Extracts the tested operand from a null-check expression and indicates whether <see langword="true"/> means null.
    /// </summary>
    /// <param name="operation">The condition operation.</param>
    /// <param name="operand">The tested operand when matched.</param>
    /// <param name="trueMeansNull">Whether a true branch indicates the operand is null.</param>
    /// <returns><see langword="true"/> if <paramref name="operation"/> is a recognized null check.</returns>
    internal static bool TryGetNullCheckOperand(IOperation? operation, out IOperation operand, out bool trueMeansNull)
    {
        var negated = false;
        while (operation is IUnaryOperation { OperatorKind: UnaryOperatorKind.Not, } notOp)
        {
            negated = !negated;
            operation = notOp.Operand;
        }

        switch (operation)
        {
            case IIsNullOperation isNullOp:
                operand = isNullOp.Operand;
                trueMeansNull = !negated;
                return true;

            case IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals, } binary:
                if (binary.RightOperand.ConstantValue is { HasValue: true, Value: null, })
                {
                    operand = binary.LeftOperand;
                    trueMeansNull = (binary.OperatorKind == BinaryOperatorKind.Equals) ^ negated;
                    return true;
                }

                if (binary.LeftOperand.ConstantValue is { HasValue: true, Value: null, })
                {
                    operand = binary.RightOperand;
                    trueMeansNull = (binary.OperatorKind == BinaryOperatorKind.Equals) ^ negated;
                    return true;
                }

                break;

            case IIsPatternOperation isPattern:
                if (isPattern.Pattern is IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: null, }, })
                {
                    operand = isPattern.Value;
                    trueMeansNull = !negated;
                    return true;
                }

                if (isPattern.Pattern is INegatedPatternOperation
                    {
                        Pattern: IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: null, }, },
                    })
                {
                    operand = isPattern.Value;
                    trueMeansNull = negated;
                    return true;
                }

                if (isPattern.Pattern is IRecursivePatternOperation recursivePattern
                    && recursivePattern.PropertySubpatterns.IsEmpty
                    && recursivePattern.DeconstructionSubpatterns.IsEmpty
                    && IsNullCheckEquivalentType(recursivePattern.InputType, recursivePattern.MatchedType))
                {
                    operand = isPattern.Value;
                    trueMeansNull = negated;
                    return true;
                }

                if (isPattern.Pattern is IDeclarationPatternOperation declarationPattern
                    && !declarationPattern.MatchesNull
                    && IsNullCheckEquivalentType(declarationPattern.InputType, declarationPattern.MatchedType))
                {
                    operand = isPattern.Value;
                    trueMeansNull = negated;
                    return true;
                }

                break;
        }

        operand = null!;
        trueMeansNull = false;
        return false;
    }

    /// <summary>
    /// Extracts the compared operands from an equality/inequality or <see cref="object.ReferenceEquals"/> check.
    /// </summary>
    /// <param name="operation">The condition operation.</param>
    /// <param name="left">The left operand when matched.</param>
    /// <param name="right">The right operand when matched.</param>
    /// <param name="trueMeansEqual">Whether a true branch indicates the operands are equal.</param>
    /// <returns><see langword="true"/> if <paramref name="operation"/> is a recognized equality check.</returns>
    internal static bool TryGetEqualityCheckOperands(
        IOperation? operation,
        out IOperation left,
        out IOperation right,
        out bool trueMeansEqual)
    {
        var negated = false;
        while (operation is IUnaryOperation { OperatorKind: UnaryOperatorKind.Not, } notOp)
        {
            negated = !negated;
            operation = notOp.Operand;
        }

        switch (operation)
        {
            case IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals, } binary:
                left = binary.LeftOperand;
                right = binary.RightOperand;
                trueMeansEqual = (binary.OperatorKind == BinaryOperatorKind.Equals) ^ negated;
                return true;

            case IInvocationOperation invocation
                when invocation.TargetMethod.Name == "ReferenceEquals"
                && invocation.TargetMethod.ContainingType?.SpecialType == SpecialType.System_Object
                && invocation.Arguments.Length == 2:
                left = invocation.Arguments[0].Value;
                right = invocation.Arguments[1].Value;
                trueMeansEqual = !negated;
                return true;
        }

        left = null!;
        right = null!;
        trueMeansEqual = false;
        return false;
    }

    /// <summary>
    /// Gets the local variable declared by a declaration or recursive pattern, if any.
    /// </summary>
    /// <param name="pattern">The pattern operation.</param>
    /// <returns>The declared local symbol, or <see langword="null"/>.</returns>
    internal static ILocalSymbol? GetPatternDeclaredLocal(IPatternOperation pattern)
    {
        return pattern switch
        {
            IDeclarationPatternOperation declarationPattern => declarationPattern.DeclaredSymbol as ILocalSymbol,
            IRecursivePatternOperation recursivePattern => recursivePattern.DeclaredSymbol as ILocalSymbol,
            _ => null,
        };
    }

    private static bool IsNullCheckEquivalentType(ITypeSymbol? inputType, ITypeSymbol? matchedType)
    {
        if (inputType is null || matchedType is null)
        {
            return false;
        }

        if (matchedType.SpecialType == SpecialType.System_Object)
        {
            return true;
        }

        if (inputType is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments.Length: 1, } n)
        {
            inputType = n.TypeArguments[0];
        }

        return SymbolEqualityComparer.Default.Equals(
            inputType.WithNullableAnnotation(NullableAnnotation.None),
            matchedType.WithNullableAnnotation(NullableAnnotation.None));
    }
}