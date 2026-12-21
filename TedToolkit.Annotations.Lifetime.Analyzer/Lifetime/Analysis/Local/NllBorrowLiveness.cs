// -----------------------------------------------------------------------
// <copyright file="NllBorrowLiveness.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using TedToolkit.Annotations.Analyzer.Lifetime.Contracts;

namespace TedToolkit.Annotations.Analyzer.Lifetime.Analysis.Local;

/// <summary>
/// Computes backward non-lexical lifetime (NLL) liveness for local and parameter symbols over a <see cref="ControlFlowGraph"/>.
/// </summary>
internal sealed class NllBorrowLiveness
{
    private readonly Dictionary<IOperation, Dictionary<ISymbol, Location>> _liveAfter = [];

    private readonly Dictionary<int, Dictionary<ISymbol, Location>> _liveOutByBlock = [];

    private NllBorrowLiveness()
    {
    }

    /// <summary>
    /// Gets or performs Analyze.
    /// </summary>
    /// <param name="graph">The graph.</param>
    /// <param name="successors">The successors.</param>
    /// <param name="cancellationToken">The cancellationToken.</param>
    /// <returns>The result.</returns>
    internal static NllBorrowLiveness Analyze(ControlFlowGraph graph, HashSet<int>[] successors, CancellationToken cancellationToken)
    {
        var liveness = new NllBorrowLiveness();
        var blockCount = graph.Blocks.Length;
        var predecessors = new List<int>[blockCount];
        for (var i = 0; i < blockCount; i++)
        {
            predecessors[i] = [];
        }

        for (var from = 0; from < blockCount; from++)
        {
            foreach (var to in successors[from])
            {
                predecessors[to].Add(from);
            }
        }

        var liveIn = new Dictionary<ISymbol, Location>[blockCount];
        var liveOut = new Dictionary<ISymbol, Location>[blockCount];
        for (var i = 0; i < blockCount; i++)
        {
            liveIn[i] = new(SymbolEqualityComparer.Default);
            liveOut[i] = new(SymbolEqualityComparer.Default);
        }

        var pending = new Queue<int>();
        for (var i = blockCount - 1; i >= 0; i--)
        {
            pending.Enqueue(i);
        }

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ordinal = pending.Dequeue();
            var block = graph.Blocks[ordinal];

            var outSet = new Dictionary<ISymbol, Location>(SymbolEqualityComparer.Default);
            foreach (var succ in successors[ordinal])
            {
                MergeInto(outSet, liveIn[succ]);
            }

            liveOut[ordinal] = outSet;
            var current = new Dictionary<ISymbol, Location>(outSet, SymbolEqualityComparer.Default);
            WalkBlockBackward(block, current, liveness._liveAfter, recordSnapshots: false, graph);

            if (!MapsEqual(liveIn[ordinal], current))
            {
                liveIn[ordinal] = current;
                foreach (var pred in predecessors[ordinal])
                {
                    pending.Enqueue(pred);
                }
            }
        }

        for (var i = 0; i < blockCount; i++)
        {
            liveness._liveOutByBlock[i] = liveOut[i];
            var current = new Dictionary<ISymbol, Location>(liveOut[i], SymbolEqualityComparer.Default);
            WalkBlockBackward(graph.Blocks[i], current, liveness._liveAfter, recordSnapshots: true, graph);
        }

