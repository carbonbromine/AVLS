// ============================================================================
// 模块分层：A0 生活领域纯数据契约层 - 候选动机 (Avls.Life.Core.Motivation)
// 文件职责：定义内部/外部候选动机信号的不可变领域记录；它是等待后续竞争评估的
//           候选信号，不是行为承诺、不是意图、也不是内核任务。
// ============================================================================

using Avls.Life.Core.Common;

namespace Avls.Life.Core.Motivation;

/// <summary>
/// 表示一条候选动机信号（Motivation）的不可变领域记录，例如无聊、目标压力或休息冲动。
/// </summary>
/// <remarks>
/// <para>语义边界：Motivation 是候选信号而非承诺。它不携带 Candidate/Committed/Resolved 行为状态，
/// 不创建行为意图，不产生 Pending Operation，也不直接请求认知资源。</para>
/// <para>不实现求分：本类型不保存强度、权重、显著性、紧迫度或竞争分数；
/// 候选评估与 Q/B/K 计算属于 A2。</para>
/// <para>关联边界：<see cref="SourceStimulus"/> 只保存可选的 <see cref="StimulusId"/> 引用，
/// 不复制刺激记录；内部动机也可以没有外部刺激来源。</para>
/// <para>时间边界：<see cref="CreatedAt"/> 规范化为 UTC；可选 <see cref="ExpiresAt"/> 必须严格晚于创建时刻。</para>
/// <para>不可变性：全部字段为只读标量、可空标识或时间，无可变集合。</para>
/// </remarks>
public sealed record MotivationSignal
{
    /// <summary>
    /// 获取候选动机信号的稳定强类型标识；构造期拒绝 <c>default(MotivationId)</c>。
    /// </summary>
    public MotivationId Id { get; }

    /// <summary>
    /// 获取权威来源键（例如 <c>mind</c>、<c>body</c>）；去除首尾空白后必须非空。
    /// </summary>
    public string Source { get; }

    /// <summary>
    /// 获取内容方定义的稳定动机类别键（例如 <c>boredom</c>、<c>goal_pressure</c>）；
    /// 去除首尾空白后必须非空。
    /// </summary>
    public string Kind { get; }

    /// <summary>
    /// 获取可选的来源刺激标识；只保存引用，不复制 <see cref="Perception.StimulusRecord"/>。
    /// </summary>
    public StimulusId? SourceStimulus { get; }

    /// <summary>
    /// 获取动机信号创建的逻辑时间；构造期规范化为 UTC 偏移零。
    /// </summary>
    public DateTimeOffset CreatedAt { get; }

    /// <summary>
    /// 获取可选的动机有效期截止逻辑时间；存在时必须严格晚于 <see cref="CreatedAt"/>。
    /// A0 不根据时间自动移除或衰减动机。
    /// </summary>
    public DateTimeOffset? ExpiresAt { get; }

    /// <summary>
    /// 构造并校验一条不可变候选动机信号。
    /// </summary>
    /// <param name="id">动机稳定标识，必须有效。</param>
    /// <param name="source">权威来源键，去除首尾空白后必须非空。</param>
    /// <param name="kind">稳定动机类别键，去除首尾空白后必须非空。</param>
    /// <param name="createdAt">创建逻辑时间；构造期规范化为 UTC。</param>
    /// <param name="sourceStimulus">可选来源刺激标识；非空时必须有效。</param>
    /// <param name="expiresAt">可选有效期截止时间；存在时必须严格晚于 <paramref name="createdAt"/>。</param>
    /// <exception cref="ArgumentException">当标识无效、来源或类别键为空白、来源刺激无效时抛出。</exception>
    /// <exception cref="ArgumentOutOfRangeException">当有效期不晚于创建时刻时抛出。</exception>
    public MotivationSignal(
        MotivationId id,
        string source,
        string kind,
        DateTimeOffset createdAt,
        StimulusId? sourceStimulus = null,
        DateTimeOffset? expiresAt = null)
    {
        if (!id.IsValid)
        {
            throw new ArgumentException("动机标识 MotivationId 未有效初始化。", nameof(id));
        }

        if (sourceStimulus is { IsValid: false })
        {
            throw new ArgumentException("动机来源刺激标识 StimulusId 未有效初始化。", nameof(sourceStimulus));
        }

        Id = id;
        Source = DomainGuard.RequireText(source, nameof(source));
        Kind = DomainGuard.RequireText(kind, nameof(kind));
        SourceStimulus = sourceStimulus;
        CreatedAt = DomainGuard.NormalizeUtc(createdAt);
        ExpiresAt = DomainGuard.NormalizeUtc(expiresAt);

        if (ExpiresAt is { } expires && expires <= CreatedAt)
        {
            throw new ArgumentOutOfRangeException(
                nameof(expiresAt),
                expiresAt,
                "动机有效期截止时刻必须严格晚于创建时刻。");
        }
    }
}
