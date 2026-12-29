// -----------------------------------------------------------------------
// <copyright file="ConstDepthMask.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

namespace TedToolkit.Annotations.Analyzer.Const;

/// <summary>
/// Provides saturating bitmask operations for 32-bit const depth contracts where bit 31 represents depth 31 and greater.
/// </summary>
internal static class ConstDepthMask
{
    /// <summary>
    /// The maximum discrete depth bit index; bit 31 represents depth 31 and all deeper levels.
    /// </summary>
    internal const int MAX_DEPTH = 31;

    /// <summary>
    /// The bit mask for depth 31 and greater.
    /// </summary>
    internal const uint MAX_DEPTH_BIT = 1U << MAX_DEPTH;

    /// <summary>
    /// Clamps a target depth to at most <see cref="MAX_DEPTH"/> while preserving negative owning-instance roots.
    /// </summary>
    /// <param name="depth">The depth to clamp.</param>
    /// <returns>The clamped depth.</returns>
    internal static int ClampDepth(int depth)
    {
        return depth > MAX_DEPTH ? MAX_DEPTH : depth;
    }

    /// <summary>
    /// Clamps a mutation depth into the valid bit range <c>[0, 31]</c>.
    /// </summary>
    /// <param name="depth">The mutation depth.</param>
    /// <returns>The clamped bit index.</returns>
    internal static int ClampMutationDepth(int depth)
    {
        if (depth <= 0)
        {
            return 0;
        }

        return depth > MAX_DEPTH ? MAX_DEPTH : depth;
    }

    /// <summary>
    /// Determines whether <paramref name="depth"/> is protected by <paramref name="protectedDepths"/>.
    /// </summary>
    /// <param name="protectedDepths">The protected depth mask.</param>
    /// <param name="depth">The mutation depth.</param>
    /// <returns><see langword="true"/> when the depth is protected; otherwise, <see langword="false"/>.</returns>
    internal static bool IsDepthProtected(uint protectedDepths, int depth)
    {
        var effective = ClampMutationDepth(depth);
        return (protectedDepths & (1U << effective)) != 0;
    }

    /// <summary>
    /// Shifts a protected depth mask right while preserving bit 31 (<c>31+</c> saturation).
    /// </summary>
    /// <param name="protectedDepths">The protected depth mask.</param>
    /// <param name="shift">The number of member hops to shift.</param>
    /// <returns>The shifted depth mask.</returns>
    internal static uint ShiftRightSaturating(uint protectedDepths, int shift)
    {
        if (shift <= 0)
        {
            return protectedDepths;
        }

        if (shift >= 32)
        {
            return (protectedDepths & MAX_DEPTH_BIT) != 0 ? uint.MaxValue : 0U;
        }

        return (uint)((int)protectedDepths >> shift);
    }

    /// <summary>
    /// Shifts a depth mask left while saturating any depth reaching or exceeding 31 into bit 31 (<c>31+</c>).
    /// </summary>
    /// <param name="depths">The depth mask to shift.</param>
    /// <param name="shift">The number of member hops to shift.</param>
    /// <returns>The shifted depth mask.</returns>
    internal static uint ShiftLeftSaturating(uint depths, int shift)
    {
        if (shift <= 0 || depths == 0)
        {
            return depths;
        }

        if (shift >= 32)
        {
            return MAX_DEPTH_BIT;
        }

        var overflow = (depths >> (32 - shift)) != 0;
        return (depths << shift) | (overflow ? MAX_DEPTH_BIT : 0U);
    }
}