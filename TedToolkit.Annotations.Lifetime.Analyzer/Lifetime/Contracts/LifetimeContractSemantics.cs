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
    /// Gets or performs STATIC_SOURCE.
    /// </summary>
    internal const string STATIC_SOURCE = "static";

    /// <summary>
    /// Gets or performs THIS_SOURCE.
    /// </summary>
    internal const string THIS_SOURCE = "this";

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
    /// <param name="sources">The sources.</param>
    internal readonly struct BorrowSpec(ImmutableArray<string> sources)
    {
        /// <summary>
        /// Gets or performs Sources.
        /// </summary>
        internal ImmutableArray<string> Sources { get; } = sources;

        /// <summary>
        /// Gets or performs IsStatic.
        /// </summary>
        internal bool IsStatic
        {
            get
            {
                return Sources.Contains(STATIC_SOURCE, StringComparer.Ordinal);
            }
        }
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
    /// Gets or performs TryGetBorrowSpec.
    /// </summary>
    /// <param name="symbol">The symbol.</param>
    /// <param name="spec">The spec.</param>
    /// <returns>The result.</returns>
    internal static bool TryGetBorrowSpec(ISymbol symbol, out BorrowSpec spec)
    {
        var attrs = symbol is IMethodSymbol method && method.MethodKind != MethodKind.Constructor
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
            spec = new([STATIC_SOURCE,]);
            return true;
        }

        if (BuiltInContracts.IsBuiltInThisBorrow(symbol))
        {
            spec = new([THIS_SOURCE,]);
            return true;
        }

        spec = default;
        return false;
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
        return HasReleaseAttribute(parameter) || BuiltInContracts.IsBuiltInReleaseParameter(parameter);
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
        if (TryGetBorrowSpec(method, out _))
        {
            return false;
        }

        if (TryGetOwnedSpec(method, out _))
        {
            return true;
        }

        if (method.AssociatedSymbol is IPropertySymbol property)
        {
            // Property getters borrow by default (even on [Owned] properties) unless explicitly marked [return: Owned].
            return false;
        }

        if (BuiltInContracts.IsExemptDisposableType(method.ReturnType)
            || BuiltInContracts.IsStaticSentinelMember(method))
        {
            return false;
        }

        return contract.IsDisposable(method.ReturnType);
    }

    /// <summary>
    /// Gets or performs IsOutputOwned.
    /// </summary>
    /// <param name="parameter">The parameter.</param>
    /// <param name="contract">The contract.</param>
    /// <returns>The result.</returns>
    internal static bool IsOutputOwned(IParameterSymbol parameter, DisposableContract contract)
    {
        if (TryGetBorrowSpec(parameter, out _))
        {
            return false;
        }

        if (TryGetOwnedSpec(parameter, out _))
        {
            return true;
        }

        if (parameter.RefKind != RefKind.Out || BuiltInContracts.IsExemptDisposableType(parameter.Type))
        {
            return false;
        }

        return contract.IsDisposable(parameter.Type);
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
    /// Gets or performs ResolveBorrowSources.
    /// </summary>
    /// <param name="spec">The spec.</param>
    /// <param name="isInstanceMember">The isInstanceMember.</param>
    /// <returns>The result.</returns>
    internal static ImmutableArray<string> ResolveBorrowSources(
        in BorrowSpec spec,
        bool isInstanceMember)
    {
        if (spec.Sources.Length > 0)
        {
            return spec.Sources;
        }

        if (isInstanceMember)
        {
            return [THIS_SOURCE,];
        }

        return [];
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
                    && SymbolEqualityComparer.Default.Equals(implementation, property)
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

    private static BorrowSpec ParseBorrowAttribute(AttributeData attr)
    {
        if (attr.ConstructorArguments.Length == 0)
        {
            return new([]);
        }

        var arg = attr.ConstructorArguments[0];
        if (arg.Kind == TypedConstantKind.Array)
        {
            var builder = ImmutableArray.CreateBuilder<string>();
            foreach (var item in arg.Values)
            {
                if (item.Value is string s)
                {
                    builder.Add(s);
                }
            }

            return new(builder.ToImmutable());
        }

        if (arg.Value is string single)
        {
            return new([single,]);
        }

        return new([]);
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
}