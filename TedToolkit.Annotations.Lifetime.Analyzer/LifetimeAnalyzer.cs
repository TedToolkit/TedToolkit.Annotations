// -----------------------------------------------------------------------
// <copyright file="LifetimeAnalyzer.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using System.Collections.Concurrent;
using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

using TedToolkit.Annotations.Analyzer.Lifetime.Analysis.Local;
using TedToolkit.Annotations.Analyzer.Lifetime.Analysis.Members;
using TedToolkit.Annotations.Analyzer.Lifetime.Contracts;

namespace TedToolkit.Annotations.Analyzer;

/// <summary>
/// Analyzes affine ownership, non-lexical borrowing, and release lifetime contracts.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class LifetimeAnalyzer : DiagnosticAnalyzer
{
    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
    {
        get
        {
            return ImmutableArray.Create(
                LifetimeDiagnostics.DoubleRelease,
                LifetimeDiagnostics.UseAfterRelease,
                LifetimeDiagnostics.UseAfterMove,
                LifetimeDiagnostics.UnreleasedResource,
                LifetimeDiagnostics.ReleasedResourceReturned,
                LifetimeDiagnostics.OwnedResourceOverwritten,
                LifetimeDiagnostics.UnobservedAsyncDispose,
                LifetimeDiagnostics.BorrowedResourceConsumed,
                LifetimeDiagnostics.BorrowLifetimeViolation,
                LifetimeDiagnostics.EscapingCallbackCapture,
                LifetimeDiagnostics.MoveUsingResource,
                LifetimeDiagnostics.OwnedMemberRequiresReleaseContract,
                LifetimeDiagnostics.OwnedMemberNotReleased,
                LifetimeDiagnostics.InvalidLifetimeContract,
                LifetimeDiagnostics.ConflictingLifetimeContract);
        }
    }

    /// <inheritdoc />
    /// <param name="context">The context.</param>
    public override void Initialize(AnalysisContext context)
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(RegisterLifetimeAnalysis);
    }

    private static void RegisterLifetimeAnalysis(CompilationStartAnalysisContext context)
    {
        var contract = DisposableContract.Create(context.Compilation);
        if (!contract.IsAvailable)
        {
            return;
        }

        var optionsProvider = context.Options.AnalyzerConfigOptionsProvider;
        var analyzedRoots = new ConcurrentDictionary<(SyntaxTree Tree, int Start, int Length), byte>();
        var localDiagnostics = new ConcurrentBag<Diagnostic>();

        context.RegisterOperationBlockAction(blockContext =>
        {
            foreach (var operationBlock in blockContext.OperationBlocks)
            {
                var root = LocalLifetimeAnalysis.GetRoot(operationBlock);
                var mode = LifetimeAnalysisOptions.GetMode(optionsProvider, root.Syntax.SyntaxTree);
                if (mode == LifetimeAnalysisMode.Disabled)
                {
                    continue;
                }

                var rootKey = (root.Syntax.SyntaxTree, root.Syntax.SpanStart, root.Syntax.Span.Length);
                if (!analyzedRoots.TryAdd(rootKey, 0))
                {
                    continue;
                }

                LocalLifetimeAnalysis.Analyze(
                    root,
                    blockContext.OwningSymbol as IMethodSymbol,
                    contract,
                    mode,
                    localDiagnostics.Add,
                    blockContext.CancellationToken);
            }
        });

        context.RegisterCompilationEndAction(compilationEndContext =>
        {
            foreach (var diagnostic in LocalLifetimeAnalysis.FilterRedundantLeaks(localDiagnostics))
            {
                compilationEndContext.ReportDiagnostic(diagnostic);
            }
        });

        LifetimeContractValidator.Register(context, contract);
        OwnedMemberLifetimeAnalysis.Register(context, contract);
    }
}