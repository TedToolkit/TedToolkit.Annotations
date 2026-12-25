// -----------------------------------------------------------------------
// <copyright file="LifetimeObjectStore.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

using TedToolkit.Annotations.Analyzer.Lifetime.Contracts;

namespace TedToolkit.Annotations.Analyzer.Lifetime.Model;

/// <summary>
/// Stores symbol bindings and abstract resource states at one control-flow point.
/// </summary>
internal sealed class LifetimeObjectStore
{
    private readonly Dictionary<ISymbol, List<LifetimeObject>> _objects = new(SymbolEqualityComparer.Default);

    private readonly Dictionary<int, LifetimeObject> _allObjects = [];

    private readonly Dictionary<CaptureId, List<IOperation>> _captureOrigins = [];

    private readonly Dictionary<CaptureId, List<int>> _capturedObjectIdentities = [];

    private readonly Dictionary<ILocalSymbol, LifetimeObject> _asyncDisposeResults = new(SymbolEqualityComparer.Default);

    private readonly Dictionary<ISymbol, PendingCasTransfer> _casBySymbol = new(SymbolEqualityComparer.Default);

    private readonly Dictionary<IOperation, PendingCasTransfer> _casByOperation = [];

    private readonly IdentityProvider _identities;

    private readonly HashSet<ISymbol> _usingSymbols;

    /// <summary>
    /// Initializes a new instance of the <see cref="LifetimeObjectStore"/> class.
    /// </summary>
    internal LifetimeObjectStore()
        : this(new(), new(SymbolEqualityComparer.Default))
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="LifetimeObjectStore"/> class.
    /// </summary>
    /// <param name="usingSymbols">The usingSymbols.</param>
    internal LifetimeObjectStore(HashSet<ISymbol> usingSymbols)
        : this(new(), usingSymbols)
    {
    }

    private LifetimeObjectStore(
        IdentityProvider identities,
        HashSet<ISymbol> usingSymbols)
    {
        _identities = identities;
        _usingSymbols = usingSymbols;
    }

    /// <summary>
    /// Gets or performs IsUsingLocal.
    /// </summary>
    /// <param name="symbol">The local or parameter symbol.</param>
    /// <returns>The result.</returns>
    internal bool IsUsingLocal(ISymbol symbol)
    {
        return _usingSymbols.Contains(symbol);
    }

    /// <summary>
    /// Gets or performs Create.
    /// </summary>
    /// <param name="symbol">The symbol.</param>
    /// <param name="creationLocation">The creationLocation.</param>
    /// <param name="isUsing">The isUsing.</param>
    /// <param name="isBorrowed">The isBorrowed.</param>
    /// <param name="isStaticBorrow">The isStaticBorrow.</param>
    /// <param name="isFromAnnotatedOrBuiltIn">The isFromAnnotatedOrBuiltIn.</param>
    /// <param name="requiresRelease">Whether leaving scope without release constitutes a leak.</param>
    /// <param name="releasedByMethodName">Optional instance release method name specified by <c>ReleasedBy</c>.</param>
    /// <returns>The result.</returns>
    internal LifetimeObject Create(
        ISymbol symbol,
        Location creationLocation,
        bool isUsing,
        bool isBorrowed,
        bool isStaticBorrow = false,
        bool isFromAnnotatedOrBuiltIn = false,
        bool requiresRelease = true,
        string? releasedByMethodName = null)
    {
        return new(
            symbol,
            creationLocation,
            isUsing,
            isBorrowed,
            isStaticBorrow,
            isFromAnnotatedOrBuiltIn,
            _identities.GetIdentity(creationLocation),
            requiresRelease,
            releasedByMethodName);
    }

    /// <summary>
    /// Gets or performs Set.
    /// </summary>
    /// <param name="symbol">The symbol.</param>
    /// <param name="lifetimeObject">The lifetimeObject.</param>
    internal void Set(ISymbol symbol, LifetimeObject lifetimeObject)
    {
        _objects[symbol] = [lifetimeObject,];
        _allObjects[lifetimeObject.Identity] = lifetimeObject;
    }

