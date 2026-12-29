// -----------------------------------------------------------------------
// <copyright file="ConstOperationWalker.Contracts.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using TedToolkit.Annotations.Analyzer.Const.Contracts;

namespace TedToolkit.Annotations.Analyzer.Const.Flow;

internal sealed partial class ConstOperationWalker
{
    private void AnalyzeMutationTarget(IOperation target)
    {
        if (target is ITupleOperation tuple)
        {
            foreach (var element in tuple.Elements)
            {
                AnalyzeMutationTarget(element);
            }

            return;
        }

        foreach (var mutationTarget in GetDirectMutationTargets(target).Distinct())
        {
            if (mutationTarget.RequiresReferenceBoundary
                || !TryGetProtectedDepths(in mutationTarget, out var protectedDepths)
                || !ConstDepthMask.IsDepthProtected(protectedDepths, mutationTarget.Depth)
                || IsFieldInitializationContext(in mutationTarget, target)
                || IsBackingFieldPropertyInitialization(target))
            {
                continue;
            }

            reportDiagnostic?.Invoke(Diagnostic.Create(
                ConstMutationAnalyzer.MutationNotAllowed,
                target.Syntax.GetLocation(),
                ConstDepthMask.ClampMutationDepth(mutationTarget.Depth),
                mutationTarget.Symbol.Name));
        }
    }

    private bool IsProtectedMutationTarget(IOperation target)
    {
        return GetDirectMutationTargets(target).Any(mutationTarget =>
            !mutationTarget.RequiresReferenceBoundary
            && TryGetProtectedDepths(in mutationTarget, out var protectedDepths)
            && ConstDepthMask.IsDepthProtected(protectedDepths, mutationTarget.Depth)
            && !IsFieldInitializationContext(in mutationTarget, target)
            && !IsBackingFieldPropertyInitialization(target));
    }

    private bool IsFieldInitializationContext(in ConstMutationTarget mutationTarget, IOperation target)
    {
        if (mutationTarget.IsReturnValue
            || mutationTarget.Symbol is not IFieldSymbol field
            || ConstDepthMask.ClampMutationDepth(mutationTarget.Depth) != 0)
        {
            return false;
        }

        if (SymbolEqualityComparer.Default.Equals(owningSymbol, field))
        {
            return true;
        }

        if (owningSymbol is not IMethodSymbol method
            || !SymbolEqualityComparer.Default.Equals(method.ContainingType, field.ContainingType))
        {
            return false;
        }

        if (field.IsStatic)
        {
            return method.MethodKind == MethodKind.StaticConstructor
                   && UnwrapConversion(target) is IFieldReferenceOperation { Field: var writtenField, }
                   && SymbolEqualityComparer.Default.Equals(writtenField, field);
        }

        return method.MethodKind == MethodKind.Constructor
               && UnwrapConversion(target) is IFieldReferenceOperation
               {
                   Field: var writtenInstanceField,
                   Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance, },
               }

