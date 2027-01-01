// ============================================================================
// 模块分层：Test / Mind（Avls.Life.Mind.Tests）
// 文件职责：验证个人配置依赖、装配期限制、旧版关闭语义和查询隔离。
// ============================================================================

using System.Text.Json;
using Avls.Framework;
using Avls.Life.Conductor;
using static Avls.Life.Mind.Tests.ModelQueue;
using static Avls.Life.Mind.Tests.IdentityRig;

using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;

/// <summary>拒绝无法解释或可能重复记账的个人配置。</summary>
public sealed class IdentityBoundaryTests
{
    private static void Reject(RecordedProfile p)
    {
        var e = Assert.Throws<ArgumentException>(() => new RecordedMindPlugin([new("probe", "a", 100, ["use", "try"])],
            "probe", "我是我。", profile: p));
        Assert.Equal("profile", e.ParamName);
    }

    /// <summary>非法范围和不能跨观察期核验的配置需要在启动时显式拒绝。</summary>
    /// <param name="memory">保留窗口。</param>
    /// <param name="agreement">印证期数。</param>
    /// <param name="influence">经验采纳比例。</param>
    /// <param name="style">尝新起点。</param>
    [Theory]
    [InlineData(2, 2, 80, 0)]
    [InlineData(91, 2, 80, 0)]
    [InlineData(3, 4, 80, 0)]
    [InlineData(7, 1, 80, 0)]
    [InlineData(7, 6, 80, 0)]
    [InlineData(7, 2, -1, 0)]
    [InlineData(7, 2, 101, 0)]
    [InlineData(7, 2, 80, -13)]
    [InlineData(7, 2, 80, 13)]
    public void RejectsMalformedPolicy(int memory, int agreement, int influence, int style) =>
        Reject(Pair(new(memory, agreement, influence, style)));

    /// <summary>共享方向允许多种需要，一种需要不能在同一次选择时为多个方向重复投票。</summary>
    [Fact]
    public void RejectsUnownedAndOverlappingValues()
    {
        Reject(Pair() with { Reflection = null });
        var a = new PersonalValue("a", "保留一点余地", ["alpha"]);
        PersonalValue[][] malformed =
        [
            [], [a with { Needs = [] }], [a with { Needs = ["z"] }],
            [a, a with { Needs = ["beta"] }], [a, a with { Key = "b" }], [a with { Needs = ["alpha", "alpha"] }],
            [a with { Key = "" }], [a with { Key = "a b" }], [a with { Wish = " 应该" }],
            [a with { Wish = new string('甲', 33) }], [a with { Wish = "爱\n好" }],
            [a with { Anchor = 13 }], [a with { Anchor = -13 }]
        ];
        foreach (var v in malformed) Reject(Pair(new(Values: v)));
        // 外部记录可能带空元素或漏填关联。走真实反序列化边界验证装配，无需伪造非空引用。
        foreach (string json in new[] { "[null]", """[{"Key":"a","Wish":"留有余地","Needs":null}]""" })
            Reject(Pair(new(Values: Assert.IsType<PersonalValue[]>(JsonSerializer.Deserialize<PersonalValue[]>(json)))));
    }

    /// <summary>只在工具提议不完整时提供字段组合说明。第二次仍有矛盾时，不接受工具结果也不擅自清空目标。</summary>
    /// <param name="noSteps">首次提出空步骤新建，或提出附带目标的保留请求。</param>
    /// <param name="fixedIt">模型是否真正更正了第二次请求。</param>
    /// <returns>检查原始纠错消息与补正次数，未通过的草稿不进入个人状态。</returns>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task EditsAreCorrectedByTheRoleAndNeverSilentlyCoerced(bool noSteps, bool fixedIt)
    {
        var first = Note("未保存的文字", noSteps ? "start" : "keep", "一个设想");
        var second = Note("只留提醒", "keep", fixedIt ? "" : "原目标");
        var role = new ModelQueue(first, Tool("arrange", second.Calls[0].Arguments, "two"), Plain("先等等"));
        var view = new RoleView("我有自己的打算。", "看见两条路。", "", "", "", ["甲", "乙"],
            "", "", "", "", "empty", null) { Prompts = MindPrompts.ExplicitPlanFields };
        var result = new PlanningCharacter(role).DecideAsync(view, false, default);
        if (fixedIt)
        {
            var saved = (await result).Note!;
            Assert.Equal(("keep", "", "只留提醒"), (saved.Edit, saved.Goal, saved.Memo));
            Assert.Empty(saved.Steps);
        }
        else await Assert.ThrowsAsync<InvalidDataException>(() => result);
        Assert.Equal(fixedIt ? 3 : 2, role.Seen.Count);
        string feedback = role.Seen[1].History[0].Answers[0];
        Assert.Contains("goal=\"\" 和 steps=[]", feedback);
        Assert.DoesNotContain("未保存的文字", feedback);
        Assert.Equal(MindPrompts.Default.Instruction, view.Prompts.Instruction);
    }

    /// <summary>旧配置不生成自我概念和证据。只观察组保留原计划、原始心境与角色看到的全部文字。</summary>
    /// <returns>比较连续两天选择后的实际体验，排除隐藏的反馈。</returns>
    [Fact]
    public async Task DisabledHasNoStateAndZeroInfluenceDoesNotChangeTheRole()
    {
        await using var legacy = await Two(Pair() with { Identity = null });
        await using var observer = await Two(Pair(new(Influence: 0)));
        for (int i = 1; i <= 4; i++)
        {
            await legacy.At(i * Day);
            await observer.At(i * Day);
            var x = await legacy.Offer(i);
            var y = await observer.Offer(i);
            Assert.Equal(x.Text, y.Text);
            Assert.Equal(legacy.Agenda.Steps, observer.Agenda.Steps);
            Assert.Equal(legacy.LastFocus.Feeling, observer.LastFocus.Feeling);
            await legacy.Perform(Path("try", i).Phrase);
            await observer.Perform(Path("try", i).Phrase);
        }
        Assert.Empty(legacy.Person().Positions);
        Assert.Empty(legacy.Person().Recent);
        Assert.Null(legacy.Person().Last);
        Assert.Null(legacy.Person().Current);
        Assert.True(observer.Axis().Core > 0);
        Assert.Equal(0, observer.Axis().Applied);
    }
}
