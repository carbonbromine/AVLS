// ============================================================================
// 模块分层：Layer 0 - Primitives 验收测试 (Avls.Kernel.Tests)
// 文件职责：独立验证 SymbolName 的命名文法合法性（P03）、默认与构造失败语义（P04）、
//           相等/哈希/Ordinal 排序契约（P05）及文化环境独立性（P06）。
// ============================================================================

using System.Globalization;
using Avls.Kernel.Primitives;

namespace Avls.Kernel.Tests.Primitives;

/// <summary>
/// 针对 <see cref="SymbolName"/> 的独立契约与边界验收测试。
/// </summary>
public sealed class SymbolNameTests
{
    /// <summary>
    /// 提供符合命名文法的合法符号名测试数据。
    /// </summary>
    public static TheoryData<string> ValidValues() => new()
    {
        "a",
        "z",
        "a.b",
        "device.power-1",
        "x_y",
        "kernel",
        "system",
        "update-baseline",
        "coding.foreground",
        "executive",
        "complete",
        "s-",
        "s_",
        "s--t",
        "s__t",
        string.Concat(Enumerable.Repeat("a.", 63)) + "a",
        string.Concat(Enumerable.Repeat("a.", 63)) + "ab",
        new string('z', 128),
    };

    /// <summary>
    /// 提供不符合命名文法或长度越界的非法非 null 字符串测试数据。
    /// </summary>
    public static TheoryData<string> InvalidValues() => new()
    {
        "",
        " ",
        "   ",
        " a",
        "a ",
        "a b",
        "\ta",
        "A",
        "Ab",
        "a.B",
        "COMPLETE",
        "café",
        "中文",
        "a\u0131",
        "\u0130",
        "a\u0301",
        "\uFF41",
        "a\u0661",
        "0",
        "1a",
        "12345",
        "_a",
        "-a",
        ".",
        ".a",
        "a.",
        "a..b",
        "a...b",
        "a.1b",
        "a._b",
        "a.-b",
        "a\n",
        "a\r",
        "a\r\n",
        "a\nb",
        "a\0",
        "a\0b",
        "\0",
        "a:b",
        "a/b",
        "a\\b",
        "a*b",
        "a+b",
        "a@b",
        string.Concat(Enumerable.Repeat("a.", 64)),
        string.Concat(Enumerable.Repeat("a.", 64)) + "a",
        new string('z', 129),
    };

    /// <summary>
    /// P03：验证所有合法字符串均可通过构造函数与 <see cref="SymbolName.TryParse"/> 原样保留。
    /// </summary>
    /// <param name="raw">合法的原始 ASCII 符号名字符串。</param>
    [Theory]
    [MemberData(nameof(ValidValues))]
    public void ValidInput_ConstructsAndParsesWithoutModification(string raw)
    {
        var constructed = new SymbolName(raw);
        Assert.True(constructed.IsValid);
        Assert.Equal(raw, constructed.Value);
        Assert.Equal(raw, constructed.ToString());

        var ok = SymbolName.TryParse(raw, out var parsed);
        Assert.True(ok);
        Assert.True(parsed.IsValid);
        Assert.Equal(raw, parsed.Value);
        Assert.Equal(raw, parsed.ToString());
        Assert.Equal(constructed, parsed);
    }

    /// <summary>
    /// P03/P04：验证所有非法非 null 字符串在构造时抛出精确的 <see cref="ArgumentException"/>，
    /// 且 <see cref="SymbolName.TryParse"/> 返回 <see langword="false"/> 并将输出重置为 <see langword="default"/>。
    /// </summary>
    /// <param name="raw">非法的非 null 字符串。</param>
    [Theory]
    [MemberData(nameof(InvalidValues))]
    public void InvalidInput_ThrowsArgumentExceptionAndTryParseOutputsDefault(string raw)
    {
        var ex = Assert.Throws<ArgumentException>(() => new SymbolName(raw));
        Assert.IsType<ArgumentException>(ex);
        Assert.Equal("value", ex.ParamName);

        var parsed = new SymbolName("seed");
        var ok = SymbolName.TryParse(raw, out parsed);
        Assert.False(ok);
        Assert.Equal(default, parsed);
        Assert.False(parsed.IsValid);
    }

    /// <summary>
    /// P04：验证传入 <see langword="null"/> 时构造函数抛出 <see cref="ArgumentNullException"/>，
    /// <see cref="SymbolName.TryParse"/> 返回 <see langword="false"/> 且输出默认值。
    /// </summary>
    [Fact]
    public void NullInput_ThrowsArgumentNullExceptionAndTryParseReturnsFalse()
    {
        var ex = Assert.Throws<ArgumentNullException>(() => new SymbolName(null!));
        Assert.Equal("value", ex.ParamName);

        var parsed = new SymbolName("seed");
        var ok = SymbolName.TryParse(null, out parsed);
        Assert.False(ok);
        Assert.Equal(default, parsed);
        Assert.False(parsed.IsValid);
    }

