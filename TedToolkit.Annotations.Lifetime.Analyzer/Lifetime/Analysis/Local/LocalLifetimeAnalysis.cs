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
        foreach (var localFunction in parentGraph.LocalFunctions)
        {
            var localFunctionGraph = parentGraph.GetLocalFunctionControlFlowGraph(localFunction, cancellationToken);
            AnalyzeGraph(
                localFunctionGraph,
                contract,
                mode,
                reportDiagnostic,
                usingLocals,
                localFunctionReleases,
                localFunction,
                new(SymbolEqualityComparer.Default),
                cancellationToken);
            AnalyzeNestedGraphs(
                localFunctionGraph,
                contract,
                mode,
                reportDiagnostic,
                usingLocals,
                localFunctionReleases,
                cancellationToken);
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
            var anonGraph = parentGraph.GetAnonymousFunctionControlFlowGraph(flowAnon, cancellationToken);
            AnalyzeGraph(
                anonGraph,
                contract,
                mode,
                reportDiagnostic,
                usingLocals,
                localFunctionReleases,
                flowAnon.Symbol,
                new(SymbolEqualityComparer.Default),
                cancellationToken);
            AnalyzeNestedGraphs(
                anonGraph,
                contract,
                mode,
                reportDiagnostic,
                usingLocals,
                localFunctionReleases,
                cancellationToken);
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
            ApplyTryEdge);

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
                    reportDiagnostic,
                    input.Clone(),
                    liveness,
                    localFunctionReleases,
                    owningMethod,
                    graph,
                    cancellationToken);
                exitWalker.ReportEndOfScope();
                continue;
            }

            ProcessBlock(
                block,
                input,
                contract,
                mode,
                reportDiagnostic,
                liveness,
                localFunctionReleases,
                owningMethod,
                graph,
                cancellationToken);
        }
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

    private static LifetimeObjectStore ApplyTryEdge(BasicBlock block, int successor, LifetimeObjectStore output)
    {
        if (block.BranchValue is null || block.ConditionalSuccessor is null)
        {
            return output;
        }

        if (block.ConditionalSuccessor.Destination?.Ordinal == successor)
        {
            return LocalLifetimeWalker.ApplyTryEdge(
                block.BranchValue,
                branchTaken: block.ConditionKind == ControlFlowConditionKind.WhenTrue,
                output);
        }

        if (block.FallThroughSuccessor?.Destination?.Ordinal == successor)
        {
            return LocalLifetimeWalker.ApplyTryEdge(
                block.BranchValue,
                branchTaken: block.ConditionKind == ControlFlowConditionKind.WhenFalse,
                output);
        }

        return output;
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
                    isFromAnnotatedOrBuiltIn: true);
                store.Set(parameter, obj);
                continue;
            }

            if (contract.IsDisposable(parameter.Type) || LifetimeContractSemantics.HasBorrowAttribute(parameter))
            {
                var location = parameter.Locations.FirstOrDefault() ?? Location.None;
                var isStatic = LifetimeContractSemantics.TryGetBorrowSpec(parameter, out var spec) && spec.IsStatic;
                var obj = store.Create(
                    parameter,
                    location,
                    isUsing: usingLocals.Contains(parameter),
                    isBorrowed: !isStatic,
                    isStaticBorrow: isStatic,
                    isFromAnnotatedOrBuiltIn: LifetimeContractSemantics.HasBorrowAttribute(parameter));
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

                case ILocalReferenceOperation localRef:
                    Locals.Add(localRef.Local);
                    break;

                case IParameterReferenceOperation paramRef:
                    Locals.Add(paramRef.Parameter);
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
                || !(LifetimeContractSemantics.GetReferencedSymbol(operation.Instance) is { } sym))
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