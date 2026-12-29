// -----------------------------------------------------------------------
// <copyright file="ConstBuiltInContracts.Linq.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using Microsoft.CodeAnalysis;

namespace TedToolkit.Annotations.Analyzer.Const.Contracts;

internal static partial class ConstBuiltInContracts
{
    private static readonly HashSet<string> _linqReadOnlyMethods = new(StringComparer.Ordinal)
    {
        "Count",
        "LongCount",
        "TryGetNonEnumeratedCount",
        "Any",
        "All",
        "Contains",
        "SequenceEqual",
        "Sum",
        "Average",
        "Min",
        "Max",
        "Aggregate",
        "Select",
        "SelectMany",
        "GroupBy",
        "Zip",
    };

    private static readonly HashSet<string> _linqElementReturningMethods = new(StringComparer.Ordinal)
    {
        "First",
        "FirstOrDefault",
        "Last",
        "LastOrDefault",
        "Single",
        "SingleOrDefault",
        "ElementAt",
        "ElementAtOrDefault",
        "MinBy",
        "MaxBy",
    };

    private static readonly HashSet<string> _linqSequencePreservingMethods = new(StringComparer.Ordinal)
    {
        "Where",
        "Skip",
        "SkipWhile",
        "SkipLast",
        "Take",
        "TakeWhile",
        "TakeLast",
        "Distinct",
        "DistinctBy",
        "Order",
        "OrderDescending",
        "OrderBy",
        "OrderByDescending",
        "ThenBy",
        "ThenByDescending",
        "Reverse",
        "DefaultIfEmpty",
        "OfType",
        "Cast",
        "Chunk",
        "Concat",
        "Union",
        "UnionBy",
        "Intersect",
        "IntersectBy",
        "Except",
        "ExceptBy",
        "ToImmutableArray",
        "ToImmutableList",
        "ToImmutableHashSet",
        "ToImmutableSortedSet",
        "ToFrozenSet",
    };

    private static readonly HashSet<string> _linqMutableMaterializerMethods = new(StringComparer.Ordinal)
    {
        "ToList",
        "ToArray",
        "ToHashSet",
        "ToDictionary",
        "ToLookup",
    };

    /// <summary>
    /// Determines whether <paramref name="method"/> returns an element from its source sequence (e.g. <c>Enumerable.First</c>).
    /// </summary>
    /// <param name="method">The invoked method symbol.</param>
    /// <returns><see langword="true"/> when <paramref name="method"/> is an element-returning LINQ query.</returns>
    internal static bool IsLinqElementReturning(IMethodSymbol method)
    {
        return IsEnumerableExtension(method) && _linqElementReturningMethods.Contains(method.Name);
    }

    /// <summary>
    /// Determines whether <paramref name="method"/> returns a sequence or immutable collection preserving source elements.
    /// </summary>
    /// <param name="method">The invoked method symbol.</param>
    /// <returns><see langword="true"/> when <paramref name="method"/> preserves element constness.</returns>
    internal static bool IsLinqSequencePreserving(IMethodSymbol method)
    {
        if (!method.IsStatic || method.Locations.Any(location => location.IsInSource) || method.ContainingType is null)
        {
            return false;
        }

        if (!_linqSequencePreservingMethods.Contains(method.Name))
        {
            return false;
        }

        var container = GetMetadataFullName(method.ContainingType);
        return container is "System.Linq.Enumerable"
            or "System.Collections.Immutable.ImmutableArray"
            or "System.Collections.Immutable.ImmutableList"
            or "System.Collections.Immutable.ImmutableHashSet"
            or "System.Collections.Immutable.ImmutableSortedSet"
            or "System.Collections.Frozen.FrozenSet";
    }

