// -----------------------------------------------------------------------
// <copyright file="OwnedMemberLifetimeAnalysis.cs" company="TedToolkit">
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
using Microsoft.CodeAnalysis.Operations;

using TedToolkit.Annotations.Analyzer.Lifetime.Contracts;

namespace TedToolkit.Annotations.Analyzer.Lifetime.Analysis.Members;

/// <summary>
/// Verifies that owned fields and properties are released exactly once by their containing type.
/// </summary>
internal static class OwnedMemberLifetimeAnalysis
{
    /// <summary>
    /// Gets or performs Register.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="contract">The contract.</param>
    internal static void Register(
        CompilationStartAnalysisContext context,
        DisposableContract contract)
    {
        var optionsProvider = context.Options.AnalyzerConfigOptionsProvider;
        var states = new ConcurrentDictionary<INamedTypeSymbol, State>(SymbolEqualityComparer.Default);
        var hierarchyCalls = new ConcurrentDictionary<IMethodSymbol, ConcurrentBag<IMethodSymbol>>(
            SymbolEqualityComparer.Default);

        context.RegisterSymbolAction(
            symbolContext =>
            {
                if (symbolContext.Symbol is not INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct, } type)
                {
                    return;
                }

                var mode = LifetimeAnalysisOptions.GetMode(optionsProvider, type.Locations.FirstOrDefault()?.SourceTree);
                if (mode == LifetimeAnalysisMode.Disabled)
                {
                    return;
                }

                states.GetOrAdd(type.OriginalDefinition, original => new(original, contract, mode));
            },
            SymbolKind.NamedType);

        context.RegisterOperationBlockAction(blockContext =>
        {
            var containingType = blockContext.OwningSymbol?.ContainingType?.OriginalDefinition;
            if (containingType is not { TypeKind: TypeKind.Class or TypeKind.Struct, })
            {
                return;
            }

            var tree = blockContext.OperationBlocks.FirstOrDefault()?.Syntax.SyntaxTree
                ?? containingType.Locations.FirstOrDefault()?.SourceTree;
            var mode = LifetimeAnalysisOptions.GetMode(optionsProvider, tree);
            if (mode == LifetimeAnalysisMode.Disabled)
            {
                return;
            }

            var state = states.GetOrAdd(containingType, original => new(original, contract, mode));
            state.Analyze(blockContext);

            if (blockContext.OwningSymbol is not IMethodSymbol { IsStatic: false, MethodKind: MethodKind.Ordinary, } method)
            {
                return;
            }

            CollectHierarchyCalls(method, containingType, blockContext.OperationBlocks, hierarchyCalls);
        });

