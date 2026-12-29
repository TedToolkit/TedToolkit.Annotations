// -----------------------------------------------------------------------
// <copyright file="ConstBuiltInContracts.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using Microsoft.CodeAnalysis;

namespace TedToolkit.Annotations.Analyzer.Const.Contracts;

/// <summary>
/// Provides built-in immutability exemptions, view-type recognition, and known mutating/read-only BCL member contracts.
/// </summary>
internal static partial class ConstBuiltInContracts
{
    private const int MAX_INSPECTED_FIELDS = 16;

    private static readonly HashSet<string> _immutableTypeNames = new(StringComparer.Ordinal)
    {
        "System.Guid",
        "System.DateTimeOffset",
        "System.TimeSpan",
        "System.DateOnly",
        "System.TimeOnly",
        "System.Half",
        "System.Int128",
        "System.UInt128",
        "System.Index",
        "System.Range",
        "System.Version",
        "System.Uri",
        "System.Type",
        "System.Text.Rune",
        "System.Numerics.BigInteger",
        "System.Numerics.Complex",
        "System.Numerics.Vector2",
        "System.Numerics.Vector3",
        "System.Numerics.Vector4",
        "System.Numerics.Quaternion",
        "System.Numerics.Matrix3x2",
        "System.Numerics.Matrix4x4",
        "System.Numerics.Plane",
        "System.Threading.CancellationToken",
        "System.Net.IPAddress",
        "System.Globalization.CultureInfo",
    };

    private static readonly HashSet<string> _shallowImmutableGenericContainerNames = new(StringComparer.Ordinal)
    {
        "System.Collections.Immutable.ImmutableArray`1",
        "System.Collections.Immutable.ImmutableList`1",
        "System.Collections.Immutable.ImmutableHashSet`1",
        "System.Collections.Immutable.ImmutableSortedSet`1",
        "System.Collections.Immutable.ImmutableDictionary`2",
        "System.Collections.Immutable.ImmutableSortedDictionary`2",
        "System.Collections.Immutable.ImmutableQueue`1",
        "System.Collections.Immutable.ImmutableStack`1",
        "System.Collections.Frozen.FrozenDictionary`2",
        "System.Collections.Frozen.FrozenSet`1",
        "System.Collections.ObjectModel.ReadOnlyCollection`1",
        "System.Collections.ObjectModel.ReadOnlyDictionary`2",
        "System.ReadOnlySpan`1",
        "System.ReadOnlyMemory`1",
    };

    private static readonly HashSet<string> _readOnlyInterfaceContainerNames = new(StringComparer.Ordinal)
    {
        "System.Collections.Generic.IReadOnlyCollection`1",
        "System.Collections.Generic.IReadOnlyList`1",
        "System.Collections.Generic.IReadOnlyDictionary`2",
        "System.Collections.Generic.IReadOnlySet`1",
    };

    private static readonly HashSet<string> _knownMutableContainerNames = new(StringComparer.Ordinal)
    {
        "System.Collections.Generic.ICollection`1",
        "System.Collections.Generic.IList`1",
        "System.Collections.Generic.IDictionary`2",
        "System.Collections.Generic.ISet`1",
        "System.Collections.Generic.List`1",
        "System.Collections.Generic.Dictionary`2",
        "System.Collections.Generic.HashSet`1",
        "System.Collections.Generic.Queue`1",
        "System.Collections.Generic.Stack`1",
        "System.Collections.Generic.LinkedList`1",
        "System.Collections.Generic.SortedSet`1",
        "System.Collections.Generic.SortedDictionary`2",
        "System.Collections.Generic.SortedList`2",
        "System.Collections.IList",
        "System.Collections.IDictionary",
        "System.Text.StringBuilder",
        "System.Span`1",
    };

    private static readonly HashSet<string> _knownMutatingMethodNames = new(StringComparer.Ordinal)
    {
        "Add",
        "AddRange",
        "Insert",
        "InsertRange",
        "Remove",
        "RemoveAll",
        "RemoveAt",
        "RemoveRange",
        "Clear",
        "Fill",
        "Sort",
        "Reverse",
        "TrimExcess",
        "EnsureCapacity",
        "Push",
        "Pop",
        "Enqueue",
        "Dequeue",
        "AddFirst",
        "AddLast",
        "RemoveFirst",
        "RemoveLast",
        "UnionWith",
        "IntersectWith",
        "ExceptWith",
        "SymmetricExceptWith",
        "Append",
        "AppendLine",
        "AppendFormat",
        "AppendJoin",
        "Replace",
        "TryAdd",
        "TryDequeue",
        "TryPop",
        "SetLength",
    };

