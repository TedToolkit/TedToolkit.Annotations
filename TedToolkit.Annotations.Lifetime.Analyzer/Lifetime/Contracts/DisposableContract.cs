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

    private const string CONFIGURED_ASYNC_DISPOSABLE_TYPE_NAME = "System.Runtime.CompilerServices.ConfiguredAsyncDisposable";

    private readonly IMethodSymbol? _safeHandleReleaseMethod;

    private readonly INamedTypeSymbol? _valueTaskType;

    private readonly IMethodSymbol? _configuredAsyncDisposeMethod;

    private DisposableContract(
        INamedTypeSymbol? disposableType,
        INamedTypeSymbol? asyncDisposableType,
        INamedTypeSymbol? safeHandleType,
        INamedTypeSymbol? valueTaskType,
        INamedTypeSymbol? configuredAsyncDisposableType)
    {
        DisposableType = disposableType;
        AsyncDisposableType = asyncDisposableType;
        _valueTaskType = valueTaskType;
        DisposeMethod = disposableType?.GetMembers("Dispose").OfType<IMethodSymbol>().SingleOrDefault();
        DisposeAsyncMethod = asyncDisposableType?.GetMembers("DisposeAsync").OfType<IMethodSymbol>().SingleOrDefault();
        _configuredAsyncDisposeMethod = configuredAsyncDisposableType
            ?.GetMembers("DisposeAsync")
            .OfType<IMethodSymbol>()
            .SingleOrDefault(method => method.Parameters.Length == 0);
        _safeHandleReleaseMethod = safeHandleType
            ?.GetMembers("ReleaseHandle")
            .OfType<IMethodSymbol>()
            .SingleOrDefault(method => method.Parameters.Length == 0);
    }

    /// <summary>
    /// Gets or performs DisposableType.
    /// </summary>
    internal INamedTypeSymbol? DisposableType { get; }

    /// <summary>
    /// Gets or performs AsyncDisposableType.
    /// </summary>
    internal INamedTypeSymbol? AsyncDisposableType { get; }

    /// <summary>
    /// Gets or performs DisposeMethod.
    /// </summary>
    internal IMethodSymbol? DisposeMethod { get; }

    /// <summary>
    /// Gets or performs DisposeAsyncMethod.
    /// </summary>
    internal IMethodSymbol? DisposeAsyncMethod { get; }

    /// <summary>
    /// Gets or performs IsAvailable.
    /// </summary>
    internal bool IsAvailable
    {
        get
        {
            return DisposableType is not null || AsyncDisposableType is not null;
        }
    }

    /// <summary>
    /// Gets or performs Create.
    /// </summary>
    /// <param name="compilation">The compilation.</param>
    /// <returns>The result.</returns>
    internal static DisposableContract Create(Compilation compilation)
    {
        return new(
            compilation.GetTypeByMetadataName(DISPOSABLE_TYPE_NAME),
            compilation.GetTypeByMetadataName(ASYNC_DISPOSABLE_TYPE_NAME),
            compilation.GetTypeByMetadataName(SAFE_HANDLE_TYPE_NAME),
            compilation.GetTypeByMetadataName(VALUE_TASK_TYPE_NAME),
            compilation.GetTypeByMetadataName(CONFIGURED_ASYNC_DISPOSABLE_TYPE_NAME));
    }

    /// <summary>
    /// Gets or performs IsDisposable.
    /// </summary>
    /// <param name="type">The type.</param>
    /// <returns>The result.</returns>
    internal bool IsDisposable(ITypeSymbol type)
    {
        return Implements(type, DisposableType) || Implements(type, AsyncDisposableType);
    }

    /// <summary>
    /// Gets or performs IsSynchronouslyDisposable.
    /// </summary>
    /// <param name="type">The type.</param>
    /// <returns>The result.</returns>
    internal bool IsSynchronouslyDisposable(ITypeSymbol type)
    {
        return Implements(type, DisposableType);
    }

    /// <summary>
    /// Gets or performs IsAsynchronouslyDisposable.
    /// </summary>
    /// <param name="type">The type.</param>
    /// <returns>The result.</returns>
    internal bool IsAsynchronouslyDisposable(ITypeSymbol type)
    {
        return Implements(type, AsyncDisposableType);
    }

    /// <summary>
    /// Gets or performs IsSynchronousRelease.
    /// </summary>
    /// <param name="method">The method.</param>
    /// <returns>The result.</returns>
    internal bool IsSynchronousRelease(IMethodSymbol method)
    {
        return IsInterfaceContractMethod(method, DisposableType, DisposeMethod);
    }

    /// <summary>
    /// Gets or performs IsAsynchronousRelease.
    /// </summary>
    /// <param name="method">The method.</param>
    /// <returns>The result.</returns>
    internal bool IsAsynchronousRelease(IMethodSymbol method)
    {
        return IsInterfaceContractMethod(method, AsyncDisposableType, DisposeAsyncMethod)
            || (_configuredAsyncDisposeMethod is not null
                && SymbolEqualityComparer.Default.Equals(method.OriginalDefinition, _configuredAsyncDisposeMethod.OriginalDefinition));
    }

    /// <summary>
    /// Gets or performs GetSynchronousReleaseMethod.
    /// </summary>
    /// <param name="type">The type.</param>
    /// <returns>The result.</returns>
    internal IMethodSymbol? GetSynchronousReleaseMethod(INamedTypeSymbol type)
    {
        return DisposeMethod is null || !CanImplementInterfaces(type)
            ? null
            : type.FindImplementationForInterfaceMember(DisposeMethod) as IMethodSymbol;
    }

    /// <summary>
    /// Gets or performs GetAsynchronousReleaseMethod.
    /// </summary>
    /// <param name="type">The type.</param>
    /// <returns>The result.</returns>
    internal IMethodSymbol? GetAsynchronousReleaseMethod(INamedTypeSymbol type)
    {
        return DisposeAsyncMethod is null || !CanImplementInterfaces(type)
            ? null
            : type.FindImplementationForInterfaceMember(DisposeAsyncMethod) as IMethodSymbol;
    }

    /// <summary>
    /// Gets or performs IsDisposeBoolMethod.
    /// </summary>
    /// <param name="method">The method.</param>
    /// <returns>The result.</returns>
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
    /// Gets or performs IsDisposeAsyncCoreMethod.
    /// </summary>
    /// <param name="method">The method.</param>
    /// <returns>The result.</returns>
    internal bool IsDisposeAsyncCoreMethod(IMethodSymbol method)
    {
        return !method.IsStatic
            && method.MethodKind == MethodKind.Ordinary
            && method.Name == "DisposeAsyncCore"
            && method.Parameters.Length == 0
            && IsValueTask(method.ReturnType);
    }

    /// <summary>
    /// Gets or performs IsSafeHandleReleaseMethod.
    /// </summary>
    /// <param name="method">The method.</param>
    /// <returns>The result.</returns>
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
    /// Gets or performs IsStandardDisposalHook.
    /// </summary>
    /// <param name="method">The method.</param>
    /// <param name="containingType">The containingType.</param>
    /// <returns>The result.</returns>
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
        if (interfaceType is null || LifetimeDefaults.IsExtensionType(type))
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
        if (interfaceType is null || interfaceMethod is null || method.IsStatic || method.Parameters.Length != 0)
        {
            return false;
        }

        if (SymbolEqualityComparer.Default.Equals(method.OriginalDefinition, interfaceMethod.OriginalDefinition))
        {
            return true;
        }

        if (!CanImplementInterfaces(method.ContainingType))
        {
            return false;
        }

        var implementation = method.ContainingType.FindImplementationForInterfaceMember(interfaceMethod) as IMethodSymbol;
        return implementation is not null
            && SymbolEqualityComparer.Default.Equals(method.OriginalDefinition, implementation.OriginalDefinition);
    }

    private static bool CanImplementInterfaces(INamedTypeSymbol? type)
    {
        return type is
        {
            IsExtension: false,
            TypeKind: TypeKind.Class or TypeKind.Struct or TypeKind.Interface,
        };
    }
}