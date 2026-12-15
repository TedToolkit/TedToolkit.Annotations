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
    /// Gets the topmost operation in the parent chain for CFG construction.
    /// </summary>
    /// <param name="operation">Any operation nested in the desired root.</param>
    /// <returns>The root operation.</returns>
    internal static IOperation GetRoot(IOperation operation)
    {
        while (operation.Parent is { } parent)
        {
            operation = parent;
        }

        return operation;
    }

    /// <summary>
    /// Creates a control-flow graph for supported operation roots.
    /// </summary>
    /// <param name="root">The root operation.</param>
    /// <param name="cancellationToken">A token used to cancel analysis.</param>
    /// <returns>The control-flow graph, or <see langword="null"/> when the root kind is unsupported.</returns>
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
    /// Builds block successor sets, optionally folding branches controlled by a parameter assumed <see langword="true"/>.
    /// </summary>
    /// <param name="graph">The control-flow graph.</param>
    /// <param name="assumedTrueParameter">An optional boolean parameter assumed <see langword="true"/> (e.g. <c>disposing</c>).</param>
    /// <returns>An array mapping each block ordinal to its successor ordinals.</returns>
    internal static HashSet<int>[] BuildSuccessors(ControlFlowGraph graph, IParameterSymbol? assumedTrueParameter = null)
    {
        var successors = Enumerable.Range(0, graph.Blocks.Length).Select(_ => new HashSet<int>()).ToArray();
        foreach (var block in graph.Blocks)
        {
            if (assumedTrueParameter is not null
                && block.ConditionalSuccessor is not null
                && TryEvaluateAssumingTrue(block.BranchValue, assumedTrueParameter, out var branchValue))
            {
                var takeConditional = (block.ConditionKind == ControlFlowConditionKind.WhenTrue && branchValue)
                    || (block.ConditionKind == ControlFlowConditionKind.WhenFalse && !branchValue);
                AddBranch(takeConditional ? block.ConditionalSuccessor : block.FallThroughSuccessor, successors);
                continue;
            }

            AddBranch(block.FallThroughSuccessor, successors);
            AddBranch(block.ConditionalSuccessor, successors);
        }

        return successors;
    }

    /// <summary>
    /// Runs a forward data-flow worklist to a fixed point over a control-flow graph.
    /// </summary>
    /// <typeparam name="TState">The abstract state type at each block entry.</typeparam>
    /// <param name="graph">The control-flow graph.</param>
    /// <param name="successors">Precomputed block successor ordinals.</param>
    /// <param name="initialState">The entry state for block 0.</param>
    /// <param name="clone">Clones a state for a successor edge or block transfer.</param>
    /// <param name="join">Joins an existing successor input state with a newly propagated state.</param>
    /// <param name="equals">Determines whether two states are equivalent.</param>
    /// <param name="processBlock">Computes the output state of a basic block from its input state.</param>
    /// <param name="cancellationToken">A token used to cancel analysis.</param>
    /// <returns>The fixed-point input states indexed by block ordinal.</returns>
    internal static TState?[] RunWorklist<TState>(
        ControlFlowGraph graph,
        HashSet<int>[] successors,
        TState initialState,
        Func<TState, TState> clone,
        Func<TState, TState, TState> join,
        Func<TState, TState, bool> equals,
        Func<BasicBlock, TState, TState> processBlock,
        CancellationToken cancellationToken)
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
                var current = inputs[successor];
                var merged = current is null ? clone(output) : join(current, output);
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
}