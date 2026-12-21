// -----------------------------------------------------------------------
// <copyright file="LifetimeTransitionResultType.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

namespace TedToolkit.Annotations.Analyzer.Lifetime.Model;

/// <summary>
/// Represents the outcome of an ownership or borrow lifetime transition.
/// </summary>
internal enum LifetimeTransitionResultType
{
    /// <summary>
    /// Gets or performs SUCCEEDED.
    /// </summary>
    SUCCEEDED = 0,

    /// <summary>
    /// Gets or performs ALREADY_RELEASED.
    /// </summary>
    ALREADY_RELEASED = 1,

    /// <summary>
    /// Gets or performs ALREADY_MOVED.
    /// </summary>
    ALREADY_MOVED = 2,

    /// <summary>
    /// Gets or performs BORROWED.
    /// </summary>
    BORROWED = 3,

    /// <summary>
    /// Gets or performs USING_MANAGED.
    /// </summary>
    USING_MANAGED = 4,

    /// <summary>
    /// Gets or performs OWNERSHIP_LOSS.
    /// </summary>
    OWNERSHIP_LOSS = 5,

    /// <summary>
    /// Gets or performs RELEASED.
    /// </summary>
    RELEASED = 6,
}