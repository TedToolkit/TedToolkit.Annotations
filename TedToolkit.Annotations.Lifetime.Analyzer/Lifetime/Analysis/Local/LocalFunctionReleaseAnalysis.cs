// -----------------------------------------------------------------------
// <copyright file="LocalFunctionReleaseAnalysis.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using TedToolkit.Annotations.Analyzer.Lifetime.Analysis.Members;
using TedToolkit.Annotations.Analyzer.Lifetime.Contracts;

namespace TedToolkit.Annotations.Analyzer.Lifetime.Analysis.Local;

/// <summary>
/// Summarizes captured local resources definitely released by local functions.
/// </summary>
internal static class LocalFunctionReleaseAnalysis
{
    /// <summary>
    /// Gets or performs Analyze.
    /// </summary>
    /// <param name="graph">The graph.</param>
    /// <param name="contract">The contract.</param>
    /// <param name="cancellationToken">The cancellationToken.</param>
    /// <returns>The result.</returns>
    internal static IReadOnlyDictionary<IMethodSymbol, HashSet<ILocalSymbol>> Analyze(
        ControlFlowGraph graph,
        DisposableContract contract,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<IMethodSymbol, HashSet<ILocalSymbol>>(SymbolEqualityComparer.Default);
        foreach (var localFunction in graph.LocalFunctions)
        {
            var localGraph = graph.GetLocalFunctionControlFlowGraph(localFunction, cancellationToken);
            var successors = LifetimeControlFlow.BuildSuccessors(localGraph);
            var inputs = LifetimeControlFlow.RunWorklist(
                localGraph,
                successors,
                new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default),
                set => new HashSet<ILocalSymbol>(set, SymbolEqualityComparer.Default),
                (a, b) =>
                {
                    var intersection = new HashSet<ILocalSymbol>(a, SymbolEqualityComparer.Default);
                    intersection.IntersectWith(b);
                    return intersection;
                },
                (a, b) => a.SetEquals(b),
                (block, input) =>
                {
                    var output = new HashSet<ILocalSymbol>(input, SymbolEqualityComparer.Default);
                    var collector = new ReleaseCollector(contract, output);
                    foreach (var op in block.Operations)
                    {
                        collector.Visit(op);
                    }

                    collector.Visit(block.BranchValue);
                    return output;
                },
                cancellationToken);

            var exitSet = inputs[localGraph.Blocks.Length - 1];
            if (exitSet is { Count: > 0, })
            {
                result[localFunction] = exitSet;
            }
        }

        return result;
    }

    /// <summary>
    /// Gets or performs ReleaseCollector.
    /// </summary>
    /// <param name="contract">The contract.</param>
    /// <param name="released">The released.</param>
    private sealed class ReleaseCollector(DisposableContract contract, HashSet<ILocalSymbol> released) : OperationWalker
    {
        /// <summary>
        /// Gets or performs VisitInvocation.
        /// </summary>
        /// <param name="operation">The operation.</param>
        public override void VisitInvocation(IInvocationOperation operation)
        {
            base.VisitInvocation(operation);
            if (OwnedMemberLifetimeAnalysis.IsReleaseInvocation(operation.TargetMethod, contract)
                && LifetimeOperationHelpers.GetReferencedLocal(operation.Instance) is { } instanceLocal)
            {
                released.Add(instanceLocal);
            }

            foreach (var arg in operation.Arguments)
            {
                if (arg.Parameter is not null
                    && (LifetimeContractSemantics.IsTransferredInput(arg.Parameter)
                        || LifetimeContractSemantics.IsReleaseParameter(arg.Parameter))
                    && LifetimeOperationHelpers.GetReferencedLocal(arg.Value) is { } argLocal)
                {
                    released.Add(argLocal);
                }
            }
        }

        /// <summary>
        /// Gets or performs VisitPropertyReference.
        /// </summary>
        /// <param name="operation">The operation.</param>
        public override void VisitPropertyReference(IPropertyReferenceOperation operation)
        {
            base.VisitPropertyReference(operation);
            if (!OwnedMemberLifetimeAnalysis.IsReleaseProperty(operation.Property)
                || LifetimeOperationHelpers.GetReferencedLocal(operation.Instance) is not { } instanceLocal)
            {
                return;
            }

            released.Add(instanceLocal);
        }
    }
}