    private static readonly HashSet<string> _knownReadOnlyMethodNames = new(StringComparer.Ordinal)
    {
        "Contains",
        "ContainsKey",
        "ContainsValue",
        "TryGetValue",
        "IndexOf",
        "LastIndexOf",
        "BinarySearch",
        "Exists",
        "TrueForAll",
        "Peek",
        "TryPeek",
        "GetValueOrDefault",
        "IsSubsetOf",
        "IsSupersetOf",
        "IsProperSubsetOf",
        "IsProperSupersetOf",
        "Overlaps",
        "SetEquals",
        "AsReadOnly",
        "GetEnumerator",
        "get_Item",
        "get_Count",
        "get_Length",
        "Find",
        "FindLast",
        "FindIndex",
        "FindLastIndex",
        "ForEach",
    };

    /// <summary>
    /// Gets built-in const depths guaranteed by the type or language semantics of <paramref name="calledContract"/>.
    /// </summary>
    /// <param name="calledContract">The target parameter or method symbol.</param>
    /// <returns>The guaranteed depth mask, or <c>0</c> if none applies.</returns>
    internal static uint GetBuiltInAvailableDepths(ISymbol calledContract)
    {
        if (calledContract is IParameterSymbol parameter)
        {
            if (parameter.ContainingSymbol is IMethodSymbol containingMethod
                && ((containingMethod.ContainingType?.SpecialType == SpecialType.System_Object
                     && containingMethod.Name == "ReferenceEquals")
                    || IsReadOnlyViewFactory(containingMethod)
                    || IsLinqReadOnlySourceParameter(containingMethod, parameter)
                    || IsLinqElementReturningSourceParameter(containingMethod, parameter)
                    || IsLinqSequencePreservingSourceParameter(containingMethod, parameter)))
            {
                return uint.MaxValue;
            }

            if (parameter.ContainingSymbol is IMethodSymbol materializerMethod
                && IsLinqMutableMaterializer(materializerMethod, parameter))
            {
                return AreReturnTypeArgumentsDeeplyImmutable(materializerMethod.ReturnType)
                    ? uint.MaxValue
                    : 3U;
            }

            if (IsDeeplyImmutableType(parameter.Type))
            {
                return uint.MaxValue;
            }

            if (IsShallowImmutableContainer(parameter.Type))
            {
                // DEPTH0 (parameter variable) and DEPTH1 (container's own state) cannot be mutated through the container.
                return 3U;
            }

            return 0U;
        }

        if (calledContract is not IMethodSymbol method)
        {
            return 0U;
        }

        if (method.ContainingType?.SpecialType == SpecialType.System_Object
            && method.Name is "GetType" or "ReferenceEquals")
        {
            return uint.MaxValue;
        }

        if (method.IsStatic || method.ContainingType is null)
        {
            return 0U;
        }

        if (IsMutableViewSliceOrSpanAccessor(method))
        {
            return 0U;
        }

        if (IsMutableCopyReceiverMethod(method))
        {
            return AreMutableCopyElementsDeeplyImmutable(method) ? uint.MaxValue : 1U;
        }

        if (IsDeeplyImmutableType(method.ContainingType)
            || IsReadOnlyViewTransform(method)
            || IsKnownReadOnlyReceiverMethod(method))
        {
            return uint.MaxValue;
        }

        if (IsShallowImmutableContainer(method.ContainingType))
        {
            return 1U;
        }

        if (method.ContainingType.IsValueType && (method.IsReadOnly || method.ContainingType.IsReadOnly))
        {
            if (HasOnlyDeeplyImmutableFields(
                    method.ContainingType,
                    new(SymbolEqualityComparer.Default),
                    requireReadOnly: method.ContainingType.IsReadOnly))
            {
                return uint.MaxValue;
            }

            // Compiler-enforced readonly struct / readonly member cannot mutate direct fields of this (DEPTH0).
            return 1U;
        }

        return 0U;
    }

