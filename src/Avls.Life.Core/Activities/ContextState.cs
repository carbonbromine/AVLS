// ============================================================================
// 模块分层：A0 生活领域纯数据契约层 - 客观情境 (Avls.Life.Core.Activities)
// 文件职责：定义持续情境（Context）的不可变领域快照；Context 表示在岗、乘车、
//           会议等客观持续状态，不是任务、不占资源、不自动取消关联活动。
// ============================================================================

using Avls.Life.Core.Common;

namespace Avls.Life.Core.Activities;

/// <summary>
/// 表示一段持续情境（Context）的不可变领域数据，例如在岗班次、列车行程或会议期间。
/// </summary>
/// <remarks>
/// <para>语义边界：Context 是客观状态，不是活动（<see cref="ActivityState"/>）也不是内核任务；
/// 它不自动占用认知资源，不携带 Operation、资源分配或生命周期状态机。</para>
/// <para>时间不变式：<see cref="StartedAt"/>、<see cref="ExpectedEndAt"/> 与 <see cref="EndedAt"/>
/// 在构造期统一规范化为 UTC 偏移零；可选结束时间必须严格晚于开始时间。</para>
/// <para>不可变性：所有属性均为只读标量或 <see cref="DateTimeOffset"/>，不存在可变集合，
/// 构造后可作为事务快照安全共享。</para>
/// </remarks>
public sealed record ContextState
{
    /// <summary>
    /// 获取情境的稳定强类型标识；构造期拒绝 <c>default(ContextId)</c>。
    /// </summary>
    public ContextId Id { get; }

    /// <summary>
    /// 获取内容方定义的稳定情境类别键（例如 <c>work_shift</c>、<c>train_journey</c>）；
    /// 去除首尾空白后必须非空。
    /// </summary>
    public string Kind { get; }

    /// <summary>
    /// 获取情境开始的逻辑时间；构造期规范化为 UTC 偏移零。
    /// </summary>
    public DateTimeOffset StartedAt { get; }

    /// <summary>
    /// 获取可选的预期结束逻辑时间；若存在则必须严格晚于 <see cref="StartedAt"/>。
    /// </summary>
    public DateTimeOffset? ExpectedEndAt { get; }

    /// <summary>
    /// 获取可选的客观结束逻辑时间；若存在则必须严格晚于 <see cref="StartedAt"/>。
    /// 情境结束不自动取消关联活动或恢复意图。
    /// </summary>
    public DateTimeOffset? EndedAt { get; }

    /// <summary>
    /// 获取可选的地点引用键；空白输入被规范化为 <see langword="null"/>，非空文本去除首尾空白。
    /// </summary>
    public string? PlaceReference { get; }

    /// <summary>
    /// 构造并校验一段不可变情境快照。
    /// </summary>
    /// <param name="id">情境稳定标识，必须有效。</param>
    /// <param name="kind">内容方定义的稳定类别键，去除首尾空白后必须非空。</param>
    /// <param name="startedAt">情境开始的逻辑时间；构造期规范化为 UTC。</param>
    /// <param name="expectedEndAt">可选预期结束时间；存在时必须严格晚于 <paramref name="startedAt"/>。</param>
    /// <param name="endedAt">可选客观结束时间；存在时必须严格晚于 <paramref name="startedAt"/>。</param>
    /// <param name="placeReference">可选地点引用键；空白输入会变为 <see langword="null"/>。</param>
    /// <exception cref="ArgumentException">当标识无效或类别键为空白时抛出。</exception>
    /// <exception cref="ArgumentOutOfRangeException">当可选结束时间不晚于开始时间时抛出。</exception>
    public ContextState(
        ContextId id,
        string kind,
        DateTimeOffset startedAt,
        DateTimeOffset? expectedEndAt = null,
        DateTimeOffset? endedAt = null,
        string? placeReference = null)
    {
        if (!id.IsValid)
        {
            throw new ArgumentException("情境标识 ContextId 未有效初始化。", nameof(id));
        }

        Id = id;
        Kind = DomainGuard.RequireText(kind, nameof(kind));
        StartedAt = DomainGuard.NormalizeUtc(startedAt);
        ExpectedEndAt = DomainGuard.NormalizeUtc(expectedEndAt);
        EndedAt = DomainGuard.NormalizeUtc(endedAt);
        PlaceReference = DomainGuard.OptionalText(placeReference);

        if (ExpectedEndAt is { } expectedEnd && expectedEnd <= StartedAt)
        {
            throw new ArgumentOutOfRangeException(
                nameof(expectedEndAt),
                expectedEndAt,
                "情境预期结束时间必须严格晚于开始时间。");
        }

        if (EndedAt is { } ended && ended <= StartedAt)
        {
            throw new ArgumentOutOfRangeException(
                nameof(endedAt),
                endedAt,
                "情境结束时间必须严格晚于开始时间。");
        }
    }
}