    /// <summary>
    /// Adds an additional bound <see cref="LifetimeObject"/> to <paramref name="symbol"/> (for multi-branch merges).
    /// </summary>
    /// <param name="symbol">The symbol.</param>
    /// <param name="lifetimeObject">The lifetime object.</param>
    internal void AddBinding(ISymbol symbol, LifetimeObject lifetimeObject)
    {
        if (!_objects.TryGetValue(symbol, out var list))
        {
            list = [];
            _objects[symbol] = list;
        }

        if (!list.Any(existing => existing.Identity == lifetimeObject.Identity))
        {
            list.Add(lifetimeObject);
        }

        _allObjects[lifetimeObject.Identity] = lifetimeObject;
    }

    /// <summary>
    /// Gets or performs TryGet.
    /// </summary>
    /// <param name="symbol">The symbol.</param>
    /// <param name="lifetimeObject">The lifetimeObject.</param>
    /// <returns>The result.</returns>
    internal bool TryGet(ISymbol symbol, out LifetimeObject lifetimeObject)
    {
        if (_objects.TryGetValue(symbol, out var list) && list.Count > 0)
        {
            lifetimeObject = list[0];
            return true;
        }

        lifetimeObject = null!;
        return false;
    }

    /// <summary>
    /// Gets all <see cref="LifetimeObject"/> instances currently bound to <paramref name="symbol"/>.
    /// </summary>
    /// <param name="symbol">The symbol.</param>
    /// <returns>The bound lifetime objects.</returns>
    internal IReadOnlyList<LifetimeObject> GetBoundObjects(ISymbol symbol)
    {
        return _objects.TryGetValue(symbol, out var list) ? list : Array.Empty<LifetimeObject>();
    }

    /// <summary>
    /// Gets or performs Remove.
    /// </summary>
    /// <param name="symbol">The symbol.</param>
    internal void Remove(ISymbol symbol)
    {
        _objects.Remove(symbol);
    }

    /// <summary>
    /// Gets or performs GetBindings.
    /// </summary>
    /// <returns>The result.</returns>
    internal IEnumerable<KeyValuePair<ISymbol, LifetimeObject>> GetBindings()
    {
        foreach (var pair in _objects)
        {
            foreach (var obj in pair.Value)
            {
                yield return new(pair.Key, obj);
            }
        }
    }

    /// <summary>
    /// Gets or performs TryResolveLifetimeObject.
    /// </summary>
    /// <param name="operation">The operation.</param>
    /// <param name="lifetimeObject">The lifetimeObject.</param>
    /// <returns>The result.</returns>
    internal bool TryResolveLifetimeObject(IOperation? operation, out LifetimeObject lifetimeObject)
    {
        var symbol = LifetimeOperationHelpers.GetReferencedSymbol(Resolve(operation));
        if (symbol is not null && TryGet(symbol, out lifetimeObject))
        {
            return true;
        }

        lifetimeObject = null!;
        return false;
    }

    /// <summary>
    /// Gets or performs SetCaptureOrigin.
    /// </summary>
    /// <param name="id">The id.</param>
    /// <param name="operation">The operation.</param>
    internal void SetCaptureOrigin(in CaptureId id, IOperation operation)
    {
        _captureOrigins[id] = [Resolve(operation) ?? operation,];
    }

    /// <summary>
    /// Gets the recorded origin expressions for a flow capture identifier.
    /// </summary>
    /// <param name="id">The capture identifier.</param>
    /// <returns>The origin operations.</returns>
    internal IReadOnlyList<IOperation> GetCaptureOrigins(in CaptureId id)
    {
        return _captureOrigins.TryGetValue(id, out var origins) ? origins : Array.Empty<IOperation>();
    }

