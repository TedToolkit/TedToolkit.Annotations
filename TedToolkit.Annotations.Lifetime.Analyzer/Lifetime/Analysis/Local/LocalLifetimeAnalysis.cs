// -----------------------------------------------------------------------
// <copyright file="LocalLifetimeAnalysis.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using TedToolkit.Annotations.Analyzer.Lifetime.Contracts;
using TedToolkit.Annotations.Analyzer.Lifetime.Model;

namespace TedToolkit.Annotations.Analyzer.Lifetime.Analysis.Local;

/// <summary>
/// Runs local affine ownership and NLL borrow lifetime analysis over a Roslyn control-flow graph.
/// </summary>
internal static class LocalLifetimeAnalysis
{
    /// <summary>
    /// Gets or performs Analyze.
    /// </summary>
    /// <param name="operationBlock">The operationBlock.</param>
    /// <param name="owningMethod">The owningMethod.</param>
    /// <param name="contract">The contract.</param>
    /// <param name="mode">The mode.</param>
    /// <param name="reportDiagnostic">The reportDiagnostic.</param>
    /// <param name="cancellationToken">The cancellationToken.</param>
    internal static void Analyze(
        IOperation operationBlock,
        IMethodSymbol? owningMethod,
        DisposableContract contract,
        LifetimeAnalysisMode mode,
        Action<Diagnostic> reportDiagnostic,
        CancellationToken cancellationToken)
    {
        var root = LifetimeControlFlow.GetRoot(operationBlock);
        if (root is IAttributeOperation)
        {
            return;
        }

        var graph = LifetimeControlFlow.TryCreateGraph(root, cancellationToken);
        if (graph is null)
        {
            var fallback = new LocalLifetimeWalker(
                contract,
                mode,
                reportDiagnostic,
                owningMethod: owningMethod,
                cancellationToken: cancellationToken);
            fallback.Visit(operationBlock);
            fallback.ReportEndOfScope();
            return;
        }

        var localFunctionReleases = LocalFunctionReleaseAnalysis.Analyze(graph, contract, cancellationToken);
        var guaranteedReleaseSymbols = CollectGuaranteedReleaseSymbols(graph, contract);
        var usingLocals = CollectUsingLocals(root);

        AnalyzeGraph(
            graph,
            contract,
            mode,
            reportDiagnostic,
            usingLocals,
            localFunctionReleases,
            owningMethod,
            guaranteedReleaseSymbols,
            cancellationToken);

        AnalyzeNestedGraphs(
            graph,
            contract,
            mode,
            reportDiagnostic,
            usingLocals,
            localFunctionReleases,
            cancellationToken);
    }

    private static void AnalyzeNestedGraphs(
        ControlFlowGraph parentGraph,
        DisposableContract contract,
        LifetimeAnalysisMode mode,
        Action<Diagnostic> reportDiagnostic,
        HashSet<ISymbol> usingLocals,
        IReadOnlyDictionary<IMethodSymbol, HashSet<ILocalSymbol>> localFunctionReleases,
        CancellationToken cancellationToken)
    {
        void AnalyzeChild(ControlFlowGraph childGraph, IMethodSymbol childSymbol)
        {
            AnalyzeGraph(
                childGraph,
                contract,
                mode,
                reportDiagnostic,
                usingLocals,
                localFunctionReleases,
                childSymbol,
                new(SymbolEqualityComparer.Default),
                cancellationToken);
            AnalyzeNestedGraphs(
                childGraph,
                contract,
                mode,
                reportDiagnostic,
                usingLocals,
                localFunctionReleases,
                cancellationToken);
        }

        foreach (var localFunction in parentGraph.LocalFunctions)
        {
            AnalyzeChild(parentGraph.GetLocalFunctionControlFlowGraph(localFunction, cancellationToken), localFunction);
        }

        var anonCollector = new FlowAnonymousFunctionCollector();
        foreach (var block in parentGraph.Blocks)
        {
            foreach (var operation in block.Operations)
            {
                anonCollector.Visit(operation);
            }

            anonCollector.Visit(block.BranchValue);
        }

        foreach (var flowAnon in anonCollector.Functions)
        {
            AnalyzeChild(parentGraph.GetAnonymousFunctionControlFlowGraph(flowAnon, cancellationToken), flowAnon.Symbol);
        }
    }

