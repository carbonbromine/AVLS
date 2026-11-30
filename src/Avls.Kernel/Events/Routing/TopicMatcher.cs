// ============================================================================
// 模块分层：Layer 2 - 盲盒路由与意图总线实现层 (Avls.Kernel.Events.Routing)
// 文件职责：提供事件主题与匿名意图主题的模式合法性校验及零分配通配符匹配算法 (TopicMatcher)。
//           支持全局通配 "*"、层级前缀通配 "<prefix>.*" 与多段精确主题匹配。
// 并发与边界设计说明：
//   1. 纯无状态静态工具类，所有方法均为可重入、无锁线程安全的纯函数。
//   2. 热路径 IsMatch 基于 ReadOnlySpan<char> 与 StringComparison.Ordinal 实现零堆内存分配比对。
//   3. 前缀通配严格要求带点号边界（如 "kernel.span.*" 转为前缀 "kernel.span." 且要求后缀非空），
//      彻底杜绝 "kernel.span.*" 误匹配父级自身 "kernel.span" 或同前缀异名命名空间 "kernel.spanner.x"。
// ============================================================================

namespace Avls.Kernel.Events.Routing;

/// <summary>
/// 提供微内核事件路由主题与订阅模式（Pattern）的语法校验及零分配匹配工具。
/// </summary>
/// <remarks>
/// <para>支持的三种合法订阅模式语法：</para>
/// <list type="bullet">
///   <item><description>全局通配符：<c>"*"</c>，匹配任意非空白主题。</description></item>
///   <item><description>层级前缀通配符：<c>"&lt;prefix&gt;.*"</c>（如 <c>"health.*"</c>、<c>"kernel.span.*"</c>），其中前缀非空、不以点号起止、不含连续双点号且不含额外星号。</description></item>
///   <item><description>精确层级主题：<c>"&lt;segment1&gt;.&lt;segment2&gt;[...]"</c>（如 <c>"health.fever"</c>），不含星号、不以点号起止、不含连续双点号且至少包含一个点号分隔符。</description></item>
/// </list>
/// </remarks>
public static class TopicMatcher
{
    /// <summary>
    /// 严格校验给定的订阅或拦截主题匹配模式是否符合微内核路由语法规范。
    /// </summary>
    /// <param name="pattern">待校验的主题匹配模式字符串（校验前会自动去除首尾空白）。</param>
    /// <exception cref="ArgumentException">
    /// 当 <paramref name="pattern"/> 为 <see langword="null"/>、全空白字符串，或违反点分层级与通配符位置约束
    /// （如单段无点号主题 <c>"health"</c>、中间通配 <c>"a.*.b"</c>、粘连星号 <c>"health*"</c>、首尾点号 <c>".a"</c> 或连续点号 <c>"a..b"</c>）时抛出。
    /// </exception>
    public static void ValidatePattern(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            throw new ArgumentException("主题匹配模式不能为空白字符串或 null。", nameof(pattern));
        }

        ReadOnlySpan<char> trimmed = pattern.AsSpan().Trim();

        // 1. 全局通配模式 "*" 合法
        if (trimmed.Equals("*", StringComparison.Ordinal))
        {
            return;
        }

        // 2. 层级前缀通配模式 "<prefix>.*"
        if (trimmed.EndsWith(".*", StringComparison.Ordinal))
        {
            ReadOnlySpan<char> prefix = trimmed[..^2];
            if (prefix.IsEmpty)
            {
                throw new ArgumentException(
                    $"非法的主题前缀通配模式 '{pattern}'：'.*' 之前的前缀不能为空。",
                    nameof(pattern));
            }

            if (prefix[0] == '.' || prefix[^1] == '.')
            {
                throw new ArgumentException(
                    $"非法的主题前缀通配模式 '{pattern}'：前缀不能以 '.' 开头或结尾。",
                    nameof(pattern));
            }

            if (prefix.Contains("..", StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"非法的主题前缀通配模式 '{pattern}'：前缀中不能包含空层级 '..'。",
                    nameof(pattern));
            }

            if (prefix.Contains('*'))
            {
                throw new ArgumentException(
                    $"非法的主题前缀通配模式 '{pattern}'：前缀中禁止包含额外的通配符 '*'。",
                    nameof(pattern));
            }

            return;
        }