    /// <summary>
    /// Collects all tracked <see cref="LifetimeObject"/> instances reachable through <paramref name="operation"/>,
    /// including across multi-branch flow captures.
    /// </summary>
    /// <param name="operation">The operation to inspect.</param>
    /// <param name="results">The list receiving distinct resolved lifetime objects.</param>
    internal void CollectResolvedLifetimeObjects(IOperation? operation, List<LifetimeObject> results)
    {
        while (true)
        {
            if (operation is IConversionOperation conv)
            {
                operation = conv.Operand;
            }
            else if (operation is IParenthesizedOperation paren)
            {
                operation = paren.Operand;
            }
            else if (LifetimeOperationHelpers.TryUnwrapConfiguredAsyncDisposable(operation, out var asyncSource))
            {
                operation = asyncSource;
            }
            else
            {
                break;
            }
        }

        if (operation is not IFlowCaptureReferenceOperation captureRef
            || !_captureOrigins.TryGetValue(captureRef.Id, out var origins))
        {
            var symbol = LifetimeOperationHelpers.GetReferencedSymbol(operation);
            if (symbol is not null && _objects.TryGetValue(symbol, out var boundList))
            {
                foreach (var obj in boundList)
                {
                    if (!results.Any(existing => existing.Identity == obj.Identity))
                    {
                        results.Add(obj);
                    }
                }
            }

            return;
        }

        foreach (var origin in origins)
        {
            CollectResolvedLifetimeObjects(origin, results);
        }
    }

    /// <summary>
    /// Gets or performs SetAsyncDisposeResult.
    /// </summary>
    /// <param name="local">The local.</param>
    /// <param name="resource">The resource.</param>
    internal void SetAsyncDisposeResult(ILocalSymbol local, LifetimeObject resource)
    {
        _asyncDisposeResults[local] = resource;
    }

    /// <summary>
    /// Gets or performs TryGetAsyncDisposeResult.
    /// </summary>
    /// <param name="operation">The operation.</param>
    /// <param name="resource">The resource.</param>
    /// <returns>The result.</returns>
    internal bool TryGetAsyncDisposeResult(IOperation? operation, out LifetimeObject resource)
    {
        var local = GetAsyncDisposeResultLocal(Resolve(operation));
        if (local is not null && _asyncDisposeResults.TryGetValue(local, out resource!))
        {
            return true;
        }

        resource = null!;
        return false;
    }

    /// <summary>
    /// Gets or performs ObserveAsyncDisposeResult.
    /// </summary>
    /// <param name="operation">The operation.</param>
    internal void ObserveAsyncDisposeResult(IOperation? operation)
    {
        if (!TryGetAsyncDisposeResult(operation, out var resource))
        {
            return;
        }

        resource.ObserveAsyncDispose();
    }

    /// <summary>
    /// Gets or performs Resolve.
    /// </summary>
    /// <param name="operation">The operation.</param>
    /// <returns>The result.</returns>
    internal IOperation? Resolve(IOperation? operation)
    {
        return operation switch
        {
            IFlowCaptureReferenceOperation captureReference
                when _captureOrigins.TryGetValue(captureReference.Id, out var origins) && origins.Count == 1 =>
                Resolve(origins[0]),
            IInvocationOperation invocation when LifetimeOperationHelpers.TryUnwrapConfiguredAsyncDisposable(invocation, out var source) =>
                Resolve(source),
            IConversionOperation conversion => Resolve(conversion.Operand),
            IParenthesizedOperation parenthesized => Resolve(parenthesized.Operand),
            _ => operation,
        };
    }

    /// <summary>
    /// Associates a flow-capture ID with the concrete <see cref="LifetimeObject"/> instances captured at a <c>using</c> statement.
    /// </summary>
    /// <param name="captureId">The flow-capture identifier.</param>
    /// <param name="objects">The captured lifetime objects.</param>
    internal void SetCapturedObjects(in CaptureId captureId, IReadOnlyList<LifetimeObject> objects)
    {
        _capturedObjectIdentities[captureId] = [.. objects.Select(o => o.Identity),];
    }