    /// <summary>
    /// Gets or performs GetRoot.
    /// </summary>
    /// <param name="operation">The operation.</param>
    /// <returns>The result.</returns>
    internal static IOperation GetRoot(IOperation operation)
    {
        return LifetimeControlFlow.GetRoot(operation);
    }

    /// <summary>
    /// Gets or performs FilterRedundantLeaks.
    /// </summary>
    /// <param name="diagnostics">The diagnostics.</param>
    /// <returns>The result.</returns>
    internal static IEnumerable<Diagnostic> FilterRedundantLeaks(IEnumerable<Diagnostic> diagnostics)
    {
        var list = diagnostics.ToList();
        var definiteDoubleReleaseLocations = new HashSet<Location>(
            list.Where(d => d.Id == LifetimeDiagnostics.DOUBLE_RELEASE_ID)
                .SelectMany(d => d.AdditionalLocations));

        return list.Where(d =>
            d.Id != LifetimeDiagnostics.UNRELEASED_RESOURCE_ID
            || !definiteDoubleReleaseLocations.Contains(d.Location));
    }

    private static void AnalyzeGraph(
        ControlFlowGraph graph,
        DisposableContract contract,
        LifetimeAnalysisMode mode,
        Action<Diagnostic> reportDiagnostic,
        HashSet<ISymbol> usingLocals,
        IReadOnlyDictionary<IMethodSymbol, HashSet<ILocalSymbol>> localFunctionReleases,
        IMethodSymbol? owningMethod,
        HashSet<ISymbol> guaranteedReleaseSymbols,
        CancellationToken cancellationToken)
    {
        var successors = LifetimeControlFlow.BuildSuccessors(graph);
        var liveness = NllBorrowLiveness.Analyze(graph, successors, cancellationToken);

        var inputs = LifetimeControlFlow.RunWorklist(
            graph,
            successors,
            CreateInitialState(usingLocals, owningMethod, guaranteedReleaseSymbols, contract),
            state => state.Clone(),
            LifetimeObjectStore.Merge,
            (a, b) => a.HasSameState(b),
            (block, input) => ProcessBlock(
                block,
                input,
                contract,
                mode,
                _ => { },
                liveness,
                localFunctionReleases,
                owningMethod,
                graph,
                cancellationToken),
            cancellationToken,
            (block, successor, output) => ApplyTryEdge(block, successor, output, contract));

        var reportedLeaks = new HashSet<Location>();
        void ReportUnique(Diagnostic diagnostic)
        {
            if (diagnostic.Id == LifetimeDiagnostics.UNRELEASED_RESOURCE_ID
                && !reportedLeaks.Add(diagnostic.Location))
            {
                return;
            }

            reportDiagnostic(diagnostic);
        }

        foreach (var block in graph.Blocks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var input = inputs[block.Ordinal];
            if (input is null)
            {
                continue;
            }

            if (block.Kind == BasicBlockKind.Exit)
            {
                var exitWalker = new LocalLifetimeWalker(
                    contract,
                    mode,
                    ReportUnique,
                    input.Clone(),
                    liveness,
                    localFunctionReleases,
                    owningMethod,
                    graph,
                    cancellationToken);
                exitWalker.ReportEndOfScope();
                continue;
            }

            var output = ProcessBlock(
                block,
                input,
                contract,
                mode,
                ReportUnique,
                liveness,
                localFunctionReleases,
                owningMethod,
                graph,
                cancellationToken);

            if (block.FallThroughSuccessor?.Semantics == ControlFlowBranchSemantics.Throw
                && !IsInsideTryWithCatch(block, graph))
            {
                var throwState = output.Clone();
                foreach (var finallyRegion in GetEnclosingFinallyRegions(block, graph))
                {
                    throwState = ExecuteFinallyRegion(
                        graph,
                        successors,
                        finallyRegion,
                        throwState,
                        contract,
                        mode,
                        liveness,
                        localFunctionReleases,
                        owningMethod,
                        cancellationToken);
                }

                var throwWalker = new LocalLifetimeWalker(
                    contract,
                    mode,
                    ReportUnique,
                    throwState,
                    liveness,
                    localFunctionReleases,
                    owningMethod,
                    graph,
                    cancellationToken);
                throwWalker.ReportEndOfScope();
            }
        }
    }

