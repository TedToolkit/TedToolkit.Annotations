// -----------------------------------------------------------------------
// <copyright file="LifetimeObject.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using Microsoft.CodeAnalysis;

namespace TedToolkit.Annotations.Analyzer.Lifetime.Model;

/// <summary>
/// Tracks the affine ownership or borrow state of a single logical resource.
/// </summary>
internal sealed class LifetimeObject
{
    private LifetimeObjectStateType _state;

    /// <summary>
    /// Initializes a new instance of the <see cref="LifetimeObject"/> class.
    /// </summary>
    /// <param name="symbol">The symbol.</param>
    /// <param name="creationLocation">The creationLocation.</param>
    /// <param name="isUsing">The isUsing.</param>
    /// <param name="isBorrowed">The isBorrowed.</param>
    /// <param name="isStaticBorrow">The isStaticBorrow.</param>
    /// <param name="isFromAnnotatedOrBuiltIn">Whether the resource originates from an annotated or built-in contract.</param>
    /// <param name="identity">The logical resource identity.</param>
    /// <param name="requiresRelease">Whether leaving scope without release constitutes a leak.</param>
    /// <param name="releasedByMethodName">Optional instance release method name specified by <c>ReleasedBy</c>.</param>
    internal LifetimeObject(
        ISymbol symbol,
        Location creationLocation,
        bool isUsing,
        bool isBorrowed,
        bool isStaticBorrow,
        bool isFromAnnotatedOrBuiltIn,
        int identity,
        bool requiresRelease = true,
        string? releasedByMethodName = null)
    {
        Symbol = symbol;
        CreationLocation = creationLocation;
        IsUsing = isUsing;
        IsBorrowed = isBorrowed;
        IsStaticBorrow = isStaticBorrow;
        IsFromAnnotatedOrBuiltIn = isFromAnnotatedOrBuiltIn;
        Identity = identity;
        RequiresRelease = requiresRelease && !isBorrowed && !isStaticBorrow;
        ReleasedByMethodName = releasedByMethodName;
        _state = isBorrowed || isStaticBorrow ? LifetimeObjectStateType.BORROWED : LifetimeObjectStateType.OWNED;
    }

    private LifetimeObject(LifetimeObject source)
    {
        Symbol = source.Symbol;
        CreationLocation = source.CreationLocation;
        IsUsing = source.IsUsing;
        IsBorrowed = source.IsBorrowed;
        IsStaticBorrow = source.IsStaticBorrow;
        IsFromAnnotatedOrBuiltIn = source.IsFromAnnotatedOrBuiltIn;
        Identity = source.Identity;
        RequiresRelease = source.RequiresRelease;
        ReleasedByMethodName = source.ReleasedByMethodName;
        _state = source._state;
        PendingAsyncDisposeLocation = source.PendingAsyncDisposeLocation;
        BorrowHosts.AddRange(source.BorrowHosts);
    }

    /// <summary>
    /// Gets or performs Symbol.
    /// </summary>
    internal ISymbol Symbol { get; }

    /// <summary>
    /// Gets or performs CreationLocation.
    /// </summary>
    internal Location CreationLocation { get; }

    /// <summary>
    /// Gets or performs IsUsing.
    /// </summary>
    internal bool IsUsing { get; private set; }

    /// <summary>
    /// Gets or performs IsBorrowed.
    /// </summary>
    internal bool IsBorrowed { get; }

    /// <summary>
    /// Gets or performs IsStaticBorrow.
    /// </summary>
    internal bool IsStaticBorrow { get; }

    /// <summary>
    /// Gets or performs IsFromAnnotatedOrBuiltIn.
    /// </summary>
    internal bool IsFromAnnotatedOrBuiltIn { get; }

    /// <summary>
    /// Gets or performs Identity.
    /// </summary>
    internal int Identity { get; }

    /// <summary>
    /// Gets a value indicating whether leaving scope without release constitutes a leak.
    /// </summary>
    internal bool RequiresRelease { get; }

    /// <summary>
    /// Gets the optional release method name specified via <c>ReleasedBy</c>.
    /// </summary>
    internal string? ReleasedByMethodName { get; }

    /// <summary>
    /// Gets the location of an unobserved <c>DisposeAsync()</c> call, if any.
    /// </summary>
    internal Location? PendingAsyncDisposeLocation { get; private set; }

