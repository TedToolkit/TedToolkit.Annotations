// -----------------------------------------------------------------------
// <copyright file="BuiltInContracts.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using Microsoft.CodeAnalysis;

namespace TedToolkit.Annotations.Analyzer.Lifetime.Contracts;

/// <summary>
/// Supplies built-in lifetime contracts for common .NET BCL types and APIs.
/// </summary>
internal static class BuiltInContracts
{
    private static readonly HashSet<string> _leaveOpenWrapperTypes = new(StringComparer.Ordinal)
    {
        "System.IO.StreamReader",
        "System.IO.StreamWriter",
        "System.IO.BinaryReader",
        "System.IO.BinaryWriter",
        "System.IO.BufferedStream",
        "System.Security.Cryptography.CryptoStream",
        "System.IO.Compression.GZipStream",
        "System.IO.Compression.DeflateStream",
        "System.IO.Compression.BrotliStream",
        "System.IO.Compression.ZLibStream",
        "System.Net.Security.SslStream",
    };

    private static readonly HashSet<string> _staticSentinelMembers = new(StringComparer.Ordinal)
    {
        "System.IO.Stream.Null",
        "System.IO.TextReader.Null",
        "System.IO.TextWriter.Null",
        "System.Threading.CancellationToken.None",
    };

    /// <summary>
    /// Read-only <c>TryGetValue</c> lookups borrow from the container rather than transferring ownership;
    /// removal methods (<c>TryRemove</c> / <c>TryDequeue</c> / <c>TryPop</c> / <c>TryRead</c> / <c>TryTake</c>) are intentionally excluded
    /// so they still transfer ownership.
    /// </summary>
    private static readonly HashSet<string> _borrowedOutTryGetValueTypes = new(StringComparer.Ordinal)
    {
        "System.Collections.Generic.IDictionary`2",
        "System.Collections.Generic.IReadOnlyDictionary`2",
        "System.Collections.Generic.Dictionary`2",
        "System.Collections.Concurrent.ConcurrentDictionary`2",
        "System.Collections.Generic.SortedDictionary`2",
        "System.Collections.Generic.SortedList`2",
        "System.Collections.Generic.OrderedDictionary`2",
        "System.Collections.Immutable.IImmutableDictionary`2",
        "System.Collections.Immutable.ImmutableDictionary`2",
        "System.Collections.Immutable.ImmutableSortedDictionary`2",
        "System.Collections.Frozen.FrozenDictionary`2",
        "System.Collections.Generic.HashSet`1",
        "System.Collections.Generic.SortedSet`1",
        "System.Collections.Immutable.IImmutableSet`1",
        "System.Collections.Immutable.ImmutableHashSet`1",
        "System.Collections.Immutable.ImmutableSortedSet`1",
        "System.Collections.Frozen.FrozenSet`1",
        "System.Collections.ObjectModel.KeyedCollection`2",
        "System.Runtime.CompilerServices.ConditionalWeakTable`2",
        "Microsoft.Extensions.Caching.Memory.IMemoryCache",
        "Microsoft.Extensions.Caching.Memory.CacheExtensions",
    };

    private static readonly HashSet<string> _borrowedOutTryPeekTypes = new(StringComparer.Ordinal)
    {
        "System.Collections.Generic.Queue`1",
        "System.Collections.Generic.Stack`1",
        "System.Collections.Concurrent.ConcurrentQueue`1",
        "System.Collections.Concurrent.ConcurrentStack`1",
        "System.Collections.Generic.PriorityQueue`2",
        "System.Threading.Channels.ChannelReader`1",
    };

    /// <summary>
    /// Determines whether a type is exempt from local disposable tracking (such as <see cref="Task"/>).
    /// </summary>
    /// <param name="type">The type.</param>
    /// <returns>The result.</returns>
    internal static bool IsExemptDisposableType(ITypeSymbol? type)
    {
        if (type is not INamedTypeSymbol named)
        {
            return false;
        }

        var fullName = GetMetadataFullName(named.OriginalDefinition);
        return fullName is "System.Threading.Tasks.Task" or "System.Threading.Tasks.Task`1";
    }

    /// <summary>
    /// Determines whether a member returns a static/shared sentinel resource.
    /// </summary>
    /// <param name="symbol">The symbol.</param>
    /// <returns>The result.</returns>
    internal static bool IsStaticSentinelMember(ISymbol symbol)
    {
        var ownerName = symbol.ContainingType is { } owner ? GetMetadataFullName(owner.OriginalDefinition) : null;
        return ownerName is not null && _staticSentinelMembers.Contains($"{ownerName}.{symbol.Name}");
    }

    /// <summary>
    /// Determines whether a property or method returns a view borrowed from <c>this</c>.
    /// </summary>
    /// <param name="symbol">The symbol.</param>
    /// <returns>The result.</returns>
    internal static bool IsBuiltInThisBorrow(ISymbol symbol)
    {
        if (symbol.ContainingType is not { } owner)
        {
            return false;
        }

        var ownerName = GetMetadataFullName(owner.OriginalDefinition);
        return (ownerName == "System.Threading.CancellationTokenSource" && symbol.Name == "Token")
            || (ownerName == "System.Buffers.IMemoryOwner`1" && symbol.Name == "Memory");
    }

    /// <summary>
    /// Determines whether a method is a built-in rent factory (e.g. <c>ArrayPool&lt;T&gt;.Rent</c>).
    /// </summary>
    /// <param name="method">The method.</param>
    /// <returns>The result.</returns>
    internal static bool IsBuiltInRentMethod(IMethodSymbol method)
    {
        return method.ContainingType is { } owner
            && GetMetadataFullName(owner.OriginalDefinition) == "System.Buffers.ArrayPool`1"
            && method.Name == "Rent";
    }

