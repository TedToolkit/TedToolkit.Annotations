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
        out string conditionParameterName,
        out bool expectedValue)
    {
        if (parameter.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.Constructor, } ctor
            && ctor.ContainingType is { } owner
            && _leaveOpenWrapperTypes.Contains(GetMetadataFullName(owner.OriginalDefinition))
            && parameter.Ordinal == 0)
        {
            var leaveOpenParam = ctor.Parameters.FirstOrDefault(p =>
                p.Type.SpecialType == SpecialType.System_Boolean
                && string.Equals(p.Name, "leaveOpen", StringComparison.Ordinal));
            if (leaveOpenParam is not null)
            {
                conditionParameterName = leaveOpenParam.Name;
                expectedValue = false;
                return true;
            }
        }

        conditionParameterName = "";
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