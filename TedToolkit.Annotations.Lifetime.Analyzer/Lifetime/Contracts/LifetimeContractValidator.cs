// -----------------------------------------------------------------------
// <copyright file="LifetimeContractValidator.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace TedToolkit.Annotations.Analyzer.Lifetime.Contracts;

/// <summary>
/// Validates <c>[Owned]</c>, <c>[Borrow]</c>, and <c>[Release]</c> declarations (<c>TAL014</c> and <c>TAL015</c>).
/// </summary>
internal static class LifetimeContractValidator
{
    /// <summary>
    /// Gets or performs Register.
    /// </summary>
    /// <param name="context">The context.</param>
    internal static void Register(CompilationStartAnalysisContext context)
    {
        context.RegisterSymbolAction(
            symbolContext => ValidateSymbol(symbolContext.Symbol, symbolContext.ReportDiagnostic),
            SymbolKind.Field,
            SymbolKind.Method,
            SymbolKind.Parameter,
            SymbolKind.Property);
    }

    private static void ValidateSymbol(ISymbol symbol, Action<Diagnostic> reportDiagnostic)
    {
        var directAttributes = LifetimeContractSemantics.GetDirectContractAttributes(symbol)
            .Where(LifetimeContractSemantics.IsLifetimeAttribute)
            .ToList();

        if (directAttributes.Count == 0 && symbol is not IMethodSymbol { MethodKind: MethodKind.Constructor, })
        {
            return;
        }

        // Check for conflicting attributes on the same symbol (e.g., [Owned] + [Borrow] or [Release]).
        var kindCount = (directAttributes.Any(LifetimeContractSemantics.IsOwnedAttribute) ? 1 : 0)
            + (directAttributes.Any(LifetimeContractSemantics.IsBorrowAttribute) ? 1 : 0)
            + (directAttributes.Any(LifetimeContractSemantics.IsReleaseAttribute) ? 1 : 0);

        if (kindCount > 1)
        {
            reportDiagnostic(Diagnostic.Create(
                LifetimeDiagnostics.InvalidLifetimeContract,
                GetLocation(directAttributes[0], symbol),
                symbol.Name));
            return;
        }

        if (symbol is IMethodSymbol method)
        {
            ValidateMethod(method, directAttributes, reportDiagnostic);
        }
        else if (symbol is IParameterSymbol parameter)
        {
            ValidateParameter(parameter, directAttributes, reportDiagnostic);
        }
        else if (symbol is IPropertySymbol property)
        {
            ValidateProperty(property, directAttributes, reportDiagnostic);
        }
        else if (symbol is IFieldSymbol field)
        {
            ValidateField(field, directAttributes, reportDiagnostic);
        }

        CheckInheritanceConflicts(symbol, directAttributes, reportDiagnostic);
    }

    private static void ValidateMethod(
        IMethodSymbol method,
        List<AttributeData> directAttributes,
        Action<Diagnostic> reportDiagnostic)
    {
        // Constructor [Borrow] is on the method itself, not return type.
        var attrs = method.MethodKind == MethodKind.Constructor
            ? method.GetAttributes().Where(LifetimeContractSemantics.IsLifetimeAttribute).ToList()
            : directAttributes;

        foreach (var attr in attrs)
        {
            if (LifetimeContractSemantics.IsOwnedAttribute(attr))
            {
                if (attr.ConstructorArguments.Length > 0)
                {
                    reportDiagnostic(Diagnostic.Create(
                        LifetimeDiagnostics.InvalidLifetimeContract,
                        GetLocation(attr, method),
                        method.Name));
                }
            }
            else if (LifetimeContractSemantics.IsBorrowAttribute(attr))
            {
                if (!LifetimeContractSemantics.TryGetBorrowSpec(method, out var spec))
                {
                    continue;
                }

                if (method.MethodKind == MethodKind.Constructor && spec.Sources.Length == 0)
                {
                    reportDiagnostic(Diagnostic.Create(
                        LifetimeDiagnostics.InvalidLifetimeContract,
                        GetLocation(attr, method),
                        method.Name));
                    continue;
                }

                if (method.IsStatic && spec.Sources.Length == 0)
                {
                    reportDiagnostic(Diagnostic.Create(
                        LifetimeDiagnostics.InvalidLifetimeContract,
                        GetLocation(attr, method),
                        method.Name));
                    continue;
                }

                if (!ValidateBorrowSources(spec, method, !method.IsStatic && method.MethodKind != MethodKind.Constructor))
                {
                    reportDiagnostic(Diagnostic.Create(
                        LifetimeDiagnostics.InvalidLifetimeContract,
                        GetLocation(attr, method),
                        method.Name));
                }
            }
        }
    }

