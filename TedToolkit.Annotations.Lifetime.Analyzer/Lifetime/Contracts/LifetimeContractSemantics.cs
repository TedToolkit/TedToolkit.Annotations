// -----------------------------------------------------------------------
// <copyright file="LifetimeContractSemantics.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace TedToolkit.Annotations.Analyzer.Lifetime.Contracts;

/// <summary>
/// Interprets <c>[Owned]</c>, <c>[Borrow]</c>, <c>[Release]</c>, and built-in BCL contracts.
/// </summary>
internal static class LifetimeContractSemantics
{
    /// <summary>
    /// Gets or performs OWNED_ATTRIBUTE_NAME.
    /// </summary>
    internal const string OWNED_ATTRIBUTE_NAME = "TedToolkit.Annotations.Lifetime.OwnedAttribute";

    /// <summary>
    /// Gets or performs BORROW_ATTRIBUTE_NAME.
    /// </summary>
    internal const string BORROW_ATTRIBUTE_NAME = "TedToolkit.Annotations.Lifetime.BorrowAttribute";

    /// <summary>
    /// Gets or performs RELEASE_ATTRIBUTE_NAME.
    /// </summary>
    internal const string RELEASE_ATTRIBUTE_NAME = "TedToolkit.Annotations.Lifetime.ReleaseAttribute";

    /// <summary>
    /// Represents a parsed <c>[Owned]</c> contract.
    /// </summary>
    /// <param name="hasReturnCondition">The hasReturnCondition.</param>
    /// <param name="returnValue">The returnValue.</param>
    /// <param name="conditionParameter">The conditionParameter.</param>
    /// <param name="expectedValue">The expectedValue.</param>
    /// <param name="releasedBy">The releasedBy.</param>
    internal readonly struct OwnedSpec(
        bool hasReturnCondition,
        bool returnValue,
        string? conditionParameter,
        bool expectedValue,
        string? releasedBy)
    {
        /// <summary>
        /// Gets or performs HasReturnCondition.
        /// </summary>
        internal bool HasReturnCondition { get; } = hasReturnCondition;

        /// <summary>
        /// Gets or performs ReturnValue.
        /// </summary>
        internal bool ReturnValue { get; } = returnValue;

        /// <summary>
        /// Gets or performs ConditionParameter.
        /// </summary>
        internal string? ConditionParameter { get; } = conditionParameter;

        /// <summary>
        /// Gets or performs ExpectedValue.
        /// </summary>
        internal bool ExpectedValue { get; } = expectedValue;

        /// <summary>
        /// Gets or performs ReleasedBy.
        /// </summary>
        internal string? ReleasedBy { get; } = releasedBy;

        /// <summary>
        /// Gets or performs IsConditional.
        /// </summary>
        internal bool IsConditional
        {
            get
            {
                return HasReturnCondition || ConditionParameter is not null;
            }
        }
    }

    /// <summary>
    /// Represents a parsed <c>[Borrow]</c> contract.
    /// </summary>
    /// <param name="isStatic">Whether the borrow has a static lifetime.</param>
    /// <param name="includeThis">Whether an instance member also borrows from <see langword="this"/>.</param>
    internal readonly struct BorrowSpec(bool isStatic, bool includeThis)
    {
        /// <summary>
        /// Gets a value indicating whether the borrow has a static lifetime.
        /// </summary>
        internal bool IsStatic { get; } = isStatic;

        /// <summary>
        /// Gets a value indicating whether the borrow also binds to <see langword="this"/>.
        /// </summary>
        internal bool IncludeThis { get; } = includeThis;
    }

    /// <summary>
    /// Gets or performs HasOwnedAttribute.
    /// </summary>
    /// <param name="symbol">The symbol.</param>
    /// <returns>The result.</returns>
    internal static bool HasOwnedAttribute(ISymbol symbol)
    {
        return TryGetOwnedSpec(symbol, out _);
    }

    /// <summary>
    /// Gets or performs HasBorrowAttribute.
    /// </summary>
    /// <param name="symbol">The symbol.</param>
    /// <returns>The result.</returns>
    internal static bool HasBorrowAttribute(ISymbol symbol)
    {
        return TryGetBorrowSpec(symbol, out _);
    }

