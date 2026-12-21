// -----------------------------------------------------------------------
// <copyright file="DiagnosticLocalizationTests.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using System.Globalization;

using TedToolkit.Annotations.Analyzer;

namespace TedToolkit.Annotations.Lifetime.Tests;

/// <summary>
/// Gets or performs DiagnosticLocalizationTests.
/// </summary>
internal sealed class DiagnosticLocalizationTests
{
    /// <summary>
    /// Gets or performs Should_localize_diagnostic_titles.
    /// </summary>
    /// <param name="id">The id.</param>
    /// <param name="expectedChinese">The expectedChinese.</param>
    /// <returns>The result.</returns>
    [Test]
    [Arguments("TAL001", "资源被重复释放")]
    [Arguments("TAL002", "使用了已释放的资源")]
    [Arguments("TAL003", "资源在所有权转移后仍被使用")]
    [Arguments("TAL004", "本地拥有的资源未被释放")]
    [Arguments("TAL005", "返回了已释放或由 using 管理的资源")]
    [Arguments("TAL006", "拥有的资源在释放前被覆盖")]
    [Arguments("TAL007", "异步释放结果未被观察")]
    [Arguments("TAL008", "借用的资源不得释放或转移")]
    [Arguments("TAL009", "借用生命周期违约")]
    [Arguments("TAL010", "逃逸回调捕获了短生命周期资源")]
    [Arguments("TAL011", "不能转移由 using 管理的资源所有权")]
    [Arguments("TAL012", "拥有成员的类型缺少兼容的释放契约")]
    [Arguments("TAL013", "拥有的成员未被释放")]
    [Arguments("TAL014", "生命周期契约无效")]
    [Arguments("TAL015", "生命周期契约与基类或接口成员冲突")]
    public async Task Should_localize_diagnostic_titles(string id, string expectedChinese)
    {
        var diagnostic = new LifetimeAnalyzer().SupportedDiagnostics.Single(d => d.Id == id);
        await Assert.That(diagnostic.Title.ToString(CultureInfo.GetCultureInfo("zh-CN"))).IsEqualTo(expectedChinese);
        await Assert.That(diagnostic.Title.ToString(CultureInfo.InvariantCulture)).IsNotEmpty();
    }
}