    private static void ValidateParameter(
        IParameterSymbol parameter,
        List<AttributeData> directAttributes,
        Action<Diagnostic> reportDiagnostic)
    {
        var method = parameter.ContainingSymbol as IMethodSymbol;
        foreach (var attr in directAttributes)
        {
            if (LifetimeContractSemantics.IsOwnedAttribute(attr))
            {
                if (attr.ConstructorArguments.Length == 1 && attr.ConstructorArguments[0].Value is bool)
                {
                    if (parameter.RefKind != RefKind.Out
                        || method is null
                        || method.ReturnType.SpecialType != SpecialType.System_Boolean)
                    {
                        reportDiagnostic(Diagnostic.Create(
                            LifetimeDiagnostics.InvalidLifetimeContract,
                            GetLocation(attr, parameter),
                            parameter.Name));
                    }
                }
                else if (attr.ConstructorArguments.Length == 2
                    && attr.ConstructorArguments[0].Value is string condParamName)
                {
                    var condParam = method?.Parameters.FirstOrDefault(p =>
                        string.Equals(p.Name, condParamName, StringComparison.Ordinal));
                    if (condParam is null
                        || condParam.Type.SpecialType != SpecialType.System_Boolean
                        || SymbolEqualityComparer.Default.Equals(condParam, parameter))
                    {
                        reportDiagnostic(Diagnostic.Create(
                            LifetimeDiagnostics.InvalidLifetimeContract,
                            GetLocation(attr, parameter),
                            parameter.Name));
                    }
                }
            }
            else if (LifetimeContractSemantics.IsBorrowAttribute(attr))
            {
                if (method is not null
                    && LifetimeContractSemantics.TryGetBorrowSpec(parameter, out var spec)
                    && !ValidateBorrowSources(spec, method, !method.IsStatic))
                {
                    reportDiagnostic(Diagnostic.Create(
                        LifetimeDiagnostics.InvalidLifetimeContract,
                        GetLocation(attr, parameter),
                        parameter.Name));
                }
            }
        }
    }

    private static void ValidateProperty(
        IPropertySymbol property,
        List<AttributeData> directAttributes,
        Action<Diagnostic> reportDiagnostic)
    {
        foreach (var attr in directAttributes)
        {
            if (LifetimeContractSemantics.IsBorrowAttribute(attr))
            {
                if (LifetimeContractSemantics.TryGetBorrowSpec(property, out var spec))
                {
                    if (property.IsStatic && spec.Sources.Length == 0)
                    {
                        reportDiagnostic(Diagnostic.Create(
                            LifetimeDiagnostics.InvalidLifetimeContract,
                            GetLocation(attr, property),
                            property.Name));
                    }
                    else if (spec.Sources.Any(s =>
                        !string.Equals(s, LifetimeContractSemantics.STATIC_SOURCE, StringComparison.Ordinal)
                        && (!string.Equals(s, LifetimeContractSemantics.THIS_SOURCE, StringComparison.Ordinal) || property.IsStatic)))
                    {
                        reportDiagnostic(Diagnostic.Create(
                            LifetimeDiagnostics.InvalidLifetimeContract,
                            GetLocation(attr, property),
                            property.Name));
                    }
                }
            }
            else if (LifetimeContractSemantics.IsOwnedAttribute(attr) && attr.ConstructorArguments.Length > 0)
            {
                reportDiagnostic(Diagnostic.Create(
                    LifetimeDiagnostics.InvalidLifetimeContract,
                    GetLocation(attr, property),
                    property.Name));
            }
        }
    }