    /// <summary>
    /// Gets or performs HasReleaseAttribute.
    /// </summary>
    /// <param name="symbol">The symbol.</param>
    /// <returns>The result.</returns>
    internal static bool HasReleaseAttribute(ISymbol symbol)
    {
        return GetContractAttributes(symbol).Any(IsReleaseAttribute);
    }

    /// <summary>
    /// Gets or performs TryGetOwnedSpec.
    /// </summary>
    /// <param name="symbol">The symbol.</param>
    /// <param name="spec">The spec.</param>
    /// <returns>The result.</returns>
    internal static bool TryGetOwnedSpec(ISymbol symbol, out OwnedSpec spec)
    {
        var attrs = symbol is IMethodSymbol method
            ? GetReturnAttributes(method)
            : GetContractAttributes(symbol);
        foreach (var attr in attrs)
        {
            if (IsOwnedAttribute(attr))
            {
                spec = ParseOwnedAttribute(attr);
                return true;
            }
        }

        if (symbol is IParameterSymbol parameter
            && BuiltInContracts.TryGetLeaveOpenStreamCondition(parameter, out var condParam, out var expected))
        {
            spec = new(false, false, condParam, expected, null);
            return true;
        }

        if (symbol is IMethodSymbol builtInMethod && BuiltInContracts.IsBuiltInRentMethod(builtInMethod))
        {
            spec = new(false, false, null, false, "Return");
            return true;
        }

        spec = default;
        return false;
    }

    /// <summary>
    /// Resolves an <c>[Owned]</c> contract including convention-based defaults (<c>Try*</c> and <c>leaveOpen</c>).
    /// </summary>
    /// <param name="symbol">The symbol.</param>
    /// <param name="contract">The disposal contract.</param>
    /// <param name="spec">The resolved specification.</param>
    /// <param name="isExplicitOrBuiltIn">Whether the contract comes from an explicit attribute, built-in rule, or <c>[Release]</c> type.</param>
    /// <returns>The result.</returns>
    internal static bool TryGetEffectiveOwnedSpec(
        ISymbol symbol,
        DisposableContract contract,
        out OwnedSpec spec,
        out bool isExplicitOrBuiltIn)
    {
        if (TryGetOwnedSpec(symbol, out spec))
        {
            isExplicitOrBuiltIn = true;
            return true;
        }

        if (symbol is IParameterSymbol parameter
            && !HasBorrowAttribute(parameter)
            && !HasReleaseAttribute(parameter)
            && !BuiltInContracts.IsBuiltInBorrowedOutParameter(parameter))
        {
            if (LifetimeDefaults.TryGetDefaultTryOutOwnedSpec(parameter, contract, out spec))
            {
                isExplicitOrBuiltIn = LifetimeDefaults.HasInstanceReleaseMethod(parameter.Type);
                return true;
            }

            if (LifetimeDefaults.TryGetDefaultLeaveOpenCondition(parameter, contract, out var condParam, out var expected))
            {
                spec = new(false, false, condParam, expected, null);
                isExplicitOrBuiltIn = LifetimeDefaults.HasInstanceReleaseMethod(parameter.Type);
                return true;
            }
        }

        isExplicitOrBuiltIn = false;
        spec = default;
        return false;
    }

    /// <summary>
    /// Gets or performs TryGetBorrowSpec.
    /// </summary>
    /// <param name="symbol">The symbol.</param>
    /// <param name="spec">The spec.</param>
    /// <returns>The result.</returns>
    internal static bool TryGetBorrowSpec(ISymbol symbol, out BorrowSpec spec)
    {
        var attrs = symbol is IMethodSymbol method
            ? GetReturnAttributes(method)
            : GetContractAttributes(symbol);
        foreach (var attr in attrs)
        {
            if (IsBorrowAttribute(attr))
            {
                spec = ParseBorrowAttribute(attr);
                return true;
            }
        }

        if (BuiltInContracts.IsStaticSentinelMember(symbol))
        {
            spec = new(isStatic: true, includeThis: false);
            return true;
        }

        if (BuiltInContracts.IsBuiltInThisBorrow(symbol))
        {
            spec = new(isStatic: false, includeThis: true);
            return true;
        }

        if (symbol is IParameterSymbol parameter && BuiltInContracts.IsBuiltInBorrowedOutParameter(parameter))
        {
            spec = new(isStatic: false, includeThis: true);
            return true;
        }

        spec = default;
        return false;
    }

