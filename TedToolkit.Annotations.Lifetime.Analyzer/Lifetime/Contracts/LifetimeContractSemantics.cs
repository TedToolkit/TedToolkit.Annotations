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
    /// The metadata name of <c>OwnedAttribute</c>.
    /// </summary>
    internal const string OWNED_ATTRIBUTE_NAME = "TedToolkit.Annotations.Lifetime.OwnedAttribute";

    /// <summary>
    /// The metadata name of <c>BorrowAttribute</c>.
    /// </summary>
    internal const string BORROW_ATTRIBUTE_NAME = "TedToolkit.Annotations.Lifetime.BorrowAttribute";

    /// <summary>
    /// The metadata name of <c>ReleaseAttribute</c>.
    /// </summary>
    internal const string RELEASE_ATTRIBUTE_NAME = "TedToolkit.Annotations.Lifetime.ReleaseAttribute";

    /// <summary>
    /// Represents a parsed <c>[Owned]</c> contract.
    /// </summary>
    /// <param name="hasReturnCondition">Whether ownership transfer depends on the method's <see langword="bool"/> return value.</param>
    /// <param name="returnValue">The return value under which ownership transfers.</param>
    /// <param name="conditionParameter">The controlling <see langword="bool"/> parameter name, if any.</param>
    /// <param name="expectedValue">The <paramref name="conditionParameter"/> value that activates ownership transfer.</param>
    /// <param name="releasedBy">The optional release method name for non-disposable rented resources.</param>
    internal readonly struct OwnedSpec(
        bool hasReturnCondition,
        bool returnValue,
        string? conditionParameter,
        bool expectedValue,
        string? releasedBy)
    {
        /// <summary>
        /// Gets a value indicating whether ownership depends on the method's <see langword="bool"/> return value.
        /// </summary>
        internal bool HasReturnCondition { get; } = hasReturnCondition;

        /// <summary>
        /// Gets the <see langword="bool"/> return value that activates ownership transfer.
        /// </summary>
        internal bool ReturnValue { get; } = returnValue;

        /// <summary>
        /// Gets the controlling <see langword="bool"/> parameter name, if any.
        /// </summary>
        internal string? ConditionParameter { get; } = conditionParameter;

        /// <summary>
        /// Gets the expected value of <see cref="ConditionParameter"/> that activates ownership transfer.
        /// </summary>
        internal bool ExpectedValue { get; } = expectedValue;

        /// <summary>
        /// Gets the optional release method name for non-disposable rented resources.
        /// </summary>
        internal string? ReleasedBy { get; } = releasedBy;

        /// <summary>
        /// Gets a value indicating whether ownership transfer is conditional on a return value or parameter.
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
    /// Determines whether <paramref name="symbol"/> carries an explicit or built-in <c>[Owned]</c> contract.
    /// </summary>
    /// <param name="symbol">The symbol.</param>
    /// <returns><see langword="true"/> if an <c>[Owned]</c> contract applies.</returns>
    internal static bool HasOwnedAttribute(ISymbol symbol)
    {
        return TryGetOwnedSpec(symbol, out _);
    }

    /// <summary>
    /// Determines whether <paramref name="symbol"/> carries an explicit or built-in <c>[Borrow]</c> contract.
    /// </summary>
    /// <param name="symbol">The symbol.</param>
    /// <returns><see langword="true"/> if a <c>[Borrow]</c> contract applies.</returns>
    internal static bool HasBorrowAttribute(ISymbol symbol)
    {
        return TryGetBorrowSpec(symbol, out _);
    }

    /// <summary>
    /// Determines whether <paramref name="symbol"/> carries an explicit <c>[Release]</c> attribute.
    /// </summary>
    /// <param name="symbol">The symbol.</param>
    /// <returns><see langword="true"/> if <c>[Release]</c> is present.</returns>
    internal static bool HasReleaseAttribute(ISymbol symbol)
    {
        return GetContractAttributes(symbol).Any(IsReleaseAttribute);
    }

    /// <summary>
    /// Attempts to resolve an explicit or built-in <c>[Owned]</c> specification on <paramref name="symbol"/>.
    /// </summary>
    /// <param name="symbol">The symbol.</param>
    /// <param name="spec">The resolved specification.</param>
    /// <returns><see langword="true"/> if an explicit or built-in <c>[Owned]</c> contract applies.</returns>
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
    /// Attempts to resolve an explicit or built-in <c>[Borrow]</c> specification on <paramref name="symbol"/>.
    /// </summary>
    /// <param name="symbol">The symbol.</param>
    /// <param name="spec">The resolved borrow specification.</param>
    /// <returns><see langword="true"/> if an explicit or built-in <c>[Borrow]</c> contract applies.</returns>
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

        if (symbol is IMethodSymbol borrowedReturnMethod
            && BuiltInContracts.IsBuiltInBorrowedReturnMethod(borrowedReturnMethod))
        {
            spec = new(isStatic: false, includeThis: !borrowedReturnMethod.IsStatic);
            return true;
        }

        if (symbol is IParameterSymbol parameter && BuiltInContracts.IsBuiltInBorrowedOutParameter(parameter))
        {
            spec = new(
                isStatic: false,
                includeThis: parameter.ContainingSymbol is IMethodSymbol { IsStatic: false, });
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
    /// Determines whether <paramref name="method"/> (or an overridden/interface declaration) is marked with <c>[Release]</c>.
    /// </summary>
    /// <param name="method">The method.</param>
    /// <returns><see langword="true"/> if <paramref name="method"/> is an instance release hook.</returns>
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
    /// Determines whether <paramref name="parameter"/> is a terminal release sink (<c>[Release]</c>, built-in, or linked via <c>ReleasedBy</c>).
    /// </summary>
    /// <param name="parameter">The parameter.</param>
    /// <returns><see langword="true"/> if passing a resource releases it.</returns>
    internal static bool IsReleaseParameter(IParameterSymbol parameter)
    {
        return HasReleaseAttribute(parameter)
            || BuiltInContracts.IsBuiltInReleaseParameter(parameter)
            || LifetimeDefaults.IsImplicitReleasedByParameter(parameter);
    }

    /// <summary>
    /// Determines whether <paramref name="field"/> is explicitly marked with <c>[Owned]</c>.
    /// </summary>
    /// <param name="field">The field.</param>
    /// <returns><see langword="true"/> if <paramref name="field"/> is an owned field.</returns>
    internal static bool IsOwnedField(IFieldSymbol field)
    {
        return HasOwnedAttribute(field);
    }

    /// <summary>
    /// Determines whether <paramref name="field"/> is explicitly marked with <c>[Borrow]</c>.
    /// </summary>
    /// <param name="field">The field.</param>
    /// <returns><see langword="true"/> if <paramref name="field"/> is a borrowed field.</returns>
    internal static bool IsBorrowedField(IFieldSymbol field)
    {
        return HasBorrowAttribute(field);
    }

    /// <summary>
    /// Determines whether <paramref name="property"/> is explicitly marked with <c>[Owned]</c>.
    /// </summary>
    /// <param name="property">The property.</param>
    /// <returns><see langword="true"/> if <paramref name="property"/> is an owned property.</returns>
    internal static bool IsOwnedProperty(IPropertySymbol property)
    {
        return HasOwnedAttribute(property);
    }

    /// <summary>
    /// Determines whether calling <paramref name="method"/> transfers ownership of its return value to the caller.
    /// </summary>
    /// <param name="method">The method.</param>
    /// <param name="contract">The disposal contract.</param>
    /// <returns><see langword="true"/> if the return value is owned by the caller.</returns>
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
    /// Determines whether an <see langword="out"/> <paramref name="parameter"/> transfers ownership to the caller.
    /// </summary>
    /// <param name="parameter">The parameter.</param>
    /// <param name="contract">The disposal contract.</param>
    /// <returns><see langword="true"/> if the <see langword="out"/> parameter produces an owned resource.</returns>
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
    /// Determines whether <paramref name="parameter"/> unconditionally transfers ownership into the callee.
    /// </summary>
    /// <param name="parameter">The parameter.</param>
    /// <returns><see langword="true"/> if <paramref name="parameter"/> is unconditionally <c>[Owned]</c>.</returns>
    internal static bool IsTransferredInput(IParameterSymbol parameter)
    {
        return TryGetOwnedSpec(parameter, out var spec) && !spec.IsConditional;
    }

    /// <summary>
    /// Determines whether a delegate <paramref name="parameter"/> escapes the call and must not capture short-lived locals.
    /// </summary>
    /// <param name="parameter">The parameter.</param>
    /// <returns><see langword="true"/> if the callback escapes.</returns>
    internal static bool IsEscapingDelegateParameter(IParameterSymbol parameter)
    {
        if (HasBorrowAttribute(parameter))
        {
            return false;
        }

        return HasOwnedAttribute(parameter) || BuiltInContracts.IsBuiltInEscapingDelegateParameter(parameter);
    }

    /// <summary>
    /// Returns the extension receiver parameter when <paramref name="member"/> is an instance member of a C# 14 extension block.
    /// </summary>
    /// <param name="member">The method or property to inspect.</param>
    /// <returns>The extension receiver parameter, or <see langword="null"/>.</returns>
    internal static IParameterSymbol? GetExtensionReceiverParameter(ISymbol member)
    {
        if (member is not (IMethodSymbol or IPropertySymbol)
            || member.IsStatic
            || member.ContainingType is not { IsExtension: true, ExtensionParameter: { } receiver, })
        {
            return null;
        }

        return receiver;
    }

    /// <summary>
    /// Determines whether <paramref name="member"/> is an instance member of a C# 14 extension block
    /// whose receiver parameter carries <c>[Borrow]</c>.
    /// </summary>
    /// <param name="member">The method or property to inspect.</param>
    /// <returns><see langword="true"/> if the extension receiver is a non-delegate <c>[Borrow]</c> parameter.</returns>
    internal static bool HasBorrowedExtensionReceiver(ISymbol member)
    {
        return GetExtensionReceiverParameter(member) is { Type.TypeKind: not TypeKind.Delegate, } receiver
            && HasBorrowAttribute(receiver);
    }

    /// <summary>
    /// Determines whether <paramref name="member"/> is an instance member of a C# 14 extension block
    /// whose receiver parameter is a <c>[Release]</c> sink.
    /// </summary>
    /// <param name="member">The method or property to inspect.</param>
    /// <returns><see langword="true"/> if the extension receiver is a release parameter.</returns>
    internal static bool HasReleaseExtensionReceiver(ISymbol member)
    {
        return GetExtensionReceiverParameter(member) is { } receiver
            && IsReleaseParameter(receiver);
    }

    /// <summary>
    /// Attempts to resolve a non-delegate <c>[Owned]</c> extension receiver parameter for <paramref name="member"/>.
    /// </summary>
    /// <param name="member">The method or property to inspect.</param>
    /// <param name="receiver">The resolved extension receiver parameter.</param>
    /// <returns><see langword="true"/> if the extension receiver unconditionally transfers ownership.</returns>
    internal static bool TryGetTransferredExtensionReceiver(ISymbol member, out IParameterSymbol receiver)
    {
        if (GetExtensionReceiverParameter(member) is { Type.TypeKind: not TypeKind.Delegate, } extReceiver
            && IsTransferredInput(extReceiver))
        {
            receiver = extReceiver;
            return true;
        }

        receiver = null!;
        return false;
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
    /// Evaluates a constant <see langword="bool"/> condition parameter (e.g., <c>leaveOpen</c>) at a call or creation site.
    /// </summary>
    /// <param name="invocation">The invocation operation, if any.</param>
    /// <param name="creation">The object creation operation, if any.</param>
    /// <param name="conditionParameterName">The controlling <see langword="bool"/> parameter name.</param>
    /// <param name="expectedValue">The value that activates ownership transfer.</param>
    /// <param name="targetMethod">The invoked method or constructor.</param>
    /// <returns><see langword="true"/> if ownership transfers at this call site.</returns>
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
    /// Determines whether <paramref name="attribute"/> is <c>OwnedAttribute</c>.
    /// </summary>
    /// <param name="attribute">The attribute.</param>
    /// <returns><see langword="true"/> if <paramref name="attribute"/> is <c>OwnedAttribute</c>.</returns>
    internal static bool IsOwnedAttribute(AttributeData attribute)
    {
        return attribute.AttributeClass?.ToDisplayString() == OWNED_ATTRIBUTE_NAME;
    }

    /// <summary>
    /// Determines whether <paramref name="attribute"/> is <c>BorrowAttribute</c>.
    /// </summary>
    /// <param name="attribute">The attribute.</param>
    /// <returns><see langword="true"/> if <paramref name="attribute"/> is <c>BorrowAttribute</c>.</returns>
    internal static bool IsBorrowAttribute(AttributeData attribute)
    {
        return attribute.AttributeClass?.ToDisplayString() == BORROW_ATTRIBUTE_NAME;
    }

    /// <summary>
    /// Determines whether <paramref name="attribute"/> is <c>ReleaseAttribute</c>.
    /// </summary>
    /// <param name="attribute">The attribute.</param>
    /// <returns><see langword="true"/> if <paramref name="attribute"/> is <c>ReleaseAttribute</c>.</returns>
    internal static bool IsReleaseAttribute(AttributeData attribute)
    {
        return attribute.AttributeClass?.ToDisplayString() == RELEASE_ATTRIBUTE_NAME;
    }

    /// <summary>
    /// Determines whether <paramref name="attribute"/> is one of the lifetime contract attributes (<c>[Owned]</c>, <c>[Borrow]</c>, or <c>[Release]</c>).
    /// </summary>
    /// <param name="attribute">The attribute.</param>
    /// <returns><see langword="true"/> if <paramref name="attribute"/> is a lifetime attribute.</returns>
    internal static bool IsLifetimeAttribute(AttributeData attribute)
    {
        return IsOwnedAttribute(attribute) || IsBorrowAttribute(attribute) || IsReleaseAttribute(attribute);
    }

    /// <summary>
    /// Returns the contract attributes declared directly on <paramref name="symbol"/> (or on its return type for non-constructor methods).
    /// </summary>
    /// <param name="symbol">The symbol.</param>
    /// <returns>The direct contract attributes.</returns>
    internal static IEnumerable<AttributeData> GetDirectContractAttributes(ISymbol symbol)
    {
        return symbol is IMethodSymbol method && method.MethodKind != MethodKind.Constructor
            ? method.GetReturnTypeAttributes()
            : symbol.GetAttributes();
    }

    /// <summary>
    /// Enumerates contract attributes on <paramref name="symbol"/> and its overridden or interface declarations.
    /// </summary>
    /// <param name="symbol">The symbol.</param>
    /// <returns>The effective contract attributes.</returns>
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
    /// Enumerates return attributes on <paramref name="method"/> and its overridden or interface declarations.
    /// </summary>
    /// <param name="method">The method.</param>
    /// <returns>The return attributes.</returns>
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
    /// Enumerates <paramref name="method"/> followed by its overridden base methods and implemented interface methods.
    /// </summary>
    /// <param name="method">The method.</param>
    /// <returns>The related methods.</returns>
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

        if (method.ContainingType is null or { IsExtension: true, })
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
    /// Enumerates <paramref name="property"/> followed by its overridden base properties and implemented interface properties.
    /// </summary>
    /// <param name="property">The property.</param>
    /// <returns>The related properties.</returns>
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

        if (property.ContainingType is null or { IsExtension: true, })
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