// ============================================================================
// 模块分层：Layer 0 - Primitives 验收测试 (Avls.Kernel.Tests)
// 文件职责：验证 Revision 的默认值语义（P04）、相等/哈希/排序（P05）、
//           文化无关格式化（P06）以及非负范围边界与无递增算术约束（P08）。
// ============================================================================

using System.Globalization;
using Avls.Kernel.Primitives;

namespace Avls.Kernel.Tests.Primitives;

/// <summary>
/// 针对 <see cref="Revision"/> 的契约与边界验收测试。
/// </summary>
public sealed class RevisionTests
{
    /// <summary>
    /// P04/P08：验证 <c>default(Revision)</c> 与 <see cref="Revision.Zero"/> 等价且值为 0。
    /// </summary>
    [Fact]
    public void Default_EqualsZero()
    {
        Revision fromDefault = default;
        var fromCtor = new Revision();
        var fromZero = new Revision(0);

        Assert.Equal(0L, fromDefault.Value);
        Assert.Equal(0L, Revision.Zero.Value);
        Assert.Equal(Revision.Zero, fromDefault);
        Assert.Equal(Revision.Zero, fromCtor);
        Assert.Equal(Revision.Zero, fromZero);
        Assert.Equal("0", Revision.Zero.ToString());
    }

    /// <summary>
    /// P08：验证 0 至 <see cref="long.MaxValue"/> 范围内的合法版本号均可构造。
    /// </summary>
    /// <param name="value">合法的非负版本号。</param>
    [Theory]
    [InlineData(0L)]
    [InlineData(1L)]
    [InlineData(42L)]
    [InlineData(long.MaxValue - 1)]
    [InlineData(long.MaxValue)]
    public void Constructor_AcceptsNonNegativeValues(long value)
    {
        var revision = new Revision(value);
        Assert.Equal(value, revision.Value);
        Assert.Equal(value.ToString(CultureInfo.InvariantCulture), revision.ToString());
    }

    /// <summary>
    /// P08：验证负值构造抛出 <see cref="ArgumentOutOfRangeException"/>。
    /// </summary>
    /// <param name="value">非法的负版本号。</param>
    [Theory]
    [InlineData(-1L)]
    [InlineData(-2L)]
    [InlineData(-1000L)]
    [InlineData(long.MinValue + 1)]
    [InlineData(long.MinValue)]
    public void Constructor_RejectsNegativeValues(long value)
    {
        var ex = Assert.Throws<ArgumentOutOfRangeException>(() => new Revision(value));
        Assert.Equal("value", ex.ParamName);
        Assert.Equal(value, ex.ActualValue);
    }

    /// <summary>
    /// P05/P08：验证相等性、哈希、字典/集合查找、<see cref="Revision.CompareTo"/> 与四个关系运算符在含极值时不溢出且完全一致。
    /// </summary>
    [Fact]
    public void EqualityHashingAndOrdering_AreConsistentAcrossExtremes()
    {
        var ordered = new[]
        {
            Revision.Zero,
            new Revision(1),
            new Revision(2),
            new Revision(1_000_000),
            new Revision(long.MaxValue - 1),
            new Revision(long.MaxValue),
        };

        var shuffled = Enumerable.Reverse(ordered).ToArray();
        Array.Sort(shuffled);
        Assert.Equal(ordered, shuffled);

        for (var i = 0; i < ordered.Length; i++)
        {
            var same = new Revision(ordered[i].Value);
            var copy = ordered[i] with { };
            Assert.True(ordered[i] == same);
            Assert.False(ordered[i] != same);
            Assert.True(ordered[i].Equals(same));
            Assert.True(ordered[i].Equals((object)same));
            Assert.Equal(ordered[i], copy);
            Assert.Equal(ordered[i].GetHashCode(), same.GetHashCode());
            Assert.Equal(0, ordered[i].CompareTo(same));
            Assert.False(ordered[i] < same);
            Assert.True(ordered[i] <= same);
            Assert.False(ordered[i] > same);
            Assert.True(ordered[i] >= same);

            for (var j = i + 1; j < ordered.Length; j++)
            {
                Assert.True(ordered[i].CompareTo(ordered[j]) < 0);
                Assert.True(ordered[j].CompareTo(ordered[i]) > 0);
                Assert.True(ordered[i] < ordered[j]);
                Assert.True(ordered[i] <= ordered[j]);
                Assert.False(ordered[i] > ordered[j]);
                Assert.False(ordered[i] >= ordered[j]);
                Assert.False(ordered[i] == ordered[j]);
                Assert.True(ordered[i] != ordered[j]);
            }
        }

        Assert.False(Revision.Zero.Equals(null));
        Assert.False(Revision.Zero.Equals((object)LogicalInstant.Zero));

        var set = new HashSet<Revision>(ordered) { new Revision(0), new Revision(long.MaxValue) };
        Assert.Equal(ordered.Length, set.Count);

        var dict = ordered.Select((value, index) => (value, index)).ToDictionary(x => x.value, x => x.index);
        Assert.Equal(0, dict[default]);
        Assert.Equal(ordered.Length - 1, dict[new Revision(long.MaxValue)]);
    }

    /// <summary>
    /// P06：验证 <see cref="Revision.ToString"/> 在多种文化下均输出 InvariantCulture 十进制整数。
    /// </summary>
    /// <param name="cultureName">待测试的文化名称。</param>
    [Theory]
    [InlineData("en-US")]
    [InlineData("tr-TR")]
    [InlineData("sv-SE")]
    [InlineData("ar-SA")]
    public void ToString_UsesInvariantCultureDecimalFormat(string cultureName)
    {
        var previousCulture = CultureInfo.CurrentCulture;
        var previousUiCulture = CultureInfo.CurrentUICulture;

        try
        {
            var culture = CultureInfo.GetCultureInfo(cultureName);
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;

            Assert.Equal("0", Revision.Zero.ToString());
            Assert.Equal("1234567", new Revision(1_234_567).ToString());
            Assert.Equal("9223372036854775807", new Revision(long.MaxValue).ToString());
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }
}