    /// <summary>
    /// Gets the concrete <see cref="LifetimeObject"/> instances captured by a <c>using</c> flow capture, if any.
    /// </summary>
    /// <param name="captureId">The flow-capture identifier.</param>
    /// <param name="objects">The resolved lifetime objects.</param>
    /// <returns><see langword="true"/> if captured objects were found.</returns>
    internal bool TryGetCapturedObjects(in CaptureId captureId, out List<LifetimeObject> objects)
    {
        if (_capturedObjectIdentities.TryGetValue(captureId, out var identities))
        {
            objects = [];
            foreach (var identity in identities)
            {
                if (_allObjects.TryGetValue(identity, out var obj))
                {
                    objects.Add(obj);
                }
            }

            if (objects.Count > 0)
            {
                return true;
            }
        }

        objects = null!;
        return false;
    }

    /// <summary>
    /// Records a pending <c>Interlocked.CompareExchange</c> transfer for an invocation operation.
    /// </summary>
    /// <param name="invocation">The invocation operation.</param>
    /// <param name="transfer">The pending CAS transfer metadata.</param>
    internal void SetPendingCasTransfer(IOperation invocation, in PendingCasTransfer transfer)
    {
        _casByOperation[invocation] = transfer;
    }

    /// <summary>
    /// Associates a symbol with a pending <c>Interlocked.CompareExchange</c> transfer.
    /// </summary>
    /// <param name="symbol">The symbol receiving the CAS return value.</param>
    /// <param name="transfer">The pending CAS transfer metadata.</param>
    internal void SetPendingCasTransfer(ISymbol symbol, in PendingCasTransfer transfer)
    {
        _casBySymbol[symbol] = transfer;
    }

    /// <summary>
    /// Removes any pending <c>Interlocked.CompareExchange</c> transfer associated with <paramref name="symbol"/>.
    /// </summary>
    /// <param name="symbol">The symbol to clear.</param>
    internal void RemovePendingCasTransfer(ISymbol symbol)
    {
        _casBySymbol.Remove(symbol);
    }

    /// <summary>
    /// Attempts to resolve a pending <c>Interlocked.CompareExchange</c> transfer for <paramref name="operand"/>.
    /// </summary>
    /// <param name="operand">The operation to inspect.</param>
    /// <param name="transfer">The resolved transfer metadata when found.</param>
    /// <returns><see langword="true"/> if a pending CAS transfer was found.</returns>
    internal bool TryGetPendingCasTransfer(IOperation? operand, out PendingCasTransfer transfer)
    {
        var resolved = Resolve(operand);
        if (resolved is not null && _casByOperation.TryGetValue(resolved, out transfer))
        {
            return true;
        }

        if (LifetimeOperationHelpers.GetReferencedSymbol(resolved) is { } sym
            && _casBySymbol.TryGetValue(sym, out transfer))
        {
            return true;
        }

        transfer = default;
        return false;
    }

    /// <summary>
    /// Attempts to look up a tracked <see cref="LifetimeObject"/> by its logical <paramref name="identity"/>.
    /// </summary>
    /// <param name="identity">The object identity.</param>
    /// <param name="obj">The resolved lifetime object when found.</param>
    /// <returns><see langword="true"/> if found.</returns>
    internal bool TryGetObjectByIdentity(int identity, out LifetimeObject obj)
    {
        return _allObjects.TryGetValue(identity, out obj!);
    }

    /// <summary>
    /// Gets or performs GetUniqueObjects.
    /// </summary>
    /// <returns>The result.</returns>
    internal HashSet<LifetimeObject> GetUniqueObjects()
    {
        return new(_allObjects.Values);
    }

    /// <summary>
    /// Gets or performs Clone.
    /// </summary>
    /// <returns>The result.</returns>
    internal LifetimeObjectStore Clone()
    {
        var clone = new LifetimeObjectStore(_identities, _usingSymbols);
        foreach (var resource in _allObjects.Values)
        {
            clone._allObjects.Add(resource.Identity, resource.Clone());
        }

        foreach (var pair in _objects)
        {
            clone._objects.Add(pair.Key, [.. pair.Value.Select(o => clone._allObjects[o.Identity]),]);
        }

        foreach (var pair in _captureOrigins)
        {
            clone._captureOrigins.Add(pair.Key, [.. pair.Value,]);
        }

        foreach (var pair in _capturedObjectIdentities)
        {
            clone._capturedObjectIdentities.Add(pair.Key, [.. pair.Value,]);
        }

        foreach (var pair in _asyncDisposeResults)
        {
            clone._asyncDisposeResults.Add(pair.Key, clone._allObjects[pair.Value.Identity]);
        }

        CopyDictionary(_casBySymbol, clone._casBySymbol);
        CopyDictionary(_casByOperation, clone._casByOperation);
        return clone;
    }

