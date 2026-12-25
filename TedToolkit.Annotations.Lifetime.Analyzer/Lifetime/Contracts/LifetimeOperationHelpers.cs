// -----------------------------------------------------------------------
// <copyright file="LifetimeOperationHelpers.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace TedToolkit.Annotations.Analyzer.Lifetime.Contracts;

/// <summary>
/// Provides Roslyn <see cref="IOperation"/> unwrapping helpers for resolving referenced symbols, members, and receivers.
/// </summary>
internal static class LifetimeOperationHelpers
{
    /// <summary>
    /// Unwraps a <c>ConfigureAwait(...)</c> call returning <c>System.Runtime.CompilerServices.ConfiguredAsyncDisposable</c>.
    /// </summary>
    /// <param name="operation">The operation to inspect.</param>
    /// <param name="source">The underlying async-disposable operand when matched.</param>
    /// <returns><see langword="true"/> if <paramref name="operation"/> is a <c>ConfiguredAsyncDisposable</c> wrapper.</returns>
    internal static bool TryUnwrapConfiguredAsyncDisposable(IOperation? operation, out IOperation source)
    {
        if (operation is IInvocationOperation invocation
            && invocation.TargetMethod.Name == "ConfigureAwait"
            && invocation.Type is INamedTypeSymbol returnType
            && BuiltInContracts.GetMetadataFullName(returnType.OriginalDefinition)
                == "System.Runtime.CompilerServices.ConfiguredAsyncDisposable")
        {
            if (invocation.Instance is { } instance)
            {
                source = instance;
                return true;
            }

            if (invocation.Arguments.Length > 0)
            {
                source = invocation.Arguments[0].Value;
                return true;
            }
        }

        source = null!;
        return false;
    }

    /// <summary>
    /// Resolves the referenced <see cref="ILocalSymbol"/> from <paramref name="operation"/>, unwrapping conversions, declarations, and conditional access.
    /// </summary>
    /// <param name="operation">The operation to inspect.</param>
    /// <returns>The referenced local symbol, or <see langword="null"/>.</returns>
    internal static ILocalSymbol? GetReferencedLocal(IOperation? operation)
    {
        return operation switch
        {
            ILocalReferenceOperation localReference => localReference.Local,
            IDeclarationExpressionOperation declaration => GetReferencedLocal(declaration.Expression),
            IConditionalAccessInstanceOperation conditionalAccess =>
                GetReferencedLocal(GetConditionalAccessReceiver(conditionalAccess)),
            IInvocationOperation invocation when TryUnwrapConfiguredAsyncDisposable(invocation, out var source) =>
                GetReferencedLocal(source),
            IConversionOperation conversion => GetReferencedLocal(conversion.Operand),
            IParenthesizedOperation parenthesized => GetReferencedLocal(parenthesized.Operand),
            _ => null,
        };
    }

    /// <summary>
    /// Resolves the referenced local or parameter <see cref="ISymbol"/> from <paramref name="operation"/>.
    /// </summary>
    /// <param name="operation">The operation to inspect.</param>
    /// <returns>The referenced local or parameter symbol, or <see langword="null"/>.</returns>
    internal static ISymbol? GetReferencedSymbol(IOperation? operation)
    {
        return operation switch
        {
            ILocalReferenceOperation localReference => localReference.Local,
            IParameterReferenceOperation parameterReference => parameterReference.Parameter,
            IDeclarationExpressionOperation declaration => GetReferencedSymbol(declaration.Expression),
            IConditionalAccessInstanceOperation conditionalAccess =>
                GetReferencedSymbol(GetConditionalAccessReceiver(conditionalAccess)),
            IInvocationOperation invocation when TryUnwrapConfiguredAsyncDisposable(invocation, out var source) =>
                GetReferencedSymbol(source),
            IConversionOperation conversion => GetReferencedSymbol(conversion.Operand),
            IParenthesizedOperation parenthesized => GetReferencedSymbol(parenthesized.Operand),
            _ => null,
        };
    }