    private static void ValidateField(
        IFieldSymbol field,
        List<AttributeData> directAttributes,
        Action<Diagnostic> reportDiagnostic)
    {
        foreach (var attr in directAttributes)
        {
            if (LifetimeContractSemantics.IsOwnedAttribute(attr) && attr.ConstructorArguments.Length > 0)
            {
                reportDiagnostic(Diagnostic.Create(
                    LifetimeDiagnostics.InvalidLifetimeContract,
                    GetLocation(attr, field),
                    field.Name));
            }
            else if (LifetimeContractSemantics.IsBorrowAttribute(attr)
                && LifetimeContractSemantics.TryGetBorrowSpec(field, out var spec))
            {
                if (spec.Sources.Any(s =>
                    !string.Equals(s, LifetimeContractSemantics.STATIC_SOURCE, StringComparison.Ordinal)
                    && (!string.Equals(s, LifetimeContractSemantics.THIS_SOURCE, StringComparison.Ordinal) || field.IsStatic)))
                {
                    reportDiagnostic(Diagnostic.Create(
                        LifetimeDiagnostics.InvalidLifetimeContract,
                        GetLocation(attr, field),
                        field.Name));
                }
            }
        }
    }

    private static bool ValidateBorrowSources(
        in LifetimeContractSemantics.BorrowSpec spec,
        IMethodSymbol method,
        bool allowThis)
    {
        foreach (var source in spec.Sources)
        {
            if (string.Equals(source, LifetimeContractSemantics.STATIC_SOURCE, StringComparison.Ordinal))
            {
                continue;
            }

            if (string.Equals(source, LifetimeContractSemantics.THIS_SOURCE, StringComparison.Ordinal))
            {
                if (!allowThis)
                {
                    return false;
                }

                continue;
            }

            if (!method.Parameters.Any(p => string.Equals(p.Name, source, StringComparison.Ordinal)))
            {
                return false;
            }
        }

        return true;
    }

    private static void CheckInheritanceConflicts(
        ISymbol symbol,
        List<AttributeData> directAttributes,
        Action<Diagnostic> reportDiagnostic)
    {
        if (directAttributes.Count == 0)
        {
            return;
        }

        var directKind = GetContractKind(directAttributes[0]);
        if (directKind == 0)
        {
            return;
        }

        var relatedAttributes = symbol switch
        {
            IMethodSymbol method => LifetimeContractSemantics.GetRelatedMethods(method).Skip(1)
                .SelectMany(m => m.GetReturnTypeAttributes()),
            IParameterSymbol { ContainingSymbol: IMethodSymbol method, } param =>
                LifetimeContractSemantics.GetRelatedMethods(method).Skip(1)
                    .Where(m => param.Ordinal < m.Parameters.Length)
                    .SelectMany(m => m.Parameters[param.Ordinal].GetAttributes()),
            IPropertySymbol property => LifetimeContractSemantics.GetRelatedProperties(property).Skip(1)
                .SelectMany(p => p.GetAttributes()),
            _ => Array.Empty<AttributeData>(),
        };

        foreach (var relatedAttr in relatedAttributes.Where(LifetimeContractSemantics.IsLifetimeAttribute))
        {
            var relatedKind = GetContractKind(relatedAttr);
            if (relatedKind != 0 && relatedKind != directKind)
            {
                reportDiagnostic(Diagnostic.Create(
                    LifetimeDiagnostics.ConflictingLifetimeContract,
                    GetLocation(directAttributes[0], symbol),
                    symbol.Name));
                return;
            }
        }
    }

    private static int GetContractKind(AttributeData attr)
    {
        if (LifetimeContractSemantics.IsOwnedAttribute(attr))
        {
            return 1;
        }

        if (LifetimeContractSemantics.IsBorrowAttribute(attr))
        {
            return 2;
        }

        if (LifetimeContractSemantics.IsReleaseAttribute(attr))
        {
            return 3;
        }

        return 0;
    }

    private static Location GetLocation(AttributeData attribute, ISymbol symbol)
    {
        return attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? symbol.Locations[0];
    }
}