    /// <summary>
    /// Resolves a <c>[Borrow]</c> contract including type-level and default borrow semantics.
    /// </summary>
    /// <param name="symbol">The symbol.</param>
    /// <param name="contract">The disposal contract.</param>
    /// <param name="spec">The resolved borrow specification.</param>
    /// <param name="isExplicitOrTypeAnnotated">Whether the contract comes from an explicit attribute, built-in rule, type-level <c>[Borrow]</c>, or <c>[Release]</c> type.</param>
    /// <returns>The result.</returns>
    internal static bool TryGetEffectiveBorrowSpec(
        ISymbol symbol,
        DisposableContract contract,
        out BorrowSpec spec,
        out bool isExplicitOrTypeAnnotated)
    {
        if (TryGetBorrowSpec(symbol, out spec))
        {
            isExplicitOrTypeAnnotated = true;
            return true;
        }

        if (symbol is not IPropertySymbol && HasOwnedAttribute(symbol))
        {
            isExplicitOrTypeAnnotated = false;
            spec = default;
            return false;
        }

        switch (symbol)
        {
            case IMethodSymbol method:
                return LifetimeDefaults.TryGetDefaultReturnBorrowSpec(method, contract, out spec, out isExplicitOrTypeAnnotated);

            case IPropertySymbol property:
                return LifetimeDefaults.TryGetDefaultPropertyBorrowSpec(property, contract, out spec, out isExplicitOrTypeAnnotated);

            case IParameterSymbol parameter:
                return LifetimeDefaults.TryGetDefaultOutBorrowSpec(parameter, out spec, out isExplicitOrTypeAnnotated);

            default:
                isExplicitOrTypeAnnotated = false;
                spec = default;
                return false;
        }
    }