    /// <summary>
    /// Determines whether passing <paramref name="parameter"/> to <paramref name="method"/> materializes
    /// protected elements into a mutable collection (<c>ToList</c>, <c>ToArray</c>, <c>ToHashSet</c>, <c>ToDictionary</c>, <c>ToLookup</c>).
    /// </summary>
    /// <param name="method">The invoked method symbol.</param>
    /// <param name="parameter">The target parameter symbol.</param>
    /// <returns><see langword="true"/> when <paramref name="method"/> is a mutable LINQ materializer for <paramref name="parameter"/>.</returns>
    internal static bool IsLinqMutableMaterializer(IMethodSymbol method, IParameterSymbol parameter)
    {
        return parameter.Ordinal == 0
               && IsEnumerableExtension(method)
               && _linqMutableMaterializerMethods.Contains(method.Name);
    }

    /// <summary>
    /// Determines whether <paramref name="method"/> is a receiver method that returns an element from a collection (e.g. <c>List&lt;T&gt;.Find</c>).
    /// </summary>
    /// <param name="method">The invoked method symbol.</param>
    /// <returns><see langword="true"/> when <paramref name="method"/> returns an element from its receiver.</returns>
    internal static bool IsElementReturningReceiverMethod(IMethodSymbol method)
    {
        return !method.IsStatic
               && !method.Locations.Any(location => location.IsInSource)
               && method.ContainingType is not null
               && GetMetadataFullName(method.ContainingType) == "System.Collections.Generic.List`1"
               && method.Name is "Find" or "FindLast";
    }

    /// <summary>
    /// Determines whether <paramref name="method"/> is a receiver method that copies elements into a new mutable container.
    /// </summary>
    /// <param name="method">The invoked method symbol.</param>
    /// <returns><see langword="true"/> for <c>List&lt;T&gt;.ToArray/GetRange/FindAll</c>, <c>CopyTo</c>, <c>Queue/Stack.ToArray</c>, or <c>Array.Clone</c>.</returns>
    internal static bool IsMutableCopyReceiverMethod(IMethodSymbol method)
    {
        if (method.IsStatic || method.Locations.Any(location => location.IsInSource) || method.ContainingType is null)
        {
            return false;
        }

        if (method.ContainingType.SpecialType == SpecialType.System_Array)
        {
            return method.Name is "Clone" or "CopyTo";
        }

        var containerName = GetMetadataFullName(method.ContainingType);
        if (method.Name is "CopyTo" or "TryCopyTo")
        {
            return _knownMutableContainerNames.Contains(containerName)
                   || _shallowImmutableGenericContainerNames.Contains(containerName)
                   || _readOnlyInterfaceContainerNames.Contains(containerName)
                   || containerName == "System.Memory`1";
        }

        return (containerName == "System.Collections.Generic.List`1" && method.Name is "ToArray" or "GetRange" or "FindAll")
               || (containerName is "System.Collections.Generic.Queue`1" or "System.Collections.Generic.Stack`1"
                   && method.Name == "ToArray");
    }

    /// <summary>
    /// Determines whether <paramref name="method"/> is <c>Array.Copy</c> and <paramref name="parameter"/> is <c>sourceArray</c>.
    /// </summary>
    /// <param name="method">The invoked method symbol.</param>
    /// <param name="parameter">The target parameter symbol.</param>
    /// <returns><see langword="true"/> when <paramref name="parameter"/> is the source array of <c>Array.Copy</c>.</returns>
    internal static bool IsArrayCopySourceParameter(IMethodSymbol method, IParameterSymbol parameter)
    {
        return method.IsStatic
               && !method.Locations.Any(location => location.IsInSource)
               && method.ContainingType?.SpecialType == SpecialType.System_Array
               && method.Name == "Copy"
               && parameter.Name == "sourceArray";
    }