    private static IEnumerable<ControlFlowRegion> GetEnclosingFinallyRegions(BasicBlock block, ControlFlowGraph graph)
    {
        for (var region = block.EnclosingRegion;
            region is not null && !ReferenceEquals(region, graph.Root) && region.Kind != ControlFlowRegionKind.Root;
            region = region.EnclosingRegion)
        {
            if (region.Kind == ControlFlowRegionKind.Try
                && region.EnclosingRegion is { Kind: ControlFlowRegionKind.TryAndFinally, } tryFinally)
            {
                foreach (var nested in tryFinally.NestedRegions)
                {
                    if (nested.Kind == ControlFlowRegionKind.Finally)
                    {
                        yield return nested;
                    }
                }
            }
        }
    }

    private static bool IsInsideTryWithCatch(BasicBlock block, ControlFlowGraph graph)
    {
        for (var region = block.EnclosingRegion;
            region is not null && !ReferenceEquals(region, graph.Root) && region.Kind != ControlFlowRegionKind.Root;
            region = region.EnclosingRegion)
        {
            if (region.Kind == ControlFlowRegionKind.Try
                && region.EnclosingRegion?.Kind == ControlFlowRegionKind.TryAndCatch)
            {
                return true;
            }
        }

        return false;
    }

    private static LifetimeObjectStore ExecuteFinallyRegion(
        ControlFlowGraph graph,
        HashSet<int>[] successors,
        ControlFlowRegion region,
        LifetimeObjectStore entryState,
        DisposableContract contract,
        LifetimeAnalysisMode mode,
        NllBorrowLiveness liveness,
        IReadOnlyDictionary<IMethodSymbol, HashSet<ILocalSymbol>> localFunctionReleases,
        IMethodSymbol? owningMethod,
        CancellationToken cancellationToken)
    {
        if (region.FirstBlockOrdinal < 0
            || region.LastBlockOrdinal < region.FirstBlockOrdinal
            || region.LastBlockOrdinal >= graph.Blocks.Length)
        {
            return entryState;
        }

        var regionInputs = new Dictionary<int, LifetimeObjectStore>() { [region.FirstBlockOrdinal] = entryState, };
        var pending = new Queue<int>();
        pending.Enqueue(region.FirstBlockOrdinal);
        LifetimeObjectStore? exitMerged = null;

        while (pending.Count > 0)
        {
            var ordinal = pending.Dequeue();
            if (ordinal < 0 || ordinal >= graph.Blocks.Length)
            {
                continue;
            }

            var block = graph.Blocks[ordinal];
            var output = ProcessBlock(
                block,
                regionInputs[ordinal],
                contract,
                mode,
                _ => { },
                liveness,
                localFunctionReleases,
                owningMethod,
                graph,
                cancellationToken);

            if (block.FallThroughSuccessor?.Semantics == ControlFlowBranchSemantics.StructuredExceptionHandling)
            {
                var exitState = ApplyTryEdge(block, block.FallThroughSuccessor.Destination?.Ordinal ?? -1, output, contract);
                exitMerged = exitMerged is null ? exitState.Clone() : LifetimeObjectStore.Merge(exitMerged, exitState);
            }

            if (block.ConditionalSuccessor?.Semantics == ControlFlowBranchSemantics.StructuredExceptionHandling)
            {
                var exitState = ApplyTryEdge(block, block.ConditionalSuccessor.Destination?.Ordinal ?? -1, output, contract);
                exitMerged = exitMerged is null ? exitState.Clone() : LifetimeObjectStore.Merge(exitMerged, exitState);
            }

            foreach (var succ in successors[ordinal])
            {
                if (succ < region.FirstBlockOrdinal || succ > region.LastBlockOrdinal)
                {
                    continue;
                }

                var edgeOutput = ApplyTryEdge(block, succ, output, contract);
                if (!regionInputs.TryGetValue(succ, out var existing))
                {
                    regionInputs[succ] = edgeOutput.Clone();
                    pending.Enqueue(succ);
                }
                else
                {
                    var merged = LifetimeObjectStore.Merge(existing, edgeOutput);
                    if (!existing.HasSameState(merged))
                    {
                        regionInputs[succ] = merged;
                        pending.Enqueue(succ);
                    }
                }
            }
        }

        if (exitMerged is not null)
        {
            return exitMerged;
        }

        if (!regionInputs.TryGetValue(region.LastBlockOrdinal, out var lastInput))
        {
            return entryState;
        }

        return ProcessBlock(
            graph.Blocks[region.LastBlockOrdinal],
            lastInput,
            contract,
            mode,
            _ => { },
            liveness,
            localFunctionReleases,
            owningMethod,
            graph,
            cancellationToken);
    }

