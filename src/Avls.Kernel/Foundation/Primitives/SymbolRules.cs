// ============================================================================
// 模块分层：K0 - Foundation.Primitives（Avls.Kernel.Foundation.Primitives）
// 文件职责：集中实现 NamespaceId、SymbolName 与 RuntimeId 共享的纯 ASCII 分段名称
//           校验规则，不涉及保留字、权限、归属权或外部配置扩展点。
// ============================================================================

using System.Diagnostics.CodeAnalysis;

namespace Avls.Kernel.Foundation.Primitives;

internal static class SymbolRules
{
    /// <summary>符号文本允许的最大 ASCII 字符长度。</summary>
    internal const int MaxLength = 128;

    /// <summary>未初始化符号值的诊断文本表示。</summary>
    internal const string UninitializedDisplay = "<uninitialized>";

    /// <summary>
    /// 校验字符串是否满足 <c>segment ('.' segment)*</c> 纯 ASCII 文法。
    /// </summary>
    internal static bool IsValid([NotNullWhen(true)] string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxLength)
        {
            return false;
        }

        var expectSegmentStart = true;

        foreach (var ch in value)
        {
            if (expectSegmentStart)
            {
                if (!IsAsciiLowerLetter(ch))
                {
                    return false;
                }

                expectSegmentStart = false;
            }
            else if (ch == '.')
            {
                expectSegmentStart = true;
            }
            else if (!IsAsciiSegmentContinuation(ch))
            {
                return false;
            }
        }

        return !expectSegmentStart;
    }

    /// <summary>
    /// 校验符号文本并在非法时抛出带参数名的明确异常。
    /// </summary>
    internal static string Validate(string value, string paramName, string typeName)
    {
        ArgumentNullException.ThrowIfNull(value, paramName);

        if (!IsValid(value))
        {
            throw new ArgumentException(
                $"Invalid {typeName}: value must be 1-{MaxLength} ASCII characters matching 'segment(.segment)*' where each segment matches '[a-z][a-z0-9_-]*'.",
                paramName);
        }

        return value;
    }

    private static bool IsAsciiLowerLetter(char ch) => ch is >= 'a' and <= 'z';

    private static bool IsAsciiSegmentContinuation(char ch) =>
        ch is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-';
}