    /// <summary>
    /// Gets or performs IsReleaseMethod.
    /// </summary>
    /// <param name="method">The method.</param>
    /// <returns>The result.</returns>
    internal static bool IsReleaseMethod(IMethodSymbol method)
    {
        if (method.IsStatic || method.MethodKind != MethodKind.Ordinary)
        {
            return false;
        }

        foreach (var related in GetRelatedMethods(method))
        {
            if (related.GetAttributes().Any(IsReleaseAttribute)
                || related.OriginalDefinition.GetAttributes().Any(IsReleaseAttribute))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Gets or performs IsReleaseParameter.
    /// </summary>
    /// <param name="parameter">The parameter.</param>
    /// <returns>The result.</returns>
    internal static bool IsReleaseParameter(IParameterSymbol parameter)
    {
        return HasReleaseAttribute(parameter)
            || BuiltInContracts.IsBuiltInReleaseParameter(parameter)
            || LifetimeDefaults.IsImplicitReleasedByParameter(parameter);
    }

    /// <summary>
    /// Gets or performs IsOwnedField.
    /// </summary>
    /// <param name="field">The field.</param>
    /// <returns>The result.</returns>
    internal static bool IsOwnedField(IFieldSymbol field)
    {
        return HasOwnedAttribute(field);
    }

    /// <summary>
    /// Gets or performs IsBorrowedField.
    /// </summary>
    /// <param name="field">The field.</param>
    /// <returns>The result.</returns>
    internal static bool IsBorrowedField(IFieldSymbol field)
    {
        return HasBorrowAttribute(field);
    }

    /// <summary>
    /// Gets or performs IsOwnedProperty.
    /// </summary>
    /// <param name="property">The property.</param>
    /// <returns>The result.</returns>
    internal static bool IsOwnedProperty(IPropertySymbol property)
    {
        return HasOwnedAttribute(property);
    }

    /// <summary>
    /// Gets or performs IsReturnOwned.
    /// </summary>
    /// <param name="method">The method.</param>
    /// <param name="contract">The contract.</param>
    /// <returns>The result.</returns>
    internal static bool IsReturnOwned(IMethodSymbol method, DisposableContract contract)
    {
        if (TryGetBorrowSpec(method, out _)
            || LifetimeDefaults.TryGetTypeBorrowSpec(method.ReturnType, out _)
            || LifetimeDefaults.IsRefStructViewReturn(method, contract))
        {
            return false;
        }

        if (TryGetOwnedSpec(method, out _))
        {
            return true;
        }

        if (method.AssociatedSymbol is IPropertySymbol)
        {
            // Property getters borrow by default (even on [Owned] properties) unless explicitly marked [return: Owned].
            return false;
        }

        return LifetimeDefaults.IsResourceType(method.ReturnType, contract);
    }

    /// <summary>
    /// Gets or performs IsOutputOwned.
    /// </summary>
    /// <param name="parameter">The parameter.</param>
    /// <param name="contract">The contract.</param>
    /// <returns>The result.</returns>
    internal static bool IsOutputOwned(IParameterSymbol parameter, DisposableContract contract)
    {
        if (TryGetBorrowSpec(parameter, out _)
            || LifetimeDefaults.TryGetTypeBorrowSpec(parameter.Type, out _))
        {
            return false;
        }

        if (TryGetOwnedSpec(parameter, out _))
        {
            return true;
        }

        if (parameter.RefKind != RefKind.Out)
        {
            return false;
        }

        return LifetimeDefaults.IsResourceType(parameter.Type, contract);
    }

    /// <summary>
    /// Gets or performs IsTransferredInput.
    /// </summary>
    /// <param name="parameter">The parameter.</param>
    /// <returns>The result.</returns>
    internal static bool IsTransferredInput(IParameterSymbol parameter)
    {
        return TryGetOwnedSpec(parameter, out var spec) && !spec.IsConditional;
    }

    /// <summary>
    /// Gets or performs IsEscapingDelegateParameter.
    /// </summary>
    /// <param name="parameter">The parameter.</param>
    /// <returns>The result.</returns>
    internal static bool IsEscapingDelegateParameter(IParameterSymbol parameter)
    {
        if (HasBorrowAttribute(parameter))
        {
            return false;
        }

        return HasOwnedAttribute(parameter) || BuiltInContracts.IsBuiltInEscapingDelegateParameter(parameter);
    }

    /// <summary>
    /// Returns all non-delegate, non-<see langword="out"/> parameters of <paramref name="method"/> marked with <c>[Borrow]</c>.
    /// </summary>
    /// <param name="method">The method or constructor.</param>
    /// <returns>The borrowed input parameters.</returns>
    internal static ImmutableArray<IParameterSymbol> GetBorrowedInputParameters(IMethodSymbol method)
    {
        return method.Parameters
            .Where(p => p.RefKind != RefKind.Out && p.Type.TypeKind != TypeKind.Delegate && HasBorrowAttribute(p))
            .ToImmutableArray();
    }

    /// <summary>
    /// Gets or performs EvaluateParameterCondition.
    /// </summary>
    /// <param name="invocation">The invocation.</param>
    /// <param name="creation">The creation.</param>
    /// <param name="conditionParameterName">The conditionParameterName.</param>
    /// <param name="expectedValue">The expectedValue.</param>
    /// <param name="targetMethod">The targetMethod.</param>
    /// <returns>The result.</returns>
    internal static bool EvaluateParameterCondition(
        IInvocationOperation? invocation,
        IObjectCreationOperation? creation,
        string conditionParameterName,
        bool expectedValue,
        IMethodSymbol targetMethod)
    {
        var arguments = invocation?.Arguments ?? creation?.Arguments ?? ImmutableArray<IArgumentOperation>.Empty;
        var condParam = targetMethod.Parameters
            .FirstOrDefault(p => string.Equals(p.Name, conditionParameterName, StringComparison.Ordinal));
        if (condParam is null)
        {
            return false;
        }

        foreach (var arg in arguments)
        {
            if (SymbolEqualityComparer.Default.Equals(arg.Parameter, condParam))
            {
                if (arg.Value.ConstantValue is { HasValue: true, Value: bool val, })
                {
                    return val == expectedValue;
                }

                // Conservative fallback when argument is dynamic: only assume ownership if default was expected or false?
                // For leaveOpen (expected=false), if dynamic, conservatively treat as borrowed to avoid false move errors,
                // unless expectedValue matches default.
                return false;
            }
        }

        if (!condParam.HasExplicitDefaultValue || condParam.ExplicitDefaultValue is not bool defaultVal)
        {
            return false;
        }

        return defaultVal == expectedValue;
    }

    /// <summary>
    /// Gets or performs IsOwnedAttribute.
    /// </summary>
    /// <param name="attribute">The attribute.</param>
    /// <returns>The result.</returns>
    internal static bool IsOwnedAttribute(AttributeData attribute)
    {
        return attribute.AttributeClass?.ToDisplayString() == OWNED_ATTRIBUTE_NAME;
    }

    /// <summary>
    /// Gets or performs IsBorrowAttribute.
    /// </summary>
    /// <param name="attribute">The attribute.</param>
    /// <returns>The result.</returns>
    internal static bool IsBorrowAttribute(AttributeData attribute)
    {
        return attribute.AttributeClass?.ToDisplayString() == BORROW_ATTRIBUTE_NAME;
    }

    /// <summary>
    /// Gets or performs IsReleaseAttribute.
    /// </summary>
    /// <param name="attribute">The attribute.</param>
    /// <returns>The result.</returns>
    internal static bool IsReleaseAttribute(AttributeData attribute)
    {
        return attribute.AttributeClass?.ToDisplayString() == RELEASE_ATTRIBUTE_NAME;
    }

    /// <summary>
    /// Gets or performs IsLifetimeAttribute.
    /// </summary>
    /// <param name="attribute">The attribute.</param>
    /// <returns>The result.</returns>
    internal static bool IsLifetimeAttribute(AttributeData attribute)
    {
        return IsOwnedAttribute(attribute) || IsBorrowAttribute(attribute) || IsReleaseAttribute(attribute);
    }

    /// <summary>
    /// Gets or performs GetDirectContractAttributes.
    /// </summary>
    /// <param name="symbol">The symbol.</param>
    /// <returns>The result.</returns>
    internal static IEnumerable<AttributeData> GetDirectContractAttributes(ISymbol symbol)
    {
        return symbol is IMethodSymbol method && method.MethodKind != MethodKind.Constructor
            ? method.GetReturnTypeAttributes()
            : symbol.GetAttributes();
    }

    /// <summary>
    /// Gets or performs GetContractAttributes.
    /// </summary>
    /// <param name="symbol">The symbol.</param>
    /// <returns>The result.</returns>
    internal static IEnumerable<AttributeData> GetContractAttributes(ISymbol symbol)
    {
        foreach (var attribute in symbol.GetAttributes())
        {
            yield return attribute;
        }

        if (symbol is IParameterSymbol { ContainingSymbol: IMethodSymbol method, } parameter)
        {
            foreach (var relatedMethod in GetRelatedMethods(method).Skip(1))
            {
                if (parameter.Ordinal < relatedMethod.Parameters.Length)
                {
                    foreach (var attribute in relatedMethod.Parameters[parameter.Ordinal].GetAttributes())
                    {
                        yield return attribute;
                    }
                }
            }
        }

        if (symbol is IPropertySymbol property)
        {
            foreach (var relatedProperty in GetRelatedProperties(property).Skip(1))
            {
                foreach (var attribute in relatedProperty.GetAttributes())
                {
                    yield return attribute;
                }
            }
        }
    }

    /// <summary>
    /// Gets or performs GetReturnAttributes.
    /// </summary>
    /// <param name="method">The method.</param>
    /// <returns>The result.</returns>
    internal static IEnumerable<AttributeData> GetReturnAttributes(IMethodSymbol method)
    {
        foreach (var relatedMethod in GetRelatedMethods(method))
        {
            foreach (var attribute in relatedMethod.GetReturnTypeAttributes())
            {
                yield return attribute;
            }
        }
    }

    /// <summary>
    /// Gets or performs GetRelatedMethods.
    /// </summary>
    /// <param name="method">The method.</param>
    /// <returns>The result.</returns>
    internal static IEnumerable<IMethodSymbol> GetRelatedMethods(IMethodSymbol method)
    {
        var seen = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        for (var current = method; current is not null; current = current.OverriddenMethod)
        {
            if (seen.Add(current))
            {
                yield return current;
            }
        }

        if (method.ContainingType is null)
        {
            yield break;
        }

        foreach (var @interface in method.ContainingType.AllInterfaces)
        {
            foreach (var interfaceMethod in @interface.GetMembers().OfType<IMethodSymbol>())
            {
                var implementation = method.ContainingType.FindImplementationForInterfaceMember(interfaceMethod) as IMethodSymbol;
                if (implementation is not null
                    && IsInOverrideChain(method, implementation)
                    && seen.Add(interfaceMethod))
                {
                    yield return interfaceMethod;
                }
            }
        }
    }

    /// <summary>
    /// Gets or performs GetRelatedProperties.
    /// </summary>
    /// <param name="property">The property.</param>
    /// <returns>The result.</returns>
    internal static IEnumerable<IPropertySymbol> GetRelatedProperties(IPropertySymbol property)
    {
        var seen = new HashSet<IPropertySymbol>(SymbolEqualityComparer.Default);
        for (var current = property; current is not null; current = current.OverriddenProperty)
        {
            if (seen.Add(current))
            {
                yield return current;
            }
        }

        if (property.ContainingType is null)
        {
            yield break;
        }

        foreach (var @interface in property.ContainingType.AllInterfaces)
        {
            foreach (var interfaceProperty in @interface.GetMembers().OfType<IPropertySymbol>())
            {
                if (property.ContainingType.FindImplementationForInterfaceMember(interfaceProperty) is IPropertySymbol implementation
                    && IsInOverrideChain(property, implementation)
                    && seen.Add(interfaceProperty))
                {
                    yield return interfaceProperty;
                }
            }
        }
    }

    /// <summary>
    /// Gets or performs GetReferencedLocal.
    /// </summary>
    /// <param name="operation">The operation.</param>
    /// <returns>The result.</returns>
    internal static ILocalSymbol? GetReferencedLocal(IOperation? operation)
    {
        return operation switch
        {
            ILocalReferenceOperation localReference => localReference.Local,
            IDeclarationExpressionOperation declaration => GetReferencedLocal(declaration.Expression),
            IConditionalAccessInstanceOperation conditionalAccess =>
                GetReferencedLocal(GetConditionalAccessReceiver(conditionalAccess)),
            IConversionOperation conversion => GetReferencedLocal(conversion.Operand),
            IParenthesizedOperation parenthesized => GetReferencedLocal(parenthesized.Operand),
            _ => null,
        };
    }

    /// <summary>
    /// Gets or performs GetReferencedSymbol.
    /// </summary>
    /// <param name="operation">The operation.</param>
    /// <returns>The result.</returns>
    internal static ISymbol? GetReferencedSymbol(IOperation? operation)
    {
        return operation switch
        {
            ILocalReferenceOperation localReference => localReference.Local,
            IParameterReferenceOperation parameterReference => parameterReference.Parameter,
            IDeclarationExpressionOperation declaration => GetReferencedSymbol(declaration.Expression),
            IConditionalAccessInstanceOperation conditionalAccess =>
                GetReferencedSymbol(GetConditionalAccessReceiver(conditionalAccess)),
            IConversionOperation conversion => GetReferencedSymbol(conversion.Operand),
            IParenthesizedOperation parenthesized => GetReferencedSymbol(parenthesized.Operand),
            _ => null,
        };
    }

    /// <summary>
    /// Gets or performs GetReferencedField.
    /// </summary>
    /// <param name="operation">The operation.</param>
    /// <returns>The result.</returns>
    internal static IFieldSymbol? GetReferencedField(IOperation? operation)
    {
        return operation switch
        {
            IFieldReferenceOperation fieldReference => fieldReference.Field,
            IConditionalAccessInstanceOperation conditionalAccess =>
                GetReferencedField(GetConditionalAccessReceiver(conditionalAccess)),
            IConversionOperation conversion => GetReferencedField(conversion.Operand),
            IParenthesizedOperation parenthesized => GetReferencedField(parenthesized.Operand),
            _ => null,
        };
    }

    /// <summary>
    /// Gets or performs GetReferencedProperty.
    /// </summary>
    /// <param name="operation">The operation.</param>
    /// <returns>The result.</returns>
    internal static IPropertySymbol? GetReferencedProperty(IOperation? operation)
    {
        return operation switch
        {
            IPropertyReferenceOperation propertyReference => propertyReference.Property,
            IConditionalAccessInstanceOperation conditionalAccess =>
                GetReferencedProperty(GetConditionalAccessReceiver(conditionalAccess)),
            IConversionOperation conversion => GetReferencedProperty(conversion.Operand),
            IParenthesizedOperation parenthesized => GetReferencedProperty(parenthesized.Operand),
            _ => null,
        };
    }

    /// <summary>
    /// Gets or performs GetReferencedParameter.
    /// </summary>
    /// <param name="operation">The operation.</param>
    /// <returns>The result.</returns>
    internal static IParameterSymbol? GetReferencedParameter(IOperation? operation)
    {
        return operation switch
        {
            IParameterReferenceOperation parameterReference => parameterReference.Parameter,
            IConversionOperation conversion => GetReferencedParameter(conversion.Operand),
            IParenthesizedOperation parenthesized => GetReferencedParameter(parenthesized.Operand),
            _ => null,
        };
    }

    /// <summary>
    /// Gets or performs GetConditionalAccessReceiver.
    /// </summary>
    /// <param name="operation">The operation.</param>
    /// <returns>The result.</returns>
    internal static IOperation? GetConditionalAccessReceiver(IConditionalAccessInstanceOperation operation)
    {
        for (var current = operation.Parent; current is not null; current = current.Parent)
        {
            if (current is IConditionalAccessOperation conditionalAccess)
            {
                return conditionalAccess.Operation;
            }
        }

        return null;
    }

    /// <summary>
    /// Gets or performs IsCurrentInstanceReference.
    /// </summary>
    /// <param name="operation">The operation.</param>
    /// <param name="ownerType">The ownerType.</param>
    /// <returns>The result.</returns>
    internal static bool IsCurrentInstanceReference(IOperation? operation, INamedTypeSymbol? ownerType)
    {
        if (ownerType is null)
        {
            return false;
        }

        return operation switch
        {
            null => true,
            IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance, Type: { } type, } =>
                SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, ownerType.OriginalDefinition),
            IConversionOperation conversion => IsCurrentInstanceReference(conversion.Operand, ownerType),
            _ => false,
        };
    }

