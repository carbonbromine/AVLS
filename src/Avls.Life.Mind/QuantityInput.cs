// ============================================================================
// 模块分层：Domain / Mind（Avls.Life.Mind）
// 文件职责：把机会需要的单个正数量和精度声明为数据，为独立解释与提供者复核提供同一个无损读法。
// ============================================================================

using System.Globalization;

namespace Avls.Life.Mind;

/// <summary>单个数量的输入约束。引语内可以包含约定的单位，不从混合叙述中挑数字。</summary>
/// <param name="Unit">自然语言单位。</param>
/// <param name="Decimals">允许的小数位数，零到四位。</param>
/// <param name="Maximum">能接受的最大值，以最小计量单位计。</param>
public sealed record QuantityInput(string Unit, int Decimals, int Maximum)
{
    internal bool Valid() => Unit is { Length: > 0 and <= 6 } && Unit.All(char.IsLetter) &&
        Decimals is >= 0 and <= 4 && Maximum > 0;

    private int Scale() => Decimals switch { 0 => 1, 1 => 10, 2 => 100, 3 => 1000, _ => 10000 };

    /// <summary>只接受本人报出的完整正十进制数，不四舍五入、不接受指数或多选值。</summary>
    /// <param name="text">本人引语。</param>
    /// <returns>最小单位的整数，无法无损读取时为零。</returns>
    public int Read(string? text)
    {
        if (!Valid() || text is not { Length: > 0 and <= 24 }) return 0;
        string value = text.EndsWith(Unit, StringComparison.Ordinal) ? text[..^Unit.Length] : text;
        int dot = value.IndexOf('.');
        int fraction = value.Length - dot - 1;
        if (value.Length is 0 or > 16 || value.Any(c => c != '.' && !char.IsAsciiDigit(c)) ||
            dot == 0 || dot > 0 && (fraction == 0 || fraction > Decimals) ||
            !decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal amount))
            return 0;
        decimal scaled = amount * Scale();
        return scaled > 0 && scaled <= Maximum ? (int)scaled : 0;
    }

    /// <summary>向本人说明当前做法的输入方式。无默认值，也不生成代为确认的提案。</summary>
    /// <param name="phrase">本人刚看到的做法。</param>
    /// <returns>简短的自然语言修正提示。</returns>
    public string Guidance(string phrase)
    {
        string maximum = ((decimal)Maximum / Scale()).ToString(CultureInfo.InvariantCulture);
        return FormattableString.Invariant($"还没办成。要是仍想“{phrase}”，就照这句说，后面加「」只填一个正数，单位{Unit}，最多{Decimals}位小数，不超过{maximum}{Unit}。一般交谈可以另说。");
    }
}
