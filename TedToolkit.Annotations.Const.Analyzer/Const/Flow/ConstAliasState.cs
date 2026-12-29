// -----------------------------------------------------------------------
// <copyright file="ConstAliasState.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;

namespace TedToolkit.Annotations.Analyzer.Const.Flow;

/// <summary>
/// Stores the possible const roots associated with locals, parameters, members, and flow captures at one CFG point.
/// </summary>
internal sealed class ConstAliasState
{
    private readonly Dictionary<ISymbol, ImmutableArray<ConstMutationTarget>> _aliases =
        new(SymbolEqualityComparer.Default);

    private readonly Dictionary<MemberAliasKey, ImmutableArray<ConstMutationTarget>> _memberAliases = [];

    private readonly Dictionary<ILocalSymbol, uint> _localDepths = new(SymbolEqualityComparer.Default);

    private readonly Dictionary<CaptureId, ImmutableArray<ConstMutationTarget>> _captures = [];

    private readonly Dictionary<CaptureId, ISymbol> _captureVariables = [];

    private readonly Dictionary<CaptureId, ImmutableArray<IOperation>> _captureOperations = [];

    /// <summary>
    /// Creates an independent copy of this state.
    /// </summary>
    /// <returns>An independent state copy.</returns>
    internal ConstAliasState Clone()
    {
        var clone = new ConstAliasState();
        CopyTo(_aliases, clone._aliases);
        CopyTo(_memberAliases, clone._memberAliases);
        CopyTo(_localDepths, clone._localDepths);
        CopyTo(_captures, clone._captures);
        CopyTo(_captureVariables, clone._captureVariables);
        CopyTo(_captureOperations, clone._captureOperations);
        return clone;
    }

    /// <summary>
    /// Merges the possible aliases from two incoming control-flow paths.
    /// </summary>
    /// <param name="first">The first incoming state.</param>
    /// <param name="second">The second incoming state.</param>
    /// <returns>The merged may-alias state.</returns>
    internal static ConstAliasState Merge(ConstAliasState first, ConstAliasState second)
    {
        // This is a may-alias lattice: anything reachable on either predecessor remains possible after the join.
        var merged = first.Clone();
        foreach (var pair in second._aliases)
        {
            merged._aliases[pair.Key] = Union(merged.GetAliases(pair.Key), pair.Value);
        }

        foreach (var pair in second._memberAliases)
        {
            merged._memberAliases[pair.Key] = Union(
                merged.GetMemberAliases(pair.Key.Container, pair.Key.MemberName),
                pair.Value);
        }

        foreach (var pair in second._localDepths)
        {
            merged._localDepths[pair.Key] = merged._localDepths.TryGetValue(pair.Key, out var depths)
                ? depths | pair.Value
                : pair.Value;
        }

        foreach (var pair in second._captures)
        {
            merged._captures[pair.Key] = Union(merged.GetCapture(pair.Key), pair.Value);
        }

        foreach (var pair in second._captureVariables)
        {
            merged._captureVariables[pair.Key] = pair.Value;
        }

        foreach (var pair in second._captureOperations)
        {
            merged._captureOperations[pair.Key] = merged._captureOperations.TryGetValue(pair.Key, out var existingOps)
                ? existingOps.AddRange(pair.Value.Where(op => !existingOps.Contains(op)))
                : pair.Value;
        }

        return merged;
    }

    /// <summary>
    /// Determines whether another state contains the same aliases and depth masks.
    /// </summary>
    /// <param name="other">The state to compare.</param>
    /// <returns><see langword="true"/> when the states are structurally equal.</returns>
    internal bool HasSameState(ConstAliasState other)
    {
        return TargetDictionaryEquals(_aliases, other._aliases)
            && TargetDictionaryEquals(_memberAliases, other._memberAliases)
            && DictionaryEquals(_localDepths, other._localDepths)
            && TargetDictionaryEquals(_captures, other._captures)
            && SymbolDictionaryEquals(_captureVariables, other._captureVariables)
            && OperationDictionaryEquals(_captureOperations, other._captureOperations);
    }

    /// <summary>
    /// Gets the possible const roots for a local or parameter symbol.
    /// </summary>
    /// <param name="symbol">The local or parameter symbol.</param>
    /// <returns>The possible const mutation roots.</returns>
    internal ImmutableArray<ConstMutationTarget> GetAliases(ISymbol symbol)
    {
        return _aliases.TryGetValue(symbol, out var targets) ? targets : ImmutableArray<ConstMutationTarget>.Empty;
    }

    /// <summary>
    /// Gets the possible const roots for a tuple or anonymous-object member on <paramref name="container"/>.
    /// </summary>
    /// <param name="container">The container local or parameter symbol.</param>
    /// <param name="memberName">The member name.</param>
    /// <returns>The possible const mutation roots.</returns>
    internal ImmutableArray<ConstMutationTarget> GetMemberAliases(ISymbol container, string memberName)
    {
        return _memberAliases.TryGetValue(new(container, memberName), out var targets)
            ? targets
            : ImmutableArray<ConstMutationTarget>.Empty;
    }

