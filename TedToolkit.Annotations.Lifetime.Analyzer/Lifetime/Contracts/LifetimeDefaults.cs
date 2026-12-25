// -----------------------------------------------------------------------
// <copyright file="LifetimeDefaults.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using System.Collections.Immutable;

using Microsoft.CodeAnalysis;

namespace TedToolkit.Annotations.Analyzer.Lifetime.Contracts;

/// <summary>
/// Centralizes default lifetime semantics, type classification, and Rust-style borrow source elision.
/// </summary>
/// <remarks>
/// This module owns four responsibilities so call sites stay concise:
/// <list type="number">
/// <item><description>Type classification: resource types (<see cref="IDisposable"/>, <c>IAsyncDisposable</c>, or <c>[Release]</c> types) and <c>[Borrow]</c> view types.</description></item>
/// <item><description>Default contracts: unannotated returns, properties, external/static fields, <c>Try*</c> <see langword="out"/> parameters, and <c>leaveOpen</c> conventions.</description></item>
/// <item><description>Rust-style borrow source elision: binding <see langword="this"/>, parameterless static borrows, or unambiguous single-input static/constructor sources.</description></item>
/// <item><description><c>ReleasedBy</c> linkage: automatically treating the target release method's matching parameter as a <c>[Release]</c> sink.</description></item>
/// </list>
/// </remarks>
internal static class LifetimeDefaults
{
    private const string NOT_NULL_WHEN_ATTRIBUTE_NAME = "System.Diagnostics.CodeAnalysis.NotNullWhenAttribute";

    private const string MAYBE_NULL_WHEN_ATTRIBUTE_NAME = "System.Diagnostics.CodeAnalysis.MaybeNullWhenAttribute";

    /// <summary>
    /// Determines whether <paramref name="type"/> is a managed resource type
    /// (<see cref="IDisposable"/>, <c>IAsyncDisposable</c>, or a type declaring an instance <c>[Release]</c> method).
    /// </summary>
    /// <param name="type">The type to classify.</param>
    /// <param name="contract">The compilation's disposal contract.</param>
    /// <returns><see langword="true"/> if <paramref name="type"/> requires lifetime tracking as a resource.</returns>
    internal static bool IsResourceType(ITypeSymbol? type, DisposableContract contract)
    {
        if (type is null || IsExtensionType(type) || BuiltInContracts.IsExemptDisposableType(type))
        {
            return false;
        }

        return contract.IsDisposable(type) || HasInstanceReleaseMethod(type);
    }

