// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：验证可选顺序无法确定时只退回复合分类，两个建议中的任一个都不能直接执行。
// ============================================================================

using Avls.Life.Conductor;
using Avls.Life.Dm;
using static Avls.Life.Mind.Tests.ModelQueue;

namespace Avls.Life.Mind.Tests;

/// <summary>顺序是附加的信息。主分类必须有效，放弃附加信息不能获得任何行动许可。</summary>
public sealed class CompoundDecisionTests
{
    private const string Many = """{"kind":"multiple","pick":0}""";
    private const string Incomplete = """{"first":1,"then":0}""";

    /// <summary>在同一范围内补正一次后仍没有两个互异的选项，交还给角色重新考虑。</summary>
    /// <param name="answer">第二次给出的不成对建议。</param>
    /// <returns>独立复合分类保留，没有新活动。</returns>
    [Theory]
    [InlineData(Incomplete)]
    [InlineData("""{"first":0,"then":2}""")]
    [InlineData("""{"first":2,"then":2}""")]
    public async Task NeitherStepIsAuthorized(string answer)
    {
        await using var r = await Rig.Start(semantic: true);
        await r.Send(Rig.Signal());
        await r.Send(Rig.Signal(topic: "b") with { Options = [new("use", "other", "移一下")] });
        var actor = new ModelQueue(Note("我还要想想"), Plain("我想碰一下再移一下"));
        var dm = new ModelQueue(Check(Many), Plain(Many), Plain(Incomplete), Plain(answer));
        await using var session = new MindSession(r.App, new PlanningCharacter(actor),
            new InterpretingAgent(dm, keepUnordered: true));
        var decision = await session.ThinkAsync();
        Assert.Equal("Committed", decision.Status);
        Assert.Equal("Compound", r.Review.Stage);
        Assert.Equal(4, dm.Seen.Count);
        Assert.Equal(2, actor.Seen.Count);
        await r.At();
        Assert.Equal(0, r.Count);
        Assert.Equal(0, r.Review.OperationKey);
    }

    /// <summary>附加字段、非整数、超范围与不完整的对象仍然被拒绝，不降格为合法建议。</summary>
    /// <param name="answer">不符合协议的第二份回答。</param>
    /// <returns>报错，保留原分类输入，不生成新的提议。</returns>
    [Theory]
    [InlineData("""{"first":1,"then":3}""")]
    [InlineData("""{"first":2,"then":-1}""")]
    [InlineData("""{"first":1,"then":1,"command":"a"}""")]
    [InlineData("""{"first":1,"then":0.5}""")]
    [InlineData("""{"first":1}""")]
    [InlineData("""{"first":1,"first":2,"then":0}""")]
    [InlineData("not json")]
    public async Task InvalidDataStillFails(string answer)
    {
        var dm = new ModelQueue(Check(Many), Plain(Many), Plain(Incomplete), Plain(answer));
        var agent = new InterpretingAgent(dm, keepUnordered: true);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            agent.InterpretAsync(new("当轮原话", false, [new("甲", false), new("乙", false)]), default));
        Assert.Equal(4, dm.Seen.Count);
    }

    /// <summary>明确的先后关系以及合法的两个零仍保留原始含义。</summary>
    /// <param name="first">第一项建议。</param>
    /// <param name="then">第二项建议。</param>
    /// <returns>只接受通过原协议的完整关系。</returns>
    [Theory]
    [InlineData(2, 1)]
    [InlineData(0, 0)]
    public async Task ValidPairsStayVerbatim(int first, int then)
    {
        var answer = System.Text.Json.JsonSerializer.Serialize(new { first, then });
        var dm = new ModelQueue(Check(Many), Plain(Many), Plain(Incomplete), Plain(answer));
        var result = await new InterpretingAgent(dm, keepUnordered: true)
            .InterpretAsync(new("当轮原话", false, [new("甲", false), new("乙", false)]), default);
        Assert.Equal(MeaningInterpreter.Refine(new("multiple", 0), answer, 2), result);
    }
}
