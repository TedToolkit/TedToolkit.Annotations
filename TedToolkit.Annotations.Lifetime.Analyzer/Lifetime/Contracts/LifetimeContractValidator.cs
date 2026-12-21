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

        if (directAttributes.Count == 0)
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
        foreach (var attr in directAttributes)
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

                var borrowedInputs = LifetimeContractSemantics.GetBorrowedInputParameters(method);
                var invalidStaticThis = spec.IsStatic && spec.IncludeThis;
                var invalidIncludeThisOnStatic = spec.IncludeThis && method.IsStatic;
                var invalidStaticWithBorrowedParams = spec.IsStatic && borrowedInputs.Length > 0;
                var invalidVoidReturn = method.ReturnsVoid;
                var missingSourceOnStaticWithParams = method.IsStatic
                    && !spec.IsStatic
                    && borrowedInputs.Length == 0
                    && method.Parameters.Length > 0;

                if (invalidStaticThis
                    || invalidIncludeThisOnStatic
                    || invalidStaticWithBorrowedParams
                    || invalidVoidReturn
                    || missingSourceOnStaticWithParams)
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
                if (!LifetimeContractSemantics.TryGetBorrowSpec(parameter, out var spec))
                {
                    continue;
                }

                if (spec.IsStatic && spec.IncludeThis)
                {
                    reportDiagnostic(Diagnostic.Create(
                        LifetimeDiagnostics.InvalidLifetimeContract,
                        GetLocation(attr, parameter),
                        parameter.Name));
                    continue;
                }

                if (parameter.RefKind == RefKind.Out)
                {
                    var borrowedInputs = method is not null
                        ? LifetimeContractSemantics.GetBorrowedInputParameters(method)
                        : System.Collections.Immutable.ImmutableArray<IParameterSymbol>.Empty;
                    var invalidOut = (spec.IncludeThis && method?.IsStatic != false)
                        || (spec.IsStatic && borrowedInputs.Length > 0)
                        || (method is { IsStatic: true, }
                            && !spec.IsStatic
                            && borrowedInputs.Length == 0
                            && method.Parameters.Any(p => p.RefKind != RefKind.Out));
                    if (invalidOut)
                    {
                        reportDiagnostic(Diagnostic.Create(
                            LifetimeDiagnostics.InvalidLifetimeContract,
                            GetLocation(attr, parameter),
                            parameter.Name));
                    }
                }
                else
                {
                    var hasBorrowedOut = method?.Parameters.Any(p =>
                        p.RefKind == RefKind.Out && LifetimeContractSemantics.HasBorrowAttribute(p)) ?? false;
                    var invalidInput = spec.IncludeThis
                        || (parameter.Type.TypeKind != TypeKind.Delegate
                            && method is not null
                            && method.MethodKind != MethodKind.Constructor
                            && method.ReturnsVoid
                            && !hasBorrowedOut);
                    if (invalidInput)
                    {
                        reportDiagnostic(Diagnostic.Create(
                            LifetimeDiagnostics.InvalidLifetimeContract,
                            GetLocation(attr, parameter),
                            parameter.Name));
                    }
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
                if (LifetimeContractSemantics.TryGetBorrowSpec(property, out var spec)
                    && ((spec.IsStatic && spec.IncludeThis) || (spec.IncludeThis && property.IsStatic)))
                {
                    reportDiagnostic(Diagnostic.Create(
                        LifetimeDiagnostics.InvalidLifetimeContract,
                        GetLocation(attr, property),
                        property.Name));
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
                if ((spec.IsStatic && spec.IncludeThis) || (spec.IncludeThis && field.IsStatic))
                {
                    reportDiagnostic(Diagnostic.Create(
                        LifetimeDiagnostics.InvalidLifetimeContract,
                        GetLocation(attr, field),
                        field.Name));
                }
            }
        }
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