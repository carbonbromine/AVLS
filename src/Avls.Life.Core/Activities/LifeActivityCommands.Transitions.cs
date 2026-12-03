// ============================================================================
// 模块分层：A1 - 活动切换与恢复命令 (Avls.Life.Core.Activities)
// 文件职责：将已批准的切换、环境变更和恢复输入送入同一个领域协调者。
// ============================================================================

using Avls.Kernel.Hosting;
using Avls.Life.Core.Common;
using Avls.Life.Core.Intentions;

namespace Avls.Life.Core.Activities;

/// <summary>已批准切换对指定现有前景活动的处理方式。</summary>
public enum ActivityDisplacement
{
    /// <summary>不授权改变现有前景；只能共存或按定义尝试次选模式。</summary>
    Coexist,
    /// <summary>暂停指定活动并记录独立恢复意图。</summary>
    Suspend,
    /// <summary>指定活动必须仍能用其注册的低需求非前景模式继续。</summary>
    Degrade,
    /// <summary>明确放弃指定活动，释放其资源；不新建恢复意图。</summary>
    Replace
}

/// <summary>Life Core 的五类容量资源；不进入内核默认注册。</summary>
public enum LifeAttentionDimension
{
    /// <summary>执行控制。</summary>
    Executive,
    /// <summary>视觉处理。</summary>
    Visual,
    /// <summary>听觉处理。</summary>
    Auditory,
    /// <summary>语言加工。</summary>
    Verbal,
    /// <summary>动作控制。</summary>
    Motor
}

public static partial class LifeActivityCommands
{
    internal const string SwitchName = "a1.switch";
    internal const string ResumeName = "a1.resume";
    internal const string MoveName = "a1.move";
    internal const string InvalidateName = "a1.invalidate";
    internal const string WithdrawResumeName = "a1.withdraw-resume";
    internal const string ExpireResumeName = "a1.expire-resume";

    /// <summary>按注册模式和真实余量计划一个已批准的切换；仅可取代指定的当前前景。</summary>
    /// <param name="id">稳定命令标识。</param>
    /// <param name="activity">新活动 ID。</param>
    /// <param name="definition">活动定义键。</param>
    /// <param name="preferred">首选运行模式。</param>
    /// <param name="context">可选关联情境。</param>
    /// <param name="previous">仅当明确授权变更时指定旧前景活动。</param>
    /// <param name="displacement">显式旧前景处理方式。</param>
    /// <param name="trigger">若允许自动恢复，须提供已批准切换的关联 ID。</param>
    /// <param name="recovery">回归策略，只用于 Suspend。</param>
    /// <param name="validUntil">恢复意图的逻辑期限；AutoResume 必填。</param>
    /// <param name="revision">可选的已批准快照版本，失败时重规划。</param>
    /// <returns>可由可信宿主提交的领域命令。</returns>
    public static RuntimeCommand Switch(Guid id, ActivityId activity, string definition, ExecutionMode preferred,
        ContextId? context = null, ActivityId? previous = null, ActivityDisplacement displacement = ActivityDisplacement.Coexist,
        IntentionId? trigger = null, ResumePolicy recovery = ResumePolicy.PreferResume, DateTimeOffset? validUntil = null,
        long? revision = null) => Make(id, SwitchName,
            new SwitchInput(new StartInput(Key(activity), ActivityDefinition.RequireLocalKey(definition, nameof(definition)),
                preferred, context is { } c ? Key(c) : null), previous is { } p ? Key(p) : null, displacement,
                trigger is { } t ? Key(t) : null, recovery, validUntil), revision);

    /// <summary>在最新地点、情境、期限及资源条件下恢复原活动；自动恢复需要绑定切换意图和版本。</summary>
    /// <param name="id">稳定命令标识。</param>
    /// <param name="activity">原活动 ID。</param>
    /// <param name="mode">需要重新获得的注册模式。</param>
    /// <param name="automatic">是否要求自动恢复许可；显式恢复由可信行为协调者发起。</param>
    /// <param name="trigger">自动恢复必须与挂起时关联一致。</param>
    /// <param name="revision">自动恢复必须提供的当前快照版本。</param>
    /// <returns>可由可信宿主提交的领域命令。</returns>
    public static RuntimeCommand Resume(Guid id, ActivityId activity, ExecutionMode mode, bool automatic = false,
        IntentionId? trigger = null, long? revision = null) => Make(id, ResumeName,
            new ResumeInput(Key(activity), mode, automatic, trigger is { } t ? Key(t) : null), revision);

    /// <summary>更新客观地点并重新验证受影响活动；独立设备不会被隐式停机。</summary>
    /// <param name="id">命令标识。</param>
    /// <param name="place">新的客观地点。</param>
    /// <param name="revision">可选预期版本。</param>
    /// <returns>供可信环境协调者提交的领域命令。</returns>
    public static RuntimeCommand Move(Guid id, string place, long? revision = null) => Make(id, MoveName,
        new KeyInput(ActivityDefinition.RequireLocalKey(place, nameof(place))), revision);

    /// <summary>硬约束使指定活动故障终结；不接受省略范围的全局抢占。</summary>
    /// <param name="id">命令标识。</param>
    /// <param name="affected">由可信环境协调者明确验证的受影响活动。</param>
    /// <param name="reason">非空原因码。</param>
    /// <param name="revision">可选预期版本。</param>
    /// <returns>供可信环境协调者提交的领域命令。</returns>
    public static RuntimeCommand Invalidate(Guid id, IEnumerable<ActivityId> affected, string reason, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(affected);
        return Make(id, InvalidateName, new InvalidateInput(affected.Select(Key).ToArray(),
            ActivityDefinition.RequireLocalKey(reason, nameof(reason))), revision);
    }

    /// <summary>撤销恢复意图；不终止、重建或自动恢复挂起活动。</summary>
    /// <param name="id">命令标识。</param>
    /// <param name="activity">相关活动 ID。</param>
    /// <param name="revision">可选预期版本。</param>
    /// <returns>供可信意图协调者提交的领域命令。</returns>
    public static RuntimeCommand WithdrawRecovery(Guid id, ActivityId activity, long? revision = null) =>
        Make(id, WithdrawResumeName, new KeyInput(Key(activity)), revision);

    internal const string CapacityName = "a1.capacity";

    /// <summary>由可信 Life Core 阶段更新容量；同时为受影响活动选择可行模式。</summary>
    /// <param name="id">命令标识。</param>
    /// <param name="dimension">待改变的领域容量维度。</param>
    /// <param name="capacity">非负 0..100 量化容量。</param>
    /// <param name="revision">可选预期版本。</param>
    /// <returns>供可信领域协调者提交的命令。</returns>
    public static RuntimeCommand SetCapacity(Guid id, LifeAttentionDimension dimension, int capacity, long? revision = null) =>
        Make(id, CapacityName, new CapacityInput(dimension, capacity), revision);

    internal sealed record CapacityInput(LifeAttentionDimension Dimension, int Capacity);
    internal sealed record SwitchInput(StartInput Next, string? Previous, ActivityDisplacement Displacement,
        string? Trigger, ResumePolicy Recovery, DateTimeOffset? ValidUntil);
    internal sealed record ResumeInput(string Key, ExecutionMode Mode, bool Automatic, string? Trigger);
    internal sealed record InvalidateInput(string[] Keys, string Reason);
}
