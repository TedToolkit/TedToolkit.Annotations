// -----------------------------------------------------------------------
// <copyright file="DiagnosticLocalizationTests.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using System.Globalization;

using TedToolkit.Annotations.Analyzer;

namespace TedToolkit.Annotations.Const.Tests;

/// <summary>
/// Contains tests for diagnostic localization.
/// </summary>
internal sealed class DiagnosticLocalizationTests
{
    /// <summary>
    /// Verifies that should localize titles.
    /// </summary>
    /// <param name="id">The diagnostic identifier.</param>
    /// <param name="expected">The expected localized title.</param>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Test]
    [Arguments("TAC300", "违反了 Const 契约")]
    [Arguments("TAC301", "Const 不能标注 out 参数")]
    [Arguments("TAC302", "AsConst.Local 用法无效")]
    [Arguments("TAC303", "生成 Const 契约")]
    [Arguments("TAC304", "源码方法需要兼容的 Const 契约")]
    [Arguments("TAC305", "外部方法没有兼容的 Const 契约")]
    [Arguments("TAC306", "不能丢弃 Const 契约")]
    [Arguments("TAC307", "Const 契约与继承或同级契约冲突")]
    [Arguments("TAC308", "按值参数上的 ConstDepth.DEPTH0 仅禁止方法内重赋值")]
    public async Task Should_localize_titles(string id, string expected)
    {
        var diagnostic = new ConstMutationAnalyzer().SupportedDiagnostics
            .Concat(new ConstContractInferenceAnalyzer().SupportedDiagnostics)
            .Single(d => d.Id == id);
        await Assert.That(diagnostic.Title.ToString(CultureInfo.GetCultureInfo("zh-CN"))).IsEqualTo(expected);
    }
}