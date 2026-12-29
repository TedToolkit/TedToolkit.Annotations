// -----------------------------------------------------------------------
// <copyright file="ConstDataFlowAnalysis.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using TedToolkit.Annotations.Analyzer.Const.Contracts;

namespace TedToolkit.Annotations.Analyzer.Const.Flow;

/// <summary>
/// Runs forward may-alias analysis over Roslyn control-flow graphs.
/// </summary>
internal static class ConstDataFlowAnalysis
{
    /// <summary>
    /// Analyzes every operation block owned by a method or accessor.
    /// </summary>
    /// <param name="context">The operation-block analysis context.</param>
    /// <param name="mode">The configured const analysis mode.</param>
    internal static void Analyze(in OperationBlockAnalysisContext context, ConstAnalysisMode mode)
    {
        if (!ShouldAnalyze(context.OwningSymbol, context.OperationBlocks, mode))
        {
            return;
        }

        var visitedLocalFunctions = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        foreach (var root in context.OperationBlocks.Select(GetRoot).Distinct())
        {
            var graph = CreateGraph(root, context.CancellationToken);
            if (graph is null)
            {
                continue;
            }

            AnalyzeGraph(
                graph,
                context.OwningSymbol,
                context.OwningSymbol,
                mode,
                context.ReportDiagnostic,
                visitedLocalFunctions,
                context.CancellationToken);
        }
    }

    private static bool ShouldAnalyze(
        ISymbol owningSymbol,
        in ImmutableArray<IOperation> operationBlocks,
        ConstAnalysisMode mode)
    {
        if (mode == ConstAnalysisMode.Strict
            && owningSymbol is IMethodSymbol strictMethod
            && !ConstContractResolver.IsMarkedMutable(strictMethod)
            && (strictMethod.MethodKind is MethodKind.PropertyGet or MethodKind.PropertySet
                || ConstBuiltInContracts.IsStandardReadOnlyObjectMethod(strictMethod)))
        {
            return true;
        }

        if (mode != ConstAnalysisMode.AnnotatedOnly
            && owningSymbol is IMethodSymbol owningMethod
            && owningMethod.Parameters.Any(parameter =>
                parameter.RefKind is RefKind.In or RefKind.RefReadOnlyParameter
                && !ConstContractResolver.IsMarkedMutable(parameter)
                && !ConstBuiltInContracts.IsDeeplyImmutableType(parameter.Type)))
        {
            return true;
        }

        if (ConstContractResolver.HasAnyContract(owningSymbol))
        {
            return true;
        }

        // Fast-path: skip CFG construction unless AsConst.Local, [Const] fields, or [return: Const] calls appear.
        var finder = new ConstSourceReferenceFinder();
        foreach (var block in operationBlocks)
        {
            finder.Visit(block);
            if (finder.Found)
            {
                return true;
            }
        }

        return false;
    }

    private sealed class ConstSourceReferenceFinder : OperationWalker
    {
        internal bool Found { get; private set; }

        public override void DefaultVisit(IOperation operation)
        {
            if (Found)
            {
                return;
            }

            base.DefaultVisit(operation);
        }

        public override void VisitInvocation(IInvocationOperation operation)
        {
            if (Found)
            {
                return;
            }

            if (ConstContractResolver.IsConstLocal(operation.TargetMethod)
                || ConstContractResolver.TryGetReturnConstDepths(operation.TargetMethod, out _))
            {
                Found = true;
                return;
            }

            base.VisitInvocation(operation);
        }

        public override void VisitFieldReference(IFieldReferenceOperation operation)
        {
            if (Found)
            {
                return;
            }

            if (ConstContractResolver.TryGetConstDepths(operation.Field, out _))
            {
                Found = true;
                return;
            }

            base.VisitFieldReference(operation);
        }

        public override void VisitPropertyReference(IPropertyReferenceOperation operation)
        {
            if (Found)
            {
                return;
            }

            if (ConstContractResolver.TryGetReturnConstDepths(operation.Property, out _))
            {
                Found = true;
                return;
            }

            base.VisitPropertyReference(operation);
        }

        public override void VisitParameterReference(IParameterReferenceOperation operation)
        {
            if (Found)
            {
                return;
            }

            if (ConstContractResolver.TryGetConstDepths(operation.Parameter, out _))
            {
                Found = true;
                return;
            }

            base.VisitParameterReference(operation);
        }

