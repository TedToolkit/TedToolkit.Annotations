// -----------------------------------------------------------------------
// <copyright file="CallbackEscapeChecker.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using TedToolkit.Annotations.Analyzer.Lifetime.Contracts;
using TedToolkit.Annotations.Analyzer.Lifetime.Diagnostics;
using TedToolkit.Annotations.Analyzer.Lifetime.Model;

namespace TedToolkit.Annotations.Analyzer.Lifetime.Analysis.Local;

/// <summary>
/// Checks escaping callbacks (lambdas and method groups) for short-lived resource captures (<c>TAL010</c>).
/// </summary>
internal static class CallbackEscapeChecker
{
    /// <summary>
    /// Inspects an argument or handler passed to an escaping delegate boundary.
    /// </summary>
    /// <param name="argumentValue">The delegate expression.</param>
    /// <param name="state">The current lifetime object store.</param>
    /// <param name="graph">The enclosing control-flow graph, if any.</param>
    /// <param name="mode">The active lifetime analysis mode.</param>
    /// <param name="isAnnotatedBoundary">Whether the call boundary is explicitly annotated or built-in.</param>
    /// <param name="diagnostics">The diagnostic reporter.</param>
    internal static void Check(
        IOperation argumentValue,
        LifetimeObjectStore state,
        ControlFlowGraph? graph,
        LifetimeAnalysisMode mode,
        bool isAnnotatedBoundary,
        LifetimeDiagnosticReporter diagnostics)
    {
        var resolved = state.Resolve(argumentValue);
        if (resolved is IDelegateCreationOperation delegateCreation)
        {
            resolved = state.Resolve(delegateCreation.Target);
        }

        if (resolved is IMethodReferenceOperation methodRef)
        {
            if (methodRef.Method.MethodKind == MethodKind.LocalFunction && graph is not null)
            {
                CheckLocalFunctionCapture(methodRef.Method, state, graph, mode, isAnnotatedBoundary, diagnostics);
                return;
            }

            var instanceSymbol = LifetimeContractSemantics.GetReferencedSymbol(state.Resolve(methodRef.Instance));
            if (instanceSymbol is not null)
            {
                ReportIfShortLived(
                    instanceSymbol,
                    methodRef.Syntax.GetLocation(),
                    state,
                    mode,
                    isAnnotatedBoundary,
                    diagnostics);
            }

            return;
        }

        var captured = CollectCaptured(resolved, graph);
        if (captured is null)
        {
            return;
        }

        foreach (var (symbol, location) in captured)
        {
            ReportIfShortLived(symbol, location, state, mode, isAnnotatedBoundary, diagnostics);
        }
    }

    private static List<(ISymbol Symbol, Location Location)>? CollectCaptured(
        IOperation? resolved,
        ControlFlowGraph? graph)
    {
        if (resolved is IAnonymousFunctionOperation anonymous)
        {
            var collector = new CaptureChecker(anonymous.Symbol);
            collector.Visit(anonymous.Body);
            return collector.Captured;
        }

        if (resolved is IFlowAnonymousFunctionOperation flowAnonymous && graph is not null)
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

            return collector.Captured;
        }

        return null;
    }

    private static void CheckLocalFunctionCapture(
        IMethodSymbol localFunction,
        LifetimeObjectStore state,
        ControlFlowGraph graph,
        LifetimeAnalysisMode mode,
        bool isAnnotatedBoundary,
        LifetimeDiagnosticReporter diagnostics)
    {
        for (var current = graph; current is not null; current = current.Parent)
        {
            if (!current.LocalFunctions.Contains(localFunction, SymbolEqualityComparer.Default))
            {
                continue;
            }

            var localGraph = current.GetLocalFunctionControlFlowGraph(localFunction);
            var collector = new CaptureChecker(localFunction);
            foreach (var block in localGraph.Blocks)
            {
                foreach (var op in block.Operations)
                {
                    collector.Visit(op);
                }

                collector.Visit(block.BranchValue);
            }

            var reported = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            foreach (var (symbol, location) in collector.Captured)
            {
                if (reported.Add(symbol))
                {
                    ReportIfShortLived(symbol, location, state, mode, isAnnotatedBoundary, diagnostics);
                }
            }

            return;
        }
    }

    private static void ReportIfShortLived(
        ISymbol symbol,
        Location location,
        LifetimeObjectStore state,
        LifetimeAnalysisMode mode,
        bool isAnnotatedBoundary,
        LifetimeDiagnosticReporter diagnostics)
    {
        if (!state.TryGet(symbol, out var resource))
        {
            return;
        }

        if (mode == LifetimeAnalysisMode.AnnotatedOnly && !resource.IsFromAnnotatedOrBuiltIn && !isAnnotatedBoundary)
        {
            return;
        }

        if (resource.IsStaticBorrow)
        {
            return;
        }

        var isShortLived = !resource.IsBorrowed || resource.BorrowHosts.Any(h => h.HostIsLocal);
        if (!isShortLived || resource.HasReleasedState || resource.HasMovedState)
        {
            return;
        }

        diagnostics.ReportEscapingCallbackCapture(location, symbol.Name, resource.CreationLocation);
    }

    private sealed class CaptureChecker(IMethodSymbol lambdaSymbol) : OperationWalker
    {
        internal List<(ISymbol Symbol, Location Location)> Captured { get; } = [];

        public override void VisitLocalReference(ILocalReferenceOperation operation)
        {
            if (SymbolEqualityComparer.Default.Equals(operation.Local.ContainingSymbol, lambdaSymbol))
            {
                return;
            }

            Captured.Add((operation.Local, operation.Syntax.GetLocation()));
        }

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