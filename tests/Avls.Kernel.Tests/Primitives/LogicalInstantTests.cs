// ============================================================================
// 模块分层：Layer 0 - Primitives 验收测试 (Avls.Kernel.Tests)
// 文件职责：验证 LogicalInstant 的默认值语义（P04）、相等/哈希/排序（P05）、
//           文化无关格式化（P06）以及 100ns 单位、关系运算符与全部强制溢出反例（P07）。
// ============================================================================

using System.Globalization;
using Avls.Kernel.Primitives;

namespace Avls.Kernel.Tests.Primitives;

/// <summary>
/// 针对 <see cref="LogicalInstant"/> 的契约、算术与极值反例测试。
/// </summary>
public sealed class LogicalInstantTests
{
    /// <summary>
    /// P04：验证 <c>default(LogicalInstant)</c> 与 <see cref="LogicalInstant.Zero"/> 等价且刻度为 0。
    /// </summary>
    [Fact]
    public void Default_EqualsZero()
    {
        LogicalInstant fromDefault = default;
        var fromCtor = new LogicalInstant();
        var fromZeroTicks = new LogicalInstant(0);

        Assert.Equal(0L, fromDefault.Ticks);
        Assert.Equal(0L, LogicalInstant.Zero.Ticks);
        Assert.Equal(LogicalInstant.Zero, fromDefault);
        Assert.Equal(LogicalInstant.Zero, fromCtor);
        Assert.Equal(LogicalInstant.Zero, fromZeroTicks);
        Assert.Equal("0", LogicalInstant.Zero.ToString());
    }

    /// <summary>
    /// P07：验证正负与极值刻度均可构造并保持精确的 100ns 单位（与 <see cref="TimeSpan.Ticks"/> 一致）。
    /// </summary>
    /// <param name="ticks">待构造的刻度值。</param>
    [Theory]
    [InlineData(long.MinValue)]
    [InlineData(-10_000_000L)]
    [InlineData(-1L)]
    [InlineData(0L)]
    [InlineData(1L)]
    [InlineData(10_000_000L)]
    [InlineData(long.MaxValue)]
    public void Constructor_AcceptsFullSignedInt64Range(long ticks)
    {
        var instant = new LogicalInstant(ticks);
        Assert.Equal(ticks, instant.Ticks);
        Assert.Equal(ticks.ToString(CultureInfo.InvariantCulture), instant.ToString());
    }

    /// <summary>
    /// P07：验证 100 纳秒单位对齐与常规正/负/零时间间隔的加减和求差运算。
    /// </summary>
    [Fact]
    public void Arithmetic_Supports100nsUnitAndSignedDurations()
    {
        Assert.Equal(new LogicalInstant(1), LogicalInstant.Zero + TimeSpan.FromTicks(1));
        Assert.Equal(new LogicalInstant(10), LogicalInstant.Zero + TimeSpan.FromMicroseconds(1));
        Assert.Equal(new LogicalInstant(10_000_000), LogicalInstant.Zero + TimeSpan.FromSeconds(1));

        var start = new LogicalInstant(-50);
        Assert.Equal(new LogicalInstant(-20), start + TimeSpan.FromTicks(30));
        Assert.Equal(new LogicalInstant(-80), start + TimeSpan.FromTicks(-30));
        Assert.Equal(start, start + TimeSpan.Zero);

        Assert.Equal(new LogicalInstant(-80), start - TimeSpan.FromTicks(30));
        Assert.Equal(new LogicalInstant(-20), start - TimeSpan.FromTicks(-30));
        Assert.Equal(start, start - TimeSpan.Zero);

        Assert.Equal(TimeSpan.FromTicks(-5), new LogicalInstant(5) - new LogicalInstant(10));
        Assert.Equal(TimeSpan.FromTicks(5), new LogicalInstant(10) - new LogicalInstant(5));
        Assert.Equal(TimeSpan.Zero, start - start);
    }

    /// <summary>
    /// P07（6.1 强制反例）：验证所有规定的时间极值合法运算与溢出异常。
    /// </summary>
    [Fact]
    public void MandatoryExtremeCounterexamples_EnforceExactCheckedSemantics()
    {
        // 1. new LogicalInstant(long.MaxValue) + TimeSpan.FromTicks(1) -> OverflowException
        Assert.Throws<OverflowException>(() => _ = new LogicalInstant(long.MaxValue) + TimeSpan.FromTicks(1));

        // 2. new LogicalInstant(long.MinValue) - TimeSpan.FromTicks(1) -> OverflowException
        Assert.Throws<OverflowException>(() => _ = new LogicalInstant(long.MinValue) - TimeSpan.FromTicks(1));

        // 3. new LogicalInstant(long.MaxValue) - new LogicalInstant(long.MinValue) -> OverflowException
        Assert.Throws<OverflowException>(() => _ = new LogicalInstant(long.MaxValue) - new LogicalInstant(long.MinValue));

        // 4. new LogicalInstant(long.MinValue) - new LogicalInstant(long.MaxValue) -> OverflowException
        Assert.Throws<OverflowException>(() => _ = new LogicalInstant(long.MinValue) - new LogicalInstant(long.MaxValue));

        // 5. new LogicalInstant(long.MinValue) - TimeSpan.MinValue -> LogicalInstant.Zero
        Assert.Equal(LogicalInstant.Zero, new LogicalInstant(long.MinValue) - TimeSpan.MinValue);

        // 6. LogicalInstant.Zero + TimeSpan.MinValue -> long.MinValue 刻度
        Assert.Equal(new LogicalInstant(long.MinValue), LogicalInstant.Zero + TimeSpan.MinValue);

        // 7. LogicalInstant.Zero - TimeSpan.MinValue -> OverflowException
        Assert.Throws<OverflowException>(() => _ = LogicalInstant.Zero - TimeSpan.MinValue);

        // 8. new LogicalInstant(5) - new LogicalInstant(10) -> TimeSpan.FromTicks(-5)
        Assert.Equal(TimeSpan.FromTicks(-5), new LogicalInstant(5) - new LogicalInstant(10));
    }