        public override void VisitLocalFunction(ILocalFunctionOperation operation)
        {
            if (Found)
            {
                return;
            }

            if (ConstContractResolver.HasAnyContract(operation.Symbol))
            {
                Found = true;
                return;
            }

            base.VisitLocalFunction(operation);
        }

        public override void VisitAnonymousFunction(IAnonymousFunctionOperation operation)
        {
            if (Found)
            {
                return;
            }

            if (ConstContractResolver.HasAnyContract(operation.Symbol))
            {
                Found = true;
                return;
            }

            base.VisitAnonymousFunction(operation);
        }

        public override void VisitVariableDeclarator(IVariableDeclaratorOperation operation)
        {
            if (Found)
            {
                return;
            }

            if (ConstContractResolver.TryGetValueTypeDefaultConstDepths(operation.Symbol.Type, out _))
            {
                Found = true;
                return;
            }

            base.VisitVariableDeclarator(operation);
        }

        public override void VisitObjectCreation(IObjectCreationOperation operation)
        {
            if (Found)
            {
                return;
            }

            if (ConstContractResolver.TryGetValueTypeDefaultConstDepths(operation.Type, out _))
            {
                Found = true;
                return;
            }

            base.VisitObjectCreation(operation);
        }
    }

    private static void AnalyzeGraph(
        ControlFlowGraph graph,
        ISymbol owningSymbol,
        ISymbol returningSymbol,
        ConstAnalysisMode mode,
        Action<Diagnostic> reportDiagnostic,
        HashSet<IMethodSymbol> visitedLocalFunctions,
        CancellationToken cancellationToken,
        ConstAliasState? initialState = null)
    {
        var inputs = ComputeInputStates(graph, owningSymbol, returningSymbol, mode, initialState, cancellationToken);
        var mergedGraphState = new ConstAliasState();
        var anonymousFunctions = new List<IFlowAnonymousFunctionOperation>();
        var anonymousFunctionBindings = new Dictionary<
            IFlowAnonymousFunctionOperation,
            List<(IParameterSymbol Parameter, ImmutableArray<ConstMutationTarget> Targets)>>();

        foreach (var block in graph.Blocks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (inputs[block.Ordinal] is not { } input)
            {
                continue;
            }

            var output = ProcessBlock(
                block,
                input,
                owningSymbol,
                returningSymbol,
                mode,
                reportDiagnostic,
                anonymousFunctions,
                anonymousFunctionBindings);
            mergedGraphState = ConstAliasState.Merge(mergedGraphState, output);
        }

        foreach (var localFunction in graph.LocalFunctions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!visitedLocalFunctions.Add(localFunction))
            {
                continue;
            }

            var localGraph = graph.GetLocalFunctionControlFlowGraph(localFunction, cancellationToken);
            AnalyzeGraph(
                localGraph,
                owningSymbol,
                localFunction,
                mode,
                reportDiagnostic,
                visitedLocalFunctions,
                cancellationToken,
                mergedGraphState);
        }