    private static LifetimeObjectStore ProcessBlock(
        BasicBlock block,
        LifetimeObjectStore input,
        DisposableContract contract,
        LifetimeAnalysisMode mode,
        Action<Diagnostic> reportDiagnostic,
        NllBorrowLiveness liveness,
        IReadOnlyDictionary<IMethodSymbol, HashSet<ILocalSymbol>> localFunctionReleases,
        IMethodSymbol? owningMethod,
        ControlFlowGraph graph,
        CancellationToken cancellationToken)
    {
        var walker = new LocalLifetimeWalker(
            contract,
            mode,
            reportDiagnostic,
            input.Clone(),
            liveness,
            localFunctionReleases,
            owningMethod,
            graph,
            cancellationToken);

        foreach (var operation in block.Operations)
        {
            walker.Visit(operation);
        }

        if (block.BranchValue is not null)
        {
            if (block.FallThroughSuccessor?.Semantics == ControlFlowBranchSemantics.Return)
            {
                walker.HandleReturnValue(block.BranchValue, block.BranchValue.Syntax.GetLocation());
            }
            else
            {
                walker.Visit(block.BranchValue);
            }
        }

        return walker.State;
    }

    private static LifetimeObjectStore ApplyTryEdge(
        BasicBlock block,
        int successor,
        LifetimeObjectStore output,
        DisposableContract contract)
    {
        return LifetimeControlFlow.TryGetBranchTaken(block, successor, out var branchTaken)
            ? LocalLifetimeWalker.ApplyTryEdge(block.BranchValue!, branchTaken, output, contract)
            : output;
    }

    private static LifetimeObjectStore CreateInitialState(
        HashSet<ISymbol> usingLocals,
        IMethodSymbol? owningMethod,
        HashSet<ISymbol> guaranteedReleaseSymbols,
        DisposableContract contract)
    {
        var store = new LifetimeObjectStore(usingLocals, guaranteedReleaseSymbols);
        if (owningMethod is null)
        {
            return store;
        }

        var isPrimaryConstructor = owningMethod.MethodKind == MethodKind.Constructor
            && owningMethod.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is TypeDeclarationSyntax);

        foreach (var parameter in owningMethod.Parameters)
        {
            if (parameter.RefKind == RefKind.Out)
            {
                continue;
            }

            // [Release] parameters are terminal drop sinks; do not track them as leak obligations inside the method.
            if (LifetimeContractSemantics.IsReleaseParameter(parameter))
            {
                continue;
            }

            // [Owned] delegate parameters express escaping callbacks (checked at call sites), not disposable obligations inside the callee.
            if (parameter.Type.TypeKind != TypeKind.Delegate && LifetimeContractSemantics.IsTransferredInput(parameter))
            {
                if (isPrimaryConstructor)
                {
                    continue;
                }

                var location = parameter.Locations.FirstOrDefault() ?? Location.None;
                var obj = store.Create(
                    parameter,
                    location,
                    isUsing: usingLocals.Contains(parameter),
                    isBorrowed: false,
                    isStaticBorrow: false,
                    isFromAnnotatedOrBuiltIn: true,
                    requiresRelease: parameter.RefKind != RefKind.Ref);
                store.Set(parameter, obj);
                continue;
            }

            if (LifetimeDefaults.IsResourceType(parameter.Type, contract)
                || LifetimeContractSemantics.HasBorrowAttribute(parameter)
                || LifetimeDefaults.TryGetTypeBorrowSpec(parameter.Type, out _))
            {
                var location = parameter.Locations.FirstOrDefault() ?? Location.None;
                var isStatic = (LifetimeContractSemantics.TryGetBorrowSpec(parameter, out var spec) && spec.IsStatic)
                    || (LifetimeDefaults.TryGetTypeBorrowSpec(parameter.Type, out var typeSpec) && typeSpec.IsStatic);
                var isFromAnnotated = LifetimeContractSemantics.HasBorrowAttribute(parameter)
                    || LifetimeDefaults.HasInstanceReleaseMethod(parameter.Type)
                    || LifetimeDefaults.TryGetTypeBorrowSpec(parameter.Type, out _);
                var obj = store.Create(
                    parameter,
                    location,
                    isUsing: usingLocals.Contains(parameter),
                    isBorrowed: !isStatic,
                    isStaticBorrow: isStatic,
                    isFromAnnotatedOrBuiltIn: isFromAnnotated);
                store.Set(parameter, obj);
            }
        }