    /// <summary>
    /// Determines whether <paramref name="method"/> is one of the standard .NET read-only contract methods
    /// (<c>Equals</c>, <c>GetHashCode</c>, <c>ToString</c>, <c>CompareTo</c>).
    /// </summary>
    /// <param name="method">The method symbol to inspect.</param>
    /// <returns><see langword="true"/> when <paramref name="method"/> is a standard read-only contract method.</returns>
    internal static bool IsStandardReadOnlyObjectMethod(IMethodSymbol method)
    {
        if (method.IsStatic)
        {
            return method.ContainingType?.SpecialType == SpecialType.System_Object
                   && method.Name == "Equals"
                   && method.Parameters.Length == 2
                   && method.ReturnType.SpecialType == SpecialType.System_Boolean;
        }

        return method.Name switch
        {
            "Equals" => method.Parameters.Length == 1 && method.ReturnType.SpecialType == SpecialType.System_Boolean,
            "GetHashCode" => method.Parameters.Length == 0 && method.ReturnType.SpecialType == SpecialType.System_Int32,
            "CompareTo" => method.Parameters.Length == 1 && method.ReturnType.SpecialType == SpecialType.System_Int32,
            "ToString" => method.ReturnType.SpecialType == SpecialType.System_String && method.Parameters.Length <= 2,
            _ => false,
        };
    }

    /// <summary>
    /// Determines whether <paramref name="parameter"/> belongs to <c>Equals</c> or <c>CompareTo</c>.
    /// </summary>
    /// <param name="parameter">The parameter symbol to inspect.</param>
    /// <returns><see langword="true"/> when <paramref name="parameter"/> is a comparison parameter.</returns>
    internal static bool IsStandardReadOnlyObjectParameter(IParameterSymbol parameter)
    {
        return parameter.ContainingSymbol is IMethodSymbol method
               && method.Name is "Equals" or "CompareTo"
               && IsStandardReadOnlyObjectMethod(method);
    }

    /// <summary>
    /// Determines whether <paramref name="method"/> is a known external mutating instance method on a BCL container.
    /// </summary>
    /// <param name="method">The invoked method symbol.</param>
    /// <returns><see langword="true"/> when the method is known to mutate its receiver.</returns>
    internal static bool IsKnownMutatingReceiverMethod(IMethodSymbol method)
    {
        if (method.IsStatic
            || method.Locations.Any(location => location.IsInSource)
            || !_knownMutatingMethodNames.Contains(method.Name)
            || method.ContainingType is not { } containingType)
        {
            return false;
        }

        return _knownMutableContainerNames.Contains(GetMetadataFullName(containingType));
    }

    /// <summary>
    /// Determines whether passing an argument to <paramref name="parameter"/> on <paramref name="method"/>
    /// inserts a reference into a mutable BCL container (causing an escape).
    /// </summary>
    /// <param name="method">The invoked method symbol.</param>
    /// <param name="parameter">The target parameter.</param>
    /// <returns><see langword="true"/> when the parameter is stored into the mutable container.</returns>
    internal static bool IsKnownContainerElementInsertion(IMethodSymbol method, IParameterSymbol parameter)
    {
        if (method.IsStatic
            || method.Locations.Any(location => location.IsInSource)
            || method.ContainingType is not { } containingType
            || !_knownMutableContainerNames.Contains(GetMetadataFullName(containingType))
            || IsDeeplyImmutableType(parameter.Type))
        {
            return false;
        }

        return method.Name switch
        {
            "Add" or "Enqueue" or "Push" or "AddFirst" or "AddLast" or "TryAdd" => true,
            "Insert" or "SetItem" => parameter.Ordinal == 1,
            _ => false,
        };
    }