    /// <summary>
    /// Gets or performs HasSameState.
    /// </summary>
    /// <param name="other">The other.</param>
    /// <returns>The result.</returns>
    internal bool HasSameState(LifetimeObjectStore other)
    {
        if (_objects.Count != other._objects.Count
            || _allObjects.Count != other._allObjects.Count
            || _captureOrigins.Count != other._captureOrigins.Count
            || _capturedObjectIdentities.Count != other._capturedObjectIdentities.Count)
        {
            return false;
        }

        foreach (var pair in _objects)
        {
            if (!other._objects.TryGetValue(pair.Key, out var otherList)
                || pair.Value.Count != otherList.Count
                || !pair.Value.Select(o => o.Identity).SequenceEqual(otherList.Select(o => o.Identity)))
            {
                return false;
            }
        }

        return _allObjects.All(pair =>
            other._allObjects.TryGetValue(pair.Key, out var otherResource)
            && pair.Value.HasSameState(otherResource))
            && _captureOrigins.All(pair =>
                other._captureOrigins.TryGetValue(pair.Key, out var otherOrigins)
                && pair.Value.Count == otherOrigins.Count
                && pair.Value.SequenceEqual(otherOrigins))
            && _capturedObjectIdentities.All(pair =>
                other._capturedObjectIdentities.TryGetValue(pair.Key, out var otherIds)
                && pair.Value.Count == otherIds.Count
                && pair.Value.SequenceEqual(otherIds))
            && DictionaryEquals(_asyncDisposeResults, other._asyncDisposeResults, (a, b) => a.Identity == b.Identity)
            && DictionaryEquals(_casBySymbol, other._casBySymbol, (a, b) => a.Equals(b))
            && DictionaryEquals(_casByOperation, other._casByOperation, (a, b) => a.Equals(b));
    }

    /// <summary>
    /// Gets or performs ReplaceWith.
    /// </summary>
    /// <param name="source">The source.</param>
    internal void ReplaceWith(LifetimeObjectStore source)
    {
        _objects.Clear();
        _allObjects.Clear();
        _captureOrigins.Clear();
        _capturedObjectIdentities.Clear();
        _asyncDisposeResults.Clear();
        _casBySymbol.Clear();
        _casByOperation.Clear();
        CopyDictionary(source._allObjects, _allObjects);

        foreach (var pair in source._objects)
        {
            _objects.Add(pair.Key, [.. pair.Value,]);
        }

        foreach (var pair in source._captureOrigins)
        {
            _captureOrigins.Add(pair.Key, [.. pair.Value,]);
        }

        foreach (var pair in source._capturedObjectIdentities)
        {
            _capturedObjectIdentities.Add(pair.Key, [.. pair.Value,]);
        }

        CopyDictionary(source._asyncDisposeResults, _asyncDisposeResults);
        CopyDictionary(source._casBySymbol, _casBySymbol);
        CopyDictionary(source._casByOperation, _casByOperation);
    }

