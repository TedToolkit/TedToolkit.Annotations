// -----------------------------------------------------------------------
// <copyright file="ConstMutationAnalyzer.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

using TedToolkit.Annotations.Analyzer.Const;
using TedToolkit.Annotations.Analyzer.Const.Contracts;
using TedToolkit.Annotations.Analyzer.Const.Flow;

namespace TedToolkit.Annotations.Analyzer;

/// <summary>
/// Reports invalid const contracts, incompatible calls, and writes that violate protected object-graph depths.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ConstMutationAnalyzer : DiagnosticAnalyzer
{
    /// <summary>
    /// The diagnostic identifier for writes that violate a const contract.
    /// </summary>
    public const string DIAGNOSTIC_ID = "TAC300";

    /// <summary>
    /// The diagnostic identifier for a const attribute applied to an out parameter.
    /// </summary>
    public const string OUT_PARAMETER_DIAGNOSTIC_ID = "TAC301";

    /// <summary>
    /// The diagnostic identifier for an invalid use of AsConst.Local.
    /// </summary>
    public const string INVALID_LOCAL_DIAGNOSTIC_ID = "TAC302";

    /// <summary>
    /// The diagnostic identifier for a source method call that lacks a compatible const contract.
    /// </summary>
    public const string SOURCE_CALL_DIAGNOSTIC_ID = "TAC304";

    /// <summary>
    /// The diagnostic identifier for an external method call that lacks a compatible const contract.
    /// </summary>
    public const string EXTERNAL_CALL_DIAGNOSTIC_ID = "TAC305";

    /// <summary>
    /// The diagnostic identifier for an assignment, return, or mutable view that discards a const contract.
    /// </summary>
    public const string ESCAPE_DIAGNOSTIC_ID = "TAC306";

    /// <summary>
    /// The diagnostic identifier for a const contract that weakens an inherited contract or conflicts with another contract.
    /// </summary>
    public const string CONFLICTING_CONTRACT_DIAGNOSTIC_ID = "TAC307";

    /// <summary>
    /// The diagnostic identifier for applying <c>ConstDepth.DEPTH0</c> alone to a by-value parameter.
    /// </summary>
    public const string BY_VALUE_DEPTH_ZERO_DIAGNOSTIC_ID = "TAC308";

    /// <summary>
    /// Describes a write that violates a const contract.
    /// </summary>
    internal static readonly DiagnosticDescriptor MutationNotAllowed = ConstDiagnostics.MutationNotAllowed;

    /// <summary>
    /// Describes an invalid const contract on an out parameter.
    /// </summary>
    internal static readonly DiagnosticDescriptor OutParameterNotAllowed = ConstDiagnostics.OutParameterNotAllowed;

    /// <summary>
    /// Describes an invalid use of <c>AsConst.Local</c>.
    /// </summary>
    internal static readonly DiagnosticDescriptor InvalidLocal = ConstDiagnostics.InvalidLocal;

    /// <summary>
    /// Describes an incompatible call to a source method.
    /// </summary>
    internal static readonly DiagnosticDescriptor SourceCallRequiresConst = ConstDiagnostics.SourceCallRequiresConst;

    /// <summary>
    /// Describes an unverifiable call to an external method.
    /// </summary>
    internal static readonly DiagnosticDescriptor ExternalCallRequiresConst = ConstDiagnostics.ExternalCallRequiresConst;

    /// <summary>
    /// Describes an assignment, return, or mutable view that discards a const contract.
    /// </summary>
    internal static readonly DiagnosticDescriptor ConstEscapeNotAllowed = ConstDiagnostics.ConstEscapeNotAllowed;

    /// <summary>
    /// Describes a conflicting or weakened const contract.
    /// </summary>
    internal static readonly DiagnosticDescriptor ConflictingConstContract = ConstDiagnostics.ConflictingConstContract;

    /// <summary>
    /// Describes <c>ConstDepth.DEPTH0</c> applied alone to a by-value parameter.
    /// </summary>
    internal static readonly DiagnosticDescriptor DepthZeroOnByValueParameter = ConstDiagnostics.DepthZeroOnByValueParameter;

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
    {
        get
        {
            return ImmutableArray.Create(
                MutationNotAllowed,
                OutParameterNotAllowed,
                InvalidLocal,
                SourceCallRequiresConst,
                ExternalCallRequiresConst,
                ConstEscapeNotAllowed,
                ConflictingConstContract,
                DepthZeroOnByValueParameter);
        }
    }

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);

        context.RegisterCompilationStartAction(RegisterConstAnalysis);
    }

    private static void RegisterConstAnalysis(CompilationStartAnalysisContext context)
    {
        if (context.Compilation.GetTypeByMetadataName("TedToolkit.Annotations.Const.ConstAttribute") is null
            && context.Compilation.GetTypeByMetadataName("TedToolkit.Annotations.Const.AsConst") is null
            && context.Compilation.GetTypeByMetadataName("TedToolkit.Annotations.Const.MutableAttribute") is null)
        {
            return;
        }

        RegisterSymbolAnalysis(context, SymbolKind.Parameter, ConstContractResolver.AnalyzeParameter);
        RegisterSymbolAnalysis(context, SymbolKind.Method, ConstContractResolver.AnalyzeMethod);
        RegisterSymbolAnalysis(context, SymbolKind.Property, ConstContractResolver.AnalyzeProperty);
        RegisterSymbolAnalysis(context, SymbolKind.Field, ConstContractResolver.AnalyzeField);

        context.RegisterOperationBlockAction(blockContext =>
        {
            var tree = blockContext.OperationBlocks.FirstOrDefault()?.Syntax.SyntaxTree;
            var mode = ConstAnalysisOptions.GetMode(blockContext.Options.AnalyzerConfigOptionsProvider, tree);
            if (mode == ConstAnalysisMode.Disabled)
            {
                return;
            }

            ConstDataFlowAnalysis.Analyze(in blockContext, mode);
        });
    }

    private delegate void SymbolAnalyzerAction(in SymbolAnalysisContext context);

    private static void RegisterSymbolAnalysis(
        CompilationStartAnalysisContext context,
        SymbolKind symbolKind,
        SymbolAnalyzerAction action)
    {
        context.RegisterSymbolAction(
            symbolContext =>
            {
                var tree = symbolContext.Symbol.Locations.FirstOrDefault()?.SourceTree;
                if (ConstAnalysisOptions.GetMode(symbolContext.Options.AnalyzerConfigOptionsProvider, tree)
                    == ConstAnalysisMode.Disabled)
                {
                    return;
                }

                action(in symbolContext);
            },
            symbolKind);
    }
}