    /// <summary>
    /// Determines whether passing an argument to <paramref name="parameter"/> on <paramref name="method"/>
    /// is known to mutate the passed array/object's contents.
    /// </summary>
    /// <param name="method">The invoked method symbol.</param>
    /// <param name="parameter">The target parameter.</param>
    /// <returns><see langword="true"/> when the parameter is known to be mutated.</returns>
    internal static bool IsKnownMutatingParameter(IMethodSymbol method, IParameterSymbol parameter)
    {
        if (method.Locations.Any(location => location.IsInSource) || method.ContainingType is null)
        {
            return false;
        }

        if (method.ContainingType.SpecialType == SpecialType.System_Array)
        {
            return method.Name switch
            {
                "Clear" or "Sort" or "Reverse" or "Fill" => parameter.Ordinal == 0,
                "Copy" => parameter.Name == "destinationArray",
                "CopyTo" => parameter.Ordinal == 0,
                _ => false,
            };
        }

        var containerName = GetMetadataFullName(method.ContainingType);
        if (method.Name == "CopyTo"
            && parameter.Ordinal == 0
            && (_knownMutableContainerNames.Contains(containerName)
                || _shallowImmutableGenericContainerNames.Contains(containerName)
                || _readOnlyInterfaceContainerNames.Contains(containerName)))
        {
            return true;
        }

        if (containerName is "System.Span`1" or "System.ReadOnlySpan`1" or "System.Memory`1" or "System.ReadOnlyMemory`1"
            && method.Name is "CopyTo" or "TryCopyTo")
        {
            return parameter.Ordinal == 0;
        }

        if (containerName is "System.Span`1" or "System.ReadOnlySpan`1" or "System.Memory`1" or "System.ReadOnlyMemory`1"
            && method.Name is "CopyTo" or "TryCopyTo")
        {
            return parameter.Ordinal == 0;
        }

        return containerName == "System.MemoryExtensions"
               && method.Name is "Reverse" or "Sort"
               && parameter.Ordinal == 0
               && parameter.Type is INamedTypeSymbol paramType
               && GetMetadataFullName(paramType) == "System.Span`1";
    }

    /// <summary>
    /// Determines whether <paramref name="method"/> is an external read-only dictionary lookup with an <see langword="out"/> value parameter.
    /// </summary>
    /// <param name="method">The invoked method symbol.</param>
    /// <param name="outParamOrdinal">The ordinal of the <see langword="out"/> parameter.</param>
    /// <returns><see langword="true"/> when the method is a dictionary <c>TryGetValue</c> lookup.</returns>
    internal static bool IsReadOnlyLookupWithOutParam(IMethodSymbol method, out int outParamOrdinal)
    {
        outParamOrdinal = 1;
        if (method.IsStatic
            || method.Locations.Any(location => location.IsInSource)
            || method.Name != "TryGetValue"
            || method.Parameters.Length != 2
            || method.Parameters[1].RefKind != RefKind.Out
            || method.ContainingType is not { } containingType)
        {
            return false;
        }

        var name = GetMetadataFullName(containingType);
        return _knownMutableContainerNames.Contains(name)
               || _shallowImmutableGenericContainerNames.Contains(name)
               || _readOnlyInterfaceContainerNames.Contains(name);
    }

    /// <summary>
    /// Determines whether <paramref name="method"/> creates a mutable memory view (<c>Span&lt;T&gt;</c>,
    /// <c>Memory&lt;T&gt;</c>, <c>ArraySegment&lt;T&gt;</c>, or <c>MemoryMarshal.GetArrayDataReference</c>) over an argument.
    /// </summary>
    /// <param name="method">The invoked method or constructor symbol.</param>
    /// <returns><see langword="true"/> when the method produces a mutable view.</returns>
    internal static bool IsMutableViewFactory(IMethodSymbol method)
    {
        if (method.Locations.Any(location => location.IsInSource) || method.ContainingType is null)
        {
            return false;
        }

        var containerName = GetMetadataFullName(method.ContainingType);
        if (method.MethodKind == MethodKind.Constructor)
        {
            return containerName is "System.Span`1" or "System.Memory`1" or "System.ArraySegment`1";
        }

        if (!method.IsStatic)
        {
            return false;
        }

        if (containerName == "System.Runtime.InteropServices.MemoryMarshal")
        {
            if (method.Name == "GetArrayDataReference")
            {
                return true;
            }

            return method.Name is "AsBytes" or "Cast"
                   && method.ReturnType is INamedTypeSymbol marshalReturn
                   && GetMetadataFullName(marshalReturn) == "System.Span`1";
        }

        if (method.Name is not ("AsSpan" or "AsMemory"))
        {
            return false;
        }

        if (containerName is not ("System.MemoryExtensions" or "System.Runtime.InteropServices.CollectionsMarshal"))
        {
            return false;
        }

        return method.ReturnType is INamedTypeSymbol returnType
               && GetMetadataFullName(returnType) is "System.Span`1" or "System.Memory`1";
    }

