// ============================================================================
// 模块分层：A0 领域契约测试层 - 情境与活动边界 (Avls.Life.Core.Tests)
// 文件职责：验证 Context 的客观时间语义、Activity 的生命周期与执行模式正交性，
//           以及二者不携带内核任务、资源分配或状态机行为。
// ============================================================================

using Avls.Life.Core.Activities;
using Avls.Life.Core.Common;

namespace Avls.Life.Core.Tests;

/// <summary>
/// 针对 <see cref="ContextState"/> 与 <see cref="ActivityState"/> 的确定性边界与正交性测试。
/// </summary>
public sealed class ContextAndActivityTests
{
    private static readonly DateTimeOffset Start =
        new(2026, 12, 4, 9, 0, 0, TimeSpan.FromHours(8));

    /// <summary>
    /// 验证 Context 将时间规范化为 UTC，并拒绝零长度或倒退的结束时间。
    /// </summary>
    [Fact]
    public void Context_ShouldNormalizeUtcAndValidateTimeBounds()
    {
        var context = new ContextState(
            new ContextId("context:work_shift:2026_12_04"),
            "  work_shift  ",
            Start,
            expectedEndAt: Start.AddHours(8),
            endedAt: Start.AddHours(8).AddMinutes(5),
            placeReference: "  office_a  ");

        Assert.Equal(TimeSpan.Zero, context.StartedAt.Offset);
        Assert.Equal(Start.ToUniversalTime(), context.StartedAt);
        Assert.Equal(TimeSpan.Zero, context.ExpectedEndAt!.Value.Offset);
        Assert.Equal(TimeSpan.Zero, context.EndedAt!.Value.Offset);
        Assert.Equal("work_shift", context.Kind);
        Assert.Equal("office_a", context.PlaceReference);

        Assert.Throws<ArgumentOutOfRangeException>(() => new ContextState(
            new ContextId("context:x"),
            "work_shift",
            Start,
            expectedEndAt: Start));

        Assert.Throws<ArgumentOutOfRangeException>(() => new ContextState(
            new ContextId("context:x"),
            "work_shift",
            Start,
            endedAt: Start.AddTicks(-1)));

        Assert.Throws<ArgumentException>(() => new ContextState(
            default,
            "work_shift",
            Start));

        Assert.Throws<ArgumentException>(() => new ContextState(
            new ContextId("context:x"),
            "   ",
            Start));
    }

    /// <summary>
    /// 验证 Context 只承载客观情境字段，不混入活动生命周期、资源分配或内核任务标识。
    /// </summary>
    [Fact]
    public void Context_ShouldNotCarryTaskOrAllocationFields()
    {
        var propertyNames = typeof(ContextState)
            .GetProperties()
            .Select(property => property.Name)
            .ToArray();

        Assert.DoesNotContain("Lifecycle", propertyNames);
        Assert.DoesNotContain("Mode", propertyNames);
        Assert.DoesNotContain(propertyNames, name => name.Contains("Operation", StringComparison.Ordinal));
        Assert.DoesNotContain(propertyNames, name => name.Contains("Resource", StringComparison.Ordinal));
    }

    /// <summary>
    /// 同一个 Ongoing 阶段可承载四种模式，暂停不结束活动或丢失进度引用。
    /// </summary>
    [Fact]
    public void Activity_ShouldKeepLifecycleAndModeOrthogonal()
    {
        foreach (var mode in Enum.GetValues<ExecutionMode>())
        {
            var activity = new ActivityState(
                new ActivityId("activity:coding:1"),
                "coding",
                ActivityLifecycle.Ongoing,
                mode,
                context: new ContextId("context:work_shift:2026_12_04"),
                startedAt: Start,
                progressReference: "progress:coding:1");

            Assert.Equal(ActivityLifecycle.Ongoing, activity.Lifecycle);
            Assert.Equal((ExecutionMode?)mode, activity.Mode);
            Assert.Equal(TimeSpan.Zero, activity.StartedAt!.Value.Offset);
            Assert.Equal("progress:coding:1", activity.ProgressReference);
        }
    }

    /// <summary>
    /// 创建或终态不能宣称活动正在前景执行，进行中则必须明确模式（可暂停）。
    /// </summary>
    [Fact]
    public void Activity_ShouldOnlyCarryCurrentModeWhenOngoing()
    {
        var id = new ActivityId("activity:x");
        foreach (var lifecycle in Enum.GetValues<ActivityLifecycle>().Where(value => value != ActivityLifecycle.Ongoing))
        {
            Assert.Null(new ActivityState(id, "coding", lifecycle, null).Mode);
            Assert.Throws<ArgumentException>(() => new ActivityState(id, "coding", lifecycle, ExecutionMode.Foreground));
        }

        Assert.Throws<ArgumentException>(() => new ActivityState(id, "coding", ActivityLifecycle.Ongoing, null));
    }

    /// <summary>
    /// 验证 Activity 拒绝未初始化标识、空白类型、未定义枚举与非法关联标识。
    /// </summary>
    [Fact]
    public void Activity_ShouldValidateIdentifiersEnumsAndOptionalReferences()
    {
        Assert.Throws<ArgumentException>(() => new ActivityState(
            default,
            "coding",
            ActivityLifecycle.Created,
            null));

        Assert.Throws<ArgumentException>(() => new ActivityState(
            new ActivityId("activity:x"),
            "   ",
            ActivityLifecycle.Created,
            null));

        Assert.Throws<ArgumentOutOfRangeException>(() => new ActivityState(
            new ActivityId("activity:x"),
            "coding",
            (ActivityLifecycle)99,
            null));

        Assert.Throws<ArgumentOutOfRangeException>(() => new ActivityState(
            new ActivityId("activity:x"),
            "coding",
            ActivityLifecycle.Created,
            (ExecutionMode)99));

        Assert.Throws<ArgumentException>(() => new ActivityState(
            new ActivityId("activity:x"),
            "coding",
            ActivityLifecycle.Created,
            null,
            context: (ContextId?)default(ContextId)));

        var minimal = new ActivityState(
            new ActivityId("activity:x"),
            "coding",
            ActivityLifecycle.Created,
            null);

        Assert.Null(minimal.Context);
        Assert.Null(minimal.StartedAt);
        Assert.Null(minimal.ProgressReference);
    }

    /// <summary>
    /// 验证 Activity 只保存活动身份与引用，不暴露内核 Operation 或资源分配属性。
    /// </summary>
    [Fact]
    public void Activity_ShouldNotExposeOperationOrAllocationState()
    {
        var propertyNames = typeof(ActivityState)
            .GetProperties()
            .Select(property => property.Name)
            .ToArray();

        Assert.Contains("Lifecycle", propertyNames);
        Assert.Contains("Mode", propertyNames);
        Assert.DoesNotContain(propertyNames, name => name.Contains("Operation", StringComparison.Ordinal));
        Assert.DoesNotContain(propertyNames, name => name.Contains("Allocation", StringComparison.Ordinal));
        Assert.DoesNotContain(propertyNames, name => name.Contains("Resource", StringComparison.Ordinal));
    }
}
