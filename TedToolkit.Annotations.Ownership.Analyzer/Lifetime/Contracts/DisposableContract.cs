// -----------------------------------------------------------------------
// <copyright file="DisposableContract.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using Microsoft.CodeAnalysis;

namespace TedToolkit.Annotations.Analyzer.Lifetime.Contracts;

/// <summary>
/// Describes the synchronous and asynchronous disposal contracts available in a compilation.
/// </summary>
internal sealed class DisposableContract
{
    private const string DISPOSABLE_TYPE_NAME = "System.IDisposable";

    private const string ASYNC_DISPOSABLE_TYPE_NAME = "System.IAsyncDisposable";

    private const string SAFE_HANDLE_TYPE_NAME = "System.Runtime.InteropServices.SafeHandle";

    private const string VALUE_TASK_TYPE_NAME = "System.Threading.Tasks.ValueTask";

    private readonly IMethodSymbol? _safeHandleReleaseMethod;

    private readonly INamedTypeSymbol? _valueTaskType;

    private DisposableContract(
        INamedTypeSymbol? disposableType,
        INamedTypeSymbol? asyncDisposableType,
        INamedTypeSymbol? safeHandleType,
        INamedTypeSymbol? valueTaskType)
    {
        DisposableType = disposableType;
        AsyncDisposableType = asyncDisposableType;
        _valueTaskType = valueTaskType;
        DisposeMethod = disposableType?.GetMembers("Dispose").OfType<IMethodSymbol>().SingleOrDefault();
        DisposeAsyncMethod = asyncDisposableType?.GetMembers("DisposeAsync").OfType<IMethodSymbol>().SingleOrDefault();
        _safeHandleReleaseMethod = safeHandleType
            ?.GetMembers("ReleaseHandle")
            .OfType<IMethodSymbol>()
            .SingleOrDefault(method => method.Parameters.Length == 0);
    }

    /// <summary>
    /// Gets the IDisposable type.
    /// </summary>
    internal INamedTypeSymbol? DisposableType { get; }

    /// <summary>
    /// Gets the IAsyncDisposable type.
    /// </summary>
    internal INamedTypeSymbol? AsyncDisposableType { get; }

    /// <summary>
    /// Gets the IDisposable.Dispose interface method.
    /// </summary>
    internal IMethodSymbol? DisposeMethod { get; }

    /// <summary>
    /// Gets the IAsyncDisposable.DisposeAsync interface method.
    /// </summary>
    internal IMethodSymbol? DisposeAsyncMethod { get; }

    /// <summary>
    /// Creates the disposal contract for a compilation.
    /// </summary>
    /// <param name="compilation">The compilation that supplies framework type symbols.</param>
    /// <returns>A contract bound to the disposal interfaces available in the compilation.</returns>
    internal static DisposableContract Create(Compilation compilation)
    {
        return new(
            compilation.GetTypeByMetadataName(DISPOSABLE_TYPE_NAME),
            compilation.GetTypeByMetadataName(ASYNC_DISPOSABLE_TYPE_NAME),
            compilation.GetTypeByMetadataName(SAFE_HANDLE_TYPE_NAME),
            compilation.GetTypeByMetadataName(VALUE_TASK_TYPE_NAME));
    }

    /// <summary>
    /// Determines whether the compilation exposes either disposal interface.
    /// </summary>
    internal bool IsAvailable
    {
        get
        {
            return DisposableType is not null || AsyncDisposableType is not null;
        }
    }

    /// <summary>
    /// Determines whether a type supports synchronous or asynchronous disposal.
    /// </summary>
    /// <param name="type">The type to inspect.</param>
    /// <returns><see langword="true"/> when the type implements either disposal interface.</returns>
    internal bool IsDisposable(ITypeSymbol type)
    {
        return Implements(type, DisposableType) || Implements(type, AsyncDisposableType);
    }

    /// <summary>
    /// Determines whether a type supports synchronous disposal.
    /// </summary>
    /// <param name="type">The type to inspect.</param>
    /// <returns><see langword="true"/> when the type implements <see cref="IDisposable"/>.</returns>
    internal bool IsSynchronouslyDisposable(ITypeSymbol type)
    {
        return Implements(type, DisposableType);
    }

    /// <summary>
    /// Determines whether a type supports asynchronous disposal.
    /// </summary>
    /// <param name="type">The type to inspect.</param>
    /// <returns><see langword="true"/> when the type implements <c>IAsyncDisposable</c>.</returns>
    internal bool IsAsynchronouslyDisposable(ITypeSymbol type)
    {
        return Implements(type, AsyncDisposableType);
    }

    /// <summary>
    /// Determines whether an invocation calls the IDisposable contract.
    /// </summary>
    /// <param name="method">The invoked method.</param>
    /// <returns><see langword="true"/> for `IDisposable.Dispose` or its implementation.</returns>
    internal bool IsSynchronousRelease(IMethodSymbol method)
    {
        return IsInterfaceContractMethod(method, DisposableType, DisposeMethod);
    }

    /// <summary>
    /// Determines whether an invocation calls the IAsyncDisposable contract.
    /// </summary>
    /// <param name="method">The invoked method.</param>
    /// <returns><see langword="true"/> for `IAsyncDisposable.DisposeAsync` or its implementation.</returns>
    internal bool IsAsynchronousRelease(IMethodSymbol method)
    {
        return IsInterfaceContractMethod(method, AsyncDisposableType, DisposeAsyncMethod);
    }

