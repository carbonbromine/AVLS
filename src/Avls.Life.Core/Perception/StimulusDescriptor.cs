// ============================================================================
// 模块分层：A0 生活领域纯数据契约层 - 刺激描述 (Avls.Life.Core.Perception)
// 文件职责：定义刺激的不可变感知描述（模态与内容引用），仅承载观察通道与
//           内容键，不包含紧迫度、权重、评分或任何注意力仲裁结果。
// ============================================================================

using Avls.Life.Core.Common;

namespace Avls.Life.Core.Perception;

/// <summary>
/// 表示刺激的不可变感知描述：感知模态与内容引用，不包含数值评分或分配结果。
/// </summary>
/// <remarks>
/// <para>语义边界：<see cref="Modality"/> 是模态键（例如 <c>visual</c>、<c>auditory</c>、<c>interoceptive</c>），
/// 由内容方定义；A0 不校验业务词表。</para>
/// <para>不实现求分：本类型不携带紧迫度、显著性、权重、屏障或任何 Q/B/K 分值；
/// 这些属于 A2 的候选计算，不得由业务方直接填写最终分数。</para>
/// <para>不可变性：仅两个只读字符串字段，构造后不可更改。</para>
/// </remarks>
public sealed record StimulusDescriptor
{
    /// <summary>
    /// 获取感知模态键；去除首尾空白后必须非空。
    /// </summary>
    public string Modality { get; }

    /// <summary>
    /// 获取可选的内容引用键，用于指向业务对象或描述文本；空白输入规范化为 <see langword="null"/>。
    /// </summary>
    public string? ContentReference { get; }

    /// <summary>
    /// 构造并校验一个不可变刺激描述。
    /// </summary>
    /// <param name="modality">感知模态键，去除首尾空白后必须非空。</param>
    /// <param name="contentReference">可选内容引用键；空白输入会变为 <see langword="null"/>。</param>
    /// <exception cref="ArgumentException">当模态键为空白时抛出。</exception>
    public StimulusDescriptor(string modality, string? contentReference = null)
    {
        Modality = DomainGuard.RequireText(modality, nameof(modality));
        ContentReference = DomainGuard.OptionalText(contentReference);
    }
}