    /// <summary>
    /// P07：验证其他相邻极值边界的合法与溢出行为。
    /// </summary>
    [Fact]
    public void AdditionalExtremeBoundaries_BehaveWithoutTruncationOrWraparound()
    {
        Assert.Equal(new LogicalInstant(long.MaxValue), new LogicalInstant(-1) - TimeSpan.MinValue);
        Assert.Equal(new LogicalInstant(-1), new LogicalInstant(long.MaxValue) + TimeSpan.MinValue);
        Assert.Equal(TimeSpan.MaxValue, new LogicalInstant(-1) - new LogicalInstant(long.MinValue));
        Assert.Equal(TimeSpan.MinValue, new LogicalInstant(long.MinValue) - LogicalInstant.Zero);

        Assert.Throws<OverflowException>(() => _ = new LogicalInstant(long.MinValue) + TimeSpan.FromTicks(-1));
        Assert.Throws<OverflowException>(() => _ = new LogicalInstant(long.MaxValue) - TimeSpan.FromTicks(-1));
        Assert.Throws<OverflowException>(() => _ = LogicalInstant.Zero - new LogicalInstant(long.MinValue));
        Assert.Throws<OverflowException>(() => _ = new LogicalInstant(1) - TimeSpan.MinValue);
    }

    /// <summary>
    /// P07：验证即使调用方处于显式 <c>unchecked</c> 上下文中，加法、减法与差值溢出仍会抛出 <see cref="OverflowException"/>。
    /// </summary>
    [Fact]
    public void Overflow_StillThrowsInsideCallerUncheckedContext()
    {
        Assert.Throws<OverflowException>(() =>
        {
            unchecked
            {
                _ = new LogicalInstant(long.MaxValue) + TimeSpan.FromTicks(1);
            }
        });

        Assert.Throws<OverflowException>(() =>
        {
            unchecked
            {
                _ = new LogicalInstant(long.MinValue) - TimeSpan.FromTicks(1);
            }
        });

        Assert.Throws<OverflowException>(() =>
        {
            unchecked
            {
                _ = LogicalInstant.Zero - TimeSpan.MinValue;
            }
        });

        Assert.Throws<OverflowException>(() =>
        {
            unchecked
            {
                _ = new LogicalInstant(long.MaxValue) - new LogicalInstant(long.MinValue);
            }
        });
    }

    /// <summary>
    /// P05/P07：验证相等性、哈希、字典/集合查找、<see cref="LogicalInstant.CompareTo"/> 与四个关系运算符在含极值时完全一致。
    /// </summary>
    [Fact]
    public void EqualityHashingAndOrdering_AreConsistentAcrossExtremes()
    {
        var ordered = new[]
        {
            new LogicalInstant(long.MinValue),
            new LogicalInstant(-10),
            new LogicalInstant(-1),
            LogicalInstant.Zero,
            new LogicalInstant(1),
            new LogicalInstant(10),
            new LogicalInstant(long.MaxValue),
        };

        var shuffled = Enumerable.Reverse(ordered).ToArray();
        Array.Sort(shuffled);
        Assert.Equal(ordered, shuffled);

        for (var i = 0; i < ordered.Length; i++)
        {
            var same = new LogicalInstant(ordered[i].Ticks);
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

        Assert.False(LogicalInstant.Zero.Equals(null));
        Assert.False(LogicalInstant.Zero.Equals((object)Revision.Zero));

        var dict = ordered.Select((value, index) => (value, index)).ToDictionary(x => x.value, x => x.index);
        Assert.Equal(ordered.Length, dict.Count);
        Assert.Equal(0, dict[new LogicalInstant(long.MinValue)]);
        Assert.Equal(ordered.Length - 1, dict[new LogicalInstant(long.MaxValue)]);
    }

    /// <summary>
    /// P06：验证 <see cref="LogicalInstant.ToString"/> 在多种文化下均输出 ASCII InvariantCulture 十进制整数（无单位、无千分位、ASCII 负号）。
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

            Assert.Equal("-9223372036854775808", new LogicalInstant(long.MinValue).ToString());
            Assert.Equal("-1234567", new LogicalInstant(-1_234_567).ToString());
            Assert.Equal("0", LogicalInstant.Zero.ToString());
            Assert.Equal("1234567", new LogicalInstant(1_234_567).ToString());
            Assert.Equal("9223372036854775807", new LogicalInstant(long.MaxValue).ToString());
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }
}
