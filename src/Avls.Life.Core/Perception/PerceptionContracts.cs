// ============================================================================
// 模块分层：A2 - 感知来源与观察契约 (Avls.Life.Core.Perception)
// 文件职责：规范局部客观刺激及实际交付观察，不定义世界事实或注意力结果。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Common;
using Avls.Life.Core.Common;

namespace Avls.Life.Core.Perception;

/// <summary>内容可报告的局部感知强度档位，不是紧迫度或最终竞争分数。</summary>
public enum StimulusIntensity
{
    /// <summary>无显著强度。</summary>
    None = 0,
    /// <summary>轻微。</summary>
    Low = 20,
    /// <summary>中等。</summary>
    Medium = 50,
    /// <summary>明显。</summary>
    High = 80,
    /// <summary>极强；不自动具备硬约束授权。</summary>
    Severe = 100
}

/// <summary>宿主授权的客观刺激来源和有界 schema。</summary>
public sealed class StimulusSourceRegistration
{
    /// <summary>先由内核绑定、不能被报告载荷覆盖的来源。</summary>
    public NamespaceId Owner { get; }
    /// <summary>此来源允许发布的外源或身体刺激种类。</summary>
    public ImmutableHashSet<StimulusKind> Kinds { get; }
    /// <summary>该来源最多同时保有的活跃条目数。</summary>
    public int MaxActive { get; }

    /// <summary>冻结来源权限、受控种类和条目上限。</summary>
    /// <param name="owner">有效非保留模块。</param>
    /// <param name="kinds">此来源可报告的非内部刺激类型。</param>
    /// <param name="maxActive">正整数条目上限，最多 256。</param>
    /// <exception cref="ArgumentException">来源或类型非法。</exception>
    /// <exception cref="ArgumentNullException">未提供类型集合。</exception>
    /// <exception cref="ArgumentOutOfRangeException">条目上限非法。</exception>
    public StimulusSourceRegistration(NamespaceId owner, IEnumerable<StimulusKind> kinds, int maxActive = 32)
    {
        ArgumentNullException.ThrowIfNull(kinds);
        if (!owner.IsValid || owner.IsKernel) throw new ArgumentException("刺激来源无效或为保留值。", nameof(owner));
        if (maxActive is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(maxActive));
        Kinds = kinds.ToImmutableHashSet();
        if (Kinds.Count == 0 || Kinds.Any(x => !Enum.IsDefined(x) || x == StimulusKind.Internal))
            throw new ArgumentException("来源必须提供有效的外部刺激 schema。", nameof(kinds));
        Owner = owner;
        MaxActive = maxActive;
    }
}

/// <summary>当前活跃刺激与其客观描述档位，仍不是观察或行动。</summary>
/// <param name="Record">带来源版本和独立意识状态的刺激。</param>
/// <param name="Intensity">上报到当前刺激上的受控局部强度。</param>
/// <param name="Deadline">可选时限，用于动态紧迫性或义务到期。</param>
/// <param name="OccurredAt">可选原始逻辑发生时刻，迟到时与生效边界不同。</param>
public sealed record LiveStimulus(StimulusRecord Record, StimulusIntensity Intensity, DateTimeOffset? Deadline,
    DateTimeOffset? OccurredAt = null);

/// <summary>真实曾交付给个体的感知，而不是由历史事实补造的新体验。</summary>
/// <param name="Stimulus">注意时的刺激身份。</param>
/// <param name="SourceRevision">实际注意到的内容版本。</param>
/// <param name="NoticedAt">真实进入注意的逻辑时刻。</param>
/// <param name="Descriptor">当时的主观观察描述；不注入原始世界日志。</param>
/// <param name="Acknowledged">仅指确认处理此观察，不代表消息已读或执行成功。</param>
public sealed record PerceptionObservation(StimulusId Stimulus, long SourceRevision, DateTimeOffset NoticedAt,
    StimulusDescriptor Descriptor, bool Acknowledged);
