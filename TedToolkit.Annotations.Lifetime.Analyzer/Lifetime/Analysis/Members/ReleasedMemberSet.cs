// -----------------------------------------------------------------------
// <copyright file="ReleasedMemberSet.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;

namespace TedToolkit.Annotations.Analyzer.Lifetime.Analysis.Members;

/// <summary>
/// Represents the abstract dataflow state of released members, called helper methods, and local aliases at a CFG point.
/// </summary>
internal sealed class ReleasedMemberSet
{
    /// <summary>
    /// Gets the set of candidate members definitely released along all incoming paths.
    /// </summary>
    internal HashSet<ISymbol> Released { get; } = new(SymbolEqualityComparer.Default);

    /// <summary>
    /// Gets the set of current-instance methods invoked along all incoming paths.
    /// </summary>
    internal HashSet<IMethodSymbol> CalledMethods { get; } = new(SymbolEqualityComparer.Default);

    /// <summary>
    /// Gets the mapping from local variables to aliased candidate members.
    /// </summary>
    internal Dictionary<ILocalSymbol, ISymbol> MemberAliases { get; } = new(SymbolEqualityComparer.Default);

    /// <summary>
    /// Gets the mapping from CFG flow captures to candidate members.
    /// </summary>
    internal Dictionary<CaptureId, ISymbol> FlowCaptures { get; } = [];

    /// <summary>
    /// Gets the list of detected member double-release locations.
    /// </summary>
    internal List<(ISymbol Member, Location Location)> DoubleReleases { get; } = [];

    /// <summary>
    /// Gets the list of detected member overwrite-before-release locations.
    /// </summary>
    internal List<(ISymbol Member, Location Location)> Overwrites { get; } = [];

    /// <summary>
    /// Intersects two abstract states at a CFG join point.
    /// </summary>
    /// <param name="first">The first incoming state.</param>
    /// <param name="second">The second incoming state.</param>
    /// <returns>The joined abstract state.</returns>
    internal static ReleasedMemberSet Intersect(ReleasedMemberSet first, ReleasedMemberSet second)
    {
        var result = first.Clone();
        result.Released.IntersectWith(second.Released);
        result.CalledMethods.IntersectWith(second.CalledMethods);
        IntersectSymbolMap(result.MemberAliases, second.MemberAliases);
        IntersectSymbolMap(result.FlowCaptures, second.FlowCaptures);
        return result;
    }

    /// <summary>
    /// Creates a deep copy of the dataflow state for branching or fixed-point iteration.
    /// </summary>
    /// <returns>The cloned state.</returns>
    internal ReleasedMemberSet Clone()
    {
        var clone = new ReleasedMemberSet();
        clone.Released.UnionWith(Released);
        clone.CalledMethods.UnionWith(CalledMethods);
        foreach (var pair in MemberAliases)
        {
            clone.MemberAliases.Add(pair.Key, pair.Value);
        }

        foreach (var pair in FlowCaptures)
        {
            clone.FlowCaptures.Add(pair.Key, pair.Value);
        }

        return clone;
    }

    /// <summary>
    /// Determines whether this state equals <paramref name="other"/> for fixed-point convergence.
    /// </summary>
    /// <param name="other">The state to compare against.</param>
    /// <returns><see langword="true"/> if both states are identical.</returns>
    internal bool SetEquals(ReleasedMemberSet other)
    {
        return Released.SetEquals(other.Released)
            && CalledMethods.SetEquals(other.CalledMethods)
            && SymbolMapEquals(MemberAliases, other.MemberAliases)
            && SymbolMapEquals(FlowCaptures, other.FlowCaptures);
    }

    private static bool SymbolMapEquals<TKey>(
        Dictionary<TKey, ISymbol> first,
        Dictionary<TKey, ISymbol> second)
        where TKey : notnull
    {
        return first.Count == second.Count
            && first.All(pair =>
                second.TryGetValue(pair.Key, out var member)
                && SymbolEqualityComparer.Default.Equals(pair.Value, member));
    }

    private static void IntersectSymbolMap<TKey>(
        Dictionary<TKey, ISymbol> target,
        Dictionary<TKey, ISymbol> other)
        where TKey : notnull
    {
        foreach (var pair in target.ToList())
        {
            if (!other.TryGetValue(pair.Key, out var member)
                || !SymbolEqualityComparer.Default.Equals(pair.Value, member))
            {
                target.Remove(pair.Key);
            }
        }
    }
}