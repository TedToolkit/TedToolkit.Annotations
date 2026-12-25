// -----------------------------------------------------------------------
// <copyright file="OwnedMemberAssignmentCollector.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using TedToolkit.Annotations.Analyzer.Lifetime.Contracts;

namespace TedToolkit.Annotations.Analyzer.Lifetime.Analysis.Members;

/// <summary>
/// Collects fields, auto-properties, and primary-constructor parameters that receive owned resources during initialization or methods.
/// </summary>
/// <param name="ownerType">The owning type.</param>
/// <param name="candidateFields">Candidate resource fields on the type.</param>
/// <param name="candidateAutoProperties">Candidate resource auto-properties on the type.</param>
/// <param name="primaryOwnedParameters">Primary-constructor <c>[Owned]</c> parameters.</param>
/// <param name="contract">The compilation's disposal contract.</param>
internal sealed class OwnedMemberAssignmentCollector(
    INamedTypeSymbol ownerType,
    HashSet<IFieldSymbol> candidateFields,
    HashSet<IPropertySymbol> candidateAutoProperties,
    HashSet<IParameterSymbol> primaryOwnedParameters,
    DisposableContract contract) : OperationWalker
{
    private readonly HashSet<ILocalSymbol> _ownedLocals = new(SymbolEqualityComparer.Default);

    /// <summary>
    /// Gets the fields inferred to own a resource.
    /// </summary>
    internal HashSet<IFieldSymbol> OwnedFields { get; } = new(SymbolEqualityComparer.Default);

    /// <summary>
    /// Gets the auto-properties inferred to own a resource.
    /// </summary>
    internal HashSet<IPropertySymbol> OwnedProperties { get; } = new(SymbolEqualityComparer.Default);

    /// <summary>
    /// Gets the primary-constructor <c>[Owned]</c> parameters transferred or released during initialization.
    /// </summary>
    internal HashSet<IParameterSymbol> TransferredParameters { get; } = new(SymbolEqualityComparer.Default);

    /// <inheritdoc />
    public override void VisitVariableDeclarator(IVariableDeclaratorOperation operation)
    {
        base.VisitVariableDeclarator(operation);
        if (operation.Initializer?.Value is not { } initValue || !IsOwnedValue(initValue))
        {
            return;
        }

        _ownedLocals.Add(operation.Symbol);
    }

    /// <inheritdoc />
    public override void VisitSimpleAssignment(ISimpleAssignmentOperation operation)
    {
        base.VisitSimpleAssignment(operation);
        if (LifetimeOperationHelpers.GetReferencedLocal(operation.Target) is { } targetLocal)
        {
            if (IsOwnedValue(operation.Value))
            {
                _ownedLocals.Add(targetLocal);
            }
            else
            {
                _ownedLocals.Remove(targetLocal);
            }
        }

        TrackPrimaryParameterTransfer(operation.Value);

        if (operation.Target is IFieldReferenceOperation fieldRef
            && LifetimeOperationHelpers.IsCurrentInstanceReference(fieldRef.Instance, ownerType)
            && candidateFields.Contains(fieldRef.Field)
            && LifetimeDefaults.IsResourceType(fieldRef.Field.Type, contract)
            && IsOwnedValue(operation.Value))
        {
            OwnedFields.Add(fieldRef.Field);
            return;
        }

        if (operation.Target is not IPropertyReferenceOperation propRef
            || !LifetimeOperationHelpers.IsCurrentInstanceReference(propRef.Instance, ownerType)
            || !candidateAutoProperties.Contains(propRef.Property)
            || !LifetimeDefaults.IsResourceType(propRef.Property.Type, contract)
            || !IsOwnedValue(operation.Value))
        {
            return;
        }

        OwnedProperties.Add(propRef.Property);
    }

    /// <inheritdoc />
    public override void VisitFieldInitializer(IFieldInitializerOperation operation)
    {
        base.VisitFieldInitializer(operation);
        TrackPrimaryParameterTransfer(operation.Value);

        if (!IsOwnedValue(operation.Value))
        {
            return;
        }

        OwnedFields.UnionWith(operation.InitializedFields.Where(candidateFields.Contains));
    }

    /// <inheritdoc />
    public override void VisitPropertyInitializer(IPropertyInitializerOperation operation)
    {
        base.VisitPropertyInitializer(operation);
        TrackPrimaryParameterTransfer(operation.Value);

        if (!IsOwnedValue(operation.Value))
        {
            return;
        }

        OwnedProperties.UnionWith(operation.InitializedProperties.Where(candidateAutoProperties.Contains));
    }

    /// <inheritdoc />
    public override void VisitInvocation(IInvocationOperation operation)
    {
        base.VisitInvocation(operation);
        if (OwnedMemberLifetimeAnalysis.IsReleaseInvocation(operation.TargetMethod, contract)
            && LifetimeOperationHelpers.GetReferencedParameter(operation.Instance) is { } releasedParam
            && primaryOwnedParameters.Contains(releasedParam))
        {
            TransferredParameters.Add(releasedParam);
        }

        foreach (var arg in OwnedMemberLifetimeAnalysis.GetReleasedArguments(operation))
        {
            if (LifetimeOperationHelpers.GetReferencedParameter(arg.Value) is not { } argParam
                || !primaryOwnedParameters.Contains(argParam))
            {
                continue;
            }

            TransferredParameters.Add(argParam);
        }

        if (!LifetimeOperationHelpers.IsInterlockedExchange(operation)
            && !LifetimeOperationHelpers.IsInterlockedCompareExchange(operation)
            && !LifetimeOperationHelpers.IsVolatileWrite(operation))
        {
            return;
        }

        TrackPrimaryParameterTransfer(operation.Arguments[1].Value);
        if (LifetimeControlFlow.UnwrapConversions(operation.Arguments[0].Value) is not IFieldReferenceOperation fieldRef
            || !LifetimeOperationHelpers.IsCurrentInstanceReference(fieldRef.Instance, ownerType)
            || !candidateFields.Contains(fieldRef.Field)
            || !LifetimeDefaults.IsResourceType(fieldRef.Field.Type, contract)
            || !IsOwnedValue(operation.Arguments[1].Value))
        {
            return;
        }

        OwnedFields.Add(fieldRef.Field);
    }

    /// <inheritdoc />
    public override void VisitPropertyReference(IPropertyReferenceOperation operation)
    {
        base.VisitPropertyReference(operation);
        if (!OwnedMemberLifetimeAnalysis.IsReleaseProperty(operation.Property)
            || LifetimeOperationHelpers.GetReferencedParameter(operation.Instance) is not { } releasedParam
            || !primaryOwnedParameters.Contains(releasedParam))
        {
            return;
        }

        TransferredParameters.Add(releasedParam);
    }

    private void TrackPrimaryParameterTransfer(IOperation value)
    {
        if (LifetimeOperationHelpers.GetReferencedParameter(value) is not { } param
            || !primaryOwnedParameters.Contains(param))
        {
            return;
        }

        TransferredParameters.Add(param);
    }

    private bool IsOwnedValue(IOperation value)
    {
        if (LifetimeControlFlow.UnwrapConversions(value) is not { } unwrapped)
        {
            return false;
        }

        if (unwrapped is IObjectCreationOperation creation
            && creation.Type is not null
            && LifetimeDefaults.IsResourceType(creation.Type, contract))
        {
            return true;
        }

        if (unwrapped is IInvocationOperation invocation && LifetimeContractSemantics.IsReturnOwned(invocation.TargetMethod, contract))
        {
            return true;
        }

        var param = LifetimeOperationHelpers.GetReferencedParameter(unwrapped);
        if (param is not null && LifetimeContractSemantics.IsTransferredInput(param))
        {
            return true;
        }

        var local = LifetimeOperationHelpers.GetReferencedLocal(unwrapped);
        return local is not null && _ownedLocals.Contains(local);
    }
}