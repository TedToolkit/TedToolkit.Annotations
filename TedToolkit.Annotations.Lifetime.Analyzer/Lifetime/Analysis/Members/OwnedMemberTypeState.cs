// -----------------------------------------------------------------------
// <copyright file="OwnedMemberTypeState.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using System.Collections.Concurrent;
using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FlowAnalysis;

using TedToolkit.Annotations.Analyzer.Lifetime.Contracts;

namespace TedToolkit.Annotations.Analyzer.Lifetime.Analysis.Members;

/// <summary>
/// Tracks owned members, release summaries, overwrites, and double-releases for a single type declaration.
/// </summary>
internal sealed class OwnedMemberTypeState
{
    private readonly DisposableContract _contract;

    private readonly LifetimeAnalysisMode _mode;

    private readonly HashSet<IMethodSymbol> _releaseMethods = new(SymbolEqualityComparer.Default);

    private readonly HashSet<IFieldSymbol> _borrowedFields = new(SymbolEqualityComparer.Default);

    private readonly HashSet<IFieldSymbol> _candidateFields = new(SymbolEqualityComparer.Default);

    private readonly HashSet<IFieldSymbol> _explicitlyOwnedFields = new(SymbolEqualityComparer.Default);

    private readonly HashSet<IFieldSymbol> _inferredOwnedFields = new(SymbolEqualityComparer.Default);

    private readonly HashSet<IPropertySymbol> _ownedProperties = new(SymbolEqualityComparer.Default);

    private readonly HashSet<IPropertySymbol> _candidateAutoProperties = new(SymbolEqualityComparer.Default);

    private readonly HashSet<IPropertySymbol> _inferredOwnedProperties = new(SymbolEqualityComparer.Default);

    private readonly HashSet<IParameterSymbol> _primaryOwnedParameters = new(SymbolEqualityComparer.Default);

    private readonly HashSet<IParameterSymbol> _transferredPrimaryOwnedParameters = new(SymbolEqualityComparer.Default);

    private readonly Dictionary<IPropertySymbol, IParameterSymbol> _recordParameterProperties = new(SymbolEqualityComparer.Default);

    private readonly HashSet<ISymbol> _candidateMembers = new(SymbolEqualityComparer.Default);

    private readonly Dictionary<IMethodSymbol, ReleasedMemberSet> _releaseSummaries = new(SymbolEqualityComparer.Default);

    private readonly List<(IMethodSymbol Method, ISymbol Member, Location Location)> _overwrites = [];

    private readonly List<(ISymbol Member, Location Location)> _doubleReleases = [];

    private readonly object _gate = new();

    private readonly INamedTypeSymbol _type;

    /// <summary>
    /// Initializes a new instance of the <see cref="OwnedMemberTypeState"/> class.
    /// </summary>
    /// <param name="type">The analyzed type symbol.</param>
    /// <param name="contract">The compilation's disposal contract.</param>
    /// <param name="mode">The active lifetime analysis mode.</param>
    internal OwnedMemberTypeState(INamedTypeSymbol type, DisposableContract contract, LifetimeAnalysisMode mode)
    {
        _type = type;
        _contract = contract;
        _mode = mode;

        if (contract.GetSynchronousReleaseMethod(type) is { } disposeMethod)
        {
            _releaseMethods.Add(disposeMethod);
        }

        if (contract.GetAsynchronousReleaseMethod(type) is { } disposeAsyncMethod)
        {
            _releaseMethods.Add(disposeAsyncMethod);
        }

        foreach (var method in type.GetMembers().OfType<IMethodSymbol>())
        {
            if (LifetimeContractSemantics.IsReleaseMethod(method)
                || contract.IsStandardDisposalHook(method, type))
            {
                _releaseMethods.Add(method);
            }
        }

        foreach (var field in type.GetMembers().OfType<IFieldSymbol>())
        {
            if (field.IsStatic || field.IsImplicitlyDeclared)
            {
                continue;
            }

            var isExplicitlyOwned = LifetimeContractSemantics.IsOwnedField(field);
            var isExplicitlyBorrowed = LifetimeContractSemantics.IsBorrowedField(field);
            if (!isExplicitlyOwned && !LifetimeDefaults.IsResourceType(field.Type, contract))
            {
                continue;
            }

            _candidateFields.Add(field);
            _candidateMembers.Add(field);
            if (isExplicitlyOwned)
            {
                _explicitlyOwnedFields.Add(field);
            }
            else if (isExplicitlyBorrowed)
            {
                _borrowedFields.Add(field);
            }
        }

        foreach (var property in type.GetMembers().OfType<IPropertySymbol>())
        {
            if (property.IsStatic)
            {
                continue;
            }

            var isAuto = LifetimeDefaults.IsAutoProperty(property);
            if (LifetimeContractSemantics.IsOwnedProperty(property)
                && (property.SetMethod is not null || isAuto))
            {
                _ownedProperties.Add(property);
                _candidateMembers.Add(property);
            }
            else if (isAuto
                && !LifetimeContractSemantics.HasBorrowAttribute(property)
                && LifetimeDefaults.IsResourceType(property.Type, contract))
            {
                _candidateAutoProperties.Add(property);
                _candidateMembers.Add(property);
            }
        }

        var primaryCtor = type.InstanceConstructors.FirstOrDefault(ctor =>
            ctor.DeclaringSyntaxReferences.Any(reference => reference.GetSyntax() is TypeDeclarationSyntax));
        foreach (var param in primaryCtor?.Parameters ?? ImmutableArray<IParameterSymbol>.Empty)
        {
            if (param.Type.TypeKind != TypeKind.Delegate
                && LifetimeContractSemantics.IsTransferredInput(param))
            {
                _primaryOwnedParameters.Add(param);
                _candidateMembers.Add(param);
                if (type.IsRecord
                    && type.GetMembers(param.Name).OfType<IPropertySymbol>().FirstOrDefault(p => !p.IsStatic) is { } recordProp)
                {
                    _recordParameterProperties[recordProp] = param;
                }
            }
        }
    }

