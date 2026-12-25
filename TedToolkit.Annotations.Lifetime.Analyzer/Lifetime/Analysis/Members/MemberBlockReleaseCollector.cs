// -----------------------------------------------------------------------
// <copyright file="MemberBlockReleaseCollector.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using TedToolkit.Annotations.Analyzer.Lifetime.Contracts;

namespace TedToolkit.Annotations.Analyzer.Lifetime.Analysis.Members;

/// <summary>
/// Walks a basic block to record member releases, double releases, overwrites, and local/flow-capture aliases.
/// </summary>
/// <param name="released">The mutable release state for the current block.</param>
/// <param name="candidateMembers">Candidate owned members on the type.</param>
/// <param name="recordParameterProperties">Record property-to-parameter mapping.</param>
/// <param name="ownerType">The owning type.</param>
/// <param name="contract">The compilation's disposal contract.</param>
/// <param name="doubleReleases">Optional list collecting double-release sites.</param>
/// <param name="overwrites">Optional list collecting overwrite-before-release sites.</param>
internal sealed class MemberBlockReleaseCollector(
    ReleasedMemberSet released,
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
        if (ResolveMember(operation.Value) is { } member)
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

        if (ResolveMember(operation.Value) is { } member)
        {
            released.MemberAliases[declaredLocal] = member;
        }
        else
        {
            released.MemberAliases.Remove(declaredLocal);
        }
    }

    /// <inheritdoc />
    public override void VisitVariableDeclarator(IVariableDeclaratorOperation operation)
    {
        base.VisitVariableDeclarator(operation);
        SetAlias(operation.Symbol, operation.Initializer?.Value);
    }

    /// <inheritdoc />
    public override void VisitSimpleAssignment(ISimpleAssignmentOperation operation)
    {
        base.VisitSimpleAssignment(operation);
        if (LifetimeOperationHelpers.GetReferencedLocal(operation.Target) is { } targetLocal)
        {
            SetAlias(targetLocal, operation.Value);
        }

        if (LifetimeOperationHelpers.GetReferencedProperty(operation.Target) is { } prop
            && LifetimeContractSemantics.IsOwnedProperty(prop)
            && ResolveMember(operation.Value) is { } assignedMember)
        {
            RecordRelease(assignedMember, operation.Value.Syntax.GetLocation());
        }

        if (!OwnedMemberLifetimeAnalysis.TryGetCurrentInstanceMember(operation.Target, ownerType, out var targetMember)
            || targetMember is null)
        {
            return;
        }

        targetMember = OwnedMemberLifetimeAnalysis.NormalizeRecordMember(targetMember, recordParameterProperties);
        if (!candidateMembers.Contains(targetMember))
        {
            return;
        }

        if (released.Released.Contains(targetMember))
        {
            var unwrapped = LifetimeControlFlow.UnwrapConversions(operation.Value);
            if (unwrapped is not IDefaultValueOperation
                && unwrapped?.ConstantValue is not { HasValue: true, Value: null, })
            {
                released.Released.Remove(targetMember);
            }

            return;
        }

        overwrites?.Add((targetMember, operation.Target.Syntax.GetLocation()));
    }

    /// <inheritdoc />
    public override void VisitInvocation(IInvocationOperation operation)
    {
        base.VisitInvocation(operation);

        if (LifetimeOperationHelpers.IsCurrentInstanceReference(operation.Instance, ownerType)
            && OwnedMemberLifetimeAnalysis.IsInTypeHierarchy(ownerType, operation.TargetMethod.ContainingType))
        {
            released.CalledMethods.Add(operation.TargetMethod);
        }

        if (OwnedMemberLifetimeAnalysis.IsReleaseInvocation(operation.TargetMethod, contract)
            && ResolveMember(operation.Instance) is { } instanceMember)
        {
            RecordRelease(instanceMember, operation.Syntax.GetLocation());
        }

        foreach (var arg in OwnedMemberLifetimeAnalysis.GetReleasedArguments(operation))
        {
            if (ResolveMember(arg.Value) is { } argMember)
            {
                RecordRelease(argMember, arg.Value.Syntax.GetLocation());
            }
        }

        var isWriteOperation = LifetimeOperationHelpers.IsVolatileWrite(operation);
        if ((!isWriteOperation
                && !LifetimeOperationHelpers.IsInterlockedExchange(operation)
                && !LifetimeOperationHelpers.IsInterlockedCompareExchange(operation))
            || !OwnedMemberLifetimeAnalysis.TryGetCurrentInstanceMember(operation.Arguments[0].Value, ownerType, out var targetMember)
            || targetMember is null)
        {
            return;
        }

        targetMember = OwnedMemberLifetimeAnalysis.NormalizeRecordMember(targetMember, recordParameterProperties);
        if (!candidateMembers.Contains(targetMember))
        {
            return;
        }

        if (released.Released.Contains(targetMember))
        {
            if (!LifetimeOperationHelpers.IsNullOrDefaultOperation(operation.Arguments[1].Value))
            {
                released.Released.Remove(targetMember);
            }

            return;
        }

        if (!isWriteOperation)
        {
            return;
        }

        overwrites?.Add((targetMember, operation.Arguments[0].Value.Syntax.GetLocation()));
    }

    /// <inheritdoc />
    public override void VisitPropertyReference(IPropertyReferenceOperation operation)
    {
        base.VisitPropertyReference(operation);
        if (!OwnedMemberLifetimeAnalysis.IsReleaseProperty(operation.Property)
            || ResolveMember(operation.Instance) is not { } instanceMember)
        {
            return;
        }

        RecordRelease(instanceMember, operation.Syntax.GetLocation());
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