        return store;
    }

    private static HashSet<ISymbol> CollectUsingLocals(IOperation root)
    {
        var collector = new UsingLocalCollector();
        collector.Visit(root);
        return collector.Locals;
    }

    private static HashSet<ISymbol> CollectGuaranteedReleaseSymbols(ControlFlowGraph graph, DisposableContract contract)
    {
        var result = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var block in graph.Blocks)
        {
            foreach (var op in block.Operations)
            {
                if (op is ILoopOperation { LoopKind: LoopKind.For or LoopKind.While, } loop
                    && IsGuaranteedToExecuteOnce(loop))
                {
                    var collector = new GuaranteedReleaseCollector(contract);
                    collector.Visit(loop.Body);
                    result.UnionWith(collector.Released);
                }
            }
        }

        return result;
    }

    private static bool IsGuaranteedToExecuteOnce(ILoopOperation loop)
    {
        if (loop is IWhileLoopOperation { ConditionIsTop: false, })
        {
            return true;
        }

        if (loop is IWhileLoopOperation { Condition.ConstantValue: { HasValue: true, Value: true, }, }
            || loop is IForLoopOperation { Condition.ConstantValue: { HasValue: true, Value: true, }, })
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Gets or performs UsingLocalCollector.
    /// </summary>
    private sealed class UsingLocalCollector : OperationWalker
    {
        /// <summary>
        /// Gets or performs Locals.
        /// </summary>
        internal HashSet<ISymbol> Locals { get; } = new(SymbolEqualityComparer.Default);

        /// <summary>
        /// Gets or performs VisitUsing.
        /// </summary>
        /// <param name="operation">The operation.</param>
        public override void VisitUsing(IUsingOperation operation)
        {
            CollectLocals(operation.Resources);
            base.VisitUsing(operation);
        }

        /// <summary>
        /// Gets or performs VisitUsingDeclaration.
        /// </summary>
        /// <param name="operation">The operation.</param>
        public override void VisitUsingDeclaration(IUsingDeclarationOperation operation)
        {
            foreach (var declarator in operation.DeclarationGroup.Declarations.SelectMany(d => d.Declarators))
            {
                Locals.Add(declarator.Symbol);
            }

            base.VisitUsingDeclaration(operation);
        }

        private void CollectLocals(IOperation? operation)
        {
            switch (operation)
            {
                case IVariableDeclarationGroupOperation group:
                    foreach (var decl in group.Declarations.SelectMany(d => d.Declarators))
                    {
                        Locals.Add(decl.Symbol);
                    }

                    break;

                case IVariableDeclarationOperation declaration:
                    foreach (var decl in declaration.Declarators)
                    {
                        Locals.Add(decl.Symbol);
                    }

                    break;

                case IVariableDeclaratorOperation declarator:
                    Locals.Add(declarator.Symbol);
                    break;
            }
        }
    }

    /// <summary>
    /// Gets or performs GuaranteedReleaseCollector.
    /// </summary>
    /// <param name="contract">The contract.</param>
    private sealed class GuaranteedReleaseCollector(DisposableContract contract) : OperationWalker
    {
        /// <summary>
        /// Gets or performs Released.
        /// </summary>
        internal HashSet<ISymbol> Released { get; } = new(SymbolEqualityComparer.Default);

        /// <summary>
        /// Gets or performs VisitInvocation.
        /// </summary>
        /// <param name="operation">The operation.</param>
        public override void VisitInvocation(IInvocationOperation operation)
        {
            base.VisitInvocation(operation);
            if ((!contract.IsSynchronousRelease(operation.TargetMethod)
                    && !contract.IsAsynchronousRelease(operation.TargetMethod)
                    && !LifetimeContractSemantics.IsReleaseMethod(operation.TargetMethod))
                || !(LifetimeOperationHelpers.GetReferencedSymbol(operation.Instance) is { } sym))
            {
                return;
            }

            Released.Add(sym);
        }
    }

    private sealed class FlowAnonymousFunctionCollector : OperationWalker
    {
        private readonly HashSet<IMethodSymbol> _seen = new(SymbolEqualityComparer.Default);

        internal List<IFlowAnonymousFunctionOperation> Functions { get; } = [];

        public override void VisitFlowAnonymousFunction(IFlowAnonymousFunctionOperation operation)
        {
            if (_seen.Add(operation.Symbol))
            {
                Functions.Add(operation);
            }

            base.VisitFlowAnonymousFunction(operation);
        }
    }
}