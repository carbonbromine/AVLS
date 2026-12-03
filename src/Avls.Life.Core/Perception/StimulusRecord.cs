// ============================================================================
// 模块分层：A0 生活领域纯数据契约层 - 刺激记录 (Avls.Life.Core.Perception)
// 文件职责：定义来源方申报的不可变刺激记录；保存稳定身份、来源、版本、时戳、
//           可选有效期、描述、有效性与意识状态，不实现注册表、去重或感知选择。
// ============================================================================

using Avls.Life.Core.Common;

namespace Avls.Life.Core.Perception;

/// <summary>
/// 表示一条可能被个体注意的内/外源刺激的不可变领域记录。
/// </summary>
/// <remarks>
/// <para>语义边界：Stimulus 不是 Fact，也不是 Observation。它表示“当前可能被注意的信号”，
/// 不保证进入意识；A0 不生成 Observation，也不把“已注意”自动解释为“已读”或“已行动”。</para>
/// <para>正交性：<see cref="Availability"/> 与 <see cref="Awareness"/> 是两个独立维度，任意已定义组合均合法；
/// 过期/撤销不会自动生成意识经历，已注意也不会自动改写有效性。</para>
/// <para>版本语义：<see cref="SourceRevision"/> 只校验非负，用于后续 A2 拒绝迟到旧更新；
/// A0 不实现重复检测、旧版本比较、撤销或复活策略。</para>
/// <para>时间边界：所有时间规范化为 UTC 偏移零；<see cref="UpdatedAt"/> 不得早于
/// <see cref="CreatedAt"/>，可选 <see cref="ExpiresAt"/> 必须严格晚于 <see cref="CreatedAt"/>。</para>
/// <para>不可变性：所有字段均为只读标量、可空标识/时间或不可变 <see cref="StimulusDescriptor"/>。</para>
/// </remarks>
public sealed record StimulusRecord
{
    /// <summary>
    /// 获取刺激的稳定强类型标识；构造期拒绝 <c>default(StimulusId)</c>。
    /// </summary>
    public StimulusId Id { get; }

    /// <summary>
    /// 获取权威来源键（例如 <c>body</c>、<c>content.message</c>）；去除首尾空白后必须非空。
    /// </summary>
    public string Source { get; }

    /// <summary>
    /// 获取刺激生命周期种类，必须是已定义枚举值。
    /// </summary>
    public StimulusKind Kind { get; }

    /// <summary>
    /// 获取来源方领域对象引用键（例如某个消息或身体指标的引用）；去除首尾空白后必须非空。
    /// </summary>
    public string SourceReference { get; }

    /// <summary>
    /// 获取来源方单调递增的修订号；构造期只校验非负，不在此比较新旧版本。
    /// </summary>
    public long SourceRevision { get; }

    /// <summary>
    /// 获取刺激创建的逻辑时间；构造期规范化为 UTC 偏移零。
    /// </summary>
    public DateTimeOffset CreatedAt { get; }

    /// <summary>
    /// 获取刺激最近一次更新的逻辑时间；必须不早于 <see cref="CreatedAt"/>。
    /// </summary>
    public DateTimeOffset UpdatedAt { get; }

    /// <summary>
    /// 获取可选有效期截止逻辑时间；存在时必须严格晚于 <see cref="CreatedAt"/>。
    /// 时间到达后是否标记过期由 A2 决定，A0 不自动改写状态。
    /// </summary>
    public DateTimeOffset? ExpiresAt { get; }

    /// <summary>
    /// 获取不可变的感知描述；不允许为空。
    /// </summary>
    public StimulusDescriptor Descriptor { get; }

    /// <summary>
    /// 获取当前刺激有效性；默认 <see cref="StimulusAvailability.Active"/>，与意识状态正交。
    /// </summary>
    public StimulusAvailability Availability { get; }

    /// <summary>
    /// 获取个体当前意识状态；默认 <see cref="AwarenessStatus.Unnoticed"/>，与有效性正交。
    /// </summary>
    public AwarenessStatus Awareness { get; }

    /// <summary>
    /// 构造并校验一条不可变刺激记录。
    /// </summary>
    /// <param name="id">刺激稳定标识，必须有效。</param>
    /// <param name="source">权威来源键，去除首尾空白后必须非空。</param>
    /// <param name="kind">刺激种类，必须是已定义枚举值。</param>
    /// <param name="sourceReference">来源方领域对象引用键，去除首尾空白后必须非空。</param>
    /// <param name="sourceRevision">非负来源修订号。</param>
    /// <param name="createdAt">创建逻辑时间；构造期规范化为 UTC。</param>
    /// <param name="updatedAt">更新逻辑时间；不得早于 <paramref name="createdAt"/>。</param>
    /// <param name="descriptor">不可变感知描述，不能为 <see langword="null"/>。</param>
    /// <param name="expiresAt">可选有效期截止时间；存在时必须严格晚于 <paramref name="createdAt"/>。</param>
    /// <param name="availability">刺激有效性，默认 <see cref="StimulusAvailability.Active"/>。</param>
    /// <param name="awareness">意识状态，默认 <see cref="AwarenessStatus.Unnoticed"/>。</param>
    /// <exception cref="ArgumentException">当标识、来源或引用键无效时抛出。</exception>
    /// <exception cref="ArgumentNullException">当 <paramref name="descriptor"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="ArgumentOutOfRangeException">当修订号为负、时间边界非法或枚举值未定义时抛出。</exception>
    public StimulusRecord(
        StimulusId id,
        string source,
        StimulusKind kind,
        string sourceReference,
        long sourceRevision,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt,
        StimulusDescriptor descriptor,
        DateTimeOffset? expiresAt = null,
        StimulusAvailability availability = StimulusAvailability.Active,
        AwarenessStatus awareness = AwarenessStatus.Unnoticed)
    {
        ArgumentNullException.ThrowIfNull(descriptor);

        if (!id.IsValid)
        {
            throw new ArgumentException("刺激标识 StimulusId 未有效初始化。", nameof(id));
        }

        DomainGuard.RequireDefined(kind, nameof(kind));
        DomainGuard.RequireDefined(availability, nameof(availability));
        DomainGuard.RequireDefined(awareness, nameof(awareness));
        DomainGuard.RequireNonNegative(sourceRevision, nameof(sourceRevision));

        Id = id;
        Source = DomainGuard.RequireText(source, nameof(source));
        Kind = kind;
        SourceReference = DomainGuard.RequireText(sourceReference, nameof(sourceReference));
        SourceRevision = sourceRevision;
        CreatedAt = DomainGuard.NormalizeUtc(createdAt);
        UpdatedAt = DomainGuard.NormalizeUtc(updatedAt);
        ExpiresAt = DomainGuard.NormalizeUtc(expiresAt);
        Descriptor = descriptor;
        Availability = availability;
        Awareness = awareness;

        if (UpdatedAt < CreatedAt)
        {
            throw new ArgumentOutOfRangeException(
                nameof(updatedAt),
                updatedAt,
                "刺激更新时刻不得早于创建时刻。");
        }

        if (ExpiresAt is { } expires && expires <= CreatedAt)
        {
            throw new ArgumentOutOfRangeException(
                nameof(expiresAt),
                expiresAt,
                "刺激有效期截止时刻必须严格晚于创建时刻。");
        }
    }
}
