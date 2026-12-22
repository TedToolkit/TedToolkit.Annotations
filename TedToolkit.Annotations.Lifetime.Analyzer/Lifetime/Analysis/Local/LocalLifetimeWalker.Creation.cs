// -----------------------------------------------------------------------
// <copyright file="LocalLifetimeWalker.Creation.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using TedToolkit.Annotations.Analyzer.Lifetime.Contracts;
using TedToolkit.Annotations.Analyzer.Lifetime.Model;

namespace TedToolkit.Annotations.Analyzer.Lifetime.Analysis.Local;

/// <summary>
/// Expression-creation, borrow-binding, and discarded-resource inspection helpers for <see cref="LocalLifetimeWalker"/>.
/// </summary>
internal sealed partial class LocalLifetimeWalker
{
    private bool TryCreateFromExpression(
        ISymbol targetSymbol,
        IOperation expression,
        Location creationLocation,
        bool isUsing,
        out LifetimeObject created)
    {
        switch (State.Resolve(expression))
        {
            case IObjectCreationOperation creation when creation.Constructor is not null:
                // 1. Check conditional leaveOpen == true wrapper borrow before treating as owned.
                if (BorrowLifetimeBinder.TryCreateLeaveOpenBorrow(targetSymbol, creation, creationLocation, contract, State, out created))
                {
                    return true;
                }

                // 2. Check constructor [Borrow] parameters, elided borrow sources, or type-level [Borrow].
                var ctorBorrowedSources = LifetimeDefaults.ResolveBorrowSourceParameters(creation.Constructor, contract, out _);
                var hasTypeBorrow = LifetimeDefaults.TryGetTypeBorrowSpec(creation.Type, out var typeBorrowSpec);
                if (ctorBorrowedSources.Length > 0 || hasTypeBorrow)
                {
                    var isDisposableWrapper = LifetimeDefaults.IsResourceType(creation.Type, contract);
                    var isExplicitAnnotated = hasTypeBorrow
                        || LifetimeContractSemantics.GetBorrowedInputParameters(creation.Constructor).Length > 0
                        || LifetimeDefaults.HasInstanceReleaseMethod(creation.Type);
                    created = BorrowLifetimeBinder.CreateBorrowObject(
                        targetSymbol,
                        creationLocation,
                        creation.Constructor,
                        hasTypeBorrow ? typeBorrowSpec : default,
                        creation.Constructor,
                        creation.Arguments,
                        instance: null,
                        contract,
                        State,
                        isOwnedWrapper: isDisposableWrapper,
                        isAnnotatedOverride: isExplicitAnnotated);
                    return true;
                }

                // 3. Otherwise track newly constructed resource types as owned.
                if (LifetimeDefaults.IsResourceType(creation.Type, contract))
                {
                    created = State.Create(
                        targetSymbol,
                        creationLocation,
                        isUsing,
                        isBorrowed: false,
                        isStaticBorrow: false,
                        isFromAnnotatedOrBuiltIn: LifetimeDefaults.HasInstanceReleaseMethod(creation.Type));
                    return true;
                }

                break;

            case IInvocationOperation invocation:
                if (LifetimeContractSemantics.TryGetEffectiveBorrowSpec(
                    invocation.TargetMethod,
                    contract,
                    out var returnBorrow,
                    out var isBorrowAnnotated))
                {
                    created = BorrowLifetimeBinder.CreateBorrowObject(
                        targetSymbol,
                        creationLocation,
                        invocation.TargetMethod,
                        returnBorrow,
                        invocation.TargetMethod,
                        invocation.Arguments,
                        invocation.Instance,
                        contract,
                        State,
                        isAnnotatedOverride: isBorrowAnnotated);
                    return true;
                }

                if (LifetimeContractSemantics.IsReturnOwned(invocation.TargetMethod, contract))
                {
                    var borrowedInputs = LifetimeDefaults.ResolveBorrowSourceParameters(invocation.TargetMethod, contract, out _);
                    if (borrowedInputs.Length > 0)
                    {
                        created = BorrowLifetimeBinder.CreateBorrowObject(
                            targetSymbol,
                            creationLocation,
                            invocation.TargetMethod,
                            default,
                            invocation.TargetMethod,
                            invocation.Arguments,
                            invocation.Instance,
                            contract,
                            State,
                            isOwnedWrapper: true);
                        return true;
                    }

                    var releasedBy = LifetimeContractSemantics.TryGetOwnedSpec(invocation.TargetMethod, out var ownedSpec)
                        ? ownedSpec.ReleasedBy
                        : null;
                    var isAnnotated = LifetimeContractSemantics.HasOwnedAttribute(invocation.TargetMethod)
                        || BuiltInContracts.IsBuiltInRentMethod(invocation.TargetMethod)
                        || LifetimeDefaults.HasInstanceReleaseMethod(invocation.TargetMethod.ReturnType);
                    created = State.Create(
                        targetSymbol,
                        creationLocation,
                        isUsing,
                        isBorrowed: false,
                        isStaticBorrow: false,
                        isFromAnnotatedOrBuiltIn: isAnnotated,
                        releasedByMethodName: releasedBy);
                    return true;
                }

                break;

            case IPropertyReferenceOperation propRef:
                if (!ShouldSuppressSelfPropertyBorrow(propRef)
                    && LifetimeContractSemantics.TryGetEffectiveBorrowSpec(
                        propRef.Property,
                        contract,
                        out var propBorrow,
                        out var isPropAnnotated))
                {
                    created = BorrowLifetimeBinder.CreateBorrowObject(
                        targetSymbol,
                        creationLocation,
                        propRef.Property,
                        propBorrow,
                        propRef.Property.GetMethod,
                        [],
                        propRef.Instance,
                        contract,
                        State,
                        isAnnotatedOverride: isPropAnnotated);
                    return true;
                }

                break;

            case IFieldReferenceOperation fieldRef:
                if (LifetimeContractSemantics.TryGetBorrowSpec(fieldRef.Field, out var fieldBorrow))
                {
                    created = BorrowLifetimeBinder.CreateBorrowObject(
                        targetSymbol,
                        creationLocation,
                        fieldRef.Field,
                        fieldBorrow,
                        method: null,
                        [],
                        fieldRef.Instance,
                        contract,
                        State);
                    return true;
                }

                if (ShouldDefaultFieldReadToBorrow(fieldRef)
                    && LifetimeDefaults.TryGetDefaultFieldBorrowSpec(
                        fieldRef.Field,
                        contract,
                        out var defaultFieldBorrow,
                        out var isFieldAnnotated))
                {
                    created = BorrowLifetimeBinder.CreateBorrowObject(
                        targetSymbol,
                        creationLocation,
                        fieldRef.Field,
                        defaultFieldBorrow,
                        method: null,
                        [],
                        fieldRef.Instance,
                        contract,
                        State,
                        isAnnotatedOverride: isFieldAnnotated);
                    return true;
                }

                break;

            case IFlowCaptureReferenceOperation captureRef:
                var origins = State.GetCaptureOrigins(captureRef.Id);
                if (origins.Count > 1)
                {
                    var anyOwned = false;
                    var anyAnnotated = false;
                    foreach (var origin in origins)
                    {
                        if (TryInspectOwnedCreation(origin, out var isOriginAnnotated))
                        {
                            anyOwned = true;
                            anyAnnotated |= isOriginAnnotated;
                        }
                    }

                    if (anyOwned)
                    {
                        created = State.Create(
                            targetSymbol,
                            creationLocation,
                            isUsing,
                            isBorrowed: false,
                            isStaticBorrow: false,
                            isFromAnnotatedOrBuiltIn: anyAnnotated);
                        return true;
                    }
                }

                break;
        }

        created = null!;
        return false;
    }

