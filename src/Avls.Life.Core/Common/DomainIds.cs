// ============================================================================
// 模块分层：A0 生活领域纯数据契约层 - 稳定强类型标识 (Avls.Life.Core.Common)
// 文件职责：定义 ContextId、ActivityId、StimulusId、IntentionId 与 MotivationId
//           等互不兼容的稳定标识值对象，杜绝跨对象 ID 混用、空值冒充与隐式转换。
// ============================================================================

namespace Avls.Life.Core.Common;

/// <summary>
/// 表示持续情境（Context）的稳定强类型标识，例如 <c>context:work_shift:2026_12_04</c>。
/// </summary>
/// <remarks>
/// <para>数值边界：<see cref="Value"/> 必须是非空、非纯空白、无首尾空白且无控制字符的稳定文本。</para>
/// <para>类型边界：与 <see cref="ActivityId"/>、<see cref="StimulusId"/>、<see cref="IntentionId"/>、
/// <see cref="MotivationId"/> 互不兼容，不存在隐式或显式数值转换。</para>
/// <para>默认值：<c>default(ContextId)</c> 的 <see cref="IsValid"/> 为 <see langword="false"/>，
/// 领域记录构造函数会拒绝该未初始化值。</para>
/// </remarks>
public readonly record struct ContextId : IComparable<ContextId>
{
    /// <summary>
    /// 获取构造期校验通过的原始稳定标识文本；未初始化实例为 <see langword="null"/>。
    /// </summary>
    public string Value { get; }

    /// <summary>
    /// 指示当前标识是否为已有效初始化的非空实例，用于防范 <c>default(ContextId)</c> 误用。
    /// </summary>
    public bool IsValid => !string.IsNullOrEmpty(Value);

    /// <summary>
    /// 使用指定的稳定文本构造 <see cref="ContextId"/>。
    /// </summary>
    /// <param name="value">非空稳定标识文本；构造期原样保留，不做静默修剪。</param>
    /// <exception cref="ArgumentException">当文本为空白、含首尾空白或控制字符时抛出。</exception>
    public ContextId(string value)
    {
        Value = DomainGuard.RequireStableId(value, nameof(value));
    }

    /// <summary>
    /// 按序数比较两个 <see cref="ContextId"/>，用于确定性集合排序。
    /// </summary>
    /// <param name="other">要比较的另一个标识。</param>
    /// <returns>标准序数字符串比较结果。</returns>
    public int CompareTo(ContextId other) => string.CompareOrdinal(Value, other.Value);

    /// <summary>
    /// 返回底层稳定标识文本。
    /// </summary>
    /// <returns>已初始化时返回 <see cref="Value"/>，否则返回 <c>"&lt;uninitialized&gt;"</c>。</returns>
    public override string ToString() => IsValid ? Value : "<uninitialized>";
}

/// <summary>
/// 表示个体活动（Activity）的稳定强类型标识，例如 <c>activity:coding:42</c>。
/// </summary>
/// <remarks>
/// <para>数值边界：<see cref="Value"/> 必须是非空、非纯空白、无首尾空白且无控制字符的稳定文本。</para>
/// <para>类型边界：与 <see cref="ContextId"/>、<see cref="StimulusId"/>、<see cref="IntentionId"/>、
/// <see cref="MotivationId"/> 互不兼容；不承载任何内核 Operation 标识。</para>
/// <para>默认值：<c>default(ActivityId)</c> 为无效值并被所有领域记录拒绝。</para>
/// </remarks>
public readonly record struct ActivityId : IComparable<ActivityId>
{
    /// <summary>
    /// 获取构造期校验通过的原始稳定标识文本；未初始化实例为 <see langword="null"/>。
    /// </summary>
    public string Value { get; }

    /// <summary>
    /// 指示当前标识是否为已有效初始化的非空实例。
    /// </summary>
    public bool IsValid => !string.IsNullOrEmpty(Value);

    /// <summary>
    /// 使用指定的稳定文本构造 <see cref="ActivityId"/>。
    /// </summary>
    /// <param name="value">非空稳定标识文本；构造期原样保留，不做静默修剪。</param>
    /// <exception cref="ArgumentException">当文本为空白、含首尾空白或控制字符时抛出。</exception>
    public ActivityId(string value)
    {
        Value = DomainGuard.RequireStableId(value, nameof(value));
    }

    /// <summary>
    /// 按序数比较两个 <see cref="ActivityId"/>，用于确定性集合排序。
    /// </summary>
    /// <param name="other">要比较的另一个标识。</param>
    /// <returns>标准序数字符串比较结果。</returns>
    public int CompareTo(ActivityId other) => string.CompareOrdinal(Value, other.Value);

    /// <summary>
    /// 返回底层稳定标识文本。
    /// </summary>
    /// <returns>已初始化时返回 <see cref="Value"/>，否则返回 <c>"&lt;uninitialized&gt;"</c>。</returns>
    public override string ToString() => IsValid ? Value : "<uninitialized>";
}

/// <summary>
/// 表示可能被注意的刺激（Stimulus）的稳定强类型标识，例如 <c>stimulus:pain:headache</c>。
/// </summary>
/// <remarks>
/// <para>数值边界：<see cref="Value"/> 必须是非空、非纯空白、无首尾空白且无控制字符的稳定文本。</para>
/// <para>类型边界：与 <see cref="ContextId"/>、<see cref="ActivityId"/>、<see cref="IntentionId"/>、
/// <see cref="MotivationId"/> 互不兼容。</para>
/// <para>默认值：<c>default(StimulusId)</c> 为无效值并被所有领域记录拒绝。</para>
/// </remarks>
public readonly record struct StimulusId : IComparable<StimulusId>
{
    /// <summary>
    /// 获取构造期校验通过的原始稳定标识文本；未初始化实例为 <see langword="null"/>。
    /// </summary>
    public string Value { get; }

    /// <summary>
    /// 指示当前标识是否为已有效初始化的非空实例。
    /// </summary>
    public bool IsValid => !string.IsNullOrEmpty(Value);

    /// <summary>
    /// 使用指定的稳定文本构造 <see cref="StimulusId"/>。
    /// </summary>
    /// <param name="value">非空稳定标识文本；构造期原样保留，不做静默修剪。</param>
    /// <exception cref="ArgumentException">当文本为空白、含首尾空白或控制字符时抛出。</exception>
    public StimulusId(string value)
    {
        Value = DomainGuard.RequireStableId(value, nameof(value));
    }

    /// <summary>
    /// 按序数比较两个 <see cref="StimulusId"/>，用于确定性集合排序。
    /// </summary>
    /// <param name="other">要比较的另一个标识。</param>
    /// <returns>标准序数字符串比较结果。</returns>
    public int CompareTo(StimulusId other) => string.CompareOrdinal(Value, other.Value);

    /// <summary>
    /// 返回底层稳定标识文本。
    /// </summary>
    /// <returns>已初始化时返回 <see cref="Value"/>，否则返回 <c>"&lt;uninitialized&gt;"</c>。</returns>
    public override string ToString() => IsValid ? Value : "<uninitialized>";
}

/// <summary>
/// 表示行为意图（BehaviorIntention）的稳定强类型标识，例如 <c>intention:reply_message:7</c>。
/// </summary>
/// <remarks>
/// <para>数值边界：<see cref="Value"/> 必须是非空、非纯空白、无首尾空白且无控制字符的稳定文本。</para>
/// <para>类型边界：与 <see cref="ContextId"/>、<see cref="ActivityId"/>、<see cref="StimulusId"/>、
/// <see cref="MotivationId"/> 互不兼容；不代表内核命令 ID 或 OperationId。</para>
/// <para>默认值：<c>default(IntentionId)</c> 为无效值并被所有领域记录拒绝。</para>
/// </remarks>
public readonly record struct IntentionId : IComparable<IntentionId>
{
    /// <summary>
    /// 获取构造期校验通过的原始稳定标识文本；未初始化实例为 <see langword="null"/>。
    /// </summary>
    public string Value { get; }

    /// <summary>
    /// 指示当前标识是否为已有效初始化的非空实例。
    /// </summary>
    public bool IsValid => !string.IsNullOrEmpty(Value);

    /// <summary>
    /// 使用指定的稳定文本构造 <see cref="IntentionId"/>。
    /// </summary>
    /// <param name="value">非空稳定标识文本；构造期原样保留，不做静默修剪。</param>
    /// <exception cref="ArgumentException">当文本为空白、含首尾空白或控制字符时抛出。</exception>
    public IntentionId(string value)
    {
        Value = DomainGuard.RequireStableId(value, nameof(value));
    }

    /// <summary>
    /// 按序数比较两个 <see cref="IntentionId"/>，用于确定性集合排序。
    /// </summary>
    /// <param name="other">要比较的另一个标识。</param>
    /// <returns>标准序数字符串比较结果。</returns>
    public int CompareTo(IntentionId other) => string.CompareOrdinal(Value, other.Value);

    /// <summary>
    /// 返回底层稳定标识文本。
    /// </summary>
    /// <returns>已初始化时返回 <see cref="Value"/>，否则返回 <c>"&lt;uninitialized&gt;"</c>。</returns>
    public override string ToString() => IsValid ? Value : "<uninitialized>";
}

/// <summary>
/// 表示内部或外部候选动机信号（Motivation）的稳定强类型标识，例如 <c>motivation:boredom:3</c>。
/// </summary>
/// <remarks>
/// <para>该标识仅标识候选信号本身；它既不是 <see cref="IntentionId"/>，也不代表已承诺的行为或内核任务。</para>
/// <para>数值边界：<see cref="Value"/> 必须是非空、非纯空白、无首尾空白且无控制字符的稳定文本。</para>
/// <para>默认值：<c>default(MotivationId)</c> 为无效值并被所有领域记录拒绝。</para>
/// </remarks>
public readonly record struct MotivationId : IComparable<MotivationId>
{
    /// <summary>
    /// 获取构造期校验通过的原始稳定标识文本；未初始化实例为 <see langword="null"/>。
    /// </summary>
    public string Value { get; }

    /// <summary>
    /// 指示当前标识是否为已有效初始化的非空实例。
    /// </summary>
    public bool IsValid => !string.IsNullOrEmpty(Value);

    /// <summary>
    /// 使用指定的稳定文本构造 <see cref="MotivationId"/>。
    /// </summary>
    /// <param name="value">非空稳定标识文本；构造期原样保留，不做静默修剪。</param>
    /// <exception cref="ArgumentException">当文本为空白、含首尾空白或控制字符时抛出。</exception>
    public MotivationId(string value)
    {
        Value = DomainGuard.RequireStableId(value, nameof(value));
    }

    /// <summary>
    /// 按序数比较两个 <see cref="MotivationId"/>，用于确定性集合排序。
    /// </summary>
    /// <param name="other">要比较的另一个标识。</param>
    /// <returns>标准序数字符串比较结果。</returns>
    public int CompareTo(MotivationId other) => string.CompareOrdinal(Value, other.Value);

    /// <summary>
    /// 返回底层稳定标识文本。
    /// </summary>
    /// <returns>已初始化时返回 <see cref="Value"/>，否则返回 <c>"&lt;uninitialized&gt;"</c>。</returns>
    public override string ToString() => IsValid ? Value : "<uninitialized>";
}