    /// <summary>
    /// Determines whether <paramref name="method"/> creates a read-only memory view (<c>ReadOnlySpan&lt;T&gt;</c>
    /// or <c>ReadOnlyMemory&lt;T&gt;</c>) or read-only collection wrapper (<c>AsReadOnly</c>) over an argument.
    /// </summary>
    /// <param name="method">The invoked method or constructor symbol.</param>
    /// <returns><see langword="true"/> when the method produces a read-only view.</returns>
    internal static bool IsReadOnlyViewFactory(IMethodSymbol method)
    {
        if (method.Locations.Any(location => location.IsInSource) || method.ContainingType is null)
        {
            return false;
        }

        var containerName = GetMetadataFullName(method.ContainingType);
        if (method.MethodKind == MethodKind.Constructor)
        {
            return containerName is "System.ReadOnlySpan`1" or "System.ReadOnlyMemory`1";
        }

        if (!method.IsStatic)
        {
            return false;
        }

        if (containerName == "System.Runtime.InteropServices.MemoryMarshal"
            && method.Name is "AsBytes" or "Cast"
            && method.ReturnType is INamedTypeSymbol marshalReturn
            && GetMetadataFullName(marshalReturn) == "System.ReadOnlySpan`1")
        {
            return true;
        }

        if (method.Name == "AsReadOnly"
            && (method.ContainingType.SpecialType == SpecialType.System_Array
                || containerName == "System.Collections.Generic.CollectionExtensions"))
        {
            return true;
        }

        if (method.Name is not ("AsSpan" or "AsMemory"))
        {
            return false;
        }

        return containerName == "System.MemoryExtensions"
               && method.ReturnType is INamedTypeSymbol returnType
               && GetMetadataFullName(returnType) is "System.ReadOnlySpan`1" or "System.ReadOnlyMemory`1";
    }

    /// <summary>
    /// Determines whether <paramref name="method"/> transforms a read-only view or collection into a read-only view without mutating state.
    /// </summary>
    /// <param name="method">The invoked method symbol.</param>
    /// <returns><see langword="true"/> for <c>ReadOnlySpan&lt;T&gt;.Slice</c>, <c>ReadOnlyMemory&lt;T&gt;.Slice</c>, <c>ReadOnlyMemory&lt;T&gt;.get_Span</c>, and <c>AsReadOnly</c>.</returns>
    internal static bool IsReadOnlyViewTransform(IMethodSymbol method)
    {
        if (method.IsStatic || method.Locations.Any(location => location.IsInSource) || method.ContainingType is null)
        {
            return false;
        }

        if (IsReadOnlySpanOrMemoryType(method.ContainingType)
            && method.Name is "Slice" or "get_Span")
        {
            return true;
        }

        return method.Name == "AsReadOnly"
               && _knownMutableContainerNames.Contains(GetMetadataFullName(method.ContainingType));
    }

    /// <summary>
    /// Determines whether <paramref name="method"/> is <c>Span&lt;T&gt;.Slice</c>, <c>Memory&lt;T&gt;.Slice</c>,
    /// <c>ArraySegment&lt;T&gt;.Slice</c>, or <c>Memory&lt;T&gt;.get_Span</c>.
    /// </summary>
    /// <param name="method">The invoked method symbol.</param>
    /// <returns><see langword="true"/> when <paramref name="method"/> produces a mutable sub-view.</returns>
    internal static bool IsMutableViewSliceOrSpanAccessor(IMethodSymbol method)
    {
        if (method.IsStatic || method.Locations.Any(location => location.IsInSource) || method.ContainingType is null)
        {
            return false;
        }

        var containerName = GetMetadataFullName(method.ContainingType);
        return (containerName is "System.Span`1" or "System.Memory`1" or "System.ArraySegment`1" && method.Name == "Slice")
               || (containerName == "System.Memory`1" && method.Name == "get_Span");
    }