        context.RegisterCompilationEndAction(compilationEndContext =>
        {
            foreach (var state in states.Values)
            {
                state.Report(compilationEndContext.ReportDiagnostic, hierarchyCalls);
            }
        });
    }

    private static void CollectHierarchyCalls(
        IMethodSymbol method,
        INamedTypeSymbol containingType,
        in ImmutableArray<IOperation> operationBlocks,
        ConcurrentDictionary<IMethodSymbol, ConcurrentBag<IMethodSymbol>> hierarchyCalls)
    {
        var collector = new HierarchyCallCollector(containingType);
        foreach (var block in operationBlocks)
        {
            collector.Visit(block);
        }

        if (collector.CalledMethods.Count == 0)
        {
            return;
        }

        var targets = hierarchyCalls.GetOrAdd(method.OriginalDefinition, _ => []);
        foreach (var called in collector.CalledMethods)
        {
            targets.Add(called.OriginalDefinition);
        }
    }

    private static bool TryGetCurrentInstanceMember(
        IOperation? operation,
        INamedTypeSymbol ownerType,
        out ISymbol? member)
    {
        switch (operation)
        {
            case IFieldReferenceOperation fieldReference when
                LifetimeContractSemantics.IsCurrentInstanceReference(fieldReference.Instance, ownerType):
                member = fieldReference.Field;
                return true;

            case IPropertyReferenceOperation propertyReference when
                LifetimeContractSemantics.IsCurrentInstanceReference(propertyReference.Instance, ownerType):
                member = propertyReference.Property;
                return true;

            case IParameterReferenceOperation parameterReference when
                parameterReference.Parameter.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.Constructor, } ctor
                && SymbolEqualityComparer.Default.Equals(ctor.ContainingType.OriginalDefinition, ownerType):
                member = parameterReference.Parameter;
                return true;

            case IConditionalAccessInstanceOperation conditionalAccess:
                return TryGetCurrentInstanceMember(
                    LifetimeContractSemantics.GetConditionalAccessReceiver(conditionalAccess),
                    ownerType,
                    out member);

            case IInvocationOperation invocation when IsInterlockedExchange(invocation):
                return TryGetCurrentInstanceMember(invocation.Arguments[0].Value, ownerType, out member);

            case IConversionOperation conversion:
                return TryGetCurrentInstanceMember(conversion.Operand, ownerType, out member);

            default:
                member = null;
                return false;
        }
    }

    private static bool IsInterlockedExchange(IInvocationOperation invocation)
    {
        return invocation.TargetMethod.Name == "Exchange"
            && invocation.TargetMethod.ContainingType?.Name == "Interlocked"
            && invocation.TargetMethod.ContainingType.ContainingNamespace?.ToDisplayString() == "System.Threading"
            && invocation.Arguments.Length >= 1;
    }

    private static bool IsReleaseInvocation(IMethodSymbol method, DisposableContract contract)
    {
        return contract.IsSynchronousRelease(method)
            || contract.IsAsynchronousRelease(method)
            || LifetimeContractSemantics.IsReleaseMethod(method);
    }

    private static IEnumerable<IArgumentOperation> GetReleasedArguments(IInvocationOperation operation)
    {
        return operation.Arguments.Where(arg =>
            arg.Parameter is not null
            && (LifetimeContractSemantics.IsTransferredInput(arg.Parameter)
                || LifetimeContractSemantics.IsReleaseParameter(arg.Parameter)));
    }

    private static bool IsInTypeHierarchy(INamedTypeSymbol? derivedType, INamedTypeSymbol? baseType)
    {
        for (var current = derivedType?.OriginalDefinition; current is not null; current = current.BaseType?.OriginalDefinition)
        {
            if (SymbolEqualityComparer.Default.Equals(current, baseType?.OriginalDefinition))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Gets or performs State.
    /// </summary>
    private sealed class State
    {
        private readonly DisposableContract _contract;

        private readonly LifetimeAnalysisMode _mode;

        private readonly HashSet<IMethodSymbol> _releaseMethods = new(SymbolEqualityComparer.Default);

        private readonly HashSet<IFieldSymbol> _borrowedFields = new(SymbolEqualityComparer.Default);

        private readonly HashSet<IFieldSymbol> _candidateFields = new(SymbolEqualityComparer.Default);

        private readonly HashSet<IFieldSymbol> _explicitlyOwnedFields = new(SymbolEqualityComparer.Default);

        private readonly HashSet<IFieldSymbol> _inferredOwnedFields = new(SymbolEqualityComparer.Default);

        private readonly HashSet<IPropertySymbol> _ownedProperties = new(SymbolEqualityComparer.Default);

        private readonly HashSet<IParameterSymbol> _primaryOwnedParameters = new(SymbolEqualityComparer.Default);

        private readonly HashSet<IParameterSymbol> _transferredPrimaryOwnedParameters = new(SymbolEqualityComparer.Default);

        private readonly Dictionary<IPropertySymbol, IParameterSymbol> _recordParameterProperties = new(SymbolEqualityComparer.Default);

        private readonly HashSet<ISymbol> _candidateMembers = new(SymbolEqualityComparer.Default);

        private readonly Dictionary<IMethodSymbol, ReleasedMembers> _releaseSummaries = new(SymbolEqualityComparer.Default);

        private readonly List<(IMethodSymbol Method, ISymbol Member, Location Location)> _overwrites = [];

        private readonly List<(ISymbol Member, Location Location)> _doubleReleases = [];

        private readonly object _gate = new();

        private readonly INamedTypeSymbol _type;

        /// <summary>
        /// Initializes a new instance of the <see cref="State"/> class.
        /// </summary>
        /// <param name="type">The type.</param>
        /// <param name="contract">The contract.</param>
        /// <param name="mode">The mode.</param>
        internal State(INamedTypeSymbol type, DisposableContract contract, LifetimeAnalysisMode mode)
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
                if (field.IsStatic)
                {
                    continue;
                }

                var isExplicitlyOwned = LifetimeContractSemantics.IsOwnedField(field);
                var isExplicitlyBorrowed = LifetimeContractSemantics.IsBorrowedField(field);
                if (!isExplicitlyOwned && !contract.IsDisposable(field.Type))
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
                if (!property.IsStatic
                    && property.SetMethod is not null
                    && LifetimeContractSemantics.IsOwnedProperty(property))
                {
                    _ownedProperties.Add(property);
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
        /// Gets or performs Analyze.
        /// </summary>
        /// <param name="context">The context.</param>
        internal void Analyze(in OperationBlockAnalysisContext context)
        {
            if (context.OwningSymbol is not IMethodSymbol method)
            {
                CollectInferredOwnedFields(context.OperationBlocks);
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
                CollectInferredOwnedFields(context.OperationBlocks);
                return;
            }

            if (_releaseMethods.Contains(method) || summary.Overwrites.Count == 0)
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
        /// Gets or performs Report.
        /// </summary>
        /// <param name="reportDiagnostic">The reportDiagnostic.</param>
        /// <param name="hierarchyCalls">The hierarchyCalls.</param>
        internal void Report(
            Action<Diagnostic> reportDiagnostic,
            ConcurrentDictionary<IMethodSymbol, ConcurrentBag<IMethodSymbol>> hierarchyCalls)
        {
            lock (_gate)
            {
                var ownedFields = new HashSet<IFieldSymbol>(_explicitlyOwnedFields, SymbolEqualityComparer.Default);
                if (_mode != LifetimeAnalysisMode.AnnotatedOnly)
                {
                    ownedFields.UnionWith(_inferredOwnedFields);
                }

                ownedFields.ExceptWith(_borrowedFields);

                var ownedMembers = new HashSet<ISymbol>(ownedFields, SymbolEqualityComparer.Default);
                ownedMembers.UnionWith(_ownedProperties);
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
                    if (!HasRequiredReleaseContract(memberType))
                    {
                        reportDiagnostic(Diagnostic.Create(
                            LifetimeDiagnostics.OwnedMemberRequiresReleaseContract,
                            member.Locations[0],
                            _type.Name,
                            member.Name));
                    }
                    else if (!releasedMembers.Contains(member))
                    {
                        reportDiagnostic(Diagnostic.Create(
                            LifetimeDiagnostics.OwnedMemberNotReleased,
                            member.Locations[0],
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

        private void CollectInferredOwnedFields(in ImmutableArray<IOperation> operationBlocks)
        {
            var collector = new OwnedFieldAssignmentCollector(_candidateFields, _primaryOwnedParameters, _contract);
            foreach (var operationBlock in operationBlocks)
            {
                collector.Visit(operationBlock);
            }

            lock (_gate)
            {
                _inferredOwnedFields.UnionWith(collector.OwnedFields);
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

        private ReleasedMembers AnalyzeReleaseSummary(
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
            var idempotentBoolFields = isReleaseOrOverride ? CollectIdempotentBoolGuardFields(graph, _type) : [];
            var disposingParameter = DisposableContract.IsDisposeBoolMethod(method) ? method.Parameters[0] : null;
            var successors = LifetimeControlFlow.BuildSuccessors(
                graph,
                disposingParameter,
                isReleaseOrOverride
                    ? branchValue => TryEvaluateIdempotentGuard(branchValue, idempotentBoolFields, _type)
                    : null);
            var inputs = LifetimeControlFlow.RunWorklist(
                graph,
                successors,
                new ReleasedMembers(),
                state => state.Clone(),
                ReleasedMembers.Intersect,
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

        private ReleasedMembers ProcessBlock(
            BasicBlock block,
            ReleasedMembers input,
            List<(ISymbol Member, Location Location)>? doubleReleases,
            List<(ISymbol Member, Location Location)>? overwrites)
        {
            var output = input.Clone();
            var collector = new BlockReleaseCollector(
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

        private ReleasedMembers ApplyNullGuardEdge(BasicBlock block, int successor, ReleasedMembers output)
        {
            if (block.BranchValue is null || block.ConditionalSuccessor is null)
            {
                return output;
            }

            bool branchTaken;
            if (block.ConditionalSuccessor.Destination?.Ordinal == successor)
            {
                branchTaken = block.ConditionKind == ControlFlowConditionKind.WhenTrue;
            }
            else if (block.FallThroughSuccessor?.Destination?.Ordinal == successor)
            {
                branchTaken = block.ConditionKind == ControlFlowConditionKind.WhenFalse;
            }
            else
            {
                return output;
            }

            if (!LifetimeControlFlow.TryGetNullCheckOperand(block.BranchValue, out var nullOperand, out var trueMeansNull)
                || branchTaken != trueMeansNull
                || ResolveMember(nullOperand, output, _candidateMembers, _recordParameterProperties, _type) is not { } member)
            {
                return output;
            }

            var cloned = output.Clone();
            cloned.Released.Add(member);
            return cloned;
        }
    }

    private static ISymbol NormalizeRecordMember(
        ISymbol member,
        IReadOnlyDictionary<IPropertySymbol, IParameterSymbol> recordParameterProperties)
    {
        return member is IPropertySymbol prop && recordParameterProperties.TryGetValue(prop, out var primaryParam)
            ? primaryParam
            : member;
    }

    private static ISymbol? ResolveMember(
        IOperation? value,
        ReleasedMembers state,
        HashSet<ISymbol> candidateMembers,
        IReadOnlyDictionary<IPropertySymbol, IParameterSymbol> recordParameterProperties,
        INamedTypeSymbol ownerType)
    {
        while (value is IConversionOperation or IParenthesizedOperation)
        {
            value = value is IConversionOperation conversion
                ? conversion.Operand
                : ((IParenthesizedOperation)value).Operand;
        }

        if (value is IFlowCaptureReferenceOperation captureRef
            && state.FlowCaptures.TryGetValue(captureRef.Id, out var captured))
        {
            return captured;
        }

        if (TryGetCurrentInstanceMember(value, ownerType, out var member) && member is not null)
        {
            member = NormalizeRecordMember(member, recordParameterProperties);
            if (candidateMembers.Contains(member))
            {
                return member;
            }
        }

        if (LifetimeContractSemantics.GetReferencedLocal(value) is not { } local
            || !state.MemberAliases.TryGetValue(local, out var aliased))
        {
            return null;
        }

        return aliased;
    }

    private static HashSet<IFieldSymbol> CollectIdempotentBoolGuardFields(ControlFlowGraph graph, INamedTypeSymbol ownerType)
    {
        var setTrue = new HashSet<IFieldSymbol>(SymbolEqualityComparer.Default);
        var resetFalse = new HashSet<IFieldSymbol>(SymbolEqualityComparer.Default);
        var collector = new BoolGuardAssignmentCollector(ownerType, setTrue, resetFalse);
        foreach (var block in graph.Blocks)
        {
            foreach (var operation in block.Operations)
            {
                collector.Visit(operation);
            }

            collector.Visit(block.BranchValue);
        }

        setTrue.ExceptWith(resetFalse);
        return setTrue;
    }

    private static bool? TryEvaluateIdempotentGuard(
        IOperation? operation,
        HashSet<IFieldSymbol> guardBoolFields,
        INamedTypeSymbol ownerType)
    {
        while (operation is IConversionOperation or IParenthesizedOperation)
        {
            operation = operation is IConversionOperation conversion
                ? conversion.Operand
                : ((IParenthesizedOperation)operation).Operand;
        }

        switch (operation)
        {
            case IUnaryOperation { OperatorKind: UnaryOperatorKind.Not, } unary:
                return TryEvaluateIdempotentGuard(unary.Operand, guardBoolFields, ownerType) is { } inner ? !inner : null;

            case IFieldReferenceOperation fieldRef
                when LifetimeContractSemantics.IsCurrentInstanceReference(fieldRef.Instance, ownerType)
                && guardBoolFields.Contains(fieldRef.Field):
                return false;

            case IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals, } binary:
                var isEquals = binary.OperatorKind == BinaryOperatorKind.Equals;
                if (TryEvaluateBoolGuardBinary(binary.LeftOperand, binary.RightOperand, guardBoolFields, ownerType, isEquals, out var bRes)
                    || TryEvaluateBoolGuardBinary(binary.RightOperand, binary.LeftOperand, guardBoolFields, ownerType, isEquals, out bRes))
                {
                    return bRes;
                }

                if (TryEvaluateInterlockedBinary(binary.LeftOperand, binary.RightOperand, ownerType, isEquals, out var iRes)
                    || TryEvaluateInterlockedBinary(binary.RightOperand, binary.LeftOperand, ownerType, isEquals, out iRes))
                {
                    return iRes;
                }

                return null;

            default:
                return null;
        }
    }

    private static bool TryEvaluateBoolGuardBinary(
        IOperation expr,
        IOperation constant,
        HashSet<IFieldSymbol> guardBoolFields,
        INamedTypeSymbol ownerType,
        bool isEquals,
        out bool result)
    {
        if (constant.ConstantValue is { HasValue: true, Value: bool constantValue, }
            && TryEvaluateIdempotentGuard(expr, guardBoolFields, ownerType) is { } evaluated)
        {
            var equal = evaluated == constantValue;
            result = isEquals ? equal : !equal;
            return true;
        }

        result = false;
        return false;
    }

    private static bool TryEvaluateInterlockedBinary(
        IOperation expr,
        IOperation constant,
        INamedTypeSymbol ownerType,
        bool isEquals,
        out bool result)
    {
        if (TryGetIntConstant(constant, out var constantValue) && IsInterlockedDisposeGuardCall(expr, ownerType))
        {
            var equal = constantValue == 0;
            result = isEquals ? equal : !equal;
            return true;
        }

        result = false;
        return false;
    }

    private static bool IsInterlockedDisposeGuardCall(IOperation? operation, INamedTypeSymbol ownerType)
    {
        while (operation is IConversionOperation or IParenthesizedOperation)
        {
            operation = operation is IConversionOperation conversion
                ? conversion.Operand
                : ((IParenthesizedOperation)operation).Operand;
        }

        if (operation is not IInvocationOperation invocation
            || invocation.TargetMethod.ContainingType?.Name != "Interlocked"
            || invocation.TargetMethod.ContainingType.ContainingNamespace?.ToDisplayString() != "System.Threading")
        {
            return false;
        }

        if (invocation.Arguments.Length == 2
            && invocation.TargetMethod.Name == "Exchange"
            && IsInstanceGuardField(invocation.Arguments[0].Value, ownerType)
            && TryGetIntConstant(invocation.Arguments[1].Value, out var exchangeValue))
        {
            return exchangeValue != 0;
        }

        return invocation.Arguments.Length == 3
            && invocation.TargetMethod.Name == "CompareExchange"
            && IsInstanceGuardField(invocation.Arguments[0].Value, ownerType)
            && TryGetIntConstant(invocation.Arguments[1].Value, out var swapValue)
            && swapValue != 0
            && TryGetIntConstant(invocation.Arguments[2].Value, out var comparand)
            && comparand == 0;
    }

    private static bool IsInstanceGuardField(IOperation operation, INamedTypeSymbol ownerType)
    {
        while (operation is IConversionOperation or IParenthesizedOperation)
        {
            operation = operation is IConversionOperation conversion
                ? conversion.Operand
                : ((IParenthesizedOperation)operation).Operand;
        }

        return operation is IFieldReferenceOperation fieldRef
            && !fieldRef.Field.IsStatic
            && LifetimeContractSemantics.IsCurrentInstanceReference(fieldRef.Instance, ownerType);
    }

    private static bool TryGetIntConstant(IOperation operation, out long value)
    {
        if (operation.ConstantValue is { HasValue: true, Value: int or long, })
        {
            value = operation.ConstantValue.Value is int intValue ? intValue : (long)operation.ConstantValue.Value;
            return true;
        }

        value = 0;
        return false;
    }

    private sealed class BoolGuardAssignmentCollector(
        INamedTypeSymbol ownerType,
        HashSet<IFieldSymbol> setTrue,
        HashSet<IFieldSymbol> resetFalse) : OperationWalker
    {
        public override void VisitSimpleAssignment(ISimpleAssignmentOperation operation)
        {
            base.VisitSimpleAssignment(operation);
            if (operation.Target is not IFieldReferenceOperation fieldRef
                || fieldRef.Field.IsStatic
                || fieldRef.Field.Type.SpecialType != SpecialType.System_Boolean
                || !LifetimeContractSemantics.IsCurrentInstanceReference(fieldRef.Instance, ownerType)
                || operation.Value.ConstantValue is not { HasValue: true, Value: bool assigned, })
            {
                return;
            }

            if (assigned)
            {
                setTrue.Add(fieldRef.Field);
            }
            else
            {
                resetFalse.Add(fieldRef.Field);
            }
        }
    }

    /// <summary>
    /// Gets or performs ReleasedMembers.
    /// </summary>
    private sealed class ReleasedMembers
    {
        /// <summary>
        /// Gets or performs Released.
        /// </summary>
        internal HashSet<ISymbol> Released { get; } = new(SymbolEqualityComparer.Default);

        /// <summary>
        /// Gets or performs CalledMethods.
        /// </summary>
        internal HashSet<IMethodSymbol> CalledMethods { get; } = new(SymbolEqualityComparer.Default);

        /// <summary>
        /// Gets or performs MemberAliases.
        /// </summary>
        internal Dictionary<ILocalSymbol, ISymbol> MemberAliases { get; } = new(SymbolEqualityComparer.Default);

        /// <summary>
        /// Gets or performs FlowCaptures.
        /// </summary>
        internal Dictionary<CaptureId, ISymbol> FlowCaptures { get; } = [];

        /// <summary>
        /// Gets or performs DoubleReleases.
        /// </summary>
        internal List<(ISymbol Member, Location Location)> DoubleReleases { get; } = [];

        /// <summary>
        /// Gets or performs Overwrites.
        /// </summary>
        internal List<(ISymbol Member, Location Location)> Overwrites { get; } = [];

        /// <summary>
        /// Gets or performs Clone.
        /// </summary>
        /// <returns>The result.</returns>
        internal ReleasedMembers Clone()
        {
            var clone = new ReleasedMembers();
            clone.Released.UnionWith(Released);
            clone.CalledMethods.UnionWith(CalledMethods);
            foreach (var pair in MemberAliases)
            {
                clone.MemberAliases.Add(pair.Key, pair.Value);
            }

            foreach (var pair in FlowCaptures)
            {
                clone.FlowCaptures.Add(pair.Key, pair.Value);
            }

            return clone;
        }

        /// <summary>
        /// Gets or performs SetEquals.
        /// </summary>
        /// <param name="other">The other.</param>
        /// <returns>The result.</returns>
        internal bool SetEquals(ReleasedMembers other)
        {
            return Released.SetEquals(other.Released)
                && CalledMethods.SetEquals(other.CalledMethods)
                && MemberAliases.Count == other.MemberAliases.Count
                && MemberAliases.All(pair =>
                    other.MemberAliases.TryGetValue(pair.Key, out var member)
                    && SymbolEqualityComparer.Default.Equals(pair.Value, member))
                && FlowCaptures.Count == other.FlowCaptures.Count
                && FlowCaptures.All(pair =>
                    other.FlowCaptures.TryGetValue(pair.Key, out var member)
                    && SymbolEqualityComparer.Default.Equals(pair.Value, member));
        }

        /// <summary>
        /// Gets or performs Intersect.
        /// </summary>
        /// <param name="first">The first.</param>
        /// <param name="second">The second.</param>
        /// <returns>The result.</returns>
        internal static ReleasedMembers Intersect(ReleasedMembers first, ReleasedMembers second)
        {
            var result = first.Clone();
            result.Released.IntersectWith(second.Released);
            result.CalledMethods.IntersectWith(second.CalledMethods);
            foreach (var pair in result.MemberAliases.ToList())
            {
                if (!second.MemberAliases.TryGetValue(pair.Key, out var member)
                    || !SymbolEqualityComparer.Default.Equals(pair.Value, member))
                {
                    result.MemberAliases.Remove(pair.Key);
                }
            }

            foreach (var pair in result.FlowCaptures.ToList())
            {
                if (!second.FlowCaptures.TryGetValue(pair.Key, out var member)
                    || !SymbolEqualityComparer.Default.Equals(pair.Value, member))
                {
                    result.FlowCaptures.Remove(pair.Key);
                }
            }

            return result;
        }
    }

    /// <summary>
    /// Gets or performs BlockReleaseCollector.
    /// </summary>
    /// <param name="released">The released.</param>
    /// <param name="candidateMembers">The candidateMembers.</param>
    /// <param name="recordParameterProperties">The recordParameterProperties.</param>
    /// <param name="ownerType">The ownerType.</param>
    /// <param name="contract">The contract.</param>
    /// <param name="doubleReleases">The doubleReleases.</param>
    /// <param name="overwrites">The overwrites.</param>
    private sealed class BlockReleaseCollector(
        ReleasedMembers released,
        HashSet<ISymbol> candidateMembers,
        IReadOnlyDictionary<IPropertySymbol, IParameterSymbol> recordParameterProperties,
        INamedTypeSymbol ownerType,
        DisposableContract contract,
        List<(ISymbol Member, Location Location)>? doubleReleases,
        List<(ISymbol Member, Location Location)>? overwrites) : OperationWalker
    {
        /// <inheritdoc />
        public override void VisitFlowCapture(IFlowCaptureOperation operation)
        {
            base.VisitFlowCapture(operation);
            if (OwnedMemberLifetimeAnalysis.ResolveMember(
                operation.Value,
                released,
                candidateMembers,
                recordParameterProperties,
                ownerType) is { } member)
            {
                released.FlowCaptures[operation.Id] = member;
            }
            else
            {
                released.FlowCaptures.Remove(operation.Id);
            }
        }

        /// <inheritdoc />
        public override void VisitIsPattern(IIsPatternOperation operation)
        {
            base.VisitIsPattern(operation);
            if (LifetimeControlFlow.GetPatternDeclaredLocal(operation.Pattern) is not { } declaredLocal)
            {
                return;
            }

            if (OwnedMemberLifetimeAnalysis.ResolveMember(
                operation.Value,
                released,
                candidateMembers,
                recordParameterProperties,
                ownerType) is { } member)
            {
                released.MemberAliases[declaredLocal] = member;
            }
            else
            {
                released.MemberAliases.Remove(declaredLocal);
            }
        }

        /// <summary>
        /// Gets or performs VisitVariableDeclarator.
        /// </summary>
        /// <param name="operation">The operation.</param>
        public override void VisitVariableDeclarator(IVariableDeclaratorOperation operation)
        {
            base.VisitVariableDeclarator(operation);
            SetAlias(operation.Symbol, operation.Initializer?.Value);
        }

        /// <summary>
        /// Gets or performs VisitSimpleAssignment.
        /// </summary>
        /// <param name="operation">The operation.</param>
        public override void VisitSimpleAssignment(ISimpleAssignmentOperation operation)
        {
            base.VisitSimpleAssignment(operation);
            if (LifetimeContractSemantics.GetReferencedLocal(operation.Target) is { } targetLocal)
            {
                SetAlias(targetLocal, operation.Value);
            }

            if (LifetimeContractSemantics.GetReferencedProperty(operation.Target) is { } prop
                && LifetimeContractSemantics.IsOwnedProperty(prop)
                && ResolveMember(operation.Value) is { } assignedMember)
            {
                RecordRelease(assignedMember, operation.Value.Syntax.GetLocation());
            }

            if (!TryGetCurrentInstanceMember(operation.Target, ownerType, out var targetMember)
                || targetMember is null)
            {
                return;
            }

            targetMember = NormalizeRecordMember(targetMember, recordParameterProperties);
            if (!candidateMembers.Contains(targetMember))
            {
                return;
            }

            var isNullValue = operation.Value.ConstantValue is { HasValue: true, Value: null, };
            if (released.Released.Contains(targetMember))
            {
                if (!isNullValue)
                {
                    released.Released.Remove(targetMember);
                }

                return;
            }

            overwrites?.Add((targetMember, operation.Target.Syntax.GetLocation()));
        }

        /// <summary>
        /// Gets or performs VisitInvocation.
        /// </summary>
        /// <param name="operation">The operation.</param>
        public override void VisitInvocation(IInvocationOperation operation)
        {
            base.VisitInvocation(operation);

            if (LifetimeContractSemantics.IsCurrentInstanceReference(operation.Instance, ownerType)
                && IsInTypeHierarchy(ownerType, operation.TargetMethod.ContainingType))
            {
                released.CalledMethods.Add(operation.TargetMethod);
            }

            if (IsReleaseInvocation(operation.TargetMethod, contract)
                && ResolveMember(operation.Instance) is { } instanceMember)
            {
                RecordRelease(instanceMember, operation.Syntax.GetLocation());
            }

            foreach (var arg in GetReleasedArguments(operation))
            {
                if (ResolveMember(arg.Value) is { } argMember)
                {
                    RecordRelease(argMember, arg.Value.Syntax.GetLocation());
                }
            }
        }

        private void RecordRelease(ISymbol member, Location location)
        {
            if (released.Released.Add(member))
            {
                return;
            }

            doubleReleases?.Add((member, location));
        }

        private void SetAlias(ILocalSymbol local, IOperation? value)
        {
            if (ResolveMember(value) is { } member)
            {
                released.MemberAliases[local] = member;
            }
            else
            {
                released.MemberAliases.Remove(local);
            }
        }

        private ISymbol? ResolveMember(IOperation? value)
        {
            return OwnedMemberLifetimeAnalysis.ResolveMember(value, released, candidateMembers, recordParameterProperties, ownerType);
        }
    }

    /// <summary>
    /// Gets or performs HierarchyCallCollector.
    /// </summary>
    /// <param name="containingType">The containingType.</param>
    private sealed class HierarchyCallCollector(INamedTypeSymbol containingType) : OperationWalker
    {
        /// <summary>
        /// Gets or performs CalledMethods.
        /// </summary>
        internal HashSet<IMethodSymbol> CalledMethods { get; } = new(SymbolEqualityComparer.Default);

        /// <summary>
        /// Gets or performs VisitInvocation.
        /// </summary>
        /// <param name="operation">The operation.</param>
        public override void VisitInvocation(IInvocationOperation operation)
        {
            base.VisitInvocation(operation);
            if (operation.TargetMethod.IsStatic
                || operation.TargetMethod.MethodKind != MethodKind.Ordinary
                || !LifetimeContractSemantics.IsCurrentInstanceReference(operation.Instance, containingType)
                || !IsInTypeHierarchy(containingType, operation.TargetMethod.ContainingType))
            {
                return;
            }

            CalledMethods.Add(operation.TargetMethod);
        }
    }

    /// <summary>
    /// Gets or performs OwnedFieldAssignmentCollector.
    /// </summary>
    /// <param name="candidateFields">The candidateFields.</param>
    /// <param name="primaryOwnedParameters">The primaryOwnedParameters.</param>
    /// <param name="contract">The contract.</param>
    private sealed class OwnedFieldAssignmentCollector(
        HashSet<IFieldSymbol> candidateFields,
        HashSet<IParameterSymbol> primaryOwnedParameters,
        DisposableContract contract) : OperationWalker
    {
        /// <summary>
        /// Gets or performs OwnedFields.
        /// </summary>
        internal HashSet<IFieldSymbol> OwnedFields { get; } = new(SymbolEqualityComparer.Default);

        /// <summary>
        /// Gets the primary constructor <c>[Owned]</c> parameters transferred or released during initialization.
        /// </summary>
        internal HashSet<IParameterSymbol> TransferredParameters { get; } = new(SymbolEqualityComparer.Default);

        /// <summary>
        /// Gets or performs VisitSimpleAssignment.
        /// </summary>
        /// <param name="operation">The operation.</param>
        public override void VisitSimpleAssignment(ISimpleAssignmentOperation operation)
        {
            base.VisitSimpleAssignment(operation);
            if (LifetimeContractSemantics.GetReferencedParameter(operation.Value) is { } assignedParam
                && primaryOwnedParameters.Contains(assignedParam))
            {
                TransferredParameters.Add(assignedParam);
            }

            var field = LifetimeContractSemantics.GetReferencedField(operation.Target);
            if (field is null
                || !candidateFields.Contains(field)
                || !contract.IsDisposable(field.Type)
                || !IsOwnedValue(operation.Value))
            {
                return;
            }

            OwnedFields.Add(field);
        }

        /// <summary>
        /// Gets or performs VisitFieldInitializer.
        /// </summary>
        /// <param name="operation">The operation.</param>
        public override void VisitFieldInitializer(IFieldInitializerOperation operation)
        {
            base.VisitFieldInitializer(operation);
            if (LifetimeContractSemantics.GetReferencedParameter(operation.Value) is { } initParam
                && primaryOwnedParameters.Contains(initParam))
            {
                TransferredParameters.Add(initParam);
            }

            if (!IsOwnedValue(operation.Value))
            {
                return;
            }

            OwnedFields.UnionWith(operation.InitializedFields.Where(candidateFields.Contains));
        }

        /// <inheritdoc />
        public override void VisitInvocation(IInvocationOperation operation)
        {
            base.VisitInvocation(operation);
            if (IsReleaseInvocation(operation.TargetMethod, contract)
                && LifetimeContractSemantics.GetReferencedParameter(operation.Instance) is { } releasedParam
                && primaryOwnedParameters.Contains(releasedParam))
            {
                TransferredParameters.Add(releasedParam);
            }

            foreach (var arg in GetReleasedArguments(operation))
            {
                if (LifetimeContractSemantics.GetReferencedParameter(arg.Value) is { } argParam
                    && primaryOwnedParameters.Contains(argParam))
                {
                    TransferredParameters.Add(argParam);
                }
            }
        }

        private bool IsOwnedValue(IOperation value)
        {
            while (value is IConversionOperation or IParenthesizedOperation)
            {
                value = value is IConversionOperation conversion
                    ? conversion.Operand
                    : ((IParenthesizedOperation)value).Operand;
            }

            if (value is IObjectCreationOperation creation
                && creation.Type is not null
                && contract.IsDisposable(creation.Type)
                && !BuiltInContracts.IsExemptDisposableType(creation.Type))
            {
                return true;
            }

            if (value is IInvocationOperation invocation && LifetimeContractSemantics.IsReturnOwned(invocation.TargetMethod, contract))
            {
                return true;
            }

            var param = LifetimeContractSemantics.GetReferencedParameter(value);
            return param is not null && LifetimeContractSemantics.IsTransferredInput(param);
        }
    }
}