// ============================================================================
// 模块分层：Layer 0 - Primitives 验收测试 (Avls.Kernel.Tests)
// 文件职责：独立验证 NamespaceId 的命名文法合法性（P03）、默认与构造失败语义（P04）、
//           相等/哈希/Ordinal 排序契约（P05）及文化环境独立性（P06）。
// ============================================================================

using System.Globalization;
using Avls.Kernel.Primitives;

namespace Avls.Kernel.Tests.Primitives;

/// <summary>
/// 针对 <see cref="NamespaceId"/> 的独立契约与边界验收测试。
/// </summary>
public sealed class NamespaceIdTests
{
    /// <summary>
    /// 提供符合命名文法的合法命名空间测试数据。
    /// </summary>
    public static TheoryData<string> ValidValues() => new()
    {
        "a",
        "z",
        "a.b",
        "a.b.c",
        "device.power-1",
        "x_y",
        "kernel",
        "system",
        "a-",
        "a_",
        "a--b",
        "a__b",
        "a0.b9.c_1-2",
        string.Concat(Enumerable.Repeat("a.", 63)) + "a",
        string.Concat(Enumerable.Repeat("a.", 63)) + "ab",
        new string('a', 128),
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
        "KERNEL",
        "café",
        "中文",
        "a\u0131",
        "\u0130",
        "a\u0301",
        "\uFF41",
        "a\u0661",
        "0",
        "1a",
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
        new string('a', 129),
    };

    /// <summary>
    /// P03：验证所有合法字符串均可通过构造函数与 <see cref="NamespaceId.TryParse"/> 原样保留。
    /// </summary>
    /// <param name="raw">合法的原始 ASCII 命名空间字符串。</param>
    [Theory]
    [MemberData(nameof(ValidValues))]
    public void ValidInput_ConstructsAndParsesWithoutModification(string raw)
    {
        var constructed = new NamespaceId(raw);
        Assert.True(constructed.IsValid);
        Assert.Equal(raw, constructed.Value);
        Assert.Equal(raw, constructed.ToString());

        var ok = NamespaceId.TryParse(raw, out var parsed);
        Assert.True(ok);
        Assert.True(parsed.IsValid);
        Assert.Equal(raw, parsed.Value);
        Assert.Equal(raw, parsed.ToString());
        Assert.Equal(constructed, parsed);
    }

    /// <summary>
    /// P03/P04：验证所有非法非 null 字符串在构造时抛出精确的 <see cref="ArgumentException"/>，
    /// 且 <see cref="NamespaceId.TryParse"/> 返回 <see langword="false"/> 并将输出重置为 <see langword="default"/>。
    /// </summary>
    /// <param name="raw">非法的非 null 字符串。</param>
    [Theory]
    [MemberData(nameof(InvalidValues))]
    public void InvalidInput_ThrowsArgumentExceptionAndTryParseOutputsDefault(string raw)
    {
        var ex = Assert.Throws<ArgumentException>(() => new NamespaceId(raw));
        Assert.IsType<ArgumentException>(ex);
        Assert.Equal("value", ex.ParamName);

        var parsed = new NamespaceId("seed");
        var ok = NamespaceId.TryParse(raw, out parsed);
        Assert.False(ok);
        Assert.Equal(default, parsed);
        Assert.False(parsed.IsValid);
    }

    /// <summary>
    /// P04：验证传入 <see langword="null"/> 时构造函数抛出 <see cref="ArgumentNullException"/>，
    /// <see cref="NamespaceId.TryParse"/> 返回 <see langword="false"/> 且输出默认值。
    /// </summary>
    [Fact]
    public void NullInput_ThrowsArgumentNullExceptionAndTryParseReturnsFalse()
    {
        var ex = Assert.Throws<ArgumentNullException>(() => new NamespaceId(null!));
        Assert.Equal("value", ex.ParamName);

        var parsed = new NamespaceId("seed");
        var ok = NamespaceId.TryParse(null, out parsed);
        Assert.False(ok);
        Assert.Equal(default, parsed);
        Assert.False(parsed.IsValid);
    }