    /// <summary>
    /// Gets all member alias targets stored on <paramref name="container"/>.
    /// </summary>
    /// <param name="container">The container local or parameter symbol.</param>
    /// <returns>The union of member alias targets.</returns>
    internal ImmutableArray<ConstMutationTarget> GetAllMemberAliases(ISymbol container)
    {
        var result = ImmutableArray<ConstMutationTarget>.Empty;
        foreach (var pair in _memberAliases)
        {
            if (SymbolEqualityComparer.Default.Equals(pair.Key.Container, container))
            {
                result = Union(result, pair.Value);
            }
        }

        return result;
    }

    /// <summary>
    /// Gets the possible const roots stored in a flow capture.
    /// </summary>
    /// <param name="captureId">The flow capture identifier.</param>
    /// <returns>The possible const mutation roots.</returns>
    internal ImmutableArray<ConstMutationTarget> GetCapture(in CaptureId captureId)
    {
        return _captures.TryGetValue(captureId, out var targets) ? targets : ImmutableArray<ConstMutationTarget>.Empty;
    }

    /// <summary>
    /// Tries to get the protected depth mask declared by <c>AsConst.Local</c>.
    /// </summary>
    /// <param name="local">The local symbol.</param>
    /// <param name="depths">The declared protected depth mask.</param>
    /// <returns><see langword="true"/> when the local has a contract.</returns>
    internal bool TryGetLocalDepths(ILocalSymbol local, out uint depths)
    {
        return _localDepths.TryGetValue(local, out depths);
    }

    /// <summary>
    /// Replaces the possible const roots for a local or parameter symbol.
    /// </summary>
    /// <param name="symbol">The local or parameter symbol.</param>
    /// <param name="targets">The possible const mutation roots.</param>
    internal void SetAliases(ISymbol symbol, in ImmutableArray<ConstMutationTarget> targets)
    {
        if (targets.IsEmpty)
        {
            _aliases.Remove(symbol);
            return;
        }

        _aliases[symbol] = targets;
    }

    /// <summary>
    /// Unions additional possible const roots into the existing aliases of a local or parameter symbol.
    /// </summary>
    /// <param name="symbol">The local or parameter symbol.</param>
    /// <param name="targets">The additional const mutation roots.</param>
    internal void MergeAliases(ISymbol symbol, in ImmutableArray<ConstMutationTarget> targets)
    {
        if (targets.IsEmpty)
        {
            return;
        }

        _aliases[symbol] = Union(GetAliases(symbol), targets);
    }

    /// <summary>
    /// Sets the possible const roots for a tuple or anonymous-object member on <paramref name="container"/>.
    /// </summary>
    /// <param name="container">The container local or parameter symbol.</param>
    /// <param name="memberName">The member name.</param>
    /// <param name="targets">The possible const mutation roots.</param>
    internal void SetMemberAliases(ISymbol container, string memberName, in ImmutableArray<ConstMutationTarget> targets)
    {
        var key = new MemberAliasKey(container, memberName);
        if (targets.IsEmpty)
        {
            _memberAliases.Remove(key);
            return;
        }

        _memberAliases[key] = targets;
    }

    /// <summary>
    /// Clears all member aliases stored on <paramref name="container"/>.
    /// </summary>
    /// <param name="container">The container local or parameter symbol.</param>
    internal void ClearMemberAliases(ISymbol container)
    {
        var keys = _memberAliases.Keys
            .Where(key => SymbolEqualityComparer.Default.Equals(key.Container, container))
            .ToArray();
        foreach (var key in keys)
        {
            _memberAliases.Remove(key);
        }
    }

    /// <summary>
    /// Replaces the possible const roots for a flow capture.
    /// </summary>
    /// <param name="captureId">The flow capture identifier.</param>
    /// <param name="targets">The possible const mutation roots.</param>
    internal void SetCapture(in CaptureId captureId, in ImmutableArray<ConstMutationTarget> targets)
    {
        if (targets.IsEmpty)
        {
            _captures.Remove(captureId);
            return;
        }

        _captures[captureId] = targets;
    }

    /// <summary>
    /// Gets the variable symbol associated with a flow capture, if any.
    /// </summary>
    /// <param name="captureId">The flow capture identifier.</param>
    /// <returns>The captured local or parameter symbol, or <see langword="null"/>.</returns>
    internal ISymbol? GetCaptureVariable(in CaptureId captureId)
    {
        return _captureVariables.TryGetValue(captureId, out var symbol) ? symbol : null;
    }

