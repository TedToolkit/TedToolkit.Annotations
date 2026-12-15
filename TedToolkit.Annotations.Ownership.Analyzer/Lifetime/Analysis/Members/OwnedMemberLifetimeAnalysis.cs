// -----------------------------------------------------------------------
// <copyright file="OwnedMemberLifetimeAnalysis.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using System.Collections.Concurrent;
using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using TedToolkit.Annotations.Analyzer.Lifetime.Contracts;

namespace TedToolkit.Annotations.Analyzer.Lifetime.Analysis.Members;

/// <summary>
/// Verifies that disposable members owned by a type are released exactly once.
/// </summary>
internal static class OwnedMemberLifetimeAnalysis
{
    /// <summary>
    /// Registers owned-member lifetime analysis.
    /// </summary>
    /// <param name="context">The compilation analysis context.</param>
    /// <param name="contract">The available disposal contracts.</param>
    internal static void Register(CompilationStartAnalysisContext context, DisposableContract contract)
    {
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

                states.GetOrAdd(type.OriginalDefinition, original => new(original, contract));
            },
            SymbolKind.NamedType);

        context.RegisterOperationBlockAction(blockContext =>
        {
            var containingType = blockContext.OwningSymbol?.ContainingType?.OriginalDefinition;
            if (containingType is not { TypeKind: TypeKind.Class or TypeKind.Struct, })
            {
                return;
            }

            var state = states.GetOrAdd(containingType, original => new(original, contract));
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
                LifetimeOwnershipSemantics.IsCurrentInstanceReference(fieldReference.Instance, ownerType):
                member = fieldReference.Field;
                return true;

            case IPropertyReferenceOperation propertyReference when
                LifetimeOwnershipSemantics.IsCurrentInstanceReference(propertyReference.Instance, ownerType):
                member = propertyReference.Property;
                return true;

            case IConditionalAccessInstanceOperation conditionalAccess:
                return TryGetCurrentInstanceMember(
                    LifetimeOwnershipSemantics.GetConditionalAccessReceiver(conditionalAccess),
                    ownerType,
                    out member);

            case IConversionOperation conversion:
                return TryGetCurrentInstanceMember(conversion.Operand, ownerType, out member);

            default:
                member = null;
                return false;
        }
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

    private static void VisitBasicBlock(BasicBlock block, OperationWalker walker)
    {
        foreach (var operation in block.Operations)
        {
            walker.Visit(operation);
        }

        walker.Visit(block.BranchValue);
    }

    /// <summary>
    /// Accumulates thread-safe per-type facts from concurrently analyzed operation blocks.
    /// </summary>
    private sealed class State
    {
        private readonly DisposableContract _contract;

        private readonly HashSet<IMethodSymbol> _releaseMethods = new(SymbolEqualityComparer.Default);

        private readonly HashSet<IFieldSymbol> _borrowedFields = new(SymbolEqualityComparer.Default);

        private readonly HashSet<IFieldSymbol> _candidateFields = new(SymbolEqualityComparer.Default);

        private readonly HashSet<IFieldSymbol> _explicitlyOwnedFields = new(SymbolEqualityComparer.Default);

        private readonly HashSet<IFieldSymbol> _inferredOwnedFields = new(SymbolEqualityComparer.Default);

        private readonly HashSet<IPropertySymbol> _ownedProperties = new(SymbolEqualityComparer.Default);

        private readonly HashSet<ISymbol> _candidateMembers = new(SymbolEqualityComparer.Default);

        private readonly Dictionary<IMethodSymbol, ReleasedMemberDataFlow.ReleasedMembers> _releaseSummaries =
            new(SymbolEqualityComparer.Default);

        private readonly List<(IMethodSymbol Method, OwnedMemberOverwriteDataFlow.OverwriteResult Result)> _overwrites = [];

        private readonly List<(ISymbol Member, Location Location)> _doubleReleases = [];

        private readonly object _gate = new();

        private readonly INamedTypeSymbol _type;

        internal State(INamedTypeSymbol type, DisposableContract contract)
        {
            _type = type;
            _contract = contract;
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
                if (LifetimeOwnershipSemantics.IsAnnotatedReleaseMethod(method)
                    || contract.IsStandardDisposalHook(method, type))
                {
                    _releaseMethods.Add(method);
                }
            }

            foreach (var field in type.GetMembers().OfType<IFieldSymbol>())
            {
                if (field.IsStatic
                    || (!contract.IsDisposable(field.Type)
                        && !OwnershipResourceShape.CanCarryDisposableResource(field.Type, contract)))
                {
                    continue;
                }

                _candidateFields.Add(field);
                _candidateMembers.Add(field);
                if (LifetimeOwnershipSemantics.IsExplicitlyOwned(field))
                {
                    _explicitlyOwnedFields.Add(field);
                }
                else if (LifetimeOwnershipSemantics.IsExplicitlyBorrowed(field))
                {
                    _borrowedFields.Add(field);
                }
            }

            foreach (var property in type.GetMembers().OfType<IPropertySymbol>())
            {
                if (!property.IsStatic
                    && property.SetMethod is not null
                    && contract.IsDisposable(property.Type)
                    && LifetimeOwnershipSemantics.IsOwnedProperty(property))
                {
                    _ownedProperties.Add(property);
                    _candidateMembers.Add(property);
                }
            }
        }

        internal void Analyze(in OperationBlockAnalysisContext context)
        {
            if (context.OwningSymbol is not IMethodSymbol method)
            {
                CollectInferredOwnedFields(context.OperationBlocks);
                return;
            }

            var releaseSummary = ReleasedMemberDataFlow.Analyze(
                method,
                context.OperationBlocks,
                _candidateFields,
                _candidateMembers,
                _type,
                _contract,
                context.CancellationToken);
            lock (_gate)
            {
                _releaseSummaries[method] = releaseSummary;
                _doubleReleases.AddRange(releaseSummary.DoubleReleases);
            }

            if (method.MethodKind == MethodKind.Constructor
                && SymbolEqualityComparer.Default.Equals(method.ContainingType.OriginalDefinition, _type))
            {
                CollectInferredOwnedFields(context.OperationBlocks);
                return;
            }

            if (_releaseMethods.Contains(method))
            {
                return;
            }

            var overwrites = OwnedMemberOverwriteDataFlow.Analyze(
                context.OperationBlocks,
                _candidateMembers,
                _type,
                _contract,
                context.CancellationToken);
            if (!overwrites.HasEntries)
            {
                return;
            }

            lock (_gate)
            {
                _overwrites.Add((method, overwrites));
            }
        }

        internal void Report(
            Action<Diagnostic> reportDiagnostic,
            ConcurrentDictionary<IMethodSymbol, ConcurrentBag<IMethodSymbol>> hierarchyCalls)
        {
            lock (_gate)
            {
                var ownedFields = new HashSet<IFieldSymbol>(_explicitlyOwnedFields, SymbolEqualityComparer.Default);
                ownedFields.UnionWith(_inferredOwnedFields);
                ownedFields.ExceptWith(_borrowedFields);

                var ownedMembers = new HashSet<ISymbol>(ownedFields, SymbolEqualityComparer.Default);
                ownedMembers.UnionWith(_ownedProperties);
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
                    var memberType = member is IFieldSymbol field ? field.Type : ((IPropertySymbol)member).Type;
                    ReportMemberRelease(member, memberType, releasedMembers.Contains(member), reportDiagnostic);
                }

                foreach (var (method, overwrites) in _overwrites)
                {
                    if (effectiveReleaseMethods.Contains(method))
                    {
                        continue;
                    }

                    foreach (var (member, location) in overwrites.Entries.Where(item => ownedMembers.Contains(item.Member)))
                    {
                        var descriptor = member is IPropertySymbol
                            ? DisposableLifetimeDiagnostics.OwnedPropertyOverwritten
                            : DisposableLifetimeDiagnostics.OwnedResourceOverwritten;
                        reportDiagnostic(Diagnostic.Create(descriptor, location, member.Name));
                    }
                }

                foreach (var (member, location) in _doubleReleases.Where(item => ownedMembers.Contains(item.Member)))
                {
                    reportDiagnostic(Diagnostic.Create(
                        DisposableLifetimeDiagnostics.DoubleDispose,
                        location,
                        member.Name));
                }
            }
        }

        private void CollectInferredOwnedFields(in ImmutableArray<IOperation> operationBlocks)
        {
            var collector = new OwnedFieldAssignmentCollector(_candidateFields, _contract);
            foreach (var operationBlock in operationBlocks)
            {
                collector.Visit(operationBlock);
            }

            lock (_gate)
            {
                _inferredOwnedFields.UnionWith(collector.OwnedFields);
            }
        }

        private void ReportMemberRelease(
            ISymbol member,
            ITypeSymbol memberType,
            bool isReleased,
            Action<Diagnostic> reportDiagnostic)
        {
            if (!HasRequiredDisposalContract(memberType))
            {
                reportDiagnostic(Diagnostic.Create(
                    DisposableLifetimeDiagnostics.OwnedFieldRequiresDisposableType,
                    member.Locations[0],
                    _type.Name,
                    member.Name));
            }
            else if (!isReleased)
            {
                reportDiagnostic(
                    Diagnostic.Create(DisposableLifetimeDiagnostics.OwnedFieldNotReleased, member.Locations[0], member.Name));
            }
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

        private bool HasRequiredDisposalContract(ITypeSymbol memberType)
        {
            if (!OwnershipResourceShape.CanCarryDisposableResource(memberType, _contract))
            {
                return false;
            }

            if (!_contract.IsDisposable(memberType))
            {
                return _releaseMethods.Count > 0;
            }

            var memberIsSync = _contract.IsSynchronouslyDisposable(memberType);
            var memberIsAsync = _contract.IsAsynchronouslyDisposable(memberType);
            var ownerIsSync = _contract.IsSynchronouslyDisposable(_type);
            var ownerIsAsync = _contract.IsAsynchronouslyDisposable(_type);

            return memberIsSync && memberIsAsync
                ? ownerIsSync || ownerIsAsync
                : (!memberIsSync || ownerIsSync) && (!memberIsAsync || ownerIsAsync);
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
    }

    private sealed class HierarchyCallCollector(INamedTypeSymbol containingType) : OperationWalker
    {
        internal HashSet<IMethodSymbol> CalledMethods { get; } = new(SymbolEqualityComparer.Default);

        public override void VisitInvocation(IInvocationOperation operation)
        {
            base.VisitInvocation(operation);
            if (operation.TargetMethod.IsStatic
                || operation.TargetMethod.MethodKind != MethodKind.Ordinary
                || !LifetimeOwnershipSemantics.IsCurrentInstanceReference(operation.Instance, containingType)
                || !IsInTypeHierarchy(containingType, operation.TargetMethod.ContainingType))
            {
                return;
            }

            CalledMethods.Add(operation.TargetMethod);
        }
    }

    /// <summary>
    /// Infers field ownership from constructor assignments whose source transfers ownership.
    /// </summary>
    /// <param name="candidateFields">Disposable fields eligible for inferred ownership.</param>
    /// <param name="contract">The known disposal contracts.</param>
    private sealed class OwnedFieldAssignmentCollector(
        HashSet<IFieldSymbol> candidateFields,
        DisposableContract contract) : OperationWalker
    {
        internal HashSet<IFieldSymbol> OwnedFields { get; } = new(SymbolEqualityComparer.Default);

        public override void VisitSimpleAssignment(ISimpleAssignmentOperation operation)
        {
            base.VisitSimpleAssignment(operation);
            var field = LifetimeOwnershipSemantics.GetReferencedField(operation.Target);
            if (field is null
                || !candidateFields.Contains(field)
                || !contract.IsDisposable(field.Type)
                || !IsOwnedValue(operation.Value))
            {
                return;
            }

            OwnedFields.Add(field);
        }

        public override void VisitFieldInitializer(IFieldInitializerOperation operation)
        {
            base.VisitFieldInitializer(operation);
            if (!IsOwnedValue(operation.Value))
            {
                return;
            }

            OwnedFields.UnionWith(operation.InitializedFields.Where(candidateFields.Contains));
        }

        private bool IsOwnedValue(IOperation value)
        {
            var parameter = LifetimeOwnershipSemantics.GetReferencedParameter(value);
            return (parameter is not null && LifetimeOwnershipSemantics.IsTransferredInput(parameter))
                || LifetimeOwnershipSemantics.GetResourceOwnership(value, contract) == LifetimeResourceOwnershipType.OWNED;
        }
    }

    /// <summary>
    /// Collects owned container fields whose elements are released or transferred anywhere in an operation block.
    /// </summary>
    /// <param name="candidateFields">Disposable or container fields eligible for ownership.</param>
    /// <param name="ownerType">The type whose members are being analyzed.</param>
    /// <param name="contract">The known disposal contracts.</param>
    private sealed class ContainerFieldReleaseCollector(
        HashSet<IFieldSymbol> candidateFields,
        INamedTypeSymbol ownerType,
        DisposableContract contract) : OperationWalker
    {
        private readonly Dictionary<ILocalSymbol, IFieldSymbol> _containerAliases = new(SymbolEqualityComparer.Default);

        internal HashSet<IFieldSymbol> ReleasedFields { get; } = new(SymbolEqualityComparer.Default);

        public override void VisitInvocation(IInvocationOperation operation)
        {
            base.VisitInvocation(operation);
            foreach (var value in LifetimeReleaseSemantics.GetReleasedValues(operation, contract))
            {
                AddIfContainerField(value);
            }
        }

        public override void VisitSimpleAssignment(ISimpleAssignmentOperation operation)
        {
            base.VisitSimpleAssignment(operation);
            if (!LifetimeReleaseSemantics.TryGetReleasedValue(operation, out var value))
            {
                return;
            }

            AddIfContainerField(value);
        }

        public override void VisitForEachLoop(IForEachLoopOperation operation)
        {
            var source = ResolveContainerField(operation.Collection);
            if (source is not null)
            {
                foreach (var local in LifetimeOwnershipSemantics.GetIterationLocals(operation))
                {
                    _containerAliases[local] = source;
                }
            }

            base.VisitForEachLoop(operation);

            foreach (var local in LifetimeOwnershipSemantics.GetIterationLocals(operation))
            {
                _containerAliases.Remove(local);
            }
        }

        private void AddIfContainerField(IOperation? value)
        {
            if (ResolveContainerField(value) is not { } field)
            {
                return;
            }

            ReleasedFields.Add(field);
        }

        private IFieldSymbol? ResolveContainerField(IOperation? value)
        {
            if (TryGetCurrentInstanceMember(value, ownerType, out var member)
                && member is IFieldSymbol field
                && candidateFields.Contains(field)
                && !contract.IsDisposable(field.Type))
            {
                return field;
            }

            if (LifetimeOwnershipSemantics.GetReferencedLocal(value) is { } referencedLocal
                && _containerAliases.TryGetValue(referencedLocal, out var alias))
            {
                return alias;
            }

            return value switch
            {
                IPropertyReferenceOperation property => ResolveContainerField(property.Instance),
                IInvocationOperation invocation => ResolveContainerField(invocation.Instance),
                IConversionOperation conversion => ResolveContainerField(conversion.Operand),
                IConditionalAccessInstanceOperation conditionalAccess => ResolveContainerField(
                    LifetimeOwnershipSemantics.GetConditionalAccessReceiver(conditionalAccess)),
                _ => null,
            };
        }
    }

    /// <summary>
    /// Computes members released on every exit path and detects definite repeated releases.
    /// </summary>
    private static class ReleasedMemberDataFlow
    {
        internal static ReleasedMembers Analyze(
            IMethodSymbol method,
            in ImmutableArray<IOperation> operationBlocks,
            HashSet<IFieldSymbol> candidateFields,
            HashSet<ISymbol> candidateMembers,
            INamedTypeSymbol ownerType,
            DisposableContract contract,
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

            var doubleReleases = new List<(ISymbol Member, Location Location)>();
            var disposingParameter = DisposableContract.IsDisposeBoolMethod(method) ? method.Parameters[0] : null;
            var successors = LifetimeControlFlow.BuildSuccessors(graph, disposingParameter);
            var inputs = LifetimeControlFlow.RunWorklist(
                graph,
                successors,
                new ReleasedMembers(),
                state => state.Clone(),
                ReleasedMembers.Intersect,
                (first, second) => first.SetEquals(second),
                (block, input) =>
                {
                    var output = input.Clone();
                    VisitBasicBlock(
                        block,
                        new BlockReleaseCollector(output, candidateFields, candidateMembers, ownerType, contract, doubleReleases));
                    return output;
                },
                cancellationToken);

            var result = inputs[graph.Blocks.Length - 1] ?? new();
            var conditionalCollector = new UnconditionalConditionalReleaseCollector(candidateMembers, ownerType, contract);
            var containerCollector = new ContainerFieldReleaseCollector(candidateFields, ownerType, contract);
            foreach (var operation in operationBlocks)
            {
                conditionalCollector.Visit(operation);
                containerCollector.Visit(operation);
            }

            result.Released.UnionWith(conditionalCollector.Released);
            result.Released.UnionWith(containerCollector.ReleasedFields);
            result.DoubleReleases.AddRange(doubleReleases);
            return result;
        }

        /// <summary>
        /// Represents the definitely-released set and aliases at one control-flow point.
        /// </summary>
        internal sealed class ReleasedMembers
        {
            internal HashSet<ISymbol> Released { get; } = new(SymbolEqualityComparer.Default);

            internal HashSet<IMethodSymbol> CalledMethods { get; } = new(SymbolEqualityComparer.Default);

            internal Dictionary<ILocalSymbol, ISymbol> MemberAliases { get; } = new(SymbolEqualityComparer.Default);

            internal List<(ISymbol Member, Location Location)> DoubleReleases { get; } = [];

            internal ReleasedMembers Clone()
            {
                var clone = new ReleasedMembers();
                clone.Released.UnionWith(Released);
                clone.CalledMethods.UnionWith(CalledMethods);
                foreach (var pair in MemberAliases)
                {
                    clone.MemberAliases.Add(pair.Key, pair.Value);
                }

                return clone;
            }

            internal bool SetEquals(ReleasedMembers other)
            {
                return Released.SetEquals(other.Released)
                    && CalledMethods.SetEquals(other.CalledMethods)
                    && MemberAliases.Count == other.MemberAliases.Count
                    && MemberAliases.All(pair =>
                        other.MemberAliases.TryGetValue(pair.Key, out var member)
                        && SymbolEqualityComparer.Default.Equals(pair.Value, member));
            }

            internal static ReleasedMembers Intersect(ReleasedMembers first, ReleasedMembers second)
            {
                // Only releases present on both predecessors are guaranteed after the join.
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

                return result;
            }
        }

        /// <summary>
        /// Advances definite release and alias state through one control-flow block.
        /// </summary>
        /// <param name="released">The mutable definite-release state.</param>
        /// <param name="candidateFields">Disposable fields eligible for ownership.</param>
        /// <param name="candidateMembers">Disposable members eligible for ownership.</param>
        /// <param name="ownerType">The type whose members are being analyzed.</param>
        /// <param name="contract">The known disposal contracts.</param>
        /// <param name="doubleReleases">The collection that receives duplicate release sites.</param>
        private sealed class BlockReleaseCollector(
            ReleasedMembers released,
            HashSet<IFieldSymbol> candidateFields,
            HashSet<ISymbol> candidateMembers,
            INamedTypeSymbol ownerType,
            DisposableContract contract,
            List<(ISymbol Member, Location Location)> doubleReleases) : OperationWalker
        {
            public override void VisitVariableDeclarator(IVariableDeclaratorOperation operation)
            {
                base.VisitVariableDeclarator(operation);
                SetAlias(operation.Symbol, operation.Initializer?.Value);
            }

            public override void VisitForEachLoop(IForEachLoopOperation operation)
            {
                var previousAliases = new Dictionary<ILocalSymbol, ISymbol?>(SymbolEqualityComparer.Default);
                foreach (var local in operation.Locals)
                {
                    previousAliases[local] = released.MemberAliases.TryGetValue(local, out var alias) ? alias : null;
                }

                if (ResolveContainerMember(operation.Collection) is { } member)
                {
                    foreach (var local in operation.Locals)
                    {
                        released.MemberAliases[local] = member;
                    }
                }

                base.VisitForEachLoop(operation);

                foreach (var pair in previousAliases)
                {
                    if (pair.Value is null)
                    {
                        released.MemberAliases.Remove(pair.Key);
                    }
                    else
                    {
                        released.MemberAliases[pair.Key] = pair.Value;
                    }
                }
            }

            public override void VisitInvocation(IInvocationOperation operation)
            {
                base.VisitInvocation(operation);
                if (SymbolEqualityComparer.Default.Equals(operation.TargetMethod.ContainingType, ownerType)
                    && LifetimeOwnershipSemantics.IsCurrentInstanceReference(operation.Instance, ownerType))
                {
                    released.CalledMethods.Add(operation.TargetMethod);
                }

                foreach (var value in LifetimeReleaseSemantics.GetReleasedValues(operation, contract))
                {
                    Add(value, operation.Syntax.GetLocation());
                }
            }

            public override void VisitSimpleAssignment(ISimpleAssignmentOperation operation)
            {
                base.VisitSimpleAssignment(operation);
                if (LifetimeOwnershipSemantics.GetReferencedLocal(operation.Target) is { } local)
                {
                    SetAlias(local, operation.Value);
                }

                if (!LifetimeReleaseSemantics.TryGetReleasedValue(operation, out var value))
                {
                    return;
                }

                Add(value, operation.Syntax.GetLocation());
            }

            private void Add(IOperation? value, Location location)
            {
                if (ResolveMember(value) is not { } member || !candidateMembers.Contains(member))
                {
                    return;
                }

                AddDoubleReleaseIfNeeded(member, released.Released.Contains(member), location);
                released.Released.Add(member);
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
                if (TryGetCurrentInstanceMember(value, ownerType, out var member))
                {
                    return member;
                }

                return LifetimeOwnershipSemantics.GetReferencedLocal(value) is { } local
                    && released.MemberAliases.TryGetValue(local, out var alias)
                        ? alias
                        : null;
            }

            private ISymbol? ResolveContainerMember(IOperation? value)
            {
                if (ResolveMember(value) is IFieldSymbol field && candidateFields.Contains(field))
                {
                    return field;
                }

                return value switch
                {
                    IPropertyReferenceOperation property => ResolveContainerMember(property.Instance),
                    IInvocationOperation invocation => ResolveContainerMember(invocation.Instance),
                    IConversionOperation conversion => ResolveContainerMember(conversion.Operand),
                    IConditionalAccessInstanceOperation conditionalAccess => ResolveContainerMember(
                        LifetimeOwnershipSemantics.GetConditionalAccessReceiver(conditionalAccess)),
                    _ => null,
                };
            }

            private void AddDoubleReleaseIfNeeded(ISymbol member, bool alreadyReleased, Location location)
            {
                if (!alreadyReleased || doubleReleases.Any(item =>
                        SymbolEqualityComparer.Default.Equals(item.Member, member)
                        && item.Location.SourceTree == location.SourceTree
                        && item.Location.SourceSpan == location.SourceSpan))
                {
                    return;
                }

                doubleReleases.Add((member, location));
            }
        }

        /// <summary>
        /// Recognizes conditional-access releases that are unconditional with respect to user control flow.
        /// </summary>
        /// <param name="candidateMembers">Disposable members eligible for ownership.</param>
        /// <param name="ownerType">The type whose members are being analyzed.</param>
        /// <param name="contract">The known disposal contracts.</param>
        private sealed class UnconditionalConditionalReleaseCollector(
            HashSet<ISymbol> candidateMembers,
            INamedTypeSymbol ownerType,
            DisposableContract contract) : OperationWalker
        {
            internal HashSet<ISymbol> Released { get; } = new(SymbolEqualityComparer.Default);

            public override void VisitInvocation(IInvocationOperation operation)
            {
                base.VisitInvocation(operation);
                if (operation.Instance is not IConditionalAccessInstanceOperation || IsInsideOptionalControlFlow(operation))
                {
                    return;
                }

                foreach (var value in LifetimeReleaseSemantics.GetReleasedValues(operation, contract))
                {
                    if (TryGetCurrentInstanceMember(value, ownerType, out var member)
                        && member is not null
                        && candidateMembers.Contains(member))
                    {
                        Released.Add(member);
                    }
                }
            }

            private static bool IsInsideOptionalControlFlow(IOperation operation)
            {
                for (var current = operation.Parent; current is not null; current = current.Parent)
                {
                    if (current is IConditionalOperation or ILoopOperation or ISwitchOperation or ITryOperation)
                    {
                        return true;
                    }
                }

                return false;
            }
        }
    }

    /// <summary>
    /// Tracks definite releases before assignments across member control-flow graphs.
    /// </summary>
    private static class OwnedMemberOverwriteDataFlow
    {
        internal static OverwriteResult Analyze(
            in ImmutableArray<IOperation> operationBlocks,
            HashSet<ISymbol> candidateMembers,
            INamedTypeSymbol ownerType,
            DisposableContract contract,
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

            var result = new OverwriteResult();
            var successors = LifetimeControlFlow.BuildSuccessors(graph);
            LifetimeControlFlow.RunWorklist(
                graph,
                successors,
                new ReleaseState(),
                state => state.Clone(),
                ReleaseState.Intersect,
                (first, second) => first.SetEquals(second),
                (block, input) =>
                {
                    var output = input.Clone();
                    VisitBasicBlock(block, new BlockOverwriteCollector(output, result, candidateMembers, ownerType, contract));
                    return output;
                },
                cancellationToken);

            return result;
        }

        /// <summary>
        /// Collects unique field and property overwrite sites.
        /// </summary>
        internal sealed class OverwriteResult
        {
            internal List<(ISymbol Member, Location Location)> Entries { get; } = [];

            internal bool HasEntries
            {
                get
                {
                    return Entries.Count > 0;
                }
            }

            internal void Add(ISymbol member, Location location)
            {
                if (Entries.Any(item =>
                        SymbolEqualityComparer.Default.Equals(item.Member, member)
                        && item.Location.SourceTree == location.SourceTree
                        && item.Location.SourceSpan == location.SourceSpan))
                {
                    return;
                }

                Entries.Add((member, location));
            }
        }

        /// <summary>
        /// Stores members definitely released on entry to a control-flow block.
        /// </summary>
        private sealed class ReleaseState
        {
            internal HashSet<ISymbol> Members { get; } = new(SymbolEqualityComparer.Default);

            internal ReleaseState Clone()
            {
                var clone = new ReleaseState();
                clone.Members.UnionWith(Members);
                return clone;
            }

            internal bool SetEquals(ReleaseState other)
            {
                return Members.SetEquals(other.Members);
            }

            internal static ReleaseState Intersect(ReleaseState first, ReleaseState second)
            {
                // An overwrite is safe only when every predecessor has already released the old value.
                var result = first.Clone();
                result.Members.IntersectWith(second.Members);
                return result;
            }
        }

        /// <summary>
        /// Reports assignments that replace members absent from the definite-release state.
        /// </summary>
        /// <param name="state">The definite-release state on block entry.</param>
        /// <param name="result">The collection that receives overwrite sites.</param>
        /// <param name="candidateMembers">Owned members that may be overwritten.</param>
        /// <param name="ownerType">The type whose members are being analyzed.</param>
        /// <param name="contract">The known disposal contracts.</param>
        private sealed class BlockOverwriteCollector(
            ReleaseState state,
            OverwriteResult result,
            HashSet<ISymbol> candidateMembers,
            INamedTypeSymbol ownerType,
            DisposableContract contract) : OperationWalker
        {
            public override void VisitInvocation(IInvocationOperation operation)
            {
                base.VisitInvocation(operation);
                foreach (var value in LifetimeReleaseSemantics.GetReleasedValues(operation, contract))
                {
                    AddReleased(value);
                }
            }

            public override void VisitSimpleAssignment(ISimpleAssignmentOperation operation)
            {
                base.VisitSimpleAssignment(operation);
                if (LifetimeReleaseSemantics.TryGetReleasedValue(operation, out var releasedValue))
                {
                    AddReleased(releasedValue);
                }

                if (!TryGetCurrentInstanceMember(operation.Target, ownerType, out var targetMember)
                    || targetMember is null
                    || !candidateMembers.Contains(targetMember))
                {
                    return;
                }

                if (!state.Members.Contains(targetMember))
                {
                    result.Add(targetMember, operation.Target.Syntax.GetLocation());
                }

                state.Members.Remove(targetMember);
            }

            private void AddReleased(IOperation? value)
            {
                if (!TryGetCurrentInstanceMember(value, ownerType, out var member)
                    || member is null
                    || !candidateMembers.Contains(member))
                {
                    return;
                }

                state.Members.Add(member);
            }
        }
    }
}