    /// <summary>
    /// P04：验证未初始化默认值（<c>default</c> 与无参构造）的 <see cref="NamespaceId.IsValid"/>、
    /// <see cref="NamespaceId.Value"/> 与 <see cref="NamespaceId.ToString"/> 契约。
    /// </summary>
    [Fact]
    public void DefaultValue_IsInvalidThrowsOnValueAndHasFixedDiagnosticString()
    {
        NamespaceId fromDefault = default;
        var fromCtor = new NamespaceId();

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
        var a1 = new NamespaceId("device.power-1");
        var a2 = new NamespaceId("device.power-1");
        var aCopy = a1 with { };
        var b = new NamespaceId("device.power-2");
        NamespaceId uninit1 = default;
        NamespaceId uninit2 = default;

        Assert.True(a1 == a2);
        Assert.False(a1 != a2);
        Assert.True(a1.Equals(a2));
        Assert.True(a1.Equals((object)a2));
        Assert.Equal(a1.GetHashCode(), a2.GetHashCode());
        Assert.Equal(a1, aCopy);

        Assert.False(a1 == b);
        Assert.True(a1 != b);
        Assert.False(a1.Equals(null));
        Assert.False(a1.Equals((object)new SymbolName("device.power-1")));

        Assert.True(uninit1 == uninit2);
        Assert.False(uninit1 == a1);
        Assert.Equal(uninit1.GetHashCode(), uninit2.GetHashCode());

        var dict = new Dictionary<NamespaceId, int>
        {
            [uninit1] = 0,
            [a1] = 1,
            [b] = 2,
        };
        Assert.Equal(0, dict[uninit2]);
        Assert.Equal(1, dict[a2]);
        Assert.Equal(2, dict[b]);

        var set = new HashSet<NamespaceId> { uninit1, uninit2, a1, a2, b };
        Assert.Equal(3, set.Count);
    }

    /// <summary>
    /// P05：验证 <see cref="NamespaceId.CompareTo"/> 的 Ordinal 全序性，且默认值排在所有有效值之前。
    /// </summary>
    [Fact]
    public void CompareTo_UsesOrdinalOrderWithDefaultFirst()
    {
        var items = new[]
        {
            new NamespaceId("b"),
            new NamespaceId("a_b"),
            new NamespaceId("a.b"),
            new NamespaceId("a-b"),
            new NamespaceId("a0"),
            new NamespaceId("a"),
            default,
        };

        Array.Sort(items);

        Assert.Equal(
            new[]
            {
                default,
                new NamespaceId("a"),
                new NamespaceId("a-b"),
                new NamespaceId("a.b"),
                new NamespaceId("a0"),
                new NamespaceId("a_b"),
                new NamespaceId("b"),
            },
            items);

        Assert.Equal(0, default(NamespaceId).CompareTo(default));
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

            Assert.True(NamespaceId.TryParse("file.id", out var id1));
            Assert.True(NamespaceId.TryParse("file.id", out var id2));
            Assert.False(NamespaceId.TryParse("file.Id", out _));
            Assert.False(NamespaceId.TryParse("file.\u0131d", out _));
            Assert.False(NamespaceId.TryParse("file.\u0130d", out _));
            Assert.Equal(id1, id2);
            Assert.Equal(0, id1.CompareTo(id2));
            Assert.True(new NamespaceId("a-b").CompareTo(new NamespaceId("a.b")) < 0);
            Assert.True(new NamespaceId("a.b").CompareTo(new NamespaceId("a_b")) < 0);
            Assert.True(new NamespaceId("i").CompareTo(new NamespaceId("j")) < 0);
            Assert.Equal("file.id", id1.ToString());
            Assert.Equal("<uninitialized>", default(NamespaceId).ToString());
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }
}