    /// <summary>
    /// Determines whether <paramref name="type"/> declares or inherits an instance <c>[Release]</c> method.
    /// </summary>
    /// <param name="type">The type to inspect.</param>
    /// <returns><see langword="true"/> if <paramref name="type"/> has an instance <c>[Release]</c> method.</returns>
    internal static bool HasInstanceReleaseMethod(ITypeSymbol? type)
    {
        if (type is null || IsExtensionType(type))
        {
            return false;
        }

        foreach (var candidate in EnumerateConcreteTypes(type))
        {
            foreach (var member in candidate.GetMembers().OfType<IMethodSymbol>())
            {
                if (!member.IsStatic
                    && member.MethodKind == MethodKind.Ordinary
                    && member.GetAttributes().Any(LifetimeContractSemantics.IsReleaseAttribute))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Attempts to resolve a type-level <c>[Borrow]</c> contract declared on <paramref name="type"/>, its bases, or interfaces.
    /// </summary>
    /// <param name="type">The type to inspect.</param>
    /// <param name="spec">The resolved borrow specification.</param>
    /// <returns><see langword="true"/> if <paramref name="type"/> carries a type-level <c>[Borrow]</c> attribute.</returns>
    internal static bool TryGetTypeBorrowSpec(ITypeSymbol? type, out LifetimeContractSemantics.BorrowSpec spec)
    {
        if (type is null || IsExtensionType(type))
        {
            spec = default;
            return false;
        }

        foreach (var candidate in EnumerateConcreteTypes(type))
        {
            foreach (var attr in candidate.GetAttributes())
            {
                if (LifetimeContractSemantics.IsBorrowAttribute(attr))
                {
                    spec = LifetimeContractSemantics.ParseBorrowAttribute(attr);
                    return true;
                }
            }
        }

        spec = default;
        return false;
    }

    /// <summary>
    /// Determines whether <paramref name="method"/> is an instance method on a resource type returning a non-resource <see langword="ref struct"/> view.
    /// </summary>
    /// <param name="method">The method to inspect.</param>
    /// <param name="contract">The compilation's disposal contract.</param>
    /// <returns><see langword="true"/> if the return value defaults to borrowing <see langword="this"/>.</returns>
    internal static bool IsRefStructViewReturn(IMethodSymbol method, DisposableContract contract)
    {
        return method.MethodKind == MethodKind.Ordinary
            && IsRefStructView(method.IsStatic, method.ContainingType, method.ReturnType, contract);
    }

    /// <summary>
    /// Determines whether <paramref name="property"/> is an instance property on a resource type returning a non-resource <see langword="ref struct"/> view.
    /// </summary>
    /// <param name="property">The property to inspect.</param>
    /// <param name="contract">The compilation's disposal contract.</param>
    /// <returns><see langword="true"/> if the property defaults to borrowing <see langword="this"/>.</returns>
    internal static bool IsRefStructViewProperty(IPropertySymbol property, DisposableContract contract)
    {
        return IsRefStructView(property.IsStatic, property.ContainingType, property.Type, contract);
    }

    /// <summary>
    /// Resolves default borrow semantics for an unannotated method return value.
    /// </summary>
    /// <param name="method">The invoked or declared method.</param>
    /// <param name="contract">The compilation's disposal contract.</param>
    /// <param name="spec">The resolved default borrow specification.</param>
    /// <param name="isExplicitOrTypeAnnotated">Whether the borrow originates from a type-level <c>[Borrow]</c>, <c>[Release]</c> type, or <c>[Borrow]</c> input.</param>
    /// <returns><see langword="true"/> if the return value defaults to a borrow.</returns>
    internal static bool TryGetDefaultReturnBorrowSpec(
        IMethodSymbol method,
        DisposableContract contract,
        out LifetimeContractSemantics.BorrowSpec spec,
        out bool isExplicitOrTypeAnnotated)
    {
        if (method.AssociatedSymbol is IPropertySymbol prop)
        {
            return TryGetDefaultPropertyBorrowSpec(prop, contract, out spec, out isExplicitOrTypeAnnotated);
        }

        if (TryGetTypeBorrowSpec(method.ReturnType, out var typeSpec))
        {
            spec = typeSpec;
            isExplicitOrTypeAnnotated = true;
            return true;
        }

        if (IsRefStructViewReturn(method, contract))
        {
            spec = new(isStatic: false, includeThis: false);
            isExplicitOrTypeAnnotated = false;
            return true;
        }

        // Non-resource return values with explicit [Borrow] input parameters default to borrowing from those inputs.
        if (!method.ReturnsVoid
            && !IsResourceType(method.ReturnType, contract)
            && (LifetimeContractSemantics.HasBorrowedExtensionReceiver(method)
                || LifetimeContractSemantics.GetBorrowedInputParameters(method).Length > 0))
        {
            spec = new(isStatic: false, includeThis: false);
            isExplicitOrTypeAnnotated = true;
            return true;
        }

        spec = default;
        isExplicitOrTypeAnnotated = false;
        return false;
    }

    /// <summary>
    /// Resolves default borrow semantics for an unannotated property read.
    /// </summary>
    /// <param name="property">The property.</param>
    /// <param name="contract">The compilation's disposal contract.</param>
    /// <param name="spec">The resolved default borrow specification.</param>
    /// <param name="isExplicitOrTypeAnnotated">Whether the borrow originates from a type-level <c>[Borrow]</c> or <c>[Release]</c> type.</param>
    /// <returns><see langword="true"/> if reading the property defaults to a borrow.</returns>
    internal static bool TryGetDefaultPropertyBorrowSpec(
        IPropertySymbol property,
        DisposableContract contract,
        out LifetimeContractSemantics.BorrowSpec spec,
        out bool isExplicitOrTypeAnnotated)
    {
        if (TryGetDefaultMemberBorrowSpec(
            property.Type,
            property.ContainingType,
            property.IsStatic,
            includeRefStructView: true,
            contract,
            out spec,
            out isExplicitOrTypeAnnotated))
        {
            return true;
        }

        if (!LifetimeContractSemantics.HasBorrowedExtensionReceiver(property))
        {
            return false;
        }

        spec = new(isStatic: false, includeThis: false);
        isExplicitOrTypeAnnotated = true;
        return true;
    }

    /// <summary>
    /// Resolves default borrow semantics for an unannotated static or external field read.
    /// </summary>
    /// <param name="field">The field.</param>
    /// <param name="contract">The compilation's disposal contract.</param>
    /// <param name="spec">The resolved default borrow specification.</param>
    /// <param name="isExplicitOrTypeAnnotated">Whether the borrow originates from a type-level <c>[Borrow]</c> or <c>[Release]</c> type.</param>
    /// <returns><see langword="true"/> if reading the field defaults to a borrow.</returns>
    internal static bool TryGetDefaultFieldBorrowSpec(
        IFieldSymbol field,
        DisposableContract contract,
        out LifetimeContractSemantics.BorrowSpec spec,
        out bool isExplicitOrTypeAnnotated)
    {
        return TryGetDefaultMemberBorrowSpec(
            field.Type,
            field.ContainingType,
            field.IsStatic,
            includeRefStructView: false,
            contract,
            out spec,
            out isExplicitOrTypeAnnotated);
    }

    /// <summary>
    /// Resolves default borrow semantics for an unannotated <see langword="out"/> parameter of a <c>[Borrow]</c> type.
    /// </summary>
    /// <param name="parameter">The <see langword="out"/> parameter.</param>
    /// <param name="spec">The resolved borrow specification.</param>
    /// <param name="isExplicitOrTypeAnnotated">Whether the type carries <c>[Borrow]</c>.</param>
    /// <returns><see langword="true"/> if the <see langword="out"/> parameter defaults to a borrow.</returns>
    internal static bool TryGetDefaultOutBorrowSpec(
        IParameterSymbol parameter,
        out LifetimeContractSemantics.BorrowSpec spec,
        out bool isExplicitOrTypeAnnotated)
    {
        if (parameter.RefKind == RefKind.Out && TryGetTypeBorrowSpec(parameter.Type, out var typeSpec))
        {
            spec = typeSpec;
            isExplicitOrTypeAnnotated = true;
            return true;
        }

        spec = default;
        isExplicitOrTypeAnnotated = false;
        return false;
    }

    /// <summary>
    /// Resolves default <c>[Owned(true)]</c> semantics for an unannotated resource <see langword="out"/> parameter
    /// on a <see cref="bool"/>-returning <c>Try*</c> or <c>[NotNullWhen(true)]</c>/<c>[MaybeNullWhen(false)]</c> method.
    /// </summary>
    /// <param name="parameter">The <see langword="out"/> parameter.</param>
    /// <param name="contract">The compilation's disposal contract.</param>
    /// <param name="spec">The resolved conditional ownership specification.</param>
    /// <returns><see langword="true"/> if the <see langword="out"/> parameter defaults to <c>[Owned(true)]</c>.</returns>
    internal static bool TryGetDefaultTryOutOwnedSpec(
        IParameterSymbol parameter,
        DisposableContract contract,
        out LifetimeContractSemantics.OwnedSpec spec)
    {
        if (parameter.RefKind == RefKind.Out
            && IsResourceType(parameter.Type, contract)
            && parameter.ContainingSymbol is IMethodSymbol { ReturnType.SpecialType: SpecialType.System_Boolean, } method
            && (method.Name.StartsWith("Try", StringComparison.Ordinal)
                || HasNotNullWhenTrueOrMaybeNullWhenFalse(parameter)))
        {
            spec = new(
                hasReturnCondition: true,
                returnValue: true,
                conditionParameter: null,
                expectedValue: false,
                releasedBy: null);
            return true;
        }

        spec = default;
        return false;
    }

    /// <summary>
    /// Resolves default <c>[Owned(nameof(leaveOpen), false)]</c> semantics when a constructor or factory method
    /// accepts a single resource parameter paired with a <see cref="bool"/> <c>leaveOpen</c> parameter.
    /// </summary>
    /// <param name="parameter">The resource parameter.</param>
    /// <param name="contract">The compilation's disposal contract.</param>
    /// <param name="conditionParameterName">The <c>leaveOpen</c> parameter name.</param>
    /// <param name="expectedValue">Always <see langword="false"/> for <c>leaveOpen</c>.</param>
    /// <returns><see langword="true"/> if the <c>leaveOpen</c> convention applies.</returns>
    internal static bool TryGetDefaultLeaveOpenCondition(
        IParameterSymbol parameter,
        DisposableContract contract,
        out string conditionParameterName,
        out bool expectedValue)
    {
        conditionParameterName = "";
        expectedValue = false;

        if (parameter.RefKind != RefKind.None
            || !IsResourceType(parameter.Type, contract)
            || parameter.ContainingSymbol is not IMethodSymbol method)
        {
            return false;
        }

        var isResourceFactory = (method.MethodKind == MethodKind.Constructor && IsResourceType(method.ContainingType, contract))
            || (method.MethodKind == MethodKind.Ordinary && IsResourceType(method.ReturnType, contract));
        if (!isResourceFactory)
        {
            return false;
        }

        var leaveOpenParam = method.Parameters.FirstOrDefault(p =>
            p.Type.SpecialType == SpecialType.System_Boolean
            && string.Equals(p.Name, "leaveOpen", StringComparison.Ordinal));
        if (leaveOpenParam is null)
        {
            return false;
        }

        // Only apply implicitly when there is a single resource input so the target of leaveOpen is unambiguous.
        var resourceParamCount = method.Parameters.Count(p =>
            p.RefKind != RefKind.Out && IsResourceType(p.Type, contract));
        if (resourceParamCount != 1)
        {
            return false;
        }

        conditionParameterName = leaveOpenParam.Name;
        return true;
    }

    /// <summary>
    /// Resolves the host input parameters for a borrow-producing method or constructor, applying Rust-style single-input elision
    /// when no explicit <c>[Borrow]</c> parameter is present.
    /// </summary>
    /// <param name="method">The method or constructor.</param>
    /// <param name="contract">The compilation's disposal contract.</param>
    /// <param name="isAmbiguous">Set to <see langword="true"/> when multiple candidate host parameters exist without explicit <c>[Borrow]</c>.</param>
    /// <returns>The resolved borrow host parameters.</returns>
    internal static ImmutableArray<IParameterSymbol> ResolveBorrowSourceParameters(
        IMethodSymbol method,
        DisposableContract contract,
        out bool isAmbiguous)
    {
        var explicitBorrowed = LifetimeContractSemantics.GetBorrowedInputParameters(method);
        if (explicitBorrowed.Length > 0)
        {
            isAmbiguous = false;
            return explicitBorrowed;
        }

        // Instance methods without explicit [Borrow] input parameters default to borrowing `this`.
        if (!method.IsStatic && method.MethodKind != MethodKind.Constructor)
        {
            isAmbiguous = false;
            return ImmutableArray<IParameterSymbol>.Empty;
        }

        var candidates = method.Parameters
            .Where(p => p.RefKind != RefKind.Out
                && p.Type.TypeKind != TypeKind.Delegate
                && !LifetimeContractSemantics.HasOwnedAttribute(p)
                && !LifetimeContractSemantics.HasReleaseAttribute(p))
            .ToList();

        // Tier 1: Prefer resource or [Borrow] view parameters when present.
        var tier1 = candidates
            .Where(p => IsResourceType(p.Type, contract) || TryGetTypeBorrowSpec(p.Type, out _))
            .ToList();
        if (tier1.Count > 0)
        {
            return SelectSingleCandidate(tier1, out isAmbiguous);
        }

        // Tier 2: Fall back to non-resource buffer/reference hosts (excluding primitives, string, object, and Type).
        var tier2 = candidates
            .Where(p => IsElidableNonResourceHostType(p.Type))
            .ToList();
        return SelectSingleCandidate(tier2, out isAmbiguous);
    }

    /// <summary>
    /// Determines whether a borrow-producing method or constructor has a valid, unambiguous host source.
    /// </summary>
    /// <param name="method">The method or constructor.</param>
    /// <param name="spec">The borrow specification.</param>
    /// <param name="contract">The compilation's disposal contract.</param>
    /// <returns><see langword="true"/> if the borrow contract is valid.</returns>
    internal static bool HasValidBorrowSource(
        IMethodSymbol method,
        in LifetimeContractSemantics.BorrowSpec spec,
        DisposableContract contract)
    {
        if (!method.IsStatic || spec.IsStatic || !method.Parameters.Any(p => p.RefKind != RefKind.Out))
        {
            return true;
        }

        var resolved = ResolveBorrowSourceParameters(method, contract, out var isAmbiguous);
        return !isAmbiguous && resolved.Length > 0;
    }

    /// <summary>
    /// Determines whether <paramref name="parameter"/> is implicitly a release sink because another member on the same type
    /// declares <c>[Owned(ReleasedBy = ...)]</c> targeting its containing method.
    /// </summary>
    /// <param name="parameter">The parameter to check.</param>
    /// <returns><see langword="true"/> if <paramref name="parameter"/> is linked via <c>ReleasedBy</c>.</returns>
    internal static bool IsImplicitReleasedByParameter(IParameterSymbol parameter)
    {
        if (parameter.ContainingSymbol is not IMethodSymbol targetMethod
            || targetMethod.ContainingType is not { } owner)
        {
            return false;
        }

        foreach (var type in EnumerateConcreteTypes(owner))
        {
            foreach (var member in type.GetMembers())
            {
                var producedType = member switch
                {
                    IMethodSymbol { MethodKind: MethodKind.Ordinary, } m => m.ReturnType,
                    IPropertySymbol p => p.Type,
                    IFieldSymbol f => f.Type,
                    _ => null,
                };
                if (producedType is null
                    || !LifetimeContractSemantics.TryGetOwnedSpec(member, out var ownedSpec)
                    || !string.Equals(ownedSpec.ReleasedBy, targetMethod.Name, StringComparison.Ordinal)
                    || !AreCompatibleReleaseTypes(producedType, parameter.Type))
                {
                    continue;
                }

                var firstMatching = targetMethod.Parameters.FirstOrDefault(p =>
                    AreCompatibleReleaseTypes(producedType, p.Type));
                if (SymbolEqualityComparer.Default.Equals(firstMatching, parameter))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Determines whether <paramref name="property"/> is an auto-implemented property backed by a compiler-generated field.
    /// </summary>
    /// <param name="property">The property to inspect.</param>
    /// <returns><see langword="true"/> if <paramref name="property"/> is an auto-property.</returns>
    internal static bool IsAutoProperty(IPropertySymbol property)
    {
        if (property.ContainingType is null or { IsExtension: true, })
        {
            return false;
        }

        return property.ContainingType.GetMembers()
            .OfType<IFieldSymbol>()
            .Any(f => f.IsImplicitlyDeclared && SymbolEqualityComparer.Default.Equals(f.AssociatedSymbol, property));
    }

    /// <summary>
    /// Determines whether <paramref name="type"/> represents a C# 14 extension marker type.
    /// </summary>
    /// <param name="type">The type to inspect.</param>
    /// <returns><see langword="true"/> if <paramref name="type"/> is an extension marker type.</returns>
    internal static bool IsExtensionType(ITypeSymbol? type)
    {
        return type is INamedTypeSymbol { IsExtension: true, } || type?.TypeKind == TypeKind.Extension;
    }

    /// <summary>
    /// Resolves the effective receiver type for a member's containing type, unwrapping C# 14 extension blocks.
    /// </summary>
    /// <param name="containingType">The containing type symbol.</param>
    /// <returns>The extension receiver type when <paramref name="containingType"/> is an extension block; otherwise <paramref name="containingType"/>.</returns>
    internal static ITypeSymbol? GetEffectiveReceiverType(ITypeSymbol? containingType)
    {
        return containingType is INamedTypeSymbol { IsExtension: true, ExtensionParameter.Type: { } receiverType, }
            ? receiverType
            : containingType;
    }

    private static bool TryGetDefaultMemberBorrowSpec(
        ITypeSymbol memberType,
        ITypeSymbol? containingType,
        bool isStatic,
        bool includeRefStructView,
        DisposableContract contract,
        out LifetimeContractSemantics.BorrowSpec spec,
        out bool isExplicitOrTypeAnnotated)
    {
        if (TryGetTypeBorrowSpec(memberType, out var typeSpec))
        {
            spec = new(typeSpec.IsStatic || isStatic, includeThis: false);
            isExplicitOrTypeAnnotated = true;
            return true;
        }

        if (IsResourceType(memberType, contract))
        {
            spec = new(isStatic, includeThis: false);
            isExplicitOrTypeAnnotated = HasInstanceReleaseMethod(memberType);
            return true;
        }

        if (includeRefStructView && IsRefStructView(isStatic, containingType, memberType, contract))
        {
            spec = new(isStatic: false, includeThis: false);
            isExplicitOrTypeAnnotated = false;
            return true;
        }

        spec = default;
        isExplicitOrTypeAnnotated = false;
        return false;
    }

    private static bool IsRefStructView(
        bool isStatic,
        ITypeSymbol? containingType,
        ITypeSymbol valueType,
        DisposableContract contract)
    {
        var receiverType = GetEffectiveReceiverType(containingType);
        return !isStatic
            && receiverType is not null
            && IsResourceType(receiverType, contract)
            && valueType.IsRefLikeType
            && !IsResourceType(valueType, contract);
    }

    private static ImmutableArray<IParameterSymbol> SelectSingleCandidate(
        List<IParameterSymbol> matches,
        out bool isAmbiguous)
    {
        if (matches.Count == 1)
        {
            isAmbiguous = false;
            return [matches[0],];
        }

        isAmbiguous = matches.Count > 1;
        return ImmutableArray<IParameterSymbol>.Empty;
    }

    private static IEnumerable<ITypeSymbol> EnumerateConcreteTypes(ITypeSymbol? type)
    {
        var seen = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var concrete in EnumerateConcreteTypesCore(type, seen))
        {
            yield return concrete;
        }
    }

    private static IEnumerable<ITypeSymbol> EnumerateConcreteTypesCore(
        ITypeSymbol? type,
        HashSet<ITypeSymbol> seen)
    {
        type = UnwrapNullable(type);
        if (type is null)
        {
            yield break;
        }

        if (type is ITypeParameterSymbol typeParameter)
        {
            if (!seen.Add(typeParameter))
            {
                yield break;
            }

            foreach (var constraint in typeParameter.ConstraintTypes)
            {
                foreach (var concrete in EnumerateConcreteTypesCore(constraint, seen))
                {
                    yield return concrete;
                }
            }

            yield break;
        }

        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.SpecialType is SpecialType.System_Object or SpecialType.System_ValueType)
            {
                break;
            }

            if (seen.Add(current))
            {
                yield return current;
            }
        }

        foreach (var @interface in type.AllInterfaces)
        {
            if (seen.Add(@interface))
            {
                yield return @interface;
            }
        }
    }

    /// <summary>
    /// Unwraps <see cref="Nullable{T}"/> and strips nullable reference annotations when supported by the type symbol.
    /// </summary>
    /// <param name="type">The type to unwrap.</param>
    /// <returns>The unwrapped type, or <see langword="null"/> if <paramref name="type"/> is <see langword="null"/>.</returns>
    internal static ITypeSymbol? UnwrapNullable(ITypeSymbol? type)
    {
        if (type is null)
        {
            return null;
        }

        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments.Length: 1, } named)
        {
            return named.TypeArguments[0];
        }

        if (type.NullableAnnotation is NullableAnnotation.None or NullableAnnotation.NotAnnotated
            || !CanAnnotateNullability(type))
        {
            return type;
        }

        return type.WithNullableAnnotation(NullableAnnotation.None);
    }

    private static bool CanAnnotateNullability(ITypeSymbol type)
    {
        return !IsExtensionType(type)
            && type.TypeKind is not (TypeKind.Module or TypeKind.Submission or TypeKind.Unknown);
    }

    private static bool IsElidableNonResourceHostType(ITypeSymbol type)
    {
        var unwrapped = UnwrapNullable(type);
        if (unwrapped is null)
        {
            return false;
        }

        if (unwrapped is IArrayTypeSymbol || unwrapped.IsRefLikeType || unwrapped.TypeKind == TypeKind.TypeParameter)
        {
            return true;
        }

        if (unwrapped.IsReferenceType)
        {
            return unwrapped.SpecialType is not (SpecialType.System_String or SpecialType.System_Object)
                && (!(unwrapped is INamedTypeSymbol named) || BuiltInContracts.GetMetadataFullName(named) != "System.Type");
        }

        return unwrapped is INamedTypeSymbol { TypeKind: TypeKind.Struct, } structType
            && BuiltInContracts.GetMetadataFullName(structType.OriginalDefinition) is "System.Memory`1" or "System.ReadOnlyMemory`1";
    }

    private static bool HasNotNullWhenTrueOrMaybeNullWhenFalse(IParameterSymbol parameter)
    {
        foreach (var attr in parameter.GetAttributes())
        {
            if (attr.ConstructorArguments.Length != 1)
            {
                continue;
            }

            var fullName = attr.AttributeClass?.ToDisplayString();
            if ((fullName == NOT_NULL_WHEN_ATTRIBUTE_NAME && attr.ConstructorArguments[0].Value is true)
                || (fullName == MAYBE_NULL_WHEN_ATTRIBUTE_NAME && attr.ConstructorArguments[0].Value is false))
            {
                return true;
            }
        }

        return false;
    }

    private static bool AreCompatibleReleaseTypes(ITypeSymbol producedType, ITypeSymbol parameterType)
    {
        var left = UnwrapNullable(producedType);
        var right = UnwrapNullable(parameterType);
        if (left is null || right is null)
        {
            return false;
        }

        return SymbolEqualityComparer.Default.Equals(left, right)
            || SymbolEqualityComparer.Default.Equals(left.OriginalDefinition, right.OriginalDefinition);
    }
}