    /// <summary>
    /// Determines whether <paramref name="method"/> is <c>RuntimeHelpers.GetSubArray</c> generated by range indexing.
    /// </summary>
    /// <param name="method">The invoked method symbol.</param>
    /// <returns><see langword="true"/> when <paramref name="method"/> is <c>RuntimeHelpers.GetSubArray</c>.</returns>
    internal static bool IsRuntimeHelpersGetSubArray(IMethodSymbol method)
    {
        return method.IsStatic
               && method.Name == "GetSubArray"
               && method.ContainingType is { } containingType
               && GetMetadataFullName(containingType) == "System.Runtime.CompilerServices.RuntimeHelpers";
    }

    /// <summary>
    /// Determines whether <paramref name="type"/> is <c>Span&lt;T&gt;</c>, <c>Memory&lt;T&gt;</c>, <c>ArraySegment&lt;T&gt;</c>,
    /// <c>ReadOnlySpan&lt;T&gt;</c>, or <c>ReadOnlyMemory&lt;T&gt;</c>.
    /// </summary>
    /// <param name="type">The type to inspect.</param>
    /// <returns><see langword="true"/> when <paramref name="type"/> is a memory view type.</returns>
    internal static bool IsMemoryViewType(ITypeSymbol? type)
    {
        return IsMutableSpanOrMemoryType(type) || IsReadOnlySpanOrMemoryType(type);
    }

    /// <summary>
    /// Determines whether <paramref name="type"/> is <c>Span&lt;T&gt;</c>, <c>Memory&lt;T&gt;</c>, or <c>ArraySegment&lt;T&gt;</c>.
    /// </summary>
    /// <param name="type">The type to inspect.</param>
    /// <returns><see langword="true"/> when <paramref name="type"/> is a mutable memory view.</returns>
    internal static bool IsMutableSpanOrMemoryType(ITypeSymbol? type)
    {
        return type is INamedTypeSymbol namedType
               && GetMetadataFullName(namedType) is "System.Span`1" or "System.Memory`1" or "System.ArraySegment`1";
    }

    /// <summary>
    /// Determines whether <paramref name="type"/> is <c>ReadOnlySpan&lt;T&gt;</c> or <c>ReadOnlyMemory&lt;T&gt;</c>.
    /// </summary>
    /// <param name="type">The type to inspect.</param>
    /// <returns><see langword="true"/> when <paramref name="type"/> is <c>ReadOnlySpan&lt;T&gt;</c> or <c>ReadOnlyMemory&lt;T&gt;</c>.</returns>
    internal static bool IsReadOnlySpanOrMemoryType(ITypeSymbol? type)
    {
        return type is INamedTypeSymbol namedType
               && GetMetadataFullName(namedType) is "System.ReadOnlySpan`1" or "System.ReadOnlyMemory`1";
    }

    /// <summary>
    /// Determines whether <paramref name="type"/> is a shallowly immutable container such as <c>ReadOnlySpan&lt;T&gt;</c> or <c>ImmutableArray&lt;T&gt;</c>.
    /// </summary>
    /// <param name="type">The type to inspect.</param>
    /// <returns><see langword="true"/> when <paramref name="type"/> is a shallowly immutable container.</returns>
    internal static bool IsShallowImmutableContainer(ITypeSymbol? type)
    {
        return type is INamedTypeSymbol namedType
               && _shallowImmutableGenericContainerNames.Contains(GetMetadataFullName(namedType));
    }

    /// <summary>
    /// Determines whether <paramref name="type"/> is deeply immutable so reading or passing it cannot mutate any graph state.
    /// </summary>
    /// <param name="type">The type to inspect.</param>
    /// <returns><see langword="true"/> when <paramref name="type"/> is deeply immutable.</returns>
    internal static bool IsDeeplyImmutableType(ITypeSymbol? type)
    {
        return IsDeeplyImmutableType(type, new(SymbolEqualityComparer.Default));
    }

    private static bool IsKnownReadOnlyReceiverMethod(IMethodSymbol method)
    {
        if (method.Locations.Any(location => location.IsInSource) || method.ContainingType is null)
        {
            return false;
        }

        var containerName = GetMetadataFullName(method.ContainingType);
        if (containerName == "System.Text.StringBuilder" && method.Name == "ToString")
        {
            return true;
        }

        if (!_knownReadOnlyMethodNames.Contains(method.Name))
        {
            return false;
        }

        return _knownMutableContainerNames.Contains(containerName)
               || _shallowImmutableGenericContainerNames.Contains(containerName)
               || _readOnlyInterfaceContainerNames.Contains(containerName);
    }

