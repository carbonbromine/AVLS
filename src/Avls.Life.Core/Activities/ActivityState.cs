// ============================================================================
// 模块分层：A0 生活领域纯数据契约层 - 活动快照 (Avls.Life.Core.Activities)
// 文件职责：定义个体活动（Activity）的不可变领域快照；仅保存领域身份、类型、
//           情境关联、生命周期、执行模式与进度引用，不复制内核任务或资源分配。
// ============================================================================

using Avls.Life.Core.Common;

namespace Avls.Life.Core.Activities;

/// <summary>
/// 表示个体参与的一项有目的或持续行为的不可变领域快照。
/// </summary>
/// <remarks>
/// <para>语义边界：Activity 不是 Kernel Operation；本类型不包含 OperationId、不保存内核生命周期、
/// 不复制资源分配，也不声明或提交任何资源需求。资源需求由独立的只读需求 profile 表达。</para>
/// <para><see cref="Lifecycle"/> 与 <see cref="Mode"/> 分别描述阶段与执行方式。
/// 只有 Ongoing 携带当前模式，可以是 Paused；未开始和终态没有当前模式。A0 不实现阶段转换。</para>
/// <para>关联边界：<see cref="Context"/> 只保存 <see cref="ContextId"/> 引用，不复制情境内容；
/// 一个活动可以有零个或一个情境关联。</para>
/// <para>不可变性：所有字段均为只读标量、可空标识或 <see cref="DateTimeOffset"/>，无可变集合。</para>
/// </remarks>
public sealed record ActivityState
{
    /// <summary>
    /// 获取活动的稳定强类型标识；构造期拒绝 <c>default(ActivityId)</c>。
    /// </summary>
    public ActivityId Id { get; }

    /// <summary>
    /// 获取内容方定义的稳定活动类型键（例如 <c>coding</c>、<c>watching_video</c>）；
    /// 去除首尾空白后必须非空。
    /// </summary>
    public string ActivityType { get; }

    /// <summary>
    /// 获取可选的所属情境标识；仅保存 ID 引用，不复制 <see cref="ContextState"/>。
    /// </summary>
    public ContextId? Context { get; }

    /// <summary>
    /// 获取活动的领域生命周期阶段；与执行模式正交，不隐含资源占用。
    /// </summary>
    public ActivityLifecycle Lifecycle { get; }

    /// <summary>
    /// 获取进行中活动的当前模式；未开始或终结则为 <see langword="null"/>。模式不表示资源已实际分配。
    /// </summary>
    public ExecutionMode? Mode { get; }

    /// <summary>
    /// 获取可选的逻辑启动时间；构造期规范化为 UTC 偏移零。创建阶段允许为空。
    /// </summary>
    public DateTimeOffset? StartedAt { get; }

    /// <summary>
    /// 获取可选的领域进度引用键；空白输入规范化为 <see langword="null"/>。
    /// 该字段只是不透明引用，不保存实际进度数值，也不表示内核进度。
    /// </summary>
    public string? ProgressReference { get; }

    /// <summary>
    /// 构造并校验一个不可变活动快照。
    /// </summary>
    /// <param name="id">活动稳定标识，必须有效。</param>
    /// <param name="activityType">内容方定义的稳定活动类型键，去除首尾空白后必须非空。</param>
    /// <param name="lifecycle">领域生命周期阶段，必须是已定义枚举值。</param>
    /// <param name="mode">Ongoing 必须提供已定义的当前模式；其他阶段必须为 <see langword="null"/>。</param>
    /// <param name="context">可选所属情境标识；非空时必须有效。</param>
    /// <param name="startedAt">可选逻辑启动时间；构造期规范化为 UTC。</param>
    /// <param name="progressReference">可选领域进度引用键；空白输入会变为 <see langword="null"/>。</param>
    /// <exception cref="ArgumentException">当活动标识无效、类型键为空白、情境标识无效或当前模式不适用于该阶段时抛出。</exception>
    /// <exception cref="ArgumentOutOfRangeException">当生命周期或执行模式为未定义枚举值时抛出。</exception>
    public ActivityState(
        ActivityId id,
        string activityType,
        ActivityLifecycle lifecycle,
        ExecutionMode? mode,
        ContextId? context = null,
        DateTimeOffset? startedAt = null,
        string? progressReference = null)
    {
        if (!id.IsValid)
        {
            throw new ArgumentException("活动标识 ActivityId 未有效初始化。", nameof(id));
        }

        if (context is { IsValid: false })
        {
            throw new ArgumentException("活动关联的情境标识 ContextId 未有效初始化。", nameof(context));
        }

        DomainGuard.RequireDefined(lifecycle, nameof(lifecycle));
        if (mode is { } value)
        {
            DomainGuard.RequireDefined(value, nameof(mode));
        }

        if ((lifecycle == ActivityLifecycle.Ongoing) != mode.HasValue)
        {
            throw new ArgumentException("仅进行中的活动具有当前执行模式。", nameof(mode));
        }

        Id = id;
        ActivityType = DomainGuard.RequireText(activityType, nameof(activityType));
        Lifecycle = lifecycle;
        Mode = mode;
        Context = context;
        StartedAt = DomainGuard.NormalizeUtc(startedAt);
        ProgressReference = DomainGuard.OptionalText(progressReference);
    }
}