               && SymbolEqualityComparer.Default.Equals(writtenInstanceField, field);
    }

    private bool IsBackingFieldPropertyInitialization(IOperation target)
    {
        if (target.Syntax.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.AssignmentExpressionSyntax
            {
                Parent: Microsoft.CodeAnalysis.CSharp.Syntax.InitializerExpressionSyntax,
            })
        {
            return true;
        }

        return UnwrapConversion(target) switch
        {
            IFieldReferenceOperation { Field: var field, } =>
                field.IsImplicitlyDeclared
                && field.AssociatedSymbol is IPropertySymbol associatedProperty
                && SymbolEqualityComparer.Default.Equals(owningSymbol, associatedProperty),
            IPropertyReferenceOperation { Property: var property, } =>
                SymbolEqualityComparer.Default.Equals(owningSymbol, property),
            _ => false,
        };
    }

    private ImmutableArray<ConstMutationTarget> GetDirectMutationTargets(IOperation target)
    {
        return target switch
        {
            ILocalReferenceOperation { Local.RefKind: RefKind.None, } localReference =>
                ImmutableArray.Create(new ConstMutationTarget(localReference.Local, 0)),
            IParameterReferenceOperation { Parameter.RefKind: RefKind.None, } parameterReference =>
                ImmutableArray.Create(new ConstMutationTarget(parameterReference.Parameter, 0)),
            _ => ResolveTargets(target),
        };
    }

    private void AnalyzeInvocationContracts(IInvocationOperation invocation)
    {
        if ((ConstBuiltInContracts.IsMutableViewFactory(invocation.TargetMethod)
             || ConstBuiltInContracts.IsMutableViewSliceOrSpanAccessor(invocation.TargetMethod))
            && IsConvertedToReadOnlyView(invocation))
        {
            return;
        }

        if (invocation.TargetMethod.MethodKind != MethodKind.DelegateInvoke)
        {
            if (invocation.Instance is { } instance)
            {
                AnalyzeCallContract(
                    invocation.TargetMethod,
                    instance,
                    invocation.Syntax.GetLocation(),
                    isReceiver: true);
            }
            else if (invocation.TargetMethod.IsStatic && IsStaticMemberOfOwningType(invocation.TargetMethod))
            {
                AnalyzeStaticStateCallContract(invocation.TargetMethod, invocation.Syntax.GetLocation());
            }
        }

        foreach (var argument in invocation.Arguments)
        {
            if (argument.Parameter is not { } parameter
                || parameter.RefKind is RefKind.Ref or RefKind.Out)
            {
                continue;
            }

            AnalyzeCallContract(
                parameter,
                argument.Value,
                argument.Syntax.GetLocation(),
                isReceiver: false,
                invocation.TargetMethod);
        }
    }

    private void PropagateReadOnlyLookupOutAliases(IInvocationOperation invocation)
    {
        if (invocation.Instance is not { } instance
            || !ConstBuiltInContracts.IsReadOnlyLookupWithOutParam(invocation.TargetMethod, out var outOrdinal))
        {
            return;
        }

        var outArg = invocation.Arguments.FirstOrDefault(arg => arg.Parameter?.Ordinal == outOrdinal);
        if (outArg is null)
        {
            return;
        }

        var targetOp = outArg.Value;
        if (targetOp is IDeclarationExpressionOperation declaration)
        {
            targetOp = declaration.ChildOperations.SingleOrDefault() ?? targetOp;
        }

        var variable = TryGetAssignableVariable(targetOp);
        if (variable is null || GetRefKind(variable) != RefKind.None)
        {
            return;
        }

        var elementTargets = ApplyPath(
            ResolveTargets(instance),
            1,
            instance.Type?.IsReferenceType == true);
        var boundTargets = ApplyValueCopyBoundary(
            outArg.Parameter?.Type,
            RefKind.None,
            elementTargets);
        State.MergeAliases(variable, boundTargets);
    }

    private void AnalyzeUnsafeReadOnlyReferences(IInvocationOperation invocation)
    {
        var isUnsafeApi = invocation.TargetMethod.ContainingType?.ToDisplayString()
            == "System.Runtime.CompilerServices.Unsafe";
        if (!isUnsafeApi && !invocation.TargetMethod.IsExtern)
        {
            return;
        }

        foreach (var argument in invocation.Arguments.Where(argument => argument.Parameter?.RefKind == RefKind.In))
        {
            AnalyzeMutationTarget(argument.Value);
        }
    }

    private void AnalyzeCallContract(
        ISymbol calledContract,
        IOperation value,
        Location location,
        bool isReceiver,
        IMethodSymbol? calledMethod = null)
    {
        calledMethod ??= (IMethodSymbol)calledContract;
        var availableDepths = GetAvailableDepths(calledContract);

        var targets = isReceiver ? ResolveTargets(value) : ResolveTargetsWithMemberEscape(value);
        foreach (var target in targets.Distinct())
        {
            if (!TryGetProtectedDepths(in target, out var protectedDepths))
            {
                continue;
            }

            var requiredDepths = GetRequiredCallDepths(
                protectedDepths,
                target,
                isReceiver);
            if (requiredDepths == 0 || (availableDepths & requiredDepths) == requiredDepths)
            {
                continue;
            }

            if (!isReceiver
                && calledContract is IParameterSymbol arrayCopyParam
                && ConstBuiltInContracts.IsArrayCopySourceParameter(calledMethod, arrayCopyParam))
            {
                if (UnwrapConversion(value).Type is IArrayTypeSymbol copySourceArr
                    && ConstBuiltInContracts.IsDeeplyImmutableType(copySourceArr.ElementType))
                {
                    continue;
                }

                if ((requiredDepths & ~3U) != 0)
                {
                    reportDiagnostic?.Invoke(Diagnostic.Create(
                        ConstMutationAnalyzer.ConstEscapeNotAllowed,
                        location,
                        target.Symbol.Name,
                        calledMethod.Name));
                }

                continue;
            }

            if (isReceiver && ConstBuiltInContracts.IsMutableViewSliceOrSpanAccessor(calledMethod))
            {
                reportDiagnostic?.Invoke(Diagnostic.Create(
                    ConstMutationAnalyzer.ConstEscapeNotAllowed,
                    location,
                    target.Symbol.Name,
                    calledMethod.Name));
                continue;
            }

            if (!isReceiver
                && calledContract is IParameterSymbol materializerParam
                && ConstBuiltInContracts.IsLinqMutableMaterializer(calledMethod, materializerParam))
            {
                reportDiagnostic?.Invoke(Diagnostic.Create(
                    ConstMutationAnalyzer.ConstEscapeNotAllowed,
                    location,
                    target.Symbol.Name,
                    calledMethod.Name));
                continue;
            }

            if (isReceiver
                && ConstBuiltInContracts.IsMutableCopyReceiverMethod(calledMethod))
            {
                if (calledMethod.ContainingType?.SpecialType == SpecialType.System_Array
                    && UnwrapConversion(value).Type is IArrayTypeSymbol receiverArr
                    && ConstBuiltInContracts.IsDeeplyImmutableType(receiverArr.ElementType))
                {
                    continue;
                }

                reportDiagnostic?.Invoke(Diagnostic.Create(
                    ConstMutationAnalyzer.ConstEscapeNotAllowed,
                    location,
                    target.Symbol.Name,
                    calledMethod.Name));
                continue;
            }

            if (!isReceiver
                && ConstBuiltInContracts.IsMutableViewFactory(calledMethod)
                && (requiredDepths & 2U) != 0)
            {
                reportDiagnostic?.Invoke(Diagnostic.Create(
                    ConstMutationAnalyzer.ConstEscapeNotAllowed,
                    location,
                    target.Symbol.Name,
                    calledMethod.ContainingType?.Name ?? calledMethod.Name));
                continue;
            }

            if (!isReceiver
                && calledContract is IParameterSymbol insertedParameter
                && ConstBuiltInContracts.IsKnownContainerElementInsertion(calledMethod, insertedParameter))
            {
                reportDiagnostic?.Invoke(Diagnostic.Create(
                    ConstMutationAnalyzer.ConstEscapeNotAllowed,
                    location,
                    target.Symbol.Name,
                    calledMethod.ContainingType?.Name ?? calledMethod.Name));
                continue;
            }

            if (isReceiver
                && ConstBuiltInContracts.IsKnownMutatingReceiverMethod(calledMethod)
                && (requiredDepths & 1U) != 0)
            {
                reportDiagnostic?.Invoke(Diagnostic.Create(
                    ConstMutationAnalyzer.MutationNotAllowed,
                    location,
                    ConstDepthMask.ClampMutationDepth(target.Depth + 1),
                    target.Symbol.Name));
                continue;
            }

            if (!isReceiver
                && calledContract is IParameterSymbol calledParameter
                && ConstBuiltInContracts.IsKnownMutatingParameter(calledMethod, calledParameter)
                && (requiredDepths & 2U) != 0)
            {
                reportDiagnostic?.Invoke(Diagnostic.Create(
                    ConstMutationAnalyzer.MutationNotAllowed,
                    location,
                    ConstDepthMask.ClampMutationDepth(target.Depth + 1),
                    target.Symbol.Name));
                continue;
            }

            ReportIncompatibleCall(calledMethod, location, target.Symbol.Name);
        }
    }

    private void ReportIncompatibleCall(IMethodSymbol calledMethod, Location location, string targetName)
    {
        var isInSource = calledMethod.Locations.Any(candidate => candidate.IsInSource);
        if (!isInSource && mode == ConstAnalysisMode.AnnotatedOnly)
        {
            return;
        }

        var descriptor = isInSource
            ? ConstMutationAnalyzer.SourceCallRequiresConst
            : ConstMutationAnalyzer.ExternalCallRequiresConst;
        reportDiagnostic?.Invoke(Diagnostic.Create(
            descriptor,
            location,
            calledMethod.Name,
            targetName));
    }

    private void AnalyzeDynamicInvocationReceiver(IOperation dynInstance, Location location, string memberName)
    {
        if (mode == ConstAnalysisMode.AnnotatedOnly)
        {
            return;
        }

        foreach (var target in ResolveTargets(dynInstance).Distinct())
        {
            if (!TryGetProtectedDepths(in target, out var protectedDepths))
            {
                continue;
            }

            var requiredDepths = GetRequiredCallDepths(protectedDepths, in target, isReceiver: true);
            if (requiredDepths == 0)
            {
                continue;
            }

            reportDiagnostic?.Invoke(Diagnostic.Create(
                ConstMutationAnalyzer.ExternalCallRequiresConst,
                location,
                memberName,
                target.Symbol.Name));
        }
    }

    private void PropagateElementCallbackContracts(IInvocationOperation invocation)
    {
        if (!ConstBuiltInContracts.TryGetElementCallbackInfo(
                invocation.TargetMethod,
                out var isReceiverSource,
                out var elementParamOrdinal))
        {
            return;
        }

        var sourceExpr = isReceiverSource
            ? invocation.Instance
            : invocation.Arguments.FirstOrDefault(arg => arg.Parameter?.Ordinal == 0)?.Value;
        if (sourceExpr is null)
        {
            return;
        }

        var sourceTargets = ResolveTargets(sourceExpr);
        if (sourceTargets.IsEmpty)
        {
            return;
        }

        var elementTargets = ApplyPath(sourceTargets, 1, sourceExpr.Type?.IsReferenceType == true);
        foreach (var argument in invocation.Arguments)
        {
            var unwrappedArg = UnwrapConversion(argument.Value);
            if (unwrappedArg is not IDelegateCreationOperation delegateCreation)
            {
                if (argument.Parameter?.Type is INamedTypeSymbol
                    {
                        TypeKind: TypeKind.Delegate,
                        DelegateInvokeMethod: { } invokeMethod,
                    })
                {
                    CheckCallbackParameterCompatibility(
                        invokeMethod,
                        elementParamOrdinal,
                        elementTargets,
                        argument.Syntax.GetLocation());
                }

                continue;
            }

            if (delegateCreation.Target is IFlowAnonymousFunctionOperation anon)
            {
                if (anonymousFunctionBindings is null)
                {
                    continue;
                }

                var parameters = anon.Symbol.Parameters;
                var effectiveOrdinal = Math.Min(elementParamOrdinal, parameters.Length - 1);
                if (effectiveOrdinal < 0)
                {
                    continue;
                }

                var elementParam = parameters[effectiveOrdinal];
                var boundTargets = ApplyValueCopyBoundary(elementParam.Type, elementParam.RefKind, elementTargets);
                if (!anonymousFunctionBindings.TryGetValue(anon, out var list))
                {
                    list = [];
                    anonymousFunctionBindings.Add(anon, list);
                }

                list.Add((elementParam, boundTargets));
            }
            else if (delegateCreation.Target is IMethodReferenceOperation { Method: var callback, })
            {
                CheckCallbackParameterCompatibility(
                    callback,
                    elementParamOrdinal,
                    elementTargets,
                    argument.Syntax.GetLocation());
            }
        }
    }

    private void CheckCallbackParameterCompatibility(
        IMethodSymbol callback,
        int elementParamOrdinal,
        in ImmutableArray<ConstMutationTarget> elementTargets,
        Location location)
    {
        var parameters = callback.Parameters;
        var effectiveOrdinal = Math.Min(elementParamOrdinal, parameters.Length - 1);
        if (effectiveOrdinal < 0)
        {
            return;
        }

        var elementParam = parameters[effectiveOrdinal];
        var availableDepths = GetAvailableDepths(elementParam);
        foreach (var target in elementTargets.Distinct())
        {
            if (!TryGetProtectedDepths(in target, out var protectedDepths))
            {
                continue;
            }

            var requiredDepths = GetRequiredCallDepths(protectedDepths, in target, isReceiver: false);
            if (requiredDepths == 0 || (availableDepths & requiredDepths) == requiredDepths)
            {
                continue;
            }

            ReportIncompatibleCall(callback, location, target.Symbol.Name);
        }
    }

    private void AnalyzePropertyAccessorContract(IOperation operation, bool isSetter)
    {
        if (UnwrapConversion(operation) is not IPropertyReferenceOperation propertyReference
            || (isSetter ? propertyReference.Property.SetMethod : propertyReference.Property.GetMethod) is not { } accessor)
        {
            return;
        }

        if (isSetter
            && (IsProtectedMutationTarget(propertyReference) || IsBackingFieldPropertyInitialization(propertyReference)))
        {
            return;
        }

        if (!isSetter
            && propertyReference.Property.Name == "Span"
            && ConstBuiltInContracts.IsReadOnlySpanOrMemoryType(propertyReference.Instance?.Type))
        {
            return;
        }

        if (!isSetter
            && ConstBuiltInContracts.IsMutableViewSliceOrSpanAccessor(accessor)
            && propertyReference.Instance is { } sliceInstance)
        {
            if (!IsConvertedToReadOnlyView(propertyReference))
            {
                AnalyzeMutableSubViewEscape(sliceInstance, propertyReference.Syntax.GetLocation(), accessor.Name);
            }

            return;
        }

        var location = propertyReference.Syntax.GetLocation();
        if (propertyReference.Instance is { } instance)
        {
            AnalyzeCallContract(accessor, instance, location, isReceiver: true);
        }
        else if (propertyReference.Property.IsStatic && IsStaticMemberOfOwningType(propertyReference.Property))
        {
            AnalyzeStaticStateCallContract(accessor, location);
        }
    }

    private void AnalyzeStaticStateCallContract(IMethodSymbol calledMethod, Location location)
    {
        if (!TryGetProtectedDepths(owningSymbol, out var requiredDepths)
            || requiredDepths == 0
            || (GetAvailableDepths(calledMethod) & requiredDepths) == requiredDepths)
        {
            return;
        }

        ReportIncompatibleCall(calledMethod, location, owningSymbol.Name);
    }

    private uint GetAvailableDepths(ISymbol calledContract)
    {
        uint depths = 0;
        if (TryGetAccessorDepths(calledContract, includeDefaultPropertyContracts: true, out var accessorDepths))
        {
            depths = accessorDepths;
        }
        else if (ConstContractResolver.TryGetConstDepths(calledContract, out var resolvedDepths))
        {
            depths = resolvedDepths;
        }

        depths |= ConstBuiltInContracts.GetBuiltInAvailableDepths(calledContract);

        if (mode != ConstAnalysisMode.AnnotatedOnly
            && !ConstContractResolver.HasDirectConstAttribute(calledContract)
            && !ConstContractResolver.IsMarkedMutable(calledContract))
        {
            if (calledContract is IParameterSymbol contractParam
                && (contractParam.RefKind is RefKind.In or RefKind.RefReadOnlyParameter
                    || ConstBuiltInContracts.IsStandardReadOnlyObjectParameter(contractParam)))
            {
                depths |= uint.MaxValue;
            }
            else if (calledContract is IMethodSymbol contractMethod
                     && ConstBuiltInContracts.IsStandardReadOnlyObjectMethod(contractMethod))
            {
                depths |= uint.MaxValue;
            }
        }

        if (ConstContractResolver.GetExtensionReceiverParameter(calledContract) is { } extReceiver
            && ConstContractResolver.TryGetConstDepths(extReceiver, out var extReceiverDepths))
        {
            depths |= ConstDepthMask.ShiftRightSaturating(extReceiverDepths, 1);
        }

        return depths;
    }

    private static uint GetRequiredCallDepths(
        uint protectedDepths,
        in ConstMutationTarget target,
        bool isReceiver)
    {
        uint requiredDepths;
        if (isReceiver)
        {
            requiredDepths = ConstDepthMask.ShiftRightSaturating(protectedDepths, target.Depth + 1);
        }
        else if (target.Depth < 0)
        {
            requiredDepths = ConstDepthMask.ShiftLeftSaturating(protectedDepths, -target.Depth);
        }
        else
        {
            requiredDepths = ConstDepthMask.ShiftRightSaturating(protectedDepths, target.Depth) & ~1U;
        }

        if (target.RequiresReferenceBoundary)
        {
            requiredDepths &= isReceiver ? ~1U : ~3U;
        }

        return requiredDepths;
    }

    private static bool IsConvertedToReadOnlyView(IOperation operation)
    {
        var current = operation.Parent;
        while (current is IParenthesizedOperation)
        {
            current = current.Parent;
        }

        return current is IConversionOperation conversion
               && ConstBuiltInContracts.IsReadOnlySpanOrMemoryType(conversion.Type);
    }
}