    private void CheckDiscardedResourceCreation(IOperation expression)
    {
        switch (State.Resolve(expression))
        {
            case IObjectCreationOperation creation when creation.Type is not null
                && LifetimeDefaults.IsResourceType(creation.Type, contract):
                if (mode != LifetimeAnalysisMode.AnnotatedOnly || LifetimeDefaults.HasInstanceReleaseMethod(creation.Type))
                {
                    _diagnostics.ReportUnreleasedLocation(creation.Syntax.GetLocation(), creation.Type.Name);
                }

                break;

            case IInvocationOperation invocation when LifetimeContractSemantics.IsReturnOwned(invocation.TargetMethod, contract):
                if (mode != LifetimeAnalysisMode.AnnotatedOnly
                    || LifetimeContractSemantics.HasOwnedAttribute(invocation.TargetMethod)
                    || BuiltInContracts.IsBuiltInRentMethod(invocation.TargetMethod)
                    || LifetimeDefaults.HasInstanceReleaseMethod(invocation.TargetMethod.ReturnType))
                {
                    _diagnostics.ReportUnreleasedLocation(invocation.Syntax.GetLocation(), invocation.TargetMethod.Name);
                }

                break;
        }
    }

    private bool TryInspectOwnedCreation(IOperation origin, out bool isAnnotated)
    {
        var resolved = State.Resolve(origin);
        if (resolved is IObjectCreationOperation creation
            && creation.Type is not null
            && LifetimeDefaults.IsResourceType(creation.Type, contract))
        {
            isAnnotated = LifetimeDefaults.HasInstanceReleaseMethod(creation.Type);
            return true;
        }

        if (resolved is IInvocationOperation invocation
            && LifetimeContractSemantics.IsReturnOwned(invocation.TargetMethod, contract))
        {
            isAnnotated = LifetimeContractSemantics.HasOwnedAttribute(invocation.TargetMethod)
                || BuiltInContracts.IsBuiltInRentMethod(invocation.TargetMethod)
                || LifetimeDefaults.HasInstanceReleaseMethod(invocation.TargetMethod.ReturnType);
            return true;
        }

        isAnnotated = false;
        return false;
    }