    /// <summary>
    /// Analyzes one operation block (initializer, constructor, or method) within the tracked type.
    /// </summary>
    /// <param name="context">The operation block analysis context.</param>
    internal void Analyze(in OperationBlockAnalysisContext context)
    {
        if (context.OwningSymbol is not IMethodSymbol method)
        {
            CollectInferredOwnedMembers(context.OperationBlocks);
            return;
        }

        var summary = AnalyzeReleaseSummary(method, context.OperationBlocks, context.CancellationToken);
        lock (_gate)
        {
            _releaseSummaries[method] = summary;
            _doubleReleases.AddRange(summary.DoubleReleases);
        }

        if (method.MethodKind == MethodKind.Constructor
            && SymbolEqualityComparer.Default.Equals(method.ContainingType.OriginalDefinition, _type))
        {
            CollectInferredOwnedMembers(context.OperationBlocks);
            return;
        }

        if (_releaseMethods.Contains(method))
        {
            return;
        }

        if (!method.IsStatic
            && SymbolEqualityComparer.Default.Equals(method.ContainingType.OriginalDefinition, _type))
        {
            CollectInferredOwnedMembers(context.OperationBlocks);
        }

        if (summary.Overwrites.Count == 0)
        {
            return;
        }

        lock (_gate)
        {
            foreach (var entry in summary.Overwrites)
            {
                _overwrites.Add((method, entry.Member, entry.Location));
            }
        }
    }

    /// <summary>
    /// Reports missing release contracts (<c>TAL012</c>), unreleased members (<c>TAL013</c>), overwrites (<c>TAL006</c>),
    /// and double releases (<c>TAL001</c>) at compilation end.
    /// </summary>
    /// <param name="reportDiagnostic">The diagnostic sink.</param>
    /// <param name="hierarchyCalls">Calls from base release methods to virtual/abstract template hooks.</param>
    internal void Report(
        Action<Diagnostic> reportDiagnostic,
        ConcurrentDictionary<IMethodSymbol, ConcurrentBag<IMethodSymbol>> hierarchyCalls)
    {
        lock (_gate)
        {
            var ownedFields = new HashSet<IFieldSymbol>(_explicitlyOwnedFields, SymbolEqualityComparer.Default);
            foreach (var inferredField in _inferredOwnedFields)
            {
                if (ShouldIncludeInferredMember(inferredField.Type))
                {
                    ownedFields.Add(inferredField);
                }
            }

            ownedFields.ExceptWith(_borrowedFields);

            var ownedProperties = new HashSet<IPropertySymbol>(_ownedProperties, SymbolEqualityComparer.Default);
            foreach (var inferredProperty in _inferredOwnedProperties)
            {
                if (ShouldIncludeInferredMember(inferredProperty.Type))
                {
                    ownedProperties.Add(inferredProperty);
                }
            }

            var ownedMembers = new HashSet<ISymbol>(ownedFields, SymbolEqualityComparer.Default);
            ownedMembers.UnionWith(ownedProperties);
            ownedMembers.UnionWith(_primaryOwnedParameters.Where(p => !_transferredPrimaryOwnedParameters.Contains(p)));
            if (ownedMembers.Count == 0)
            {
                return;
            }

            var effectiveReleaseMethods = ResolveEffectiveReleaseMethods(hierarchyCalls);
            var releasedMembers = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            var visitedMethods = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
            foreach (var releaseMethod in effectiveReleaseMethods)
            {
                CollectReleaseEffects(releaseMethod, visitedMethods, releasedMembers);
            }

            foreach (var member in ownedMembers)
            {
                var memberType = member switch
                {
                    IFieldSymbol field => field.Type,
                    IPropertySymbol property => property.Type,
                    _ => ((IParameterSymbol)member).Type,
                };
                var memberLocation = member.Locations.FirstOrDefault() ?? Location.None;
                if (!HasRequiredReleaseContract(memberType))
                {
                    reportDiagnostic(Diagnostic.Create(
                        LifetimeDiagnostics.OwnedMemberRequiresReleaseContract,
                        memberLocation,
                        _type.Name,
                        member.Name));
                }
                else if (!releasedMembers.Contains(member))
                {
                    reportDiagnostic(Diagnostic.Create(
                        LifetimeDiagnostics.OwnedMemberNotReleased,
                        memberLocation,
                        member.Name));
                }
            }

            foreach (var (method, member, location) in _overwrites)
            {
                if (effectiveReleaseMethods.Contains(method) || !ownedMembers.Contains(member))
                {
                    continue;
                }

                reportDiagnostic(Diagnostic.Create(
                    LifetimeDiagnostics.OwnedResourceOverwritten,
                    location,
                    member.Name));
            }

            foreach (var (member, location) in _doubleReleases.Where(item => ownedMembers.Contains(item.Member)))
            {
                reportDiagnostic(Diagnostic.Create(
                    LifetimeDiagnostics.DoubleRelease,
                    location,
                    member.Name));
            }
        }
    }