    /// <summary>
    /// Gets the host identities that this borrow depends on (empty for owned or static borrows).
    /// </summary>
    internal List<(int HostIdentity, ISymbol HostSymbol, bool HostIsLocal, Location BorrowLocation)> BorrowHosts { get; } = [];

    /// <summary>
    /// Gets a value indicating whether the resource is currently in the owned state.
    /// </summary>
    internal bool HasOwnedState
    {
        get
        {
            return (_state & LifetimeObjectStateType.OWNED) != 0;
        }
    }

    /// <summary>
    /// Gets or performs HasReleasedState.
    /// </summary>
    internal bool HasReleasedState
    {
        get
        {
            return (_state & LifetimeObjectStateType.RELEASED) != 0;
        }
    }

    /// <summary>
    /// Gets or performs HasMovedState.
    /// </summary>
    internal bool HasMovedState
    {
        get
        {
            return (_state & LifetimeObjectStateType.MOVED) != 0;
        }
    }

    /// <summary>
    /// Marks the resource as managed by a <c>using</c> scope.
    /// </summary>
    internal void MarkUsing()
    {
        IsUsing = true;
    }

    /// <summary>
    /// Gets or performs RegisterPendingAsyncDispose.
    /// </summary>
    /// <param name="location">The location.</param>
    internal void RegisterPendingAsyncDispose(Location location)
    {
        PendingAsyncDisposeLocation = location;
    }

    /// <summary>
    /// Observes the pending asynchronous disposal.
    /// </summary>
    internal void ObserveAsyncDispose()
    {
        PendingAsyncDisposeLocation = null;
    }

    /// <summary>
    /// Gets or performs AddBorrowHost.
    /// </summary>
    /// <param name="hostIdentity">The hostIdentity.</param>
    /// <param name="hostSymbol">The hostSymbol.</param>
    /// <param name="hostIsLocal">The hostIsLocal.</param>
    /// <param name="borrowLocation">The borrowLocation.</param>
    internal void AddBorrowHost(int hostIdentity, ISymbol hostSymbol, bool hostIsLocal, Location borrowLocation)
    {
        if (BorrowHosts.Any(h => h.HostIdentity == hostIdentity))
        {
            return;
        }

        BorrowHosts.Add((hostIdentity, hostSymbol, hostIsLocal, borrowLocation));
    }

    /// <summary>
    /// Gets or performs Release.
    /// </summary>
    /// <param name="allowUsingScopeExit">The allowUsingScopeExit.</param>
    /// <returns>The result.</returns>
    internal LifetimeTransitionResultType Release(bool allowUsingScopeExit = false)
    {
        if (IsBorrowed || IsStaticBorrow)
        {
            return LifetimeTransitionResultType.BORROWED;
        }

        if (!allowUsingScopeExit && IsUsing)
        {
            return LifetimeTransitionResultType.ALREADY_RELEASED;
        }

        if (_state == LifetimeObjectStateType.RELEASED)
        {
            return LifetimeTransitionResultType.ALREADY_RELEASED;
        }

        if (_state == LifetimeObjectStateType.MOVED)
        {
            return LifetimeTransitionResultType.ALREADY_MOVED;
        }

        _state = LifetimeObjectStateType.RELEASED;
        return LifetimeTransitionResultType.SUCCEEDED;
    }

    /// <summary>
    /// Validates whether this resource can be moved without mutating its state.
    /// </summary>
    /// <returns>The validation result.</returns>
    internal LifetimeTransitionResultType ValidateMove()
    {
        if (IsBorrowed || IsStaticBorrow)
        {
            return LifetimeTransitionResultType.BORROWED;
        }

        if (IsUsing)
        {
            return LifetimeTransitionResultType.USING_MANAGED;
        }

        if (_state == LifetimeObjectStateType.MOVED)
        {
            return LifetimeTransitionResultType.ALREADY_MOVED;
        }

        if (_state == LifetimeObjectStateType.RELEASED)
        {
            return LifetimeTransitionResultType.RELEASED;
        }

        return LifetimeTransitionResultType.SUCCEEDED;
    }