        // 3. 非 "*" 且不以 ".*" 结尾，但仍包含 '*' 的一切形式（如 "a.*.b"、"health*"、"*a"）一律非法
        if (trimmed.Contains('*'))
        {
            throw new ArgumentException(
                $"非法的主题通配模式 '{pattern}'：通配符 '*' 仅允许作为全局 '*' 或末尾层级 '.*' 使用。",
                nameof(pattern));
        }

        // 4. 精确主题模式：不能以 '.' 开头或结尾，不能包含 ".."，且至少包含一个 '.'
        if (trimmed[0] == '.' || trimmed[^1] == '.')
        {
            throw new ArgumentException(
                $"非法的精确主题模式 '{pattern}'：主题不能以 '.' 开头或结尾。",
                nameof(pattern));
        }

        if (trimmed.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"非法的精确主题模式 '{pattern}'：主题不能包含连续点号 '..'。",
                nameof(pattern));
        }

        if (!trimmed.Contains('.'))
        {
            throw new ArgumentException(
                $"非法的精确主题模式 '{pattern}'：精确主题必须至少包含一个层级分隔点 '.'（例如 'health.fever'）。",
                nameof(pattern));
        }
    }

    /// <summary>
    /// 使用零内存分配的序号字符切片比较，判断目标主题是否命中指定的路由模式。
    /// </summary>
    /// <param name="pattern">路由订阅模式（如 <c>"*"</c>、<c>"kernel.span.*"</c> 或 <c>"health.fever"</c>）。</param>
    /// <param name="topic">实际发布的事件或意图主题字符串（如 <c>"kernel.span.started"</c>）。</param>
    /// <returns>若模式与主题均非空白且按微内核层级边界规则匹配成功则返回 <see langword="true"/>，否则返回 <see langword="false"/>。</returns>
    public static bool IsMatch(string pattern, string topic)
    {
        if (string.IsNullOrWhiteSpace(pattern) || string.IsNullOrWhiteSpace(topic))
        {
            return false;
        }

        ReadOnlySpan<char> patternSpan = pattern.AsSpan().Trim();
        ReadOnlySpan<char> topicSpan = topic.AsSpan().Trim();

        // 1. 全局通配 "*"
        if (patternSpan.Equals("*", StringComparison.Ordinal))
        {
            return true;
        }

        // 2. 层级前缀通配 "<prefix>.*"（长度必须大于 2，确保带点前缀至少含 "<char>."）
        if (patternSpan.Length > 2 && patternSpan.EndsWith(".*", StringComparison.Ordinal))
        {
            ReadOnlySpan<char> prefix = patternSpan[..^2];
            if (prefix[0] == '.' || prefix[^1] == '.' || prefix.Contains('*') || prefix.Contains("..", StringComparison.Ordinal))
            {
                return false;
            }

            // 取带末尾点号的前缀（例如 "kernel.span.*" -> "kernel.span."），强制层级边界对齐且后缀非空
            ReadOnlySpan<char> prefixWithDot = patternSpan[..^1];
            return topicSpan.StartsWith(prefixWithDot, StringComparison.Ordinal)
                   && topicSpan.Length > prefixWithDot.Length;
        }

        // 3. 精确匹配（若含未通过前缀规则的非法 '*' 则绝不按字面量星号误匹配）
        if (patternSpan.Contains('*'))
        {
            return false;
        }

        return topicSpan.Equals(patternSpan, StringComparison.Ordinal);
    }
}