    /// <summary>
    /// Associates a flow capture with its underlying local or parameter symbol.
    /// </summary>
    /// <param name="captureId">The flow capture identifier.</param>
    /// <param name="symbol">The captured local or parameter symbol, or <see langword="null"/>.</param>
    internal void SetCaptureVariable(in CaptureId captureId, ISymbol? symbol)
    {
        if (symbol is null)
        {
            _captureVariables.Remove(captureId);
            return;
        }

        _captureVariables[captureId] = symbol;
    }

    /// <summary>
    /// Gets the lvalue operations associated with a flow capture, if any.
    /// </summary>
    /// <param name="captureId">The flow capture identifier.</param>
    /// <returns>The captured lvalue operations.</returns>
    internal ImmutableArray<IOperation> GetCaptureOperations(in CaptureId captureId)
    {
        return _captureOperations.TryGetValue(captureId, out var operations)
            ? operations
            : ImmutableArray<IOperation>.Empty;
    }

    /// <summary>
    /// Associates a flow capture with its underlying lvalue operation.
    /// </summary>
    /// <param name="captureId">The flow capture identifier.</param>
    /// <param name="operation">The captured lvalue operation.</param>
    internal void SetCaptureOperation(in CaptureId captureId, IOperation operation)
    {
        _captureOperations[captureId] = ImmutableArray.Create(operation);
    }

    /// <summary>
    /// Sets the protected depth mask declared by <c>AsConst.Local</c>.
    /// </summary>
    /// <param name="local">The local symbol.</param>
    /// <param name="depths">The protected depth mask.</param>
    internal void SetLocalDepths(ILocalSymbol local, uint depths)
    {
        _localDepths[local] = depths;
    }

    /// <summary>
    /// Returns the set union of two mutation-target collections.
    /// </summary>
    /// <param name="first">The first target collection.</param>
    /// <param name="second">The second target collection.</param>
    /// <returns>The target union.</returns>
    internal static ImmutableArray<ConstMutationTarget> Union(
        in ImmutableArray<ConstMutationTarget> first,
        in ImmutableArray<ConstMutationTarget> second)
    {
        var builder = first.ToBuilder();
        foreach (var target in second)
        {
            if (!builder.Any(candidate => candidate.Equals(target)))
            {
                builder.Add(target);
            }
        }

        return builder.ToImmutable();
    }

    private static bool DictionaryEquals<TKey, TValue>(Dictionary<TKey, TValue> first, Dictionary<TKey, TValue> second)
        where TKey : notnull
    {
        if (first.Count != second.Count)
        {
            return false;
        }

        return first.All(pair => second.TryGetValue(pair.Key, out var value) && EqualityComparer<TValue>.Default.Equals(pair.Value, value));
    }

    private static bool TargetDictionaryEquals<TKey>(
        Dictionary<TKey, ImmutableArray<ConstMutationTarget>> first,
        Dictionary<TKey, ImmutableArray<ConstMutationTarget>> second)
        where TKey : notnull
    {
        if (first.Count != second.Count)
        {
            return false;
        }

        return first.All(pair =>
            second.TryGetValue(pair.Key, out var value)
            && pair.Value.Length == value.Length
            && pair.Value.All(value.Contains));
    }

    private static bool SymbolDictionaryEquals<TKey>(
        Dictionary<TKey, ISymbol> first,
        Dictionary<TKey, ISymbol> second)
        where TKey : notnull
    {
        if (first.Count != second.Count)
        {
            return false;
        }

        return first.All(pair =>
            second.TryGetValue(pair.Key, out var value)
            && SymbolEqualityComparer.Default.Equals(pair.Value, value));
    }

    private static bool OperationDictionaryEquals(
        Dictionary<CaptureId, ImmutableArray<IOperation>> first,
        Dictionary<CaptureId, ImmutableArray<IOperation>> second)
    {
        if (first.Count != second.Count)
        {
            return false;
        }

        return first.All(pair =>
            second.TryGetValue(pair.Key, out var value)
            && pair.Value.Length == value.Length
            && pair.Value.All(value.Contains));
    }

    private static void CopyTo<TKey, TValue>(Dictionary<TKey, TValue> source, Dictionary<TKey, TValue> destination)
        where TKey : notnull
    {
        foreach (var pair in source)
        {
            destination.Add(pair.Key, pair.Value);
        }
    }

    private readonly struct MemberAliasKey(ISymbol container, string memberName) : IEquatable<MemberAliasKey>
    {
        internal ISymbol Container { get; } = container;

        internal string MemberName { get; } = memberName;

        public bool Equals(MemberAliasKey other)
        {
            return StringComparer.Ordinal.Equals(MemberName, other.MemberName)
                   && SymbolEqualityComparer.Default.Equals(Container, other.Container);
        }

        public override bool Equals(object? obj)
        {
            return obj is MemberAliasKey other && Equals(other);
        }

        public override int GetHashCode()
        {
            return (SymbolEqualityComparer.Default.GetHashCode(Container) * 397)
                   ^ StringComparer.Ordinal.GetHashCode(MemberName);
        }
    }
}