        return liveness;
    }

    /// <summary>
    /// Determines whether <paramref name="symbol"/> has a reachable use after <paramref name="operation"/>.
    /// </summary>
    /// <param name="operation">The operation.</param>
    /// <param name="symbol">The symbol.</param>
    /// <param name="nextUseLocation">The nextUseLocation.</param>
    /// <returns>The result.</returns>
    internal bool TryGetLiveUseAfter(IOperation operation, ISymbol symbol, out Location nextUseLocation)
    {
        if (_liveAfter.TryGetValue(operation, out var live) && live.TryGetValue(symbol, out nextUseLocation!))
        {
            return true;
        }

        nextUseLocation = null!;
        return false;
    }

    /// <summary>
    /// Determines whether <paramref name="symbol"/> is live at the exit of <paramref name="blockOrdinal"/>.
    /// </summary>
    /// <param name="blockOrdinal">The blockOrdinal.</param>
    /// <param name="symbol">The symbol.</param>
    /// <param name="nextUseLocation">The nextUseLocation.</param>
    /// <returns>The result.</returns>
    internal bool TryGetLiveUseAfterBlock(int blockOrdinal, ISymbol symbol, out Location nextUseLocation)
    {
        if (_liveOutByBlock.TryGetValue(blockOrdinal, out var live) && live.TryGetValue(symbol, out nextUseLocation!))
        {
            return true;
        }

        nextUseLocation = null!;
        return false;
    }

    private static void WalkBlockBackward(
        BasicBlock block,
        Dictionary<ISymbol, Location> live,
        Dictionary<IOperation, Dictionary<ISymbol, Location>> snapshots,
        bool recordSnapshots,
        ControlFlowGraph? livenessGraph)
    {
        var steps = new List<OperationStep>();
        foreach (var op in block.Operations)
        {
            CollectSteps(op, steps, livenessGraph);
        }

        if (block.BranchValue is not null)
        {
            CollectSteps(block.BranchValue, steps, livenessGraph);
        }

        for (var i = steps.Count - 1; i >= 0; i--)
        {
            var step = steps[i];
            if (recordSnapshots)
            {
                snapshots[step.Operation] = new(live, SymbolEqualityComparer.Default);
            }

            if (step.IsKill)
            {
                live.Remove(step.Symbol);
            }
            else if (step.IsUse)
            {
                live[step.Symbol] = step.Location;
            }
        }
    }

    private static void CollectSteps(IOperation operation, List<OperationStep> steps, ControlFlowGraph? livenessGraph)
    {
        switch (operation)
        {
            case ILocalReferenceOperation localRef when !IsAssignmentTarget(localRef):
                steps.Add(OperationStep.Use(localRef, localRef.Local, localRef.Syntax.GetLocation()));
                break;

            case IParameterReferenceOperation paramRef when !IsAssignmentTarget(paramRef):
                steps.Add(OperationStep.Use(paramRef, paramRef.Parameter, paramRef.Syntax.GetLocation()));
                break;

            case IAnonymousFunctionOperation anonymous:
                foreach (var captured in CollectCapturedSymbols(anonymous))
                {
                    steps.Add(OperationStep.Use(anonymous, captured, anonymous.Syntax.GetLocation()));
                }

                break;

            case IFlowAnonymousFunctionOperation flowAnonymous when livenessGraph is not null:
                var anonGraph = livenessGraph.GetAnonymousFunctionControlFlowGraph(flowAnonymous);
                foreach (var captured in CollectCapturedSymbols(flowAnonymous.Symbol, anonGraph))
                {
                    steps.Add(OperationStep.Use(flowAnonymous, captured, flowAnonymous.Syntax.GetLocation()));
                }

                break;

            case ISimpleAssignmentOperation assignment:
                CollectSteps(assignment.Value, steps, livenessGraph);
                if (LifetimeContractSemantics.GetReferencedSymbol(assignment.Target) is { } targetSym)
                {
                    steps.Add(OperationStep.Kill(assignment, targetSym, assignment.Target.Syntax.GetLocation()));
                }
                else
                {
                    CollectSteps(assignment.Target, steps, livenessGraph);
                }

                steps.Add(OperationStep.Marker(assignment));
                return;

            case IVariableDeclaratorOperation declarator:
                if (declarator.Initializer is not null)
                {
                    CollectSteps(declarator.Initializer.Value, steps, livenessGraph);
                }

                steps.Add(OperationStep.Kill(declarator, declarator.Symbol, declarator.Syntax.GetLocation()));
                return;

            default:
                foreach (var child in operation.ChildOperations)
                {
                    CollectSteps(child, steps, livenessGraph);
                }

                steps.Add(OperationStep.Marker(operation));
                return;
        }
    }

    private static bool IsAssignmentTarget(IOperation reference)
    {
        var current = reference;
        while (current.Parent is IConversionOperation or IParenthesizedOperation)
        {
            current = current.Parent;
        }

        return current.Parent is ISimpleAssignmentOperation assignment && ReferenceEquals(assignment.Target, current);
    }

    private static HashSet<ISymbol> CollectCapturedSymbols(IAnonymousFunctionOperation anonymous)
    {
        var collector = new CapturedSymbolCollector(anonymous.Symbol);
        collector.Visit(anonymous.Body);
        return collector.Symbols;
    }

    private static HashSet<ISymbol> CollectCapturedSymbols(IMethodSymbol lambdaSymbol, ControlFlowGraph anonGraph)
    {
        var collector = new CapturedSymbolCollector(lambdaSymbol);
        foreach (var block in anonGraph.Blocks)
        {
            foreach (var op in block.Operations)
            {
                collector.Visit(op);
            }

            collector.Visit(block.BranchValue);
        }

        return collector.Symbols;
    }

    private static void MergeInto(Dictionary<ISymbol, Location> target, Dictionary<ISymbol, Location> source)
    {
        foreach (var pair in source)
        {
            if (!target.ContainsKey(pair.Key))
            {
                target.Add(pair.Key, pair.Value);
            }
        }
    }

    private static bool MapsEqual(Dictionary<ISymbol, Location> a, Dictionary<ISymbol, Location> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        foreach (var pair in a)
        {
            if (!b.ContainsKey(pair.Key))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Gets or performs OperationStep.
    /// </summary>
    /// <param name="operation">The operation.</param>
    /// <param name="symbol">The symbol.</param>
    /// <param name="location">The location.</param>
    /// <param name="isUse">The isUse.</param>
    /// <param name="isKill">The isKill.</param>
    private readonly struct OperationStep(IOperation operation, ISymbol? symbol, Location location, bool isUse, bool isKill)
    {
        /// <summary>
        /// Gets or performs Operation.
        /// </summary>
        internal IOperation Operation { get; } = operation;

        /// <summary>
        /// Gets or performs Symbol.
        /// </summary>
        internal ISymbol Symbol { get; } = symbol!;

        /// <summary>
        /// Gets or performs Location.
        /// </summary>
        internal Location Location { get; } = location;

        /// <summary>
        /// Gets or performs IsUse.
        /// </summary>
        internal bool IsUse { get; } = isUse;

        /// <summary>
        /// Gets or performs IsKill.
        /// </summary>
        internal bool IsKill { get; } = isKill;

        /// <summary>
        /// Gets or performs Use.
        /// </summary>
        /// <param name="op">The op.</param>
        /// <param name="sym">The sym.</param>
        /// <param name="loc">The loc.</param>
        /// <returns>The result.</returns>
        internal static OperationStep Use(IOperation op, ISymbol sym, Location loc)
        {
            return new(op, sym, loc, true, false);
        }

        /// <summary>
        /// Gets or performs Kill.
        /// </summary>
        /// <param name="op">The op.</param>
        /// <param name="sym">The sym.</param>
        /// <param name="loc">The loc.</param>
        /// <returns>The result.</returns>
        internal static OperationStep Kill(IOperation op, ISymbol sym, Location loc)
        {
            return new(op, sym, loc, false, true);
        }

        /// <summary>
        /// Gets or performs Marker.
        /// </summary>
        /// <param name="op">The op.</param>
        /// <returns>The result.</returns>
        internal static OperationStep Marker(IOperation op)
        {
            return new(op, null, Location.None, false, false);
        }
    }

    /// <summary>
    /// Gets or performs CapturedSymbolCollector.
    /// </summary>
    /// <param name="lambdaSymbol">The lambdaSymbol.</param>
    private sealed class CapturedSymbolCollector(IMethodSymbol lambdaSymbol) : OperationWalker
    {
        /// <summary>
        /// Gets or performs Symbols.
        /// </summary>
        internal HashSet<ISymbol> Symbols { get; } = new(SymbolEqualityComparer.Default);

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

            Symbols.Add(operation.Local);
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

            Symbols.Add(operation.Parameter);
        }
    }
}