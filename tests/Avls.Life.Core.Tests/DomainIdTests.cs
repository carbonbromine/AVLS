// ============================================================================
// 模块分层：A0 领域契约测试层 - 强类型标识边界 (Avls.Life.Core.Tests)
// 文件职责：验证五类稳定标识的合法性校验、默认值保护、类型隔离与确定性排序，
//           确保 Context/Activity/Stimulus/Intention/Motivation 身份不可混用。
// ============================================================================

using System.Reflection;
using Avls.Life.Core.Common;

namespace Avls.Life.Core.Tests;

/// <summary>
/// 针对 <see cref="ContextId"/>、<see cref="ActivityId"/>、<see cref="StimulusId"/>、
/// <see cref="IntentionId"/> 与 <see cref="MotivationId"/> 的确定性边界测试。
/// </summary>
public sealed class DomainIdTests
{
    /// <summary>
    /// 验证所有标识保留原始稳定文本、拒绝空白/首尾空白/控制字符，并保护默认未初始化值。
    /// </summary>
    [Fact]
    public void DomainIds_ShouldExposeStableValueAndRejectIllegalText()
    {
        Assert.Equal("context:work_shift", new ContextId("context:work_shift").Value);
        Assert.Equal("activity:coding:42", new ActivityId("activity:coding:42").Value);
        Assert.Equal("stimulus:pain:head", new StimulusId("stimulus:pain:head").Value);
        Assert.Equal("intention:reply:7", new IntentionId("intention:reply:7").Value);
        Assert.Equal("motivation:boredom:3", new MotivationId("motivation:boredom:3").Value);

        Assert.True(new ContextId("context:x").IsValid);
        Assert.Equal("context:x", new ContextId("context:x").ToString());

        Assert.Throws<ArgumentException>(() => new ContextId(null!));
        Assert.Throws<ArgumentException>(() => new ContextId(""));
        Assert.Throws<ArgumentException>(() => new ContextId("   "));
        Assert.Throws<ArgumentException>(() => new ContextId(" context:x"));
        Assert.Throws<ArgumentException>(() => new ContextId("context:x "));
        Assert.Throws<ArgumentException>(() => new ContextId("context\tx"));
        Assert.Throws<ArgumentException>(() => new ActivityId("activity\nx"));
        Assert.Throws<ArgumentException>(() => new StimulusId(" "));
        Assert.Throws<ArgumentException>(() => new IntentionId(""));
        Assert.Throws<ArgumentException>(() => new MotivationId("motivation:boredom:3 "));

        Assert.False(default(ContextId).IsValid);
        Assert.Equal("<uninitialized>", default(ContextId).ToString());
        Assert.Equal("<uninitialized>", default(MotivationId).ToString());
    }

    /// <summary>
    /// 验证五类标识是互不相同的 CLR 类型，且不存在公开的隐式/显式转换运算符。
    /// </summary>
    [Fact]
    public void DomainIds_ShouldBeDistinctTypesWithoutConversions()
    {
        var idTypes = new[]
        {
            typeof(ContextId),
            typeof(ActivityId),
            typeof(StimulusId),
            typeof(IntentionId),
            typeof(MotivationId)
        };

        Assert.Equal(idTypes.Length, idTypes.Distinct().Count());

        foreach (var idType in idTypes)
        {
            var conversions = idType
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(method => method.Name is "op_Implicit" or "op_Explicit")
                .ToArray();

            Assert.Empty(conversions);
        }
    }

    /// <summary>
    /// 验证标识按序数稳定排序，且相同文本在不同实例之间具有值相等性。
    /// </summary>
    [Fact]
    public void DomainIds_ShouldSortOrdinalAndCompareByValue()
    {
        var first = new ActivityId("activity:a");
        var second = new ActivityId("activity:b");

        Assert.True(first.CompareTo(second) < 0);
        Assert.True(second.CompareTo(first) > 0);
        Assert.Equal(0, first.CompareTo(new ActivityId("activity:a")));
        Assert.Equal(first, new ActivityId("activity:a"));
        Assert.NotEqual(first, second);

        Assert.Equal(0, default(StimulusId).CompareTo(default(StimulusId)));
    }
}
