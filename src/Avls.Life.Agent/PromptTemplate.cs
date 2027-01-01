// ============================================================================
// 模块分层：Domain / Agent（Avls.Life.Agent）
// 文件职责：将调用方声明的模板编译成有界的文字和命名槽，不依赖角色、语言模板或业务协议。
// ============================================================================

using System.Text;

namespace Avls.Life.Agent;

/// <summary>只支持双花括号命名槽的纯文本模板。结构由受信调用方提供，填入的值永不再次解释。</summary>
/// <remarks>构造后不可变，可跨请求复用。没有表达式求值、反射、文件读取或在全局登记模板的能力。</remarks>
public sealed class PromptTemplate
{
    private readonly record struct Part(string Text, bool Slot);
    private readonly Part[] _parts;
    private readonly int _limit;

    /// <summary>编译一份有限模板。允许重复使用同名槽，未知槽在填充时拒绝。</summary>
    /// <param name="pattern">受信的固定文字和如 {{name}} 的槽名。系统源文件的换行统一为换行符。</param>
    /// <param name="maxCharacters">渲染后字符上限，最多六万五千五百三十六个代码单元。</param>
    /// <exception cref="InvalidDataException">模板为空、过长、槽非法、未闭合或项目过多。</exception>
    public PromptTemplate(string pattern, int maxCharacters = 6500)
    {
        if (string.IsNullOrEmpty(pattern) || pattern.Length > 16_384 || maxCharacters is <= 0 or > 65_536)
            throw new InvalidDataException("模板或输出长度限制无效。");
        string source = pattern.ReplaceLineEndings("\n");
        _limit = maxCharacters;
        var parts = new List<Part>();
        int offset = 0;
        while (offset < source.Length)
        {
            int start = source.IndexOf("{{", offset, StringComparison.Ordinal);
            if (start < 0) { parts.Add(new(source[offset..], false)); break; }
            if (start > offset) parts.Add(new(source[offset..start], false));
            int end = source.IndexOf("}}", start + 2, StringComparison.Ordinal);
            if (end < 0) throw new InvalidDataException("命名槽未闭合。");
            string key = source[(start + 2)..end];
            if (key.Length is < 1 or > 64 || !key.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') || parts.Count >= 128)
                throw new InvalidDataException("命名槽名称或数量非法。");
            parts.Add(new(key, true));
            offset = end + 2;
        }
        _parts = [.. parts];
    }

    /// <summary>逐段拷贝调用者允许的字段。不会泄露未被引用的额外数据，也不会截断末尾要求。</summary>
    /// <param name="values">仅含本次可见字段的字典，值允许包含原始换行或看起来像另一段模板的文字。</param>
    /// <returns>长度通过检查的一份完整文字。</returns>
    /// <exception cref="InvalidDataException">缺少必需值、值为空引用或结果超过本次上限。</exception>
    public string Render(IReadOnlyDictionary<string, string> values)
    {
        var result = new StringBuilder();
        foreach (var part in _parts)
        {
            string? text = part.Slot ? values.GetValueOrDefault(part.Text) : part.Text;
            if (text is null || text.Length > _limit - result.Length)
                throw new InvalidDataException("模板字段不完整或渲染结果超出限制。");
            result.Append(text);
        }
        return result.ToString();
    }
}