    /// <summary>
    /// Gets or performs Merge.
    /// </summary>
    /// <param name="first">The first.</param>
    /// <param name="second">The second.</param>
    /// <returns>The result.</returns>
    internal static LifetimeObjectStore Merge(LifetimeObjectStore first, LifetimeObjectStore second)
    {
        var merged = first.Clone();

        foreach (var pair in second._allObjects)
        {
            if (merged._allObjects.TryGetValue(pair.Key, out var existing))
            {
                existing.MergeFrom(pair.Value);
            }
            else
            {
                merged._allObjects.Add(pair.Key, pair.Value.Clone());
            }
        }

        foreach (var pair in second._objects)
        {
            if (merged._objects.TryGetValue(pair.Key, out var existingList))
            {
                foreach (var secondObj in pair.Value)
                {
                    if (!existingList.Any(o => o.Identity == secondObj.Identity))
                    {
                        existingList.Add(merged._allObjects[secondObj.Identity]);
                    }
                }
            }
            else
            {
                merged._objects[pair.Key] = [.. pair.Value.Select(o => merged._allObjects[o.Identity]),];
            }
        }

        foreach (var pair in second._captureOrigins)
        {
            if (first._captureOrigins.TryGetValue(pair.Key, out var firstOrigins))
            {
                var combined = new List<IOperation>(firstOrigins);
                foreach (var secondOp in pair.Value)
                {
                    if (!combined.Any(existing =>
                        ReferenceEquals(existing, secondOp)
                        || ReferencesSameLifetimeObject(first, existing, second, secondOp)))
                    {
                        combined.Add(secondOp);
                    }
                }

                merged._captureOrigins[pair.Key] = combined;
            }
            else
            {
                merged._captureOrigins[pair.Key] = [.. pair.Value,];
            }
        }

        foreach (var pair in second._capturedObjectIdentities)
        {
            if (merged._capturedObjectIdentities.TryGetValue(pair.Key, out var existingIds))
            {
                foreach (var id in pair.Value)
                {
                    if (!existingIds.Contains(id))
                    {
                        existingIds.Add(id);
                    }
                }
            }
            else
            {
                merged._capturedObjectIdentities[pair.Key] = [.. pair.Value,];
            }
        }

        IntersectDictionary(
            merged._asyncDisposeResults,
            first._asyncDisposeResults,
            second._asyncDisposeResults,
            (a, b) => a.Identity == b.Identity,
            v => merged._allObjects[v.Identity]);
        IntersectDictionary(
            merged._casBySymbol,
            first._casBySymbol,
            second._casBySymbol,
            (a, b) => a.Equals(b),
            v => v);
        IntersectDictionary(
            merged._casByOperation,
            first._casByOperation,
            second._casByOperation,
            (a, b) => a.Equals(b),
            v => v);

        return merged;
    }

    private static void CopyDictionary<TKey, TValue>(
        Dictionary<TKey, TValue> source,
        Dictionary<TKey, TValue> target)
        where TKey : notnull
    {
        foreach (var pair in source)
        {
            target.Add(pair.Key, pair.Value);
        }
    }

    private static bool DictionaryEquals<TKey, TValue>(
        Dictionary<TKey, TValue> first,
        Dictionary<TKey, TValue> second,
        Func<TValue, TValue, bool> valueEquals)
        where TKey : notnull
    {
        return first.Count == second.Count
            && first.All(pair => second.TryGetValue(pair.Key, out var otherValue) && valueEquals(pair.Value, otherValue));
    }

    private static void IntersectDictionary<TKey, TValue>(
        Dictionary<TKey, TValue> merged,
        Dictionary<TKey, TValue> first,
        Dictionary<TKey, TValue> second,
        Func<TValue, TValue, bool> valueEquals,
        Func<TValue, TValue> project)
        where TKey : notnull
    {
        foreach (var pair in second)
        {
            if (first.TryGetValue(pair.Key, out var firstValue) && valueEquals(firstValue, pair.Value))
            {
                merged[pair.Key] = project(pair.Value);
            }
            else
            {
                merged.Remove(pair.Key);
            }
        }

        foreach (var key in first.Keys.Where(key => !second.ContainsKey(key)).ToList())
        {
            merged.Remove(key);
        }
    }

    private static bool ReferencesSameLifetimeObject(
        LifetimeObjectStore firstStore,
        IOperation firstOperation,
        LifetimeObjectStore secondStore,
        IOperation secondOperation)
    {
        return firstStore.TryResolveLifetimeObject(firstOperation, out var firstResource)
            && secondStore.TryResolveLifetimeObject(secondOperation, out var secondResource)
            && firstResource.Identity == secondResource.Identity;
    }

