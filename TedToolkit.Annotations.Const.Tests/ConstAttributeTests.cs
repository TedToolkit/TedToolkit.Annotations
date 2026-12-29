// -----------------------------------------------------------------------
// <copyright file="ConstAttributeTests.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using TedToolkit.Annotations.Const;

namespace TedToolkit.Annotations.Analyzer.Tests;

/// <summary>
/// Contains tests for const attribute.
/// </summary>
internal sealed class ConstAttributeTests
{
    /// <summary>
    /// 验证默认构造的 Const 特性保护全部三十二个深度。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_protect_all_32_depths_when_depths_are_omitted()
    {
        var attribute = new ConstAttribute();

        await Assert.That(attribute.Depths).IsEqualTo(ConstDepth.ALL);
        await Assert.That((uint)attribute.Depths).IsEqualTo(uint.MaxValue);
    }

    /// <summary>
    /// 验证深度枚举的每个成员都映射到唯一的三十二位掩码位。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_map_each_depth_to_its_corresponding_bit()
    {
        for (var depth = 0; depth < 32; depth++)
        {
            var value = Enum.Parse<ConstDepth>($"DEPTH{depth}");

            await Assert.That((uint)value).IsEqualTo(1U << depth);
        }
    }

    /// <summary>
    /// 验证 Const 特性可显式限制受保护的对象图深度。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_preserve_explicit_depth_mask_when_constructed()
    {
        const ConstDepth expected = ConstDepth.DEPTH0 | ConstDepth.DEPTH2 | ConstDepth.DEPTH31;
        var attribute = new ConstAttribute(expected);

        await Assert.That(attribute.Depths).IsEqualTo(expected);
    }

    /// <summary>
    /// 验证大于等于深度掩码会保护其起始深度及全部更深层级。
    /// </summary>
    /// <param name="depths">The <paramref name="depths"/> value for the test case.</param>
    /// <param name="expectedMask">The <paramref name="expectedMask"/> value for the test case.</param>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    [Arguments(ConstDepth.DEPTH0_OR_GREATER, uint.MaxValue)]
    [Arguments(ConstDepth.DEPTH1_OR_GREATER, 0xFFFFFFFEU)]
    [Arguments(ConstDepth.DEPTH16_OR_GREATER, 0xFFFF0000U)]
    [Arguments(ConstDepth.DEPTH31_OR_GREATER, 0x80000000U)]
    public async Task Should_protect_starting_depth_and_all_greater_depths(
        ConstDepth depths,
        uint expectedMask)
    {
        await Assert.That((uint)depths).IsEqualTo(expectedMask);
    }

    /// <summary>
    /// 验证每个大于等于和小于等于深度掩码均覆盖正确的连续位范围，且已移除 DEPTH31_OR_LOWER。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_map_all_contiguous_depth_masks_to_expected_bits()
    {
        for (var depth = 0; depth < 32; depth++)
        {
            var greater = Enum.Parse<ConstDepth>($"DEPTH{depth}_OR_GREATER");
            await Assert.That((uint)greater).IsEqualTo(uint.MaxValue << depth);

            if (depth < 31)
            {
                var lower = Enum.Parse<ConstDepth>($"DEPTH{depth}_OR_LOWER");
                await Assert.That((uint)lower).IsEqualTo((1U << (depth + 1)) - 1U);
            }
        }

        await Assert.That(Enum.TryParse<ConstDepth>("DEPTH31_OR_LOWER", out _)).IsFalse();
    }

    /// <summary>
    /// 验证 ConstAttribute 与 MutableAttribute 支持预期的 AttributeTargets。
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    public async Task Should_have_expected_attribute_usage_targets()
    {
        var constUsage = (AttributeUsageAttribute)Attribute.GetCustomAttribute(
            typeof(ConstAttribute),
            typeof(AttributeUsageAttribute))!;
        var mutableUsage = (AttributeUsageAttribute)Attribute.GetCustomAttribute(
            typeof(MutableAttribute),
            typeof(AttributeUsageAttribute))!;

        await Assert.That(constUsage.ValidOn).IsEqualTo(
            AttributeTargets.Class
            | AttributeTargets.Struct
            | AttributeTargets.Interface
            | AttributeTargets.Method
            | AttributeTargets.Property
            | AttributeTargets.Parameter
            | AttributeTargets.Field
            | AttributeTargets.ReturnValue);
        await Assert.That(mutableUsage.ValidOn).IsEqualTo(
            AttributeTargets.Method
            | AttributeTargets.Property
            | AttributeTargets.Parameter
            | AttributeTargets.Field
            | AttributeTargets.ReturnValue);
    }
}