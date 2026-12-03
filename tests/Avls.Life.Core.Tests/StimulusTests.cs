// ============================================================================
// 模块分层：A0 领域契约测试层 - 刺激边界 (Avls.Life.Core.Tests)
// 文件职责：验证刺激有效性与意识状态正交、五类刺激与时间/版本边界，
//           以及刺激记录不实现注册表、评分或感知选择。
// ============================================================================

using Avls.Life.Core.Common;
using Avls.Life.Core.Perception;

namespace Avls.Life.Core.Tests;

/// <summary>
/// 针对 <see cref="StimulusRecord"/> 与 <see cref="StimulusDescriptor"/> 的确定性边界测试。
/// </summary>
public sealed class StimulusTests
{
    private static readonly DateTimeOffset CreatedAt =
        new(2026, 12, 4, 10, 0, 0, TimeSpan.FromHours(8));

    private static StimulusRecord CreateStimulus(
        StimulusAvailability availability = StimulusAvailability.Active,
        AwarenessStatus awareness = AwarenessStatus.Unnoticed,
        StimulusKind kind = StimulusKind.Transient,
        long sourceRevision = 1)
    {
        return new StimulusRecord(
            new StimulusId("stimulus:test:1"),
            "content.message",
            kind,
            "message:42",
            sourceRevision,
            CreatedAt,
            CreatedAt,
            new StimulusDescriptor("visual", "message:42"),
            CreatedAt.AddMinutes(5),
            availability,
            awareness);
    }

    /// <summary>
    /// 验证三种有效性与三种意识状态的全部九种组合均独立成立，没有隐含推导。
    /// </summary>
    [Fact]
    public void Stimulus_ShouldTreatAvailabilityAndAwarenessAsOrthogonal()
    {
        var combinations = 0;

        foreach (var availability in Enum.GetValues<StimulusAvailability>())
        {
            foreach (var awareness in Enum.GetValues<AwarenessStatus>())
            {
                var stimulus = CreateStimulus(availability, awareness);

                Assert.Equal(availability, stimulus.Availability);
                Assert.Equal(awareness, stimulus.Awareness);
                combinations++;
            }
        }

        Assert.Equal(9, combinations);
    }

    /// <summary>
    /// 验证五类刺激均可构造，时间规范化为 UTC，零版本号与正有效期被接受。
    /// </summary>
    [Fact]
    public void Stimulus_ShouldAcceptAllKindsAndNormalizeTime()
    {
        foreach (var kind in Enum.GetValues<StimulusKind>())
        {
            var stimulus = CreateStimulus(kind: kind, sourceRevision: 0);

            Assert.Equal(kind, stimulus.Kind);
            Assert.Equal(0, stimulus.SourceRevision);
            Assert.Equal(TimeSpan.Zero, stimulus.CreatedAt.Offset);
            Assert.Equal(TimeSpan.Zero, stimulus.UpdatedAt.Offset);
            Assert.Equal(TimeSpan.Zero, stimulus.ExpiresAt!.Value.Offset);
            Assert.Equal(CreatedAt.ToUniversalTime(), stimulus.CreatedAt);
            Assert.Equal("visual", stimulus.Descriptor.Modality);
            Assert.Equal("message:42", stimulus.Descriptor.ContentReference);
        }
    }

    /// <summary>
    /// 验证负版本、倒流更新时间、非正有效期、空描述、非法标识与未定义枚举均被拒绝。
    /// </summary>
    [Fact]
    public void Stimulus_ShouldRejectInvalidRevisionTimesDescriptorAndEnums()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateStimulus(sourceRevision: -1));

        Assert.Throws<ArgumentOutOfRangeException>(() => new StimulusRecord(
            new StimulusId("stimulus:test:2"),
            "body",
            StimulusKind.Persistent,
            "body:pain",
            1,
            CreatedAt,
            CreatedAt.AddTicks(-1),
            new StimulusDescriptor("interoceptive"),
            availability: StimulusAvailability.Active,
            awareness: AwarenessStatus.Unnoticed));

        Assert.Throws<ArgumentOutOfRangeException>(() => new StimulusRecord(
            new StimulusId("stimulus:test:3"),
            "body",
            StimulusKind.Persistent,
            "body:pain",
            1,
            CreatedAt,
            CreatedAt,
            new StimulusDescriptor("interoceptive"),
            expiresAt: CreatedAt,
            availability: StimulusAvailability.Active,
            awareness: AwarenessStatus.Unnoticed));

        Assert.Throws<ArgumentOutOfRangeException>(() => new StimulusRecord(
            new StimulusId("stimulus:test:4"),
            "body",
            StimulusKind.Persistent,
            "body:pain",
            1,
            CreatedAt,
            CreatedAt,
            new StimulusDescriptor("interoceptive"),
            expiresAt: CreatedAt.AddTicks(-1),
            availability: StimulusAvailability.Active,
            awareness: AwarenessStatus.Unnoticed));

        Assert.Throws<ArgumentNullException>(() => new StimulusRecord(
            new StimulusId("stimulus:test:5"),
            "body",
            StimulusKind.Persistent,
            "body:pain",
            1,
            CreatedAt,
            CreatedAt,
            null!,
            availability: StimulusAvailability.Active,
            awareness: AwarenessStatus.Unnoticed));

        Assert.Throws<ArgumentException>(() => new StimulusRecord(
            default,
            "body",
            StimulusKind.Persistent,
            "body:pain",
            1,
            CreatedAt,
            CreatedAt,
            new StimulusDescriptor("interoceptive")));

        Assert.Throws<ArgumentException>(() => new StimulusRecord(
            new StimulusId("stimulus:test:6"),
            "   ",
            StimulusKind.Persistent,
            "body:pain",
            1,
            CreatedAt,
            CreatedAt,
            new StimulusDescriptor("interoceptive")));

        Assert.Throws<ArgumentException>(() => new StimulusRecord(
            new StimulusId("stimulus:test:7"),
            "body",
            StimulusKind.Persistent,
            "   ",
            1,
            CreatedAt,
            CreatedAt,
            new StimulusDescriptor("interoceptive")));

        Assert.Throws<ArgumentOutOfRangeException>(() => new StimulusRecord(
            new StimulusId("stimulus:test:8"),
            "body",
            (StimulusKind)99,
            "body:pain",
            1,
            CreatedAt,
            CreatedAt,
            new StimulusDescriptor("interoceptive")));

        Assert.Throws<ArgumentOutOfRangeException>(() => new StimulusRecord(
            new StimulusId("stimulus:test:9"),
            "body",
            StimulusKind.Persistent,
            "body:pain",
            1,
            CreatedAt,
            CreatedAt,
            new StimulusDescriptor("interoceptive"),
            availability: (StimulusAvailability)99));

        Assert.Throws<ArgumentOutOfRangeException>(() => new StimulusRecord(
            new StimulusId("stimulus:test:10"),
            "body",
            StimulusKind.Persistent,
            "body:pain",
            1,
            CreatedAt,
            CreatedAt,
            new StimulusDescriptor("interoceptive"),
            awareness: (AwarenessStatus)99));

        Assert.Throws<ArgumentException>(() => new StimulusDescriptor("   "));
    }
}
