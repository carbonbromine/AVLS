// ============================================================================
// 模块分层：A0 生活领域纯数据契约层 - 内部校验守卫 (Avls.Life.Core.Common)
// 文件职责：集中实现稳定标识、必填文本、UTC 时间与 0..100 整数需求的构造期校验，
//           保证所有领域记录在创建时即拒绝空白、越界与未定义枚举值。
// ============================================================================

namespace Avls.Life.Core.Common;

/// <summary>
/// 领域记录内部共享的构造期校验守卫；不对外暴露，不持有任何状态。
/// </summary>
internal static class DomainGuard
{
    /// <summary>
    /// 校验稳定标识文本：非空、非纯空白、无首尾空白、无控制字符。
    /// </summary>
    /// <param name="value">待校验的原始标识文本。</param>
    /// <param name="paramName">抛出异常时回传的参数名。</param>
    /// <returns>原样保留的合法标识文本，不做静默修剪以免改变对象身份。</returns>
    /// <exception cref="ArgumentException">当标识为空白、含首尾空白或控制字符时抛出。</exception>
    internal static string RequireStableId(string? value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("稳定标识不能为空白字符串。", paramName);
        }

        if (!string.Equals(value, value.Trim(), StringComparison.Ordinal))
        {
            throw new ArgumentException("稳定标识不能包含首尾空白字符。", paramName);
        }

        foreach (var character in value)
        {
            if (char.IsControl(character))
            {
                throw new ArgumentException("稳定标识不能包含控制字符。", paramName);
            }
        }

        return value;
    }

    /// <summary>
    /// 校验必填文本并去除首尾空白；允许中间空格。
    /// </summary>
    /// <param name="value">待校验文本。</param>
    /// <param name="paramName">抛出异常时回传的参数名。</param>
    /// <returns>去除首尾空白后的非空文本。</returns>
    /// <exception cref="ArgumentException">当文本为空白字符串时抛出。</exception>
    internal static string RequireText(string? value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("必填文本不能为空白字符串。", paramName);
        }

        return value.Trim();
    }

    /// <summary>
    /// 将可选文本规范化为去空白文本；空白输入返回 <see langword="null"/>。
    /// </summary>
    /// <param name="value">可选原始文本。</param>
    /// <returns>去空白后的文本；输入为空白时返回 <see langword="null"/>。</returns>
    internal static string? OptionalText(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// 将逻辑时间规范化为 UTC 偏移零，保证同一瞬时在不同入参偏移下可确定性比较。
    /// </summary>
    /// <param name="value">带任意偏移的逻辑时间。</param>
    /// <returns>UTC 偏移为零的同一瞬时。</returns>
    internal static DateTimeOffset NormalizeUtc(DateTimeOffset value) => value.ToUniversalTime();

    /// <summary>
    /// 将可选逻辑时间规范化为 UTC 偏移零；<see langword="null"/> 原样返回。
    /// </summary>
    /// <param name="value">可选的带偏移逻辑时间。</param>
    /// <returns>UTC 偏移为零的同一瞬时；输入为空时返回 <see langword="null"/>。</returns>
    internal static DateTimeOffset? NormalizeUtc(DateTimeOffset? value) => value?.ToUniversalTime();

    /// <summary>
    /// 校验资源需求档位数值落在闭区间 <c>[0, 100]</c>。
    /// </summary>
    /// <param name="value">待校验的整数需求值。</param>
    /// <param name="paramName">抛出异常时回传的参数名。</param>
    /// <returns>原样返回的合法需求值。</returns>
    /// <exception cref="ArgumentOutOfRangeException">当数值小于 <c>0</c> 或大于 <c>100</c> 时抛出。</exception>
    internal static int RequireDemand(int value, string paramName)
    {
        if (value is < 0 or > 100)
        {
            throw new ArgumentOutOfRangeException(paramName, value, "资源需求必须落在闭区间 [0, 100] 内。");
        }

        return value;
    }

    /// <summary>
    /// 校验版本号等非负整数。
    /// </summary>
    /// <param name="value">待校验的整数。</param>
    /// <param name="paramName">抛出异常时回传的参数名。</param>
    /// <returns>原样返回的非负整数。</returns>
    /// <exception cref="ArgumentOutOfRangeException">当数值小于 <c>0</c> 时抛出。</exception>
    internal static long RequireNonNegative(long value, string paramName)
    {
        if (value < 0)
        {
            throw new ArgumentOutOfRangeException(paramName, value, "版本号或计数必须大于等于 0。");
        }

        return value;
    }

    /// <summary>
    /// 校验枚举值确实属于其声明集合，拒绝外部强转产生的未定义状态。
    /// </summary>
    /// <typeparam name="TEnum">待校验的枚举类型。</typeparam>
    /// <param name="value">待校验的枚举值。</param>
    /// <param name="paramName">抛出异常时回传的参数名。</param>
    /// <exception cref="ArgumentOutOfRangeException">当枚举值未定义时抛出。</exception>
    internal static void RequireDefined<TEnum>(TEnum value, string paramName)
        where TEnum : struct, Enum
    {
        if (!Enum.IsDefined(value))
        {
            throw new ArgumentOutOfRangeException(paramName, value, $"未定义的 {typeof(TEnum).Name} 枚举值。");
        }
    }
}