    private void ReportDirectBorrowedRelease(IInvocationOperation operation)
    {
        switch (State.Resolve(operation.Instance))
        {
            case IInvocationOperation inv
                when LifetimeContractSemantics.TryGetEffectiveBorrowSpec(inv.TargetMethod, contract, out _, out var isInvAnnotated)
                    && (mode != LifetimeAnalysisMode.AnnotatedOnly || isInvAnnotated):
                _diagnostics.ReportRelease(
                    LifetimeTransitionResultType.BORROWED,
                    operation.Syntax.GetLocation(),
                    inv.TargetMethod.Name,
                    inv.Syntax.GetLocation());
                break;

            case IPropertyReferenceOperation propRef
                when LifetimeContractSemantics.TryGetBorrowSpec(propRef.Property, out _)
                    || (!LifetimeContractSemantics.IsOwnedProperty(propRef.Property)
                        && !LifetimeOperationHelpers.IsCurrentInstanceReference(propRef.Instance, owningMethod?.ContainingType)
                        && LifetimeContractSemantics.TryGetEffectiveBorrowSpec(propRef.Property, contract, out _, out var isPropAnnotated)
                        && (mode != LifetimeAnalysisMode.AnnotatedOnly || isPropAnnotated)):
                _diagnostics.ReportRelease(
                    LifetimeTransitionResultType.BORROWED,
                    operation.Syntax.GetLocation(),
                    propRef.Property.Name,
                    propRef.Syntax.GetLocation());
                break;

            case IFieldReferenceOperation fieldRef
                when LifetimeContractSemantics.IsBorrowedField(fieldRef.Field)
                    || (ShouldDefaultFieldReadToBorrow(fieldRef)
                        && LifetimeDefaults.TryGetDefaultFieldBorrowSpec(fieldRef.Field, contract, out _, out var isFieldAnnotated)
                        && (mode != LifetimeAnalysisMode.AnnotatedOnly || isFieldAnnotated)):
                _diagnostics.ReportRelease(
                    LifetimeTransitionResultType.BORROWED,
                    operation.Syntax.GetLocation(),
                    fieldRef.Field.Name,
                    fieldRef.Syntax.GetLocation());
                break;
        }
    }

    private bool ShouldSuppressSelfPropertyBorrow(IPropertyReferenceOperation propRef)
    {
        // Keep internal `this.Prop` reads inside the owning type unborrowed so Dispose() can release owned/auto properties directly.
        return !propRef.Property.IsStatic
            && !LifetimeContractSemantics.HasBorrowAttribute(propRef.Property)
            && !LifetimeDefaults.TryGetTypeBorrowSpec(propRef.Property.Type, out _)
            && LifetimeOperationHelpers.IsCurrentInstanceReference(propRef.Instance, owningMethod?.ContainingType)
            && (LifetimeContractSemantics.IsOwnedProperty(propRef.Property) || LifetimeDefaults.IsAutoProperty(propRef.Property));
    }

    private bool ShouldDefaultFieldReadToBorrow(IFieldReferenceOperation fieldRef)
    {
        // Never default `this._field` reads inside the owning type to [Borrow], so patterns like `if (_s is { } s) s.Dispose();` work.
        return fieldRef.Field.IsStatic
            || !LifetimeOperationHelpers.IsCurrentInstanceReference(fieldRef.Instance, owningMethod?.ContainingType);
    }

    private bool TryResolveAssignedBorrow(
        IOperation value,
        IPropertySymbol? prop,
        IFieldSymbol? field,
        out LifetimeObject resolved)
    {
        if (State.TryResolveLifetimeObject(value, out resolved))
        {
            return true;
        }

        var targetSym = (ISymbol?)prop ?? field;
        return targetSym is not null
            && TryCreateFromExpression(targetSym, value, value.Syntax.GetLocation(), isUsing: false, out resolved);
    }
}