    /// <summary>
    /// Resolves the referenced <see cref="IFieldSymbol"/> from <paramref name="operation"/>.
    /// </summary>
    /// <param name="operation">The operation to inspect.</param>
    /// <returns>The referenced field symbol, or <see langword="null"/>.</returns>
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
    /// Resolves the referenced <see cref="IPropertySymbol"/> from <paramref name="operation"/>.
    /// </summary>
    /// <param name="operation">The operation to inspect.</param>
    /// <returns>The referenced property symbol, or <see langword="null"/>.</returns>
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
    /// Resolves the referenced <see cref="IParameterSymbol"/> from <paramref name="operation"/>.
    /// </summary>
    /// <param name="operation">The operation to inspect.</param>
    /// <returns>The referenced parameter symbol, or <see langword="null"/>.</returns>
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
    /// Walks up from <paramref name="operation"/> to find the receiver expression of the enclosing <see cref="IConditionalAccessOperation"/>.
    /// </summary>
    /// <param name="operation">The conditional access instance operation.</param>
    /// <returns>The receiver operation, or <see langword="null"/>.</returns>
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
    /// Determines whether <paramref name="operation"/> refers to the current <see langword="this"/> instance of <paramref name="ownerType"/>.
    /// </summary>
    /// <param name="operation">The receiver operation (or <see langword="null"/> for implicit instance access).</param>
    /// <param name="ownerType">The owning type to compare against.</param>
    /// <returns><see langword="true"/> if <paramref name="operation"/> targets the current instance of <paramref name="ownerType"/>.</returns>
    internal static bool IsCurrentInstanceReference(IOperation? operation, INamedTypeSymbol? ownerType)
    {
        if (ownerType is null or { IsExtension: true, })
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
    /// Enumerates all iteration locals declared or referenced by <paramref name="operation"/>.
    /// </summary>
    /// <param name="operation">The <see langword="foreach"/> loop operation.</param>
    /// <returns>The iteration local symbols.</returns>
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

    /// <summary>
    /// Determines whether <paramref name="invocation"/> is a call to <c>System.Threading.Interlocked.Exchange</c>.
    /// </summary>
    /// <param name="invocation">The invocation operation.</param>
    /// <returns><see langword="true"/> if the call is <c>Interlocked.Exchange</c>.</returns>
    internal static bool IsInterlockedExchange(IInvocationOperation invocation)
    {
        return invocation.TargetMethod.Name == "Exchange"
            && invocation.TargetMethod.ContainingType?.Name == "Interlocked"
            && invocation.TargetMethod.ContainingType.ContainingNamespace?.ToDisplayString() == "System.Threading"
            && invocation.Arguments.Length == 2;
    }

    /// <summary>
    /// Determines whether <paramref name="invocation"/> is a call to <c>System.Threading.Interlocked.CompareExchange</c>.
    /// </summary>
    /// <param name="invocation">The invocation operation.</param>
    /// <returns><see langword="true"/> if the call is <c>Interlocked.CompareExchange</c>.</returns>
    internal static bool IsInterlockedCompareExchange(IInvocationOperation invocation)
    {
        return invocation.TargetMethod.Name == "CompareExchange"
            && invocation.TargetMethod.ContainingType?.Name == "Interlocked"
            && invocation.TargetMethod.ContainingType.ContainingNamespace?.ToDisplayString() == "System.Threading"
            && invocation.Arguments.Length == 3;
    }

    /// <summary>
    /// Determines whether <paramref name="operation"/> represents a <see langword="null"/> or <see langword="default"/> value.
    /// </summary>
    /// <param name="operation">The operation to inspect.</param>
    /// <returns><see langword="true"/> if <paramref name="operation"/> is <see langword="null"/> or <see langword="default"/>.</returns>
    internal static bool IsNullOrDefaultOperation(IOperation? operation)
    {
        while (operation is IConversionOperation or IParenthesizedOperation)
        {
            operation = operation is IConversionOperation conversion
                ? conversion.Operand
                : ((IParenthesizedOperation)operation).Operand;
        }

        return operation is IDefaultValueOperation
            || operation?.ConstantValue is { HasValue: true, Value: null, };
    }

    /// <summary>
    /// Determines whether <paramref name="invocation"/> is a call to <c>System.Threading.Volatile.Read</c>.
    /// </summary>
    /// <param name="invocation">The invocation operation.</param>
    /// <returns><see langword="true"/> if the call is <c>Volatile.Read</c>.</returns>
    internal static bool IsVolatileRead(IInvocationOperation invocation)
    {
        return invocation.TargetMethod.Name == "Read"
            && invocation.TargetMethod.ContainingType?.Name == "Volatile"
            && invocation.TargetMethod.ContainingType.ContainingNamespace?.ToDisplayString() == "System.Threading"
            && invocation.Arguments.Length == 1;
    }

    /// <summary>
    /// Determines whether <paramref name="invocation"/> is a call to <c>System.Threading.Volatile.Write</c>.
    /// </summary>
    /// <param name="invocation">The invocation operation.</param>
    /// <returns><see langword="true"/> if the call is <c>Volatile.Write</c>.</returns>
    internal static bool IsVolatileWrite(IInvocationOperation invocation)
    {
        return invocation.TargetMethod.Name == "Write"
            && invocation.TargetMethod.ContainingType?.Name == "Volatile"
            && invocation.TargetMethod.ContainingType.ContainingNamespace?.ToDisplayString() == "System.Threading"
            && invocation.Arguments.Length == 2;
    }
}