    private static ILocalSymbol? GetAsyncDisposeResultLocal(IOperation? operation)
    {
        return operation switch
        {
            ILocalReferenceOperation localReference => localReference.Local,
            IConversionOperation conversion => GetAsyncDisposeResultLocal(conversion.Operand),
            IInvocationOperation { TargetMethod.Name: "ConfigureAwait" or "AsTask" or "Preserve", Instance: { } instance, } =>
                GetAsyncDisposeResultLocal(instance),
            _ => null,
        };
    }

    /// <summary>
    /// Gets or performs IdentityProvider.
    /// </summary>
    private sealed class IdentityProvider
    {
        private readonly Dictionary<(SyntaxTree? Tree, TextSpan Span), int> _identities = [];

        /// <summary>
        /// Gets or performs GetIdentity.
        /// </summary>
        /// <param name="location">The location.</param>
        /// <returns>The result.</returns>
        internal int GetIdentity(Location location)
        {
            var key = (location.SourceTree, location.SourceSpan);
            if (_identities.TryGetValue(key, out var identity))
            {
                return identity;
            }

            identity = _identities.Count + 1;
            _identities.Add(key, identity);
            return identity;
        }
    }

    /// <summary>
    /// Tracks a pending <c>Interlocked.CompareExchange</c> transfer across its result branch check.
    /// </summary>
    internal readonly struct PendingCasTransfer : IEquatable<PendingCasTransfer>
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="PendingCasTransfer"/> struct.
        /// </summary>
        /// <param name="replacementObjectIdentity">The identity of the candidate replacement object, if any.</param>
        /// <param name="returnObjectIdentity">The identity of the returned previous object, if any.</param>
        /// <param name="comparandIsNull">Whether the comparand is <see langword="null"/> or <see langword="default"/>.</param>
        /// <param name="comparandSymbol">The symbol of the comparand when non-null, if any.</param>
        internal PendingCasTransfer(
            int? replacementObjectIdentity,
            int? returnObjectIdentity,
            bool comparandIsNull,
            ISymbol? comparandSymbol)
        {
            ReplacementObjectIdentity = replacementObjectIdentity;
            ReturnObjectIdentity = returnObjectIdentity;
            ComparandIsNull = comparandIsNull;
            ComparandSymbol = comparandSymbol;
        }

        /// <summary>
        /// Gets the identity of the candidate replacement object, if any.
        /// </summary>
        internal int? ReplacementObjectIdentity { get; }

        /// <summary>
        /// Gets the identity of the returned previous object, if any.
        /// </summary>
        internal int? ReturnObjectIdentity { get; }

        /// <summary>
        /// Gets a value indicating whether the comparand is <see langword="null"/> or <see langword="default"/>.
        /// </summary>
        internal bool ComparandIsNull { get; }

        /// <summary>
        /// Gets the comparand symbol when non-null, if any.
        /// </summary>
        internal ISymbol? ComparandSymbol { get; }

        /// <inheritdoc />
        public bool Equals(PendingCasTransfer other)
        {
            return ReplacementObjectIdentity == other.ReplacementObjectIdentity
                && ReturnObjectIdentity == other.ReturnObjectIdentity
                && ComparandIsNull == other.ComparandIsNull
                && SymbolEqualityComparer.Default.Equals(ComparandSymbol, other.ComparandSymbol);
        }

        /// <inheritdoc />
        public override bool Equals(object? obj)
        {
            return obj is PendingCasTransfer other && Equals(other);
        }

        /// <inheritdoc />
        public override int GetHashCode()
        {
            unchecked
            {
                var hash = ReplacementObjectIdentity.GetHashCode();
                hash = (hash * 397) ^ ReturnObjectIdentity.GetHashCode();
                hash = (hash * 397) ^ ComparandIsNull.GetHashCode();
                hash = (hash * 397) ^ SymbolEqualityComparer.Default.GetHashCode(ComparandSymbol);
                return hash;
            }
        }
    }
}