    /// <summary>
    /// Determines whether a parameter is a built-in release sink (e.g. <c>ArrayPool&lt;T&gt;.Return(array)</c>).
    /// </summary>
    /// <param name="parameter">The parameter.</param>
    /// <returns>The result.</returns>
    internal static bool IsBuiltInReleaseParameter(IParameterSymbol parameter)
    {
        return parameter.ContainingSymbol is IMethodSymbol method
            && method.ContainingType is { } owner
            && GetMetadataFullName(owner.OriginalDefinition) == "System.Buffers.ArrayPool`1"
            && method.Name == "Return"
            && parameter.Ordinal == 0;
    }

    /// <summary>
    /// Gets the conditional ownership specification for a built-in <c>leaveOpen</c> wrapper constructor parameter.
    /// </summary>
    /// <param name="parameter">The parameter.</param>
    /// <param name="conditionParameterName">The conditionParameterName.</param>
    /// <param name="expectedValue">The expectedValue.</param>
    /// <returns>The result.</returns>
    internal static bool TryGetLeaveOpenStreamCondition(
        IParameterSymbol parameter,
        out string? conditionParameterName,
        out bool expectedValue)
    {
        if (parameter.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.Constructor, } ctor
            && ctor.ContainingType is { } owner
            && _leaveOpenWrapperTypes.Contains(GetMetadataFullName(owner.OriginalDefinition))
            && parameter.Ordinal == 0
            && parameter.Type.SpecialType != SpecialType.System_String)
        {
            var leaveOpenParam = ctor.Parameters.FirstOrDefault(p =>
                p.Type.SpecialType == SpecialType.System_Boolean
                && string.Equals(p.Name, "leaveOpen", StringComparison.Ordinal));
            conditionParameterName = leaveOpenParam?.Name;
            expectedValue = false;
            return true;
        }

        conditionParameterName = null;
        expectedValue = false;
        return false;
    }

    /// <summary>
    /// Determines whether a delegate parameter is known to escape in the BCL (e.g. <c>Task.Run</c>, <c>Timer</c>).
    /// </summary>
    /// <param name="parameter">The parameter.</param>
    /// <returns>The result.</returns>
    internal static bool IsBuiltInEscapingDelegateParameter(IParameterSymbol parameter)
    {
        if (parameter.ContainingSymbol is not IMethodSymbol method || method.ContainingType is not { } owner)
        {
            return false;
        }

        var ownerName = GetMetadataFullName(owner.OriginalDefinition);
        return (ownerName == "System.Threading.Tasks.Task" && method.Name == "Run")
            || (ownerName == "System.Threading.Tasks.TaskFactory" && method.Name == "StartNew")
            || (ownerName == "System.Threading.ThreadPool"
                && method.Name is "QueueUserWorkItem" or "UnsafeQueueUserWorkItem")
            || (ownerName == "System.Threading.Timer"
                && method.MethodKind == MethodKind.Constructor
                && parameter.Ordinal == 0);
    }

    /// <summary>
    /// Determines whether an <see langword="out"/> parameter is a non-owning collection lookup (e.g. <c>TryGetValue</c> or <c>TryPeek</c>).
    /// </summary>
    /// <param name="parameter">The parameter.</param>
    /// <returns>The result.</returns>
    internal static bool IsBuiltInBorrowedOutParameter(IParameterSymbol parameter)
    {
        if (parameter.RefKind != RefKind.Out || parameter.ContainingSymbol is not IMethodSymbol method)
        {
            return false;
        }

        foreach (var related in LifetimeContractSemantics.GetRelatedMethods(method))
        {
            if (related.ContainingType is not { } owner)
            {
                continue;
            }

            var ownerName = GetMetadataFullName(owner.OriginalDefinition);
            if ((related.Name == "TryGetTarget" && ownerName == "System.WeakReference`1")
                || (related.Name == "TryGetValue" && _borrowedOutTryGetValueTypes.Contains(ownerName))
                || (related.Name == "TryPeek" && _borrowedOutTryPeekTypes.Contains(ownerName)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Determines whether a method is a built-in DI service resolution method whose returned instance is borrowed from the container/scope.
    /// </summary>
    /// <param name="method">The method.</param>
    /// <returns><see langword="true"/> if the method returns a container-managed borrow.</returns>
    internal static bool IsBuiltInBorrowedReturnMethod(IMethodSymbol method)
    {
        foreach (var related in LifetimeContractSemantics.GetRelatedMethods(method))
        {
            if (related.ContainingType is not { } owner)
            {
                continue;
            }

            var ownerName = GetMetadataFullName(owner.OriginalDefinition);
            if ((ownerName == "System.IServiceProvider" && related.Name == "GetService")
                || (ownerName == "Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions"
                    && related.Name is "GetService" or "GetRequiredService")
                || (ownerName is "Microsoft.Extensions.DependencyInjection.ServiceProviderKeyedServiceExtensions"
                    or "Microsoft.Extensions.DependencyInjection.IKeyedServiceProvider"
                    && related.Name is "GetKeyedService" or "GetRequiredKeyedService"))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Gets or performs GetMetadataFullName.
    /// </summary>
    /// <param name="type">The type.</param>
    /// <returns>The result.</returns>
    internal static string GetMetadataFullName(INamedTypeSymbol type)
    {
        var ns = type.ContainingNamespace is { IsGlobalNamespace: false, }
            ? type.ContainingNamespace.ToDisplayString() + "."
            : "";
        return ns + type.MetadataName;
    }
}