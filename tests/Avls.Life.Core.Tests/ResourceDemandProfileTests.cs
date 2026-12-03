// ============================================================================
// 模块分层：A0 领域契约测试层 - 有限 profile 边界 (Avls.Life.Core.Tests)
// 文件职责：验证 None/Light/Moderate/Heavy/Full 固定映射、五维 0..100 整数边界、
//           前景需求标记以及 profile 只暴露不可变需求、不暴露分配结果。
// ============================================================================

using Avls.Life.Core.Profiles;

namespace Avls.Life.Core.Tests;

/// <summary>
/// 针对 <see cref="ResourceDemandLevel"/> 与 <see cref="ResourceDemandProfile"/> 的确定性边界测试。
/// </summary>
public sealed class ResourceDemandProfileTests
{
    /// <summary>
    /// 验证五个语义档位固定映射为 0/10/30/60/100，避免浮点魔法值。
    /// </summary>
    [Fact]
    public void ResourceDemandLevels_ShouldMapToFixedIntegerScale()
    {
        Assert.Equal(0, (int)ResourceDemandLevel.None);
        Assert.Equal(10, (int)ResourceDemandLevel.Light);
        Assert.Equal(30, (int)ResourceDemandLevel.Moderate);
        Assert.Equal(60, (int)ResourceDemandLevel.Heavy);
        Assert.Equal(100, (int)ResourceDemandLevel.Full);
    }

    /// <summary>
    /// 验证有限档位构造 profile 时逐维映射，且前景需求只作为布尔需求保存。
    /// </summary>
    [Fact]
    public void Profile_ShouldMapFromFiniteLevels()
    {
        var profile = ResourceDemandProfile.FromLevels(
            ResourceDemandLevel.None,
            ResourceDemandLevel.Light,
            ResourceDemandLevel.Moderate,
            ResourceDemandLevel.Heavy,
            ResourceDemandLevel.Full,
            requiresForeground: true);

        Assert.Equal(0, profile.Executive);
        Assert.Equal(10, profile.Visual);
        Assert.Equal(30, profile.Auditory);
        Assert.Equal(60, profile.Verbal);
        Assert.Equal(100, profile.Motor);
        Assert.True(profile.RequiresForeground);
    }

    /// <summary>
    /// 验证五个维度各自接受闭区间端点 0 与 100，越界值直接拒绝而不静默钳制。
    /// </summary>
    [Fact]
    public void Profile_ShouldAcceptBoundariesAndRejectOutOfRangeDemands()
    {
        var atZero = new ResourceDemandProfile(0, 0, 0, 0, 0, requiresForeground: false);
        var atHundred = new ResourceDemandProfile(100, 100, 100, 100, 100, requiresForeground: true);

        Assert.Equal(0, atZero.Executive);
        Assert.Equal(100, atHundred.Motor);

        Assert.Throws<ArgumentOutOfRangeException>(() => new ResourceDemandProfile(-1, 0, 0, 0, 0, false));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ResourceDemandProfile(0, -1, 0, 0, 0, false));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ResourceDemandProfile(0, 0, -1, 0, 0, false));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ResourceDemandProfile(0, 0, 0, -1, 0, false));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ResourceDemandProfile(0, 0, 0, 0, -1, false));

        Assert.Throws<ArgumentOutOfRangeException>(() => new ResourceDemandProfile(101, 0, 0, 0, 0, false));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ResourceDemandProfile(0, 101, 0, 0, 0, false));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ResourceDemandProfile(0, 0, 101, 0, 0, false));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ResourceDemandProfile(0, 0, 0, 101, 0, false));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ResourceDemandProfile(0, 0, 0, 0, 101, false));
    }

    /// <summary>
    /// 验证从有限档位构造时拒绝未定义枚举值，避免外部强转绕过档位约束。
    /// </summary>
    [Fact]
    public void Profile_ShouldRejectUndefinedFiniteLevels()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ResourceDemandProfile.FromLevels(
            (ResourceDemandLevel)11,
            ResourceDemandLevel.None,
            ResourceDemandLevel.None,
            ResourceDemandLevel.None,
            ResourceDemandLevel.None,
            false));

        Assert.Throws<ArgumentOutOfRangeException>(() => ResourceDemandProfile.FromLevels(
            ResourceDemandLevel.None,
            ResourceDemandLevel.None,
            ResourceDemandLevel.None,
            ResourceDemandLevel.None,
            (ResourceDemandLevel)11,
            false));
    }

    /// <summary>
    /// 验证 profile 只暴露五个需求维度与前景需求，不含容量、分配、刷新或集合字段。
    /// </summary>
    [Fact]
    public void Profile_ShouldOnlyExposeImmutableDemands()
    {
        var profileType = typeof(ResourceDemandProfile);
        var properties = profileType.GetProperties();

        Assert.True(profileType.IsSealed);
        Assert.Equal(6, properties.Length);
        Assert.Contains(properties, property => property.Name == "Executive");
        Assert.Contains(properties, property => property.Name == "Visual");
        Assert.Contains(properties, property => property.Name == "Auditory");
        Assert.Contains(properties, property => property.Name == "Verbal");
        Assert.Contains(properties, property => property.Name == "Motor");
        Assert.Contains(properties, property => property.Name == "RequiresForeground");

        foreach (var property in properties)
        {
            Assert.False(property.SetMethod is { IsPublic: true });
            Assert.True(property.PropertyType == typeof(int) || property.PropertyType == typeof(bool));
        }

        Assert.DoesNotContain(properties, property =>
            property.Name.Contains("Capacity", StringComparison.Ordinal) ||
            property.Name.Contains("Allocation", StringComparison.Ordinal));
    }

    /// <summary>
    /// 验证相同需求产生值相等且哈希一致的 profile，便于确定性快照比较。
    /// </summary>
    [Fact]
    public void Profile_ShouldBeDeterministicValueObject()
    {
        var first = new ResourceDemandProfile(80, 65, 5, 55, 25, true);
        var second = new ResourceDemandProfile(80, 65, 5, 55, 25, true);

        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
        Assert.NotEqual(first, new ResourceDemandProfile(80, 65, 5, 55, 25, false));
    }
}