    /// <summary>
    /// Gets or performs Move.
    /// </summary>
    /// <returns>The result.</returns>
    internal LifetimeTransitionResultType Move()
    {
        var validation = ValidateMove();
        if (validation != LifetimeTransitionResultType.SUCCEEDED)
        {
            return validation;
        }

        _state = (_state & ~LifetimeObjectStateType.OWNED) | LifetimeObjectStateType.MOVED;
        return LifetimeTransitionResultType.SUCCEEDED;
    }

    /// <summary>
    /// Gets or performs Use.
    /// </summary>
    /// <returns>The result.</returns>
    internal LifetimeTransitionResultType Use()
    {
        if (IsBorrowed || IsStaticBorrow || (_state & LifetimeObjectStateType.OWNED) != 0)
        {
            return LifetimeTransitionResultType.SUCCEEDED;
        }

        return (_state & LifetimeObjectStateType.RELEASED) != 0
            ? LifetimeTransitionResultType.RELEASED
            : LifetimeTransitionResultType.ALREADY_MOVED;
    }

    /// <summary>
    /// Gets or performs CompleteScope.
    /// </summary>
    /// <returns>The result.</returns>
    internal LifetimeTransitionResultType CompleteScope()
    {
        if (!RequiresRelease
            || IsBorrowed
            || IsStaticBorrow
            || IsUsing
            || (_state & LifetimeObjectStateType.OWNED) == 0)
        {
            return LifetimeTransitionResultType.SUCCEEDED;
        }

        _state = (_state & ~LifetimeObjectStateType.OWNED) | LifetimeObjectStateType.MOVED;
        return LifetimeTransitionResultType.OWNERSHIP_LOSS;
    }

    /// <summary>
    /// Gets or performs Overwrite.
    /// </summary>
    /// <returns>The result.</returns>
    internal LifetimeTransitionResultType Overwrite()
    {
        return CompleteScope();
    }

    /// <summary>
    /// Gets or performs Clone.
    /// </summary>
    /// <returns>The result.</returns>
    internal LifetimeObject Clone()
    {
        return new(this);
    }

    /// <summary>
    /// Gets or performs MergeFrom.
    /// </summary>
    /// <param name="other">The other.</param>
    /// <exception cref="ArgumentException">Only states for the same resource can be merged.</exception>
    internal void MergeFrom(LifetimeObject other)
    {
        if (Identity != other.Identity)
        {
            throw new ArgumentException("Only states for the same resource can be merged.", nameof(other));
        }

        _state |= other._state;
        IsUsing &= other.IsUsing;
        PendingAsyncDisposeLocation ??= other.PendingAsyncDisposeLocation;
        foreach (var host in other.BorrowHosts)
        {
            AddBorrowHost(host.HostIdentity, host.HostSymbol, host.HostIsLocal, host.BorrowLocation);
        }
    }

    /// <summary>
    /// Compares abstract state for CFG fixed-point convergence.
    /// </summary>
    /// <param name="other">The other.</param>
    /// <returns>The result.</returns>
    internal bool HasSameState(LifetimeObject other)
    {
        return Identity == other.Identity
            && _state == other._state
            && IsUsing == other.IsUsing
            && IsBorrowed == other.IsBorrowed
            && IsStaticBorrow == other.IsStaticBorrow
            && RequiresRelease == other.RequiresRelease
            && string.Equals(ReleasedByMethodName, other.ReleasedByMethodName, StringComparison.Ordinal)
            && Equals(PendingAsyncDisposeLocation, other.PendingAsyncDisposeLocation)
            && BorrowHosts.Count == other.BorrowHosts.Count;
    }

    /// <summary>
    /// Gets or performs LifetimeObjectStateType.
    /// </summary>
    [Flags]
    private enum LifetimeObjectStateType
    {
        /// <summary>
        /// Gets or performs NONE.
        /// </summary>
        NONE = 0,

        /// <summary>
        /// Gets or performs OWNED.
        /// </summary>
        OWNED = 1,

        /// <summary>
        /// Gets or performs RELEASED.
        /// </summary>
        RELEASED = 1 << 1,

        /// <summary>
        /// Gets or performs MOVED.
        /// </summary>
        MOVED = 1 << 2,

        /// <summary>
        /// Gets or performs BORROWED.
        /// </summary>
        BORROWED = 1 << 3,
    }
}