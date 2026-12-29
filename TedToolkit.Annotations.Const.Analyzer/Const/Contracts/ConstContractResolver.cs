// -----------------------------------------------------------------------
// <copyright file="ConstContractResolver.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace TedToolkit.Annotations.Analyzer.Const.Contracts;

/// <summary>
/// Resolves direct and inherited const contracts and validates their declaration sites.
/// </summary>
internal static class ConstContractResolver
{
    /// <summary>
    /// The metadata name of <c>ConstAttribute</c>.
    /// </summary>
    private const string CONST_ATTRIBUTE_NAME = "TedToolkit.Annotations.Const.ConstAttribute";

    /// <summary>
    /// The metadata name of <c>MutableAttribute</c>.
    /// </summary>
    private const string MUTABLE_ATTRIBUTE_NAME = "TedToolkit.Annotations.Const.MutableAttribute";

    /// <summary>
    /// The metadata name of the <c>AsConst</c> helper type.
    /// </summary>
    private const string EXPLICIT_TYPE_NAME = "TedToolkit.Annotations.Const.AsConst";

    /// <summary>
    /// Validates const contracts on parameters (out parameters, inherited weakening, conflicts, and by-value DEPTH0).
    /// </summary>
    /// <param name="context">The symbol analysis context.</param>
    internal static void AnalyzeParameter(in SymbolAnalysisContext context)
    {
        var parameter = (IParameterSymbol)context.Symbol;
        var attribute = GetDirectConstAttribute(parameter);
        var isMutable = IsMarkedMutable(parameter);
        if (attribute is not null && isMutable)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                ConstMutationAnalyzer.ConflictingConstContract,
                GetLocation(attribute, parameter, context.CancellationToken),
                parameter.Name));
            return;
        }

        if (isMutable)
        {
            if (TryGetInheritedConstDepths(parameter, out var inheritedMutableDepths) && inheritedMutableDepths != 0)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    ConstMutationAnalyzer.ConflictingConstContract,
                    GetMutableLocation(parameter, context.CancellationToken),
                    parameter.Name));
            }

            return;
        }

        if (attribute is null)
        {
            return;
        }

        if (parameter.RefKind == RefKind.Out)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                ConstMutationAnalyzer.OutParameterNotAllowed,
                GetLocation(attribute, parameter, context.CancellationToken),
                parameter.Name));
            return;
        }

        if (!TryGetAttributeDepths(attribute, out var directDepths))
        {
            return;
        }

        if (parameter.RefKind == RefKind.None
            && !IsExtensionReceiverParameter(parameter)
            && directDepths == 1U)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                ConstMutationAnalyzer.DepthZeroOnByValueParameter,
                GetLocation(attribute, parameter, context.CancellationToken),
                parameter.Name));
        }

        if (!TryGetInheritedConstDepths(parameter, out var inheritedDepths)
            || (directDepths & inheritedDepths) == inheritedDepths)
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            ConstMutationAnalyzer.ConflictingConstContract,
            GetLocation(attribute, parameter, context.CancellationToken),
            parameter.Name));
    }

    /// <summary>
    /// Validates const contracts on methods (inherited method and return contract weakening and conflicts).
    /// </summary>
    /// <param name="context">The symbol analysis context.</param>
    internal static void AnalyzeMethod(in SymbolAnalysisContext context)
    {
        var method = (IMethodSymbol)context.Symbol;
        var directAttr = GetDirectConstAttribute(method);
        var isMutable = IsMarkedMutable(method);
        if (directAttr is not null && isMutable)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                ConstMutationAnalyzer.ConflictingConstContract,
                GetLocation(directAttr, method, context.CancellationToken),
                method.Name));
        }
        else if (isMutable)
        {
            if (TryGetMethodInheritedDepths(method, out var inheritedMutableDepths) && inheritedMutableDepths != 0)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    ConstMutationAnalyzer.ConflictingConstContract,
                    GetMutableLocation(method, context.CancellationToken),
                    method.Name));
            }
        }
        else if (directAttr is not null
                 && TryGetAttributeDepths(directAttr, out var declaredMethodDepths)
                 && TryGetMethodInheritedDepths(method, out var inheritedDepths)
                 && (declaredMethodDepths & inheritedDepths) != inheritedDepths)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                ConstMutationAnalyzer.ConflictingConstContract,
                GetLocation(directAttr, method, context.CancellationToken),
                method.Name));
        }

        var directReturnAttr = GetDirectReturnConstAttribute(method);
        var isReturnMutable = IsReturnMarkedMutable(method);
        if (directReturnAttr is not null && isReturnMutable)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                ConstMutationAnalyzer.ConflictingConstContract,
                GetLocation(directReturnAttr, method, context.CancellationToken),
                method.Name));
            return;
        }

        if (isReturnMutable)
        {
            if (TryGetInheritedReturnConstDepths(method, out var inheritedReturnMutableDepths)
                && inheritedReturnMutableDepths != 0)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    ConstMutationAnalyzer.ConflictingConstContract,
                    GetReturnMutableLocation(method, context.CancellationToken),
                    method.Name));
            }

            return;
        }

        if (directReturnAttr is null
            || !TryGetAttributeDepths(directReturnAttr, out var declaredReturnDepths)
            || !TryGetInheritedReturnConstDepths(method, out var inheritedReturnDepths)
            || (declaredReturnDepths & inheritedReturnDepths) == inheritedReturnDepths)
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            ConstMutationAnalyzer.ConflictingConstContract,
            GetLocation(directReturnAttr, method, context.CancellationToken),
            method.Name));
    }

    /// <summary>
    /// Validates const contracts on properties (inherited property contract weakening and conflicts).
    /// </summary>
    /// <param name="context">The symbol analysis context.</param>
    internal static void AnalyzeProperty(in SymbolAnalysisContext context)
    {
        var property = (IPropertySymbol)context.Symbol;
        var directAttr = GetDirectConstAttribute(property);
        var isMutable = IsMarkedMutable(property);
        if (directAttr is not null && isMutable)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                ConstMutationAnalyzer.ConflictingConstContract,
                GetLocation(directAttr, property, context.CancellationToken),
                property.Name));
            return;
        }

        if (isMutable)
        {
            if (TryGetPropertyInheritedDepths(property, out var inheritedMutableDepths) && inheritedMutableDepths != 0)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    ConstMutationAnalyzer.ConflictingConstContract,
                    GetMutableLocation(property, context.CancellationToken),
                    property.Name));
            }

            return;
        }

        if (directAttr is null
            || !TryGetAttributeDepths(directAttr, out var declaredDepths)
            || !TryGetPropertyInheritedDepths(property, out var inheritedDepths)
            || (declaredDepths & inheritedDepths) == inheritedDepths)
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            ConstMutationAnalyzer.ConflictingConstContract,
            GetLocation(directAttr, property, context.CancellationToken),
            property.Name));
    }

    /// <summary>
    /// Validates const and mutable contracts on fields.
    /// </summary>
    /// <param name="context">The symbol analysis context.</param>
    internal static void AnalyzeField(in SymbolAnalysisContext context)
    {
        var field = (IFieldSymbol)context.Symbol;
        if (GetDirectConstAttribute(field) is not { } constAttr || !IsMutableField(field))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            ConstMutationAnalyzer.ConflictingConstContract,
            GetLocation(constAttr, field, context.CancellationToken),
            field.Name));
    }

    /// <summary>
    /// Determines whether <paramref name="field"/> is marked with <c>MutableAttribute</c>.
    /// </summary>
    /// <param name="field">The field symbol to inspect.</param>
    /// <returns><see langword="true"/> when <paramref name="field"/> is marked mutable.</returns>
    internal static bool IsMutableField(IFieldSymbol field)
    {
        return IsMarkedMutable(field);
    }

    /// <summary>
    /// Determines whether <paramref name="symbol"/> is marked with <c>MutableAttribute</c>.
    /// </summary>
    /// <param name="symbol">The symbol to inspect.</param>
    /// <returns><see langword="true"/> when <paramref name="symbol"/> is marked mutable.</returns>
    internal static bool IsMarkedMutable(ISymbol symbol)
    {
        return symbol.GetAttributes().Any(candidate =>
            candidate.AttributeClass?.ToDisplayString() == MUTABLE_ATTRIBUTE_NAME);
    }

    /// <summary>
    /// Determines whether <paramref name="method"/> has <c>[return: Mutable]</c>.
    /// </summary>
    /// <param name="method">The method symbol to inspect.</param>
    /// <returns><see langword="true"/> when the return value is marked mutable.</returns>
    internal static bool IsReturnMarkedMutable(IMethodSymbol method)
    {
        return method.GetReturnTypeAttributes().Any(candidate =>
            candidate.AttributeClass?.ToDisplayString() == MUTABLE_ATTRIBUTE_NAME);
    }

    /// <summary>
    /// Determines whether <paramref name="symbol"/> carries a direct <c>[Const]</c> attribute.
    /// </summary>
    /// <param name="symbol">The symbol to inspect.</param>
    /// <returns><see langword="true"/> when a direct <c>[Const]</c> attribute is present.</returns>
    internal static bool HasDirectConstAttribute(ISymbol symbol)
    {
        return GetDirectConstAttribute(symbol) is not null;
    }

    /// <summary>
    /// Gets the type-level <c>[Const]</c> depth mask declared on <paramref name="type"/> or its base/interface hierarchy.
    /// </summary>
    /// <param name="type">The type symbol to inspect.</param>
    /// <param name="depths">The union of type-level const depths.</param>
    /// <returns><see langword="true"/> when at least one type-level contract applies.</returns>
    internal static bool TryGetTypeConstDepths(ITypeSymbol? type, out uint depths)
    {
        depths = 0;
        if (type is not INamedTypeSymbol namedType)
        {
            return false;
        }

        var found = false;
        for (var current = namedType; current is not null; current = current.BaseType)
        {
            if (TryGetDirectConstDepths(current, out var directDepths))
            {
                depths |= directDepths;
                found = true;
            }
        }

        foreach (var iface in namedType.AllInterfaces)
        {
            if (TryGetDirectConstDepths(iface, out var ifaceDepths))
            {
                depths |= ifaceDepths;
                found = true;
            }
        }

        return found;
    }

    /// <summary>
    /// Gets the default const depth mask inherited by values (locals, parameters, fields, returns) of a type-level <c>[Const]</c> type.
    /// </summary>
    /// <param name="type">The value type.</param>
    /// <param name="depths">The value-shifted depth mask (<c>DEPTH0</c> of the type maps to <c>DEPTH1</c>).</param>
    /// <returns><see langword="true"/> when a type-level contract applies to values of <paramref name="type"/>.</returns>
    internal static bool TryGetValueTypeDefaultConstDepths(ITypeSymbol? type, out uint depths)
    {
        if (!TryGetTypeConstDepths(type, out var typeDepths))
        {
            depths = 0;
            return false;
        }

        depths = ConstDepthMask.ShiftLeftSaturating(typeDepths, 1);
        return depths != 0;
    }

    /// <summary>
    /// Gets the effective direct and inherited const depth mask for a symbol.
    /// </summary>
    /// <param name="symbol">The symbol whose contract is requested.</param>
    /// <param name="depths">The union of all applicable const depth masks.</param>
    /// <returns><see langword="true"/> when at least one contract exists.</returns>
    internal static bool TryGetConstDepths(ISymbol symbol, out uint depths)
    {
        var visited = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        return TryGetConstDepths(symbol, visited, out depths);
    }

    /// <summary>
    /// Gets the effective direct and inherited return-value const depth mask for a method.
    /// </summary>
    /// <param name="method">The method whose return contract is requested.</param>
    /// <param name="depths">The union of all applicable return const depth masks.</param>
    /// <returns><see langword="true"/> when at least one return contract exists.</returns>
    internal static bool TryGetReturnConstDepths(IMethodSymbol method, out uint depths)
    {
        var visited = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        return TryGetReturnConstDepths(method, visited, out depths);
    }

    /// <summary>
    /// Gets the effective direct and inherited return-value const depth mask for a property getter.
    /// </summary>
    /// <param name="property">The property whose getter return contract is requested.</param>
    /// <param name="depths">The union of all applicable return const depth masks.</param>
    /// <returns><see langword="true"/> when at least one return contract exists.</returns>
    internal static bool TryGetReturnConstDepths(IPropertySymbol property, out uint depths)
    {
        if (property.GetMethod is not { } getter)
        {
            depths = 0;
            return false;
        }

        return TryGetReturnConstDepths(getter, out depths);
    }

    /// <summary>
    /// Gets the effective contract for a property accessor while preserving accessor-over-property precedence.
    /// </summary>
    /// <param name="accessor">The property accessor.</param>
    /// <param name="depths">The effective protected depths.</param>
    /// <returns><see langword="true"/> when an explicit or inherited contract exists.</returns>
    internal static bool TryGetAccessorDepths(IMethodSymbol accessor, out uint depths)
    {
        if (accessor.AssociatedSymbol is not IPropertySymbol property)
        {
            return TryGetConstDepths(accessor, out depths);
        }

        bool found;
        uint declaredDepths;
        if (TryGetDirectConstDepths(accessor, out declaredDepths))
        {
            found = true;
        }
        else if (IsMarkedMutable(accessor))
        {
            found = false;
            declaredDepths = 0;
        }
        else if (TryGetDirectConstDepths(property, out declaredDepths))
        {
            found = true;
        }
        else if (IsMarkedMutable(property))
        {
            found = false;
            declaredDepths = 0;
        }
        else if (!accessor.IsStatic
                 && !(accessor.MethodKind == MethodKind.PropertySet && accessor.IsInitOnly)
                 && TryGetTypeConstDepths(accessor.ContainingType, out declaredDepths))
        {
            found = true;
        }
        else
        {
            found = false;
            declaredDepths = 0;
        }

        depths = found ? declaredDepths : 0;

        var visited = new HashSet<ISymbol>(SymbolEqualityComparer.Default)
        {
            accessor,
            property,
        };
        found |= UnionContractSources(accessor, visited, ref depths);
        found |= UnionContractSources(property, visited, ref depths);
        return found;
    }

    /// <summary>
    /// Determines whether a method is one of the <c>AsConst.Local</c> overloads.
    /// </summary>
    /// <param name="method">The method to inspect.</param>
    /// <returns><see langword="true"/> when the method is <c>AsConst.Local</c>.</returns>
    internal static bool IsConstLocal(IMethodSymbol method)
    {
        return method.Name == "Local" && method.ContainingType?.ToDisplayString() == EXPLICIT_TYPE_NAME;
    }

    /// <summary>
    /// Determines whether <paramref name="owningSymbol"/> or any of its parameters, return contract, or extension receiver has a const contract.
    /// </summary>
    /// <param name="owningSymbol">The method or property accessor symbol.</param>
    /// <returns><see langword="true"/> when at least one explicit or inherited contract applies.</returns>
    internal static bool HasAnyContract(ISymbol owningSymbol)
    {
        if (owningSymbol is IMethodSymbol { MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet, } accessor)
        {
            if (TryGetAccessorDepths(accessor, out _))
            {
                return true;
            }
        }
        else if (TryGetConstDepths(owningSymbol, out _))
        {
            return true;
        }

        if (owningSymbol is IMethodSymbol method)
        {
            if (TryGetReturnConstDepths(method, out _))
            {
                return true;
            }

            if (method.Parameters.Any(parameter => TryGetConstDepths(parameter, out _)))
            {
                return true;
            }

            if (method.AssociatedSymbol is IPropertySymbol property
                && property.Parameters.Any(parameter => TryGetConstDepths(parameter, out _)))
            {
                return true;
            }
        }

        return GetExtensionReceiverParameter(owningSymbol) is { } extReceiver
               && TryGetConstDepths(extReceiver, out _);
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

    private static bool IsExtensionReceiverParameter(IParameterSymbol parameter)
    {
        return parameter.ContainingType is { IsExtension: true, ExtensionParameter: { } receiver, }
               && SymbolEqualityComparer.Default.Equals(receiver, parameter);
    }

    private static bool TryGetConstDepths(ISymbol symbol, HashSet<ISymbol> visited, out uint depths)
    {
        if (!visited.Add(symbol))
        {
            depths = 0;
            return false;
        }

        var found = TryGetDirectConstDepths(symbol, out depths);
        if (!found && !IsMarkedMutable(symbol) && TryGetDefaultConstDepthsForSymbol(symbol, out var defaultDepths))
        {
            depths |= defaultDepths;
            found = true;
        }

        if (!IsMarkedMutable(symbol) && TryGetValueTypeDefaultForMember(symbol, out var valueTypeDepths))
        {
            depths |= valueTypeDepths;
            found = true;
        }

        found |= UnionContractSources(symbol, visited, ref depths);
        return found;
    }

    private static bool TryGetDefaultConstDepthsForSymbol(ISymbol symbol, out uint depths)
    {
        switch (symbol)
        {
            case IMethodSymbol method
                when !method.IsStatic
                     && method.MethodKind is not (MethodKind.Constructor or MethodKind.StaticConstructor or MethodKind.Destructor)
                     && !(method.MethodKind == MethodKind.PropertySet && method.IsInitOnly):
                return TryGetTypeConstDepths(method.ContainingType, out depths);

            case IPropertySymbol { IsStatic: false, } property:
                return TryGetTypeConstDepths(property.ContainingType, out depths);

            default:
                depths = 0;
                return false;
        }
    }

    private static bool TryGetValueTypeDefaultForMember(ISymbol symbol, out uint depths)
    {
        var type = symbol switch
        {
            IParameterSymbol { RefKind: not RefKind.Out, } parameter => parameter.Type,
            IFieldSymbol field => field.Type,
            _ => null,
        };
        return TryGetValueTypeDefaultConstDepths(type, out depths);
    }

    private static bool TryGetMethodInheritedDepths(IMethodSymbol method, out uint inheritedDepths)
    {
        var hasInherited = TryGetInheritedConstDepths(method, out inheritedDepths);
        if (method.MethodKind is MethodKind.PropertyGet or MethodKind.PropertySet
            && method.AssociatedSymbol is IPropertySymbol associatedProperty
            && TryGetInheritedConstDepths(associatedProperty, out var inheritedPropertyDepths))
        {
            inheritedDepths |= inheritedPropertyDepths;
            hasInherited = true;
        }

        return hasInherited;
    }

    private static bool TryGetPropertyInheritedDepths(IPropertySymbol property, out uint inheritedDepths)
    {
        var hasInherited = TryGetInheritedConstDepths(property, out inheritedDepths);
        if (property.GetMethod is { } getter
            && GetDirectConstAttribute(getter) is null
            && TryGetInheritedConstDepths(getter, out var inheritedGetterDepths))
        {
            inheritedDepths |= inheritedGetterDepths;
            hasInherited = true;
        }

        if (property.SetMethod is { } setter
            && GetDirectConstAttribute(setter) is null
            && TryGetInheritedConstDepths(setter, out var inheritedSetterDepths))
        {
            inheritedDepths |= inheritedSetterDepths;
            hasInherited = true;
        }

        return hasInherited;
    }

    private static bool TryGetInheritedConstDepths(ISymbol symbol, out uint depths)
    {
        depths = 0;
        var visited = new HashSet<ISymbol>(SymbolEqualityComparer.Default) { symbol, };
        return UnionContractSources(symbol, visited, ref depths);
    }

    private static bool UnionContractSources(ISymbol symbol, HashSet<ISymbol> visited, ref uint depths)
    {
        // Implementations must honor every base and interface promise, so depth masks compose by union.
        var found = false;
        foreach (var source in GetContractSources(symbol))
        {
            if (TryGetConstDepths(source, visited, out var inheritedDepths))
            {
                depths |= inheritedDepths;
                found = true;
            }
        }

        return found;
    }

    private static bool TryGetReturnConstDepths(IMethodSymbol method, HashSet<IMethodSymbol> visited, out uint depths)
    {
        if (!visited.Add(method))
        {
            depths = 0;
            return false;
        }

        var found = TryGetDirectReturnConstDepths(method, out depths);
        if (!IsReturnMarkedMutable(method)
            && !method.ReturnsVoid
            && TryGetValueTypeDefaultConstDepths(method.ReturnType, out var valueTypeDepths))
        {
            depths |= valueTypeDepths;
            found = true;
        }

        found |= UnionReturnContractSources(method, visited, ref depths);
        return found;
    }

    private static bool TryGetInheritedReturnConstDepths(IMethodSymbol method, out uint depths)
    {
        depths = 0;
        var visited = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default) { method, };
        return UnionReturnContractSources(method, visited, ref depths);
    }

    private static bool UnionReturnContractSources(IMethodSymbol method, HashSet<IMethodSymbol> visited, ref uint depths)
    {
        var found = false;
        foreach (var source in GetMethodSources(method))
        {
            if (TryGetReturnConstDepths(source, visited, out var inheritedDepths))
            {
                depths |= inheritedDepths;
                found = true;
            }
        }

        return found;
    }

    private static bool TryGetDirectConstDepths(ISymbol symbol, out uint depths)
    {
        if (GetDirectConstAttribute(symbol) is not { } attribute)
        {
            depths = 0;
            return false;
        }

        return TryGetAttributeDepths(attribute, out depths);
    }

    private static bool TryGetDirectReturnConstDepths(IMethodSymbol method, out uint depths)
    {
        if (GetDirectReturnConstAttribute(method) is not { } attribute)
        {
            depths = 0;
            return false;
        }

        return TryGetAttributeDepths(attribute, out depths);
    }

    private static bool TryGetAttributeDepths(AttributeData attribute, out uint depths)
    {
        if (attribute.ConstructorArguments.IsEmpty)
        {
            depths = uint.MaxValue;
            return true;
        }

        if (attribute.ConstructorArguments[0].Value is uint value)
        {
            depths = value;
            return true;
        }

        depths = 0;
        return false;
    }

    private static IEnumerable<ISymbol> GetContractSources(ISymbol symbol)
    {
        switch (symbol)
        {
            case IParameterSymbol parameter when parameter.ContainingSymbol is IMethodSymbol method:
                foreach (var source in GetMethodSources(method))
                {
                    if (parameter.Ordinal < source.Parameters.Length)
                    {
                        yield return source.Parameters[parameter.Ordinal];
                    }
                }

                break;

            case IParameterSymbol parameter when parameter.ContainingSymbol is IPropertySymbol property:
                foreach (var source in GetContractSources(property).OfType<IPropertySymbol>())
                {
                    if (parameter.Ordinal < source.Parameters.Length)
                    {
                        yield return source.Parameters[parameter.Ordinal];
                    }
                }

                break;

            case IMethodSymbol method:
                foreach (var source in GetMethodSources(method))
                {
                    yield return source;
                }

                break;

            case IPropertySymbol property:
                if (property.OverriddenProperty is not null)
                {
                    yield return property.OverriddenProperty;
                }

                foreach (var source in property.ExplicitInterfaceImplementations)
                {
                    yield return source;
                }

                foreach (var source in GetImplicitInterfaceImplementations(property))
                {
                    yield return source;
                }

                break;
        }
    }

    private static IEnumerable<IMethodSymbol> GetMethodSources(IMethodSymbol method)
    {
        if (method.OverriddenMethod is not null)
        {
            yield return method.OverriddenMethod;
        }

        foreach (var source in method.ExplicitInterfaceImplementations)
        {
            yield return source;
        }

        if (method.ContainingType is null or { IsExtension: true, })
        {
            yield break;
        }

        foreach (var interfaceType in method.ContainingType.AllInterfaces)
        {
            foreach (var member in interfaceType.GetMembers().OfType<IMethodSymbol>())
            {
                if (SymbolEqualityComparer.Default.Equals(method.ContainingType.FindImplementationForInterfaceMember(member), method))
                {
                    yield return member;
                }
            }
        }
    }

    private static IEnumerable<IPropertySymbol> GetImplicitInterfaceImplementations(IPropertySymbol property)
    {
        if (property.ContainingType is null or { IsExtension: true, })
        {
            yield break;
        }

        foreach (var interfaceType in property.ContainingType.AllInterfaces)
        {
            foreach (var member in interfaceType.GetMembers().OfType<IPropertySymbol>())
            {
                if (SymbolEqualityComparer.Default.Equals(property.ContainingType.FindImplementationForInterfaceMember(member), property))
                {
                    yield return member;
                }
            }
        }
    }

    private static AttributeData? GetDirectConstAttribute(ISymbol symbol)
    {
        return symbol.GetAttributes().FirstOrDefault(candidate =>
            candidate.AttributeClass?.ToDisplayString() == CONST_ATTRIBUTE_NAME);
    }

    private static AttributeData? GetDirectReturnConstAttribute(IMethodSymbol method)
    {
        return method.GetReturnTypeAttributes().FirstOrDefault(candidate =>
            candidate.AttributeClass?.ToDisplayString() == CONST_ATTRIBUTE_NAME);
    }

    private static Location GetLocation(AttributeData attribute, ISymbol symbol, CancellationToken cancellationToken)
    {
        return attribute.ApplicationSyntaxReference?.GetSyntax(cancellationToken).GetLocation()
            ?? symbol.Locations.FirstOrDefault()
            ?? Location.None;
    }

    private static Location GetMutableLocation(ISymbol symbol, CancellationToken cancellationToken)
    {
        var mutableAttr = symbol.GetAttributes().FirstOrDefault(candidate =>
            candidate.AttributeClass?.ToDisplayString() == MUTABLE_ATTRIBUTE_NAME);
        return mutableAttr is not null
            ? GetLocation(mutableAttr, symbol, cancellationToken)
            : symbol.Locations.FirstOrDefault() ?? Location.None;
    }

    private static Location GetReturnMutableLocation(IMethodSymbol method, CancellationToken cancellationToken)
    {
        var mutableAttr = method.GetReturnTypeAttributes().FirstOrDefault(candidate =>
            candidate.AttributeClass?.ToDisplayString() == MUTABLE_ATTRIBUTE_NAME);
        return mutableAttr is not null
            ? GetLocation(mutableAttr, method, cancellationToken)
            : method.Locations.FirstOrDefault() ?? Location.None;
    }
}