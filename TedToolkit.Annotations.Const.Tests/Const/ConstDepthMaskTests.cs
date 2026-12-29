// -----------------------------------------------------------------------
// <copyright file="ConstDepthMaskTests.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using TedToolkit.Annotations.Analyzer.Const;

namespace TedToolkit.Annotations.Analyzer.Tests.Const;

/// <summary>
/// Unit tests for <see cref="ConstDepthMask"/> saturating bitmask operations.
/// </summary>
internal sealed class ConstDepthMaskTests
{
    /// <summary>
    /// 验证 ClampDepth 保留负根深度并将大于 31 的深度饱和到 31。
    /// </summary>
    /// <param name="input">The input depth.</param>
    /// <param name="expected">The expected clamped depth.</param>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    [Arguments(-1, -1)]
    [Arguments(0, 0)]
    [Arguments(31, 31)]
    [Arguments(32, 31)]
    [Arguments(100, 31)]
    public async Task Should_clamp_depth_preserving_negative_root_and_saturating_at_31(int input, int expected)
    {
        await Assert.That(ConstDepthMask.ClampDepth(input)).IsEqualTo(expected);
    }

    /// <summary>
    /// 验证 ClampMutationDepth 将深度限制在 0 到 31 区间内。
    /// </summary>
    /// <param name="input">The input depth.</param>
    /// <param name="expected">The expected bit index.</param>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    [Arguments(-1, 0)]
    [Arguments(0, 0)]
    [Arguments(31, 31)]
    [Arguments(32, 31)]
    public async Task Should_clamp_mutation_depth_between_0_and_31(int input, int expected)
    {
        await Assert.That(ConstDepthMask.ClampMutationDepth(input)).IsEqualTo(expected);
    }

    /// <summary>
    /// 验证 DEPTH31_OR_GREATER 对深度 31 及所有更深层次保持保护。
    /// </summary>
    /// <param name="depth">The mutation depth.</param>
    /// <param name="expectedProtected">Whether the depth is protected.</param>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    [Arguments(30, false)]
    [Arguments(31, true)]
    [Arguments(32, true)]
    [Arguments(64, true)]
    public async Task Should_treat_bit_31_as_saturating_protection_for_31_plus(int depth, bool expectedProtected)
    {
        await Assert.That(ConstDepthMask.IsDepthProtected(ConstDepthMask.MAX_DEPTH_BIT, depth))
            .IsEqualTo(expectedProtected);
    }

    /// <summary>
    /// 验证 ShiftRightSaturating 使用算术右移保留第 31 位的无限深度保护语义。
    /// </summary>
    /// <param name="mask">The input depth mask.</param>
    /// <param name="shift">The shift count.</param>
    /// <param name="expected">The expected shifted mask.</param>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    [Arguments(0x8000_0000U, 0, 0x8000_0000U)]
    [Arguments(0x8000_0000U, 1, 0xC000_0000U)]
    [Arguments(0x8000_0000U, 31, uint.MaxValue)]
    [Arguments(0x8000_0000U, 32, uint.MaxValue)]
    [Arguments(0x8000_0000U, 100, uint.MaxValue)]
    [Arguments(0x0000_0006U, 1, 0x0000_0003U)]
    [Arguments(0x0000_0006U, 32, 0U)]
    public async Task Should_shift_right_with_31_plus_saturation(uint mask, int shift, uint expected)
    {
        await Assert.That(ConstDepthMask.ShiftRightSaturating(mask, shift)).IsEqualTo(expected);
    }

    /// <summary>
    /// 验证 ShiftLeftSaturating 将溢出第 31 位的保护深度饱和到第 31 位。
    /// </summary>
    /// <param name="mask">The input depth mask.</param>
    /// <param name="shift">The shift count.</param>
    /// <param name="expected">The expected shifted mask.</param>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    [Arguments(0x0000_0001U, 0, 0x0000_0001U)]
    [Arguments(0x0000_0001U, 1, 0x0000_0002U)]
    [Arguments(uint.MaxValue, 1, 0xFFFF_FFFEU)]
    [Arguments(uint.MaxValue, 2, 0xFFFF_FFFCU)]
    [Arguments(uint.MaxValue, 31, 0x8000_0000U)]
    [Arguments(uint.MaxValue, 32, 0x8000_0000U)]
    [Arguments(0x0000_0000U, 5, 0x0000_0000U)]
    public async Task Should_shift_left_with_31_plus_saturation(uint mask, int shift, uint expected)
    {
        await Assert.That(ConstDepthMask.ShiftLeftSaturating(mask, shift)).IsEqualTo(expected);
    }
}