        foreach (var anonymousFunction in anonymousFunctions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var anonymousGraph = graph.GetAnonymousFunctionControlFlowGraph(anonymousFunction, cancellationToken);
            var anonInitialState = mergedGraphState.Clone();
            if (anonymousFunctionBindings.TryGetValue(anonymousFunction, out var bindings))
            {
                foreach (var (parameter, targets) in bindings)
                {
                    anonInitialState.MergeAliases(parameter, targets);
                }
            }

            AnalyzeGraph(
                anonymousGraph,
                owningSymbol,
                anonymousFunction.Symbol,
                mode,
                reportDiagnostic,
                visitedLocalFunctions,
                cancellationToken,
                anonInitialState);
        }
    }

    private static ConstAliasState?[] ComputeInputStates(
        ControlFlowGraph graph,
        ISymbol owningSymbol,
        ISymbol returningSymbol,
        ConstAnalysisMode mode,
        ConstAliasState? initialState,
        CancellationToken cancellationToken)
    {
        // A work queue computes the least fixed point; loop back-edges can add aliases to blocks already visited.
        var inputs = new ConstAliasState?[graph.Blocks.Length];
        var successors = BuildSuccessors(graph);
        inputs[0] = initialState?.Clone() ?? new();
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

            var output = ProcessBlock(block, input, owningSymbol, returningSymbol, mode, null, null);
            foreach (var successor in successors[block.Ordinal])
            {
                Propagate(graph.Blocks[successor], output, inputs, pending);
            }
        }

        return inputs;
    }

    private static ConstAliasState ProcessBlock(
        BasicBlock block,
        ConstAliasState input,
        ISymbol owningSymbol,
        ISymbol returningSymbol,
        ConstAnalysisMode mode,
        Action<Diagnostic>? reportDiagnostic,
        List<IFlowAnonymousFunctionOperation>? anonymousFunctions,
        Dictionary<
            IFlowAnonymousFunctionOperation,
            List<(IParameterSymbol Parameter, ImmutableArray<ConstMutationTarget> Targets)>>? anonymousFunctionBindings = null)
    {
        var walker = new ConstOperationWalker(
            owningSymbol,
            mode,
            input.Clone(),
            reportDiagnostic,
            anonymousFunctions,
            returningSymbol,
            anonymousFunctionBindings);
        foreach (var operation in block.Operations)
        {
            walker.Visit(operation);
        }

        walker.Visit(block.BranchValue);
        if (block.FallThroughSuccessor?.Semantics == ControlFlowBranchSemantics.Return
            && block.BranchValue is { } returnValue)
        {
            walker.AnalyzeReturnValue(returnValue);
        }

        return walker.State;
    }

    private static void Propagate(
        BasicBlock destination,
        ConstAliasState output,
        ConstAliasState?[] inputs,
        Queue<BasicBlock> pending)
    {
        var existing = inputs[destination.Ordinal];
        var merged = existing is null ? output.Clone() : ConstAliasState.Merge(existing, output);
        if (existing?.HasSameState(merged) == true)
        {
            return;
        }

        inputs[destination.Ordinal] = merged;
        pending.Enqueue(destination);
    }

    private static HashSet<int>[] BuildSuccessors(ControlFlowGraph graph)
    {
        var successors = Enumerable.Range(0, graph.Blocks.Length).Select(_ => new HashSet<int>()).ToArray();
        foreach (var block in graph.Blocks)
        {
            AddBranch(block.FallThroughSuccessor, successors);
            AddBranch(block.ConditionalSuccessor, successors);
        }

        AddExceptionalBranches(graph.Root, successors);

        return successors;
    }

    private static void AddExceptionalBranches(ControlFlowRegion region, HashSet<int>[] successors)
    {
        // Roslyn's ordinary successor edges do not enumerate every operation that can jump into a handler.
        // Connecting every try block to each handler is conservative for a may-alias analysis.
        if (region.Kind is ControlFlowRegionKind.TryAndCatch or ControlFlowRegionKind.TryAndFinally
            && region.NestedRegions.FirstOrDefault(candidate => candidate.Kind == ControlFlowRegionKind.Try) is { } tryRegion)
        {
            foreach (var handler in region.NestedRegions.Where(candidate => candidate.Kind != ControlFlowRegionKind.Try))
            {
                for (var source = tryRegion.FirstBlockOrdinal; source <= tryRegion.LastBlockOrdinal; source++)
                {
                    successors[source].Add(handler.FirstBlockOrdinal);
                }
            }
        }

        foreach (var nestedRegion in region.NestedRegions)
        {
            AddExceptionalBranches(nestedRegion, successors);
        }
    }

    private static void AddBranch(ControlFlowBranch? branch, HashSet<int>[] successors)
    {
        if (branch?.Destination is not { } destination)
        {
            return;
        }

        var sourceOrdinal = branch.Source.Ordinal;
        foreach (var region in branch.FinallyRegions)
        {
            successors[sourceOrdinal].Add(region.FirstBlockOrdinal);
            sourceOrdinal = region.LastBlockOrdinal;
        }

        successors[sourceOrdinal].Add(destination.Ordinal);
    }

    private static IOperation GetRoot(IOperation operation)
    {
        while (operation.Parent is { } parent)
        {
            operation = parent;
        }

        return operation;
    }

    private static ControlFlowGraph? CreateGraph(IOperation operation, CancellationToken cancellationToken)
    {
        return operation switch
        {
            IBlockOperation block => ControlFlowGraph.Create(block, cancellationToken),
            IMethodBodyOperation methodBody => ControlFlowGraph.Create(methodBody, cancellationToken),
            IConstructorBodyOperation constructorBody => ControlFlowGraph.Create(constructorBody, cancellationToken),
            IFieldInitializerOperation fieldInitializer => ControlFlowGraph.Create(fieldInitializer, cancellationToken),
            IPropertyInitializerOperation propertyInitializer => ControlFlowGraph.Create(propertyInitializer, cancellationToken),
            _ => null,
        };
    }
}