    /// <summary>
    /// Gets or performs GetIterationLocals.
    /// </summary>
    /// <param name="operation">The operation.</param>
    /// <returns>The result.</returns>
    internal static IEnumerable<ILocalSymbol> GetIterationLocals(IForEachLoopOperation operation)
    {
        foreach (var iterationLocal in operation.Locals)
        {
            yield return iterationLocal;
        }

        var loopControlLocal = GetIterationLocal(operation.LoopControlVariable);
        if (loopControlLocal is null
            || operation.Locals.Contains(loopControlLocal, SymbolEqualityComparer.Default))
        {
            yield break;
        }

        yield return loopControlLocal;
    }

    private static ILocalSymbol? GetIterationLocal(IOperation operation)
    {
        return operation is IVariableDeclaratorOperation { Symbol: ILocalSymbol local, }
            ? local
            : GetReferencedLocal(operation);
    }

    private static OwnedSpec ParseOwnedAttribute(AttributeData attr)
    {
        var hasReturnCond = false;
        var returnVal = false;
        string? condParam = null;
        var expectedVal = false;
        string? releasedBy = null;

        if (attr.ConstructorArguments.Length == 1 && attr.ConstructorArguments[0].Value is bool rv)
        {
            hasReturnCond = true;
            returnVal = rv;
        }
        else if (attr.ConstructorArguments.Length == 2
            && attr.ConstructorArguments[0].Value is string pName
            && attr.ConstructorArguments[1].Value is bool ev)
        {
            condParam = pName;
            expectedVal = ev;
        }

        foreach (var named in attr.NamedArguments)
        {
            if (named.Key == "ReleasedBy" && named.Value.Value is string rb)
            {
                releasedBy = rb;
            }
        }

        return new(hasReturnCond, returnVal, condParam, expectedVal, releasedBy);
    }

    /// <summary>
    /// Parses a <see cref="BorrowSpec"/> from a <c>[Borrow]</c> attribute.
    /// </summary>
    /// <param name="attr">The attribute data.</param>
    /// <returns>The parsed specification.</returns>
    internal static BorrowSpec ParseBorrowAttribute(AttributeData attr)
    {
        var isStatic = false;
        var includeThis = false;
        foreach (var named in attr.NamedArguments)
        {
            if (named.Key == "Static" && named.Value.Value is bool s)
            {
                isStatic = s;
            }
            else if (named.Key == "IncludeThis" && named.Value.Value is bool it)
            {
                includeThis = it;
            }
        }

        return new(isStatic, includeThis);
    }

    private static bool IsInOverrideChain(IMethodSymbol method, IMethodSymbol candidate)
    {
        for (var current = method; current is not null; current = current.OverriddenMethod)
        {
            if (SymbolEqualityComparer.Default.Equals(current, candidate))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsInOverrideChain(IPropertySymbol property, IPropertySymbol candidate)
    {
        for (var current = property; current is not null; current = current.OverriddenProperty)
        {
            if (SymbolEqualityComparer.Default.Equals(current, candidate))
            {
                return true;
            }
        }

        return false;
    }
}