    /// <summary>
    /// Gets element-callback delegate information for LINQ and list query/iteration methods.
    /// </summary>
    /// <param name="method">The invoked method symbol.</param>
    /// <param name="isReceiverSource"><see langword="true"/> when the source collection is the receiver instance; <see langword="false"/> for parameter 0.</param>
    /// <param name="elementParamOrdinal">The ordinal of the element parameter inside the callback delegate.</param>
    /// <returns><see langword="true"/> when <paramref name="method"/> invokes a callback with collection elements.</returns>
    internal static bool TryGetElementCallbackInfo(
        IMethodSymbol method,
        out bool isReceiverSource,
        out int elementParamOrdinal)
    {
        isReceiverSource = false;
        elementParamOrdinal = 0;
        if (method.Locations.Any(location => location.IsInSource) || method.ContainingType is null)
        {
            return false;
        }

        if (!method.IsStatic && GetMetadataFullName(method.ContainingType) == "System.Collections.Generic.List`1")
        {
            if (method.Name is not (
                "Exists" or "TrueForAll" or "Find" or "FindAll"
                or "FindIndex" or "FindLast" or "FindLastIndex" or "ForEach"))
            {
                return false;
            }

            isReceiverSource = true;
            return true;
        }

        if (!IsEnumerableExtension(method))
        {
            return false;
        }

        if (method.Name == "Aggregate")
        {
            // Aggregate(source, (acc, elem) => ...) passes element as parameter 1.
            elementParamOrdinal = 1;
            return true;
        }

        return method.Name is "Any" or "All" or "Count" or "LongCount" or "First" or "FirstOrDefault"
            or "Last" or "LastOrDefault" or "Single" or "SingleOrDefault" or "Where"
            or "SkipWhile" or "TakeWhile" or "DistinctBy" or "OrderBy" or "OrderByDescending"
            or "ThenBy" or "ThenByDescending" or "MinBy" or "MaxBy" or "Min" or "Max"
            or "Sum" or "Average" or "Select" or "SelectMany" or "GroupBy" or "ToDictionary"
            or "ToLookup";
    }

    private static bool IsEnumerableExtension(IMethodSymbol method)
    {
        return method.IsStatic
               && !method.Locations.Any(location => location.IsInSource)
               && method.ContainingType is { } containingType
               && GetMetadataFullName(containingType) == "System.Linq.Enumerable";
    }

    private static bool IsLinqReadOnlySourceParameter(IMethodSymbol method, IParameterSymbol parameter)
    {
        if (!IsEnumerableExtension(method) || !_linqReadOnlyMethods.Contains(method.Name))
        {
            return false;
        }

        return parameter.Ordinal == 0 || (method.Name == "SequenceEqual" && parameter.Ordinal == 1);
    }

    private static bool IsLinqElementReturningSourceParameter(IMethodSymbol method, IParameterSymbol parameter)
    {
        return parameter.Ordinal == 0 && IsLinqElementReturning(method);
    }

    private static bool IsLinqSequencePreservingSourceParameter(IMethodSymbol method, IParameterSymbol parameter)
    {
        if (!IsLinqSequencePreserving(method))
        {
            return false;
        }

        return parameter.Ordinal == 0
               || (method.Name is "Concat" or "Union" or "UnionBy" or "Intersect" or "IntersectBy" or "Except" or "ExceptBy"
                   && parameter.Ordinal == 1);
    }

    private static bool AreReturnTypeArgumentsDeeplyImmutable(ITypeSymbol returnType)
    {
        return returnType switch
        {
            IArrayTypeSymbol arrayType => IsDeeplyImmutableType(arrayType.ElementType),
            INamedTypeSymbol { IsGenericType: true, } namedType => namedType.TypeArguments.All(IsDeeplyImmutableType),
            _ => false,
        };
    }

    private static bool AreMutableCopyElementsDeeplyImmutable(IMethodSymbol method)
    {
        if (method.ReturnType is IArrayTypeSymbol arrayType)
        {
            return IsDeeplyImmutableType(arrayType.ElementType);
        }

        return method.ContainingType is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1, } namedType
               && IsDeeplyImmutableType(namedType.TypeArguments[0]);
    }
}