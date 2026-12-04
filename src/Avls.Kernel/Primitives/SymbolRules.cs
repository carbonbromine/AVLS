// ============================================================================
// 模块分层：Layer 0 - Primitives (Avls.Kernel.Primitives)
// 文件职责：集中实现 NamespaceId 与 SymbolName 共享的纯 ASCII 分段名称校验规则，
//           不涉及保留字、权限、归属权或外部配置扩展点。
// ============================================================================

using System.Diagnostics.CodeAnalysis;

namespace Avls.Kernel.Primitives;

internal static class SymbolRules
{
    internal const int MaxLength = 128;

    internal const string UninitializedDisplay = "<uninitialized>";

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