    private static bool HasOnlyDeeplyImmutableFields(
        INamedTypeSymbol type,
        HashSet<ITypeSymbol> visited,
        bool requireReadOnly,
        bool requireFieldsOrRecord = false)
    {
        var inspectedCount = 0;
        for (var current = type;
             current?.SpecialType is not (null or SpecialType.System_Object or SpecialType.System_ValueType);
             current = current.BaseType)
        {
            if (!current.Locations.Any(location => location.IsInSource))
            {
                return false;
            }

            if (requireReadOnly
                && current.GetMembers().OfType<IPropertySymbol>().Any(property =>
                    !property.IsStatic && property.SetMethod is { IsInitOnly: false, }))
            {
                return false;
            }

            foreach (var field in current.GetMembers().OfType<IFieldSymbol>())
            {
                if (field.IsStatic)
                {
                    continue;
                }

                inspectedCount++;
                if (inspectedCount > MAX_INSPECTED_FIELDS
                    || (requireReadOnly && !field.IsReadOnly)
                    || ConstContractResolver.IsMutableField(field)
                    || !IsDeeplyImmutableType(field.Type, visited))
                {
                    return false;
                }
            }
        }

        return !requireFieldsOrRecord || type.IsRecord || inspectedCount > 0;
    }

    private static bool IsDeeplyImmutableType(ITypeSymbol? type, HashSet<ITypeSymbol> visited)
    {
        if (type is null)
        {
            return false;
        }

        if (IsIntrinsicSpecialType(type.SpecialType) || type.TypeKind == TypeKind.Enum)
        {
            return true;
        }

        if (type is not INamedTypeSymbol namedType)
        {
            return false;
        }

        if (namedType.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
            && namedType.TypeArguments.Length == 1)
        {
            return IsDeeplyImmutableType(namedType.TypeArguments[0], visited);
        }

        var metadataName = GetMetadataFullName(namedType);
        if (_immutableTypeNames.Contains(metadataName))
        {
            return true;
        }

        if (!visited.Add(namedType))
        {
            return false;
        }

        try
        {
            if (_shallowImmutableGenericContainerNames.Contains(metadataName))
            {
                return namedType.TypeArguments.All(arg => IsDeeplyImmutableType(arg, visited));
            }

            if (!namedType.Locations.Any(location => location.IsInSource))
            {
                return false;
            }

            if (namedType.IsValueType && namedType.IsReadOnly)
            {
                return HasOnlyDeeplyImmutableFields(namedType, visited, requireReadOnly: true);
            }

            return namedType.TypeKind == TypeKind.Class
                   && namedType.IsSealed
                   && HasOnlyDeeplyImmutableFields(namedType, visited, requireReadOnly: true, requireFieldsOrRecord: true);
        }
        finally
        {
            visited.Remove(namedType);
        }
    }

    private static bool IsIntrinsicSpecialType(SpecialType specialType)
    {
        return specialType is SpecialType.System_Boolean
            or SpecialType.System_Char
            or SpecialType.System_SByte
            or SpecialType.System_Byte
            or SpecialType.System_Int16
            or SpecialType.System_UInt16
            or SpecialType.System_Int32
            or SpecialType.System_UInt32
            or SpecialType.System_Int64
            or SpecialType.System_UInt64
            or SpecialType.System_Decimal
            or SpecialType.System_Single
            or SpecialType.System_Double
            or SpecialType.System_String
            or SpecialType.System_IntPtr
            or SpecialType.System_UIntPtr
            or SpecialType.System_DateTime
            or SpecialType.System_Void;
    }

    private static string GetMetadataFullName(INamedTypeSymbol type)
    {
        var original = type.OriginalDefinition;
        if (original.ContainingNamespace is null or { IsGlobalNamespace: true, })
        {
            return original.MetadataName;
        }

        return $"{original.ContainingNamespace.ToDisplayString()}.{original.MetadataName}";
    }
}