// ============================================================================
// 模块分层：Layer 0 - 微内核基础值对象与契约层 (Avls.Kernel.Common)
// 文件职责：定义插件唯一命名空间标识符 (NamespaceId)，在类型系统层面强制执行
//           命名空间格式校验与事件主题归属权验证，杜绝插件伪造跨命名空间标识。
// ============================================================================

using System.Text.RegularExpressions;

namespace Avls.Kernel.Common;

/// <summary>
/// 表示微内核或业务插件的全局唯一命名空间值对象（例如 <c>kernel</c>、<c>economy</c>、<c>health</c>）。
/// </summary>
/// <remarks>
/// <para>设计内涵：</para>
/// <list type="bullet">
///   <item><description>在 AVLS 极简微内核架构中，所有状态键、事件来源、工具前缀与配额统计均以命名空间作为唯一隔离边界。</description></item>
///   <item><description>合法格式必须以小写英文字母开头，仅由小写字母、数字与下划线组成，长度严格限制在 2~32 个字符之间。</description></item>
/// </list>
/// </remarks>
public readonly partial record struct NamespaceId : IComparable<NamespaceId>
{
    /// <summary>
    /// 微内核自身保留的唯一系统命名空间常量（值为 <c>"kernel"</c>）。
    /// 外部业务插件在注册时禁止占用此保留标识。
    /// </summary>
    public static readonly NamespaceId Kernel = new("kernel", skipValidation: true);

    /// <summary>
    /// 获取经校验后的底层命名空间字符串值（全小写规范化形式）。
    /// </summary>
    public string Value { get; }

    /// <summary>
    /// 指示当前命名空间是否为已有效初始化的非空实例（防范 <c>default(NamespaceId)</c> 未初始化误用）。
    /// </summary>
    public bool IsValid => !string.IsNullOrEmpty(Value);

    /// <summary>
    /// 指示当前命名空间是否为微内核保留的 <c>kernel</c> 命名空间。
    /// </summary>
    public bool IsKernel => string.Equals(Value, "kernel", StringComparison.Ordinal);

    private NamespaceId(string value, bool skipValidation)
    {
        Value = skipValidation ? value : ValidateAndNormalize(value);
    }

    /// <summary>
    /// 使用指定的命名空间名称构造并校验 <see cref="NamespaceId"/> 实例。
    /// </summary>
    /// <param name="value">原始命名空间字符串（如 <c>"economy"</c>、<c>"short_video"</c>）。</param>
    /// <exception cref="ArgumentException">当字符串为空、包含非法字符或长度越界时抛出。</exception>
    public NamespaceId(string value) : this(value, skipValidation: false)
    {
    }

    /// <summary>
    /// 解析并创建非内核插件专用的命名空间标识；若传入保留字 <c>"kernel"</c> 则拒绝并抛出异常。
    /// </summary>
    /// <param name="pluginNamespace">待注册的业务插件命名空间名称。</param>
    /// <returns>通过合法性与非保留字检查的 <see cref="NamespaceId"/>。</returns>
    /// <exception cref="ArgumentException">当名称格式非法或试图冒用 <c>"kernel"</c> 保留字时抛出。</exception>
    public static NamespaceId CreateForPlugin(string pluginNamespace)
    {
        var ns = new NamespaceId(pluginNamespace);
        if (ns.IsKernel)
        {
            throw new ArgumentException("业务插件禁止使用微内核保留命名空间 'kernel'。", nameof(pluginNamespace));
        }
        return ns;
    }

    /// <summary>
    /// 校验给定的事件主题（Topic）是否合法归属于当前命名空间。
    /// </summary>
    /// <remarks>
    /// 规则：事件主题必须以 <c>"{Namespace}."</c> 作为前缀（例如 <c>health</c> 插件只能发布 <c>health.acute_fever</c>），
    /// 从而在路由入口处杜绝 A 插件伪造 B 插件领域事实事件的行为。
    /// </remarks>
    /// <param name="topic">待校验的层级化事件主题字符串。</param>
    /// <returns>若主题归属合法且后缀非空则返回 <see langword="true"/>，否则返回 <see langword="false"/>。</returns>
    public bool OwnsTopic(string topic)
    {
        if (!IsValid || string.IsNullOrWhiteSpace(topic))
        {
            return false;
        }

        var prefix = $"{Value}.";
        return topic.StartsWith(prefix, StringComparison.Ordinal) && topic.Length > prefix.Length;
    }

    /// <summary>
    /// 按字典序比较两个 <see cref="NamespaceId"/> 实例，用于确定性的集合排序与快照输出。
    /// </summary>
    /// <param name="other">要比较的另一个命名空间标识。</param>
    /// <returns>标准字典序比较整数结果。</returns>
    public int CompareTo(NamespaceId other) => string.CompareOrdinal(Value, other.Value);

    /// <summary>
    /// 返回底层命名空间字符串表示。
    /// </summary>
    /// <returns>若未初始化返回 <c>"&lt;uninitialized&gt;"</c>，否则返回 <see cref="Value"/>。</returns>
    public override string ToString() => IsValid ? Value : "<uninitialized>";

    private static string ValidateAndNormalize(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new ArgumentException("命名空间标识不能为空白字符串。", nameof(raw));
        }

        var trimmed = raw.Trim();
        if (!NamespacePattern().IsMatch(trimmed))
        {
            throw new ArgumentException(
                $"非法的命名空间标识 '{raw}'：必须以小写字母开头，仅含 [a-z0-9_]，且长度在 2~32 字符之间。",
                nameof(raw));
        }

        return trimmed;
    }

    [GeneratedRegex("^[a-z][a-z0-9_]{1,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex NamespacePattern();
}