    private static bool IsOverrideOf(IMethodSymbol method, IMethodSymbol targetDefinition)
    {
        for (var current = method.OverriddenMethod; current is not null; current = current.OverriddenMethod)
        {
            if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, targetDefinition))
            {
                return true;
            }
        }

        return false;
    }

    private bool ShouldIncludeInferredMember(ITypeSymbol memberType)
    {
        return _mode != LifetimeAnalysisMode.AnnotatedOnly
            || LifetimeDefaults.HasInstanceReleaseMethod(memberType);
    }

    private void CollectInferredOwnedMembers(in ImmutableArray<IOperation> operationBlocks)
    {
        var collector = new OwnedMemberAssignmentCollector(
            _type,
            _candidateFields,
            _candidateAutoProperties,
            _primaryOwnedParameters,
            _contract);
        foreach (var operationBlock in operationBlocks)
        {
            collector.Visit(operationBlock);
        }

        lock (_gate)
        {
            _inferredOwnedFields.UnionWith(collector.OwnedFields);
            _inferredOwnedProperties.UnionWith(collector.OwnedProperties);
            _transferredPrimaryOwnedParameters.UnionWith(collector.TransferredParameters);
        }
    }

    private bool HasRequiredReleaseContract(ITypeSymbol memberType)
    {
        if (!_contract.IsDisposable(memberType))
        {
            return _releaseMethods.Count > 0;
        }

        var memberIsSync = _contract.IsSynchronouslyDisposable(memberType);
        var memberIsAsync = _contract.IsAsynchronouslyDisposable(memberType);
        var ownerIsSync = _contract.IsSynchronouslyDisposable(_type);
        var ownerIsAsync = _contract.IsAsynchronouslyDisposable(_type);
        var hasCustomRelease = _releaseMethods.Any(LifetimeContractSemantics.IsReleaseMethod);

        if (memberIsSync && memberIsAsync)
        {
            return ownerIsSync || ownerIsAsync || hasCustomRelease;
        }

        return (!memberIsSync || ownerIsSync || hasCustomRelease)
            && (!memberIsAsync || ownerIsAsync || hasCustomRelease);
    }

    private HashSet<IMethodSymbol> ResolveEffectiveReleaseMethods(
        ConcurrentDictionary<IMethodSymbol, ConcurrentBag<IMethodSymbol>> hierarchyCalls)
    {
        var overrides = _type.GetMembers().OfType<IMethodSymbol>().Where(method => method.IsOverride).ToList();
        if (overrides.Count == 0)
        {
            return _releaseMethods;
        }

        var effective = new HashSet<IMethodSymbol>(_releaseMethods, SymbolEqualityComparer.Default);
        var visitedDefs = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        var pending = new Queue<IMethodSymbol>();
        foreach (var method in _releaseMethods)
        {
            if (visitedDefs.Add(method.OriginalDefinition))
            {
                pending.Enqueue(method.OriginalDefinition);
            }
        }

        while (pending.Count > 0)
        {
            var current = pending.Dequeue();
            if (!hierarchyCalls.TryGetValue(current, out var calledTargets))
            {
                continue;
            }

            foreach (var targetDef in calledTargets)
            {
                if (visitedDefs.Add(targetDef))
                {
                    pending.Enqueue(targetDef);
                }

                if (targetDef is { IsVirtual: false, IsAbstract: false, IsOverride: false, })
                {
                    continue;
                }

                foreach (var candidate in overrides)
                {
                    if (!IsOverrideOf(candidate, targetDef))
                    {
                        continue;
                    }

                    effective.Add(candidate);
                    if (visitedDefs.Add(candidate.OriginalDefinition))
                    {
                        pending.Enqueue(candidate.OriginalDefinition);
                    }
                }
            }
        }

        return effective;
    }

    private void CollectReleaseEffects(
        IMethodSymbol method,
        HashSet<IMethodSymbol> visitedMethods,
        HashSet<ISymbol> releasedMembers)
    {
        if (!visitedMethods.Add(method) || !_releaseSummaries.TryGetValue(method, out var summary))
        {
            return;
        }

        releasedMembers.UnionWith(summary.Released);
        foreach (var calledMethod in summary.CalledMethods)
        {
            CollectReleaseEffects(calledMethod, visitedMethods, releasedMembers);
        }
    }

    private ReleasedMemberSet AnalyzeReleaseSummary(
        IMethodSymbol method,
        in ImmutableArray<IOperation> operationBlocks,
        CancellationToken cancellationToken)
    {
        if (operationBlocks.FirstOrDefault() is not { } operationBlock)
        {
            return new();
        }

        var graph = LifetimeControlFlow.TryCreateGraph(LifetimeControlFlow.GetRoot(operationBlock), cancellationToken);
        if (graph is null)
        {
            return new();
        }

        var collectOverwrites = method.MethodKind != MethodKind.Constructor && !_releaseMethods.Contains(method);
        var isReleaseOrOverride = _releaseMethods.Contains(method) || method.IsOverride;
        var disposingParameter = DisposableContract.IsDisposeBoolMethod(method) ? method.Parameters[0] : null;
        var successors = LifetimeControlFlow.BuildSuccessors(
            graph,
            disposingParameter,
            isReleaseOrOverride ? IdempotentDisposeGuard.CreateBranchEvaluator(graph, _type) : null);
        var inputs = LifetimeControlFlow.RunWorklist(
            graph,
            successors,
            new ReleasedMemberSet(),
            state => state.Clone(),
            ReleasedMemberSet.Intersect,
            (a, b) => a.SetEquals(b),
            (block, input) => ProcessBlock(block, input, doubleReleases: null, overwrites: null),
            cancellationToken,
            ApplyNullGuardEdge);

        var doubleReleases = new List<(ISymbol Member, Location Location)>();
        var overwrites = new List<(ISymbol Member, Location Location)>();
        foreach (var block in graph.Blocks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (inputs[block.Ordinal] is not { } input)
            {
                continue;
            }

            _ = ProcessBlock(block, input, doubleReleases, collectOverwrites ? overwrites : null);
        }

        var result = inputs[graph.Blocks.Length - 1] ?? new();
        result.DoubleReleases.AddRange(doubleReleases);
        result.Overwrites.AddRange(overwrites);
        return result;
    }

    private ReleasedMemberSet ProcessBlock(
        BasicBlock block,
        ReleasedMemberSet input,
        List<(ISymbol Member, Location Location)>? doubleReleases,
        List<(ISymbol Member, Location Location)>? overwrites)
    {
        var output = input.Clone();
        var collector = new MemberBlockReleaseCollector(
            output,
            _candidateMembers,
            _recordParameterProperties,
            _type,
            _contract,
            doubleReleases,
            overwrites);
        foreach (var op in block.Operations)
        {
            collector.Visit(op);
        }

        collector.Visit(block.BranchValue);
        return output;
    }

    private ReleasedMemberSet ApplyNullGuardEdge(BasicBlock block, int successor, ReleasedMemberSet output)
    {
        if (!LifetimeControlFlow.TryGetBranchTaken(block, successor, out var branchTaken)
            || !LifetimeControlFlow.TryGetNullCheckOperand(block.BranchValue, out var nullOperand, out var trueMeansNull)
            || branchTaken != trueMeansNull
            || OwnedMemberLifetimeAnalysis.ResolveMember(
                nullOperand,
                output,
                _candidateMembers,
                _recordParameterProperties,
                _type) is not { } member)
        {
            return output;
        }

        var cloned = output.Clone();
        cloned.Released.Add(member);
        return cloned;
    }
}