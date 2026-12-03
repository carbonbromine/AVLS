// ============================================================================
// 模块分层：A0 生活领域纯数据契约层 - 行为意图 (Avls.Life.Core.Intentions)
// 文件职责：定义独立于内核任务的行为意图不可变记录；保存稳定身份、动作类别、
//           候选/承诺/已解决状态与可选关联，不产生 Pending Operation 或资源分配。
// ============================================================================

using Avls.Life.Core.Common;

namespace Avls.Life.Core.Intentions;

/// <summary>
/// 表示一条行为意图（BehaviorIntention）的不可变领域记录。
/// </summary>
/// <remarks>
/// <para>语义边界：行为意图独立于 <see cref="Activities.ActivityState"/> 与内核 Operation；
/// 候选状态不会创建任务，承诺状态也不会自动分配资源或保证执行。</para>
/// <para>关联边界：<see cref="TargetActivity"/> 与 <see cref="SourceStimulus"/> 只保存强类型 ID 引用，
/// 不复制活动/刺激内容，也不引入 OperationId。</para>
/// <para>时间边界：创建时间规范化为 UTC；可选有效期必须严格晚于创建时刻。</para>
/// <para>不可变性：全部字段为只读标量、可空标识或时间，无可变集合。</para>
/// </remarks>
public sealed record BehaviorIntention
{
    /// <summary>
    /// 获取行为意图的稳定强类型标识；构造期拒绝 <c>default(IntentionId)</c>。
    /// </summary>
    public IntentionId Id { get; }

    /// <summary>
    /// 获取内容方定义的稳定动作类别键（例如 <c>reply_message</c>、<c>resume_activity</c>）；
    /// 去除首尾空白后必须非空。
    /// </summary>
    public string ActionKind { get; }

    /// <summary>
    /// 获取行为意图当前状态；必须是 <see cref="BehaviorIntentionStatus"/> 的已定义值。
    /// </summary>
    public BehaviorIntentionStatus Status { get; }

    /// <summary>
    /// 获取意图创建的逻辑时间；构造期规范化为 UTC 偏移零。
    /// </summary>
    public DateTimeOffset CreatedAt { get; }

    /// <summary>
    /// 获取可选的意图有效期截止逻辑时间；存在时必须严格晚于 <see cref="CreatedAt"/>。
    /// A0 不实现过期清理。
    /// </summary>
    public DateTimeOffset? ExpiresAt { get; }

    /// <summary>
    /// 获取可选的来源刺激标识；只保存引用，不复制刺激记录。
    /// </summary>
    public StimulusId? SourceStimulus { get; }

    /// <summary>
    /// 获取可选的目标活动标识；只保存引用，不创建或修改活动，也不代表任务已开始。
    /// </summary>
    public ActivityId? TargetActivity { get; }

    /// <summary>
    /// 构造并校验一条不可变行为意图。
    /// </summary>
    /// <param name="id">意图稳定标识，必须有效。</param>
    /// <param name="actionKind">稳定动作类别键，去除首尾空白后必须非空。</param>
    /// <param name="status">意图状态，必须是已定义枚举值。</param>
    /// <param name="createdAt">创建逻辑时间；构造期规范化为 UTC。</param>
    /// <param name="sourceStimulus">可选来源刺激标识；非空时必须有效。</param>
    /// <param name="targetActivity">可选目标活动标识；非空时必须有效。</param>
    /// <param name="expiresAt">可选有效期截止时间；存在时必须严格晚于 <paramref name="createdAt"/>。</param>
    /// <exception cref="ArgumentException">当意图标识无效、动作键为空白或关联标识无效时抛出。</exception>
    /// <exception cref="ArgumentOutOfRangeException">当状态枚举未定义或有效期不晚于创建时刻时抛出。</exception>
    public BehaviorIntention(
        IntentionId id,
        string actionKind,
        BehaviorIntentionStatus status,
        DateTimeOffset createdAt,
        StimulusId? sourceStimulus = null,
        ActivityId? targetActivity = null,
        DateTimeOffset? expiresAt = null)
    {
        if (!id.IsValid)
        {
            throw new ArgumentException("行为意图标识 IntentionId 未有效初始化。", nameof(id));
        }

        if (sourceStimulus is { IsValid: false })
        {
            throw new ArgumentException("行为意图来源刺激标识 StimulusId 未有效初始化。", nameof(sourceStimulus));
        }

        if (targetActivity is { IsValid: false })
        {
            throw new ArgumentException("行为意图目标活动标识 ActivityId 未有效初始化。", nameof(targetActivity));
        }

        DomainGuard.RequireDefined(status, nameof(status));

        Id = id;
        ActionKind = DomainGuard.RequireText(actionKind, nameof(actionKind));
        Status = status;
        CreatedAt = DomainGuard.NormalizeUtc(createdAt);
        ExpiresAt = DomainGuard.NormalizeUtc(expiresAt);
        SourceStimulus = sourceStimulus;
        TargetActivity = targetActivity;

        if (ExpiresAt is { } expires && expires <= CreatedAt)
        {
            throw new ArgumentOutOfRangeException(
                nameof(expiresAt),
                expiresAt,
                "行为意图有效期截止时刻必须严格晚于创建时刻。");
        }
    }
}