    /// <summary>
    /// P04：验证未初始化默认值（<c>default</c> 与无参构造）的 <see cref="SymbolName.IsValid"/>、
    /// <see cref="SymbolName.Value"/> 与 <see cref="SymbolName.ToString"/> 契约。
    /// </summary>
    [Fact]
    public void DefaultValue_IsInvalidThrowsOnValueAndHasFixedDiagnosticString()
    {
        SymbolName fromDefault = default;
        var fromCtor = new SymbolName();

        Assert.False(fromDefault.IsValid);
        Assert.False(fromCtor.IsValid);
        Assert.Equal("<uninitialized>", fromDefault.ToString());
        Assert.Equal("<uninitialized>", fromCtor.ToString());
        Assert.Throws<InvalidOperationException>(() => _ = fromDefault.Value);
        Assert.Throws<InvalidOperationException>(() => _ = fromCtor.Value);
        Assert.Equal(fromDefault, fromCtor);
        Assert.True(fromDefault == fromCtor);
        Assert.False(fromDefault != fromCtor);
    }

    /// <summary>
    /// P05：验证值相等性、哈希一致性、字典/集合查找、跨类型不等价以及 <c>with { }</c> 拷贝保持不变量。
    /// </summary>
    [Fact]
    public void EqualityAndHashing_WorkForValidAndDefaultValues()
    {
        var a1 = new SymbolName("update-baseline");
        var a2 = new SymbolName("update-baseline");
        var aCopy = a1 with { };
        var b = new SymbolName("complete");
        SymbolName uninit1 = default;
        SymbolName uninit2 = default;

        Assert.True(a1 == a2);
        Assert.False(a1 != a2);
        Assert.True(a1.Equals(a2));
        Assert.True(a1.Equals((object)a2));
        Assert.Equal(a1.GetHashCode(), a2.GetHashCode());
        Assert.Equal(a1, aCopy);

        Assert.False(a1 == b);
        Assert.True(a1 != b);
        Assert.False(a1.Equals(null));
        Assert.False(a1.Equals((object)new NamespaceId("update-baseline")));

        Assert.True(uninit1 == uninit2);
        Assert.False(uninit1 == a1);
        Assert.Equal(uninit1.GetHashCode(), uninit2.GetHashCode());

        var dict = new Dictionary<SymbolName, int>
        {
            [uninit1] = 0,
            [a1] = 1,
            [b] = 2,
        };
        Assert.Equal(0, dict[uninit2]);
        Assert.Equal(1, dict[a2]);
        Assert.Equal(2, dict[b]);

        var set = new HashSet<SymbolName> { uninit1, uninit2, a1, a2, b };
        Assert.Equal(3, set.Count);
    }

    /// <summary>
    /// P05：验证 <see cref="SymbolName.CompareTo"/> 的 Ordinal 全序性，且默认值排在所有有效值之前。
    /// </summary>
    [Fact]
    public void CompareTo_UsesOrdinalOrderWithDefaultFirst()
    {
        var items = new[]
        {
            new SymbolName("b"),
            new SymbolName("a_b"),
            new SymbolName("a.b"),
            new SymbolName("a-b"),
            new SymbolName("a0"),
            new SymbolName("a"),
            default,
        };

        Array.Sort(items);

        Assert.Equal(
            new[]
            {
                default,
                new SymbolName("a"),
                new SymbolName("a-b"),
                new SymbolName("a.b"),
                new SymbolName("a0"),
                new SymbolName("a_b"),
                new SymbolName("b"),
            },
            items);

        Assert.Equal(0, default(SymbolName).CompareTo(default));
        for (var i = 0; i < items.Length; i++)
        {
            Assert.Equal(0, items[i].CompareTo(items[i]));
            for (var j = i + 1; j < items.Length; j++)
            {
                Assert.True(items[i].CompareTo(items[j]) < 0);
                Assert.True(items[j].CompareTo(items[i]) > 0);
            }
        }
    }

    /// <summary>
    /// P06：验证在多种文化环境下解析、相等比较与排序结果完全一致，并在 <c>finally</c> 中恢复原文化。
    /// </summary>
    /// <param name="cultureName">待测试的文化名称。</param>
    [Theory]
    [InlineData("en-US")]
    [InlineData("tr-TR")]
    [InlineData("sv-SE")]
    [InlineData("fr-FR")]
    public void Operations_AreCultureIndependent(string cultureName)
    {
        var previousCulture = CultureInfo.CurrentCulture;
        var previousUiCulture = CultureInfo.CurrentUICulture;

        try
        {
            var culture = CultureInfo.GetCultureInfo(cultureName);
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;

            Assert.True(SymbolName.TryParse("item.index", out var s1));
            Assert.True(SymbolName.TryParse("item.index", out var s2));
            Assert.False(SymbolName.TryParse("item.Index", out _));
            Assert.False(SymbolName.TryParse("item.\u0131ndex", out _));
            Assert.False(SymbolName.TryParse("item.\u0130ndex", out _));
            Assert.Equal(s1, s2);
            Assert.Equal(0, s1.CompareTo(s2));
            Assert.True(new SymbolName("a-b").CompareTo(new SymbolName("a.b")) < 0);
            Assert.True(new SymbolName("a.b").CompareTo(new SymbolName("a_b")) < 0);
            Assert.True(new SymbolName("i").CompareTo(new SymbolName("j")) < 0);
            Assert.Equal("item.index", s1.ToString());
            Assert.Equal("<uninitialized>", default(SymbolName).ToString());
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }
}
