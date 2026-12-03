// ============================================================================
// 模块分层：A0 生活领域纯数据契约层 - 恢复意图 (Avls.Life.Core.Intentions)
// 文件职责：定义活动挂起后保留的恢复资料（ResumeIntention）：活动引用、策略、
//           触发关联、挂起时间、可选有效期、情境与进度引用；不执行恢复调度。
// ============================================================================

using Avls.Life.Core.Common;

namespace Avls.Life.Core.Intentions;

/// <summary>
/// 表示活动挂起后保存的不可变恢复意图资料，供后续策略重新验证是否恢复。
/// </summary>
/// <remarks>
/// <para>语义边界：ResumeIntention 是“恢复候选资料”，不是恢复动作。A0 不自动恢复任何活动，
/// 不实现 LIFO、租约完成自动恢复或恢复失败处理；这些属于 A1。</para>
/// <para>关联边界：<see cref="Activity"/>、<see cref="Context"/> 与 <see cref="TriggeringIntention"/>
/// 只保存强类型 ID 引用，不复制活动/情境内容，不引入 OperationId。</para>
/// <para>时间边界：<see cref="SuspendedAt"/> 与 <see cref="ValidUntil"/> 规范化为 UTC；
/// 可选有效期必须严格晚于挂起时刻。</para>
/// <para>不可变性：全部字段为只读标量、可空标识或时间，无可变集合。</para>
/// </remarks>
public sealed record ResumeIntention
{
    /// <summary>
    /// 获取被挂起活动的稳定标识；构造期拒绝 <c>default(ActivityId)</c>。
    /// </summary>
    public ActivityId Activity { get; }

    /// <summary>
    /// 获取恢复策略；必须是 <see cref="ResumePolicy"/> 的已定义值。
    /// </summary>
    public ResumePolicy Policy { get; }

    /// <summary>
    /// 获取可选的触发行为意图标识；只保存引用。为 <see langword="null"/> 表示挂起并非由
    /// 已批准行为意图触发（例如硬约束），A1 不得据此推断自动恢复。
    /// </summary>
    public IntentionId? TriggeringIntention { get; }

    /// <summary>
    /// 获取活动挂起的逻辑时间；构造期规范化为 UTC 偏移零。
    /// </summary>
    public DateTimeOffset SuspendedAt { get; }

    /// <summary>
    /// 获取可选的恢复有效期截止逻辑时间；存在时必须严格晚于 <see cref="SuspendedAt"/>。
    /// </summary>
    public DateTimeOffset? ValidUntil { get; }

    /// <summary>
    /// 获取可选的挂起时所处情境标识；只保存引用，不复制情境内容。
    /// </summary>
    public ContextId? Context { get; }

    /// <summary>
    /// 获取可选的进度引用键；空白输入规范化为 <see langword="null"/>。
    /// 该字段只是不透明引用，不保存进度数值，也不保证恢复后进度仍然有效。
    /// </summary>
    public string? ProgressReference { get; }

    /// <summary>
    /// 构造并校验一条不可变恢复意图资料。
    /// </summary>
    /// <param name="activity">被挂起活动标识，必须有效。</param>
    /// <param name="policy">恢复策略，必须是已定义枚举值。</param>
    /// <param name="suspendedAt">挂起逻辑时间；构造期规范化为 UTC。</param>
    /// <param name="triggeringIntention">可选触发行为意图标识；非空时必须有效。</param>
    /// <param name="validUntil">可选恢复有效期截止时间；存在时必须严格晚于 <paramref name="suspendedAt"/>。</param>
    /// <param name="context">可选挂起情境标识；非空时必须有效。</param>
    /// <param name="progressReference">可选进度引用键；空白输入会变为 <see langword="null"/>。</param>
    /// <exception cref="ArgumentException">当活动标识无效、触发意图或情境标识无效时抛出。</exception>
    /// <exception cref="ArgumentOutOfRangeException">当恢复策略未定义或有效期不晚于挂起时刻时抛出。</exception>
    public ResumeIntention(
        ActivityId activity,
        ResumePolicy policy,
        DateTimeOffset suspendedAt,
        IntentionId? triggeringIntention = null,
        DateTimeOffset? validUntil = null,
        ContextId? context = null,
        string? progressReference = null)
    {
        if (!activity.IsValid)
        {
            throw new ArgumentException("恢复意图关联的活动标识 ActivityId 未有效初始化。", nameof(activity));
        }

        if (triggeringIntention is { IsValid: false })
        {
            throw new ArgumentException("恢复意图触发标识 IntentionId 未有效初始化。", nameof(triggeringIntention));
        }

        if (context is { IsValid: false })
        {
            throw new ArgumentException("恢复意图关联的情境标识 ContextId 未有效初始化。", nameof(context));
        }

        DomainGuard.RequireDefined(policy, nameof(policy));

        Activity = activity;
        Policy = policy;
        TriggeringIntention = triggeringIntention;
        SuspendedAt = DomainGuard.NormalizeUtc(suspendedAt);
        ValidUntil = DomainGuard.NormalizeUtc(validUntil);
        Context = context;
        ProgressReference = DomainGuard.OptionalText(progressReference);

        if (ValidUntil is { } valid && valid <= SuspendedAt)
        {
            throw new ArgumentOutOfRangeException(
                nameof(validUntil),
                validUntil,
                "恢复意图有效期截止时刻必须严格晚于挂起时刻。");
        }
    }
}