    /// <summary>
    /// Finds a type's implementation of IDisposable.Dispose.
    /// </summary>
    /// <param name="type">The implementing type.</param>
    /// <returns>The method that implements `IDisposable.Dispose`, or <see langword="null"/>.</returns>
    internal IMethodSymbol? GetSynchronousReleaseMethod(INamedTypeSymbol type)
    {
        return DisposeMethod is null ? null : type.FindImplementationForInterfaceMember(DisposeMethod) as IMethodSymbol;
    }

    /// <summary>
    /// Finds a type's implementation of IAsyncDisposable.DisposeAsync.
    /// </summary>
    /// <param name="type">The implementing type.</param>
    /// <returns>The method that implements `IAsyncDisposable.DisposeAsync`, or <see langword="null"/>.</returns>
    internal IMethodSymbol? GetAsynchronousReleaseMethod(INamedTypeSymbol type)
    {
        return DisposeAsyncMethod is null ? null : type.FindImplementationForInterfaceMember(DisposeAsyncMethod) as IMethodSymbol;
    }

    /// <summary>
    /// Determines whether a method is the standard <c>Dispose(bool)</c> pattern hook.
    /// </summary>
    /// <param name="method">The method to inspect.</param>
    /// <returns><see langword="true"/> when <paramref name="method"/> matches <c>void Dispose(bool)</c>.</returns>
    internal static bool IsDisposeBoolMethod(IMethodSymbol method)
    {
        return !method.IsStatic
            && method.MethodKind == MethodKind.Ordinary
            && method.Name == "Dispose"
            && method.ReturnsVoid
            && method.Parameters.Length == 1
            && method.Parameters[0].Type.SpecialType == SpecialType.System_Boolean
            && method.Parameters[0].RefKind == RefKind.None;
    }

    /// <summary>
    /// Determines whether a method is the standard <c>DisposeAsyncCore()</c> pattern hook.
    /// </summary>
    /// <param name="method">The method to inspect.</param>
    /// <returns><see langword="true"/> when <paramref name="method"/> matches <c>ValueTask DisposeAsyncCore()</c>.</returns>
    internal bool IsDisposeAsyncCoreMethod(IMethodSymbol method)
    {
        return !method.IsStatic
            && method.MethodKind == MethodKind.Ordinary
            && method.Name == "DisposeAsyncCore"
            && method.Parameters.Length == 0
            && IsValueTask(method.ReturnType);
    }

    /// <summary>
    /// Determines whether a method overrides <c>SafeHandle.ReleaseHandle()</c>.
    /// </summary>
    /// <param name="method">The method to inspect.</param>
    /// <returns><see langword="true"/> when <paramref name="method"/> is or overrides <c>SafeHandle.ReleaseHandle()</c>.</returns>
    internal bool IsSafeHandleReleaseMethod(IMethodSymbol method)
    {
        if (_safeHandleReleaseMethod is null || method.IsStatic || method.MethodKind != MethodKind.Ordinary)
        {
            return false;
        }

        for (var current = method; current is not null; current = current.OverriddenMethod)
        {
            if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, _safeHandleReleaseMethod.OriginalDefinition))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Determines whether a method is a standard BCL disposal hook for the given containing type.
    /// </summary>
    /// <param name="method">The method to inspect.</param>
    /// <param name="containingType">The type that declares or inherits the method.</param>
    /// <returns><see langword="true"/> when the method is a recognized BCL disposal hook.</returns>
    internal bool IsStandardDisposalHook(IMethodSymbol method, INamedTypeSymbol containingType)
    {
        return (IsSynchronouslyDisposable(containingType) && (IsDisposeBoolMethod(method) || IsSafeHandleReleaseMethod(method)))
            || (IsAsynchronouslyDisposable(containingType) && IsDisposeAsyncCoreMethod(method));
    }

    private bool IsValueTask(ITypeSymbol type)
    {
        return _valueTaskType is not null
            && SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, _valueTaskType.OriginalDefinition);
    }

    private static bool Implements(ITypeSymbol type, INamedTypeSymbol? interfaceType)
    {
        if (interfaceType is null)
        {
            return false;
        }

        if (SymbolEqualityComparer.Default.Equals(type, interfaceType)
            || type.AllInterfaces.Any(candidate => SymbolEqualityComparer.Default.Equals(candidate, interfaceType)))
        {
            return true;
        }

        return type is ITypeParameterSymbol typeParameter
            && typeParameter.ConstraintTypes.Any(constraint => Implements(constraint, interfaceType));
    }

    private static bool IsInterfaceContractMethod(
        IMethodSymbol method,
        INamedTypeSymbol? interfaceType,
        IMethodSymbol? interfaceMethod)
    {
        if (interfaceType is null || interfaceMethod is null || method.Parameters.Length != 0)
        {
            return false;
        }

        if (SymbolEqualityComparer.Default.Equals(method.OriginalDefinition, interfaceMethod.OriginalDefinition))
        {
            return true;
        }

        var implementation = method.ContainingType.FindImplementationForInterfaceMember(interfaceMethod) as IMethodSymbol;
        return implementation is not null
            && SymbolEqualityComparer.Default.Equals(method.OriginalDefinition, implementation.OriginalDefinition);
    }
}