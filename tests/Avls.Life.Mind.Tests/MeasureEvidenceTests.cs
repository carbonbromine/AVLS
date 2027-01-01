// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：以独立计量端口核对版本、身份、权限、回滚、未见条件、真实反馈与多次消费。
// ============================================================================

using Avls.Framework;
using Avls.Life.Mind;
using Avls.MindLab.Archive;

namespace Avls.Life.Mind.Tests;

// 抽象提供者不认识职位、余额和疾病。两种同一对象上的做法可拥有不同条件与真实结果。
internal static class ScaleRig
{
    internal const long Minute = TimeSpan.TicksPerMinute;
    internal static GoalCriterion Rule => new("progress", "probe", "a", "level", "水平", "格", 0, 100);
    internal static RecordedProfile Profile => new([new("progress", "做好手里的事", 100, 90)],
        [new("progress", "probe", "a", 100, "use"), new("progress", "probe", "a", 100, "try")],
        Reactivity: 0, Planning: new(), Criteria: [Rule]);

    internal static Task<Rig> Start(RecordedProfile? profile = null, string result = "OK", bool reverse = false) =>
        Rig.Start(result, reverse: reverse, profile: profile ?? Profile, keys: ["use", "try"], metric: "level");

    internal static Possibility Act(string key = "use", long? amount = 40, long? effort = null,
        string? phrase = null, bool repeatable = true) =>
        new(key, "origin", phrase ?? (key == "use" ? "沿甲路" : "沿乙路"), Repeatable: repeatable,
            Estimate: amount is null && effort is null ? null : new(amount, effort));

    internal static Impression See(long version, long amount, PersonalChange? change = null,
        Possibility[]? choices = null) =>
        new("a", version, $"我看到水平为{amount}格。", 55, 6 * TimeSpan.TicksPerDay, choices ?? [Act()],
            Measure: new("level", amount, change));

    // 让真实 Activity 给出尝试键。先发个人变动，之后独立核对，测试能在任一个边界插入替换或撤回。
    internal static async Task<PersonalChange> Attempt(Rig r, long before, string key = "use")
    {
        int prior = r.Count;
        Assert.Equal(CallStatus.Committed, await r.Say(r.Seen.Turn, Act(key).Phrase));
        Assert.Equal("Admitted", r.Review.Stage);
        await r.At(r.App.Now.Ticks);
        Assert.Equal(prior + 1, r.Count);
        Assert.True(r.Operation > 0);
        return new(r.Operation, key, "origin", before, 0);
    }

    internal static async Task Settle(Rig r, Impression item)
    {
        Assert.True(await r.Send(item));
        await r.Reconcile();
        Assert.Equal("Completed", r.Review.Stage);
        Assert.True((await r.Open()).Turn > 0);
    }
}

/// <summary>每份可归因的变动都需要同时通过真实发生、同一目标和本人获知三层判断。</summary>
public sealed class MeasureEvidenceTests
{
    /// <summary>拒绝没有授权量纲、重复目标或仍同时挂着固定缓解的配置。</summary>
    /// <param name="defect">独立替换的一项约束。</param>
    /// <returns>装配失败，不创建半有效关联。</returns>
    [Theory]
    [InlineData("unit")]
    [InlineData("metric")]
    [InlineData("provider")]
    [InlineData("need")]
    [InlineData("option")]
    [InlineData("equal")]
    [InlineData("double")]
    [InlineData("planning")]
    [InlineData("scale")]
    [InlineData("empty")]
    [InlineData("negative")]
    [InlineData("weight")]
    [InlineData("duplicate")]
    public async Task InvalidScaleNeverStarts(string defect)
    {
        var c = ScaleRig.Rule;
        var p = ScaleRig.Profile;
        var invalid = defect switch
        {
            "unit" => p with { Criteria = [c with { Unit = "  " }] },
            "metric" => p with { Criteria = [c with { Metric = "another" }] },
            "provider" => p with { Criteria = [c with { Source = "elsewhere" }] },
            "need" => p with { Criteria = [c with { Need = "unknown" }] },
            "option" => p with { Links = [new("progress", "probe", "a", 100)] },
            "equal" => p with { Criteria = [c with { Target = 0 }] },
            "double" => p with { Links = [p.Links[0] with { Relief = 1 }] },
            "planning" => p with { Planning = null },
            "scale" => p with { Criteria = [c with { Decimals = 7 }] },
            "empty" => p with { Criteria = [] },
            "negative" => p with { Criteria = [c with { Baseline = -1 }] },
            "weight" => p with { Criteria = [c with { TimeWeight = 101 }] },
            "duplicate" => p with { Criteria = [c, c] },
            _ => throw new ArgumentException("未识别的反例。", nameof(defect))
        };
        await Assert.ThrowsAsync<ArgumentException>("profile", () => ScaleRig.Start(invalid));
    }

    /// <summary>不能从无权主题夹带计量、空报价、错误时长、伪造个人成果或直接访问受信评价。</summary>
    /// <returns>一系列拒绝后同一版本仍可正常交付。</returns>
    [Fact]
    public async Task MeasurePermissionAndInputShapes()
    {
        await using var r = await ScaleRig.Start();
        var item = ScaleRig.See(1, 10);
        foreach (var invalid in new[]
        {
            item with { Topic = "b" }, item with { Measure = new("wrong", 10) },
            item with { Measure = null }, ScaleRig.See(1, -1),
            item with { Options = [ScaleRig.Act() with { Estimate = new(null, null) }] },
            item with { Options = [ScaleRig.Act(amount: long.MinValue)] },
            item with { Options = [ScaleRig.Act(effort: -1)] },
            item with { Options = [ScaleRig.Act(effort: 1441 * ScaleRig.Minute)] },
            item with { Text = "", Options = [], Salience = 0, Lifetime = 0 }
        }) Assert.False(await r.Send(invalid));
        Assert.True(await r.Send(item));
        Assert.False(await r.Send(ScaleRig.See(2, 20, new(1, "use", "origin", 10, 0))));
        Assert.False(r.Actor.Query(new("lc.mind.valuation")).HasResult);
        Assert.Equal(0, r.Valuation.Turn);
        var first = await r.Open();
        Assert.DoesNotContain("progress", first.Text);
        Assert.DoesNotContain("origin", first.Text);
        Assert.DoesNotContain("level", first.Text);
        Assert.Equal(10L, Assert.Single(r.Valuation.Readings).Value);
    }

    /// <summary>错误的键、目标、种类、前值或时长不能污染后续真实报告。睡眠保留一份尚未学习的交接。</summary>
    /// <param name="reverse">交换插件安装次序。</param>
    /// <returns>核对和查询可重复，只有清醒开窗才更新一次。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BindThenSettleThenPerceive(bool reverse)
    {
        await using var r = await ScaleRig.Start(reverse: reverse);
        Assert.True(await r.Send(ScaleRig.See(1, 10)));
        await r.Open();
        var proof = await ScaleRig.Attempt(r, 10);
        foreach (var bad in new[]
        {
            proof with { OperationKey = proof.OperationKey + 1 }, proof with { Option = "try" },
            proof with { Target = "neighbour" }, proof with { Before = 11 }, proof with { EffortTicks = 1 },
            proof with { EffortTicks = -1 }
        }) Assert.False(await r.Send(ScaleRig.See(2, 40, bad)));

        var actual = ScaleRig.See(2, 40, proof);
        var aborted = await r.Driver.ExecuteAsync(new("probe.inject"), new { item = actual, abort = true });
        Assert.Equal(CallStatus.Rejected, aborted.Status);
        Assert.True(await r.Send(actual));
        Assert.False(await r.Send(actual));
        Assert.False(await r.Send(ScaleRig.See(3, 70, proof with { Before = 40 })));
        // 另一件事又改变了环境。这部分既不算上次行动的成绩，也不能抹去上次结算。
        Assert.True(await r.Send(ScaleRig.See(3, 75)));
        await r.Driver.ExecuteAsync(new("probe.span"), new { width = 0 });
        await r.Reconcile();
        await r.Reconcile();
        Assert.Equal(0, (await r.Open()).Turn);
        Assert.Null(r.Valuation.Received);
        Assert.Empty(r.Purpose.Experience);
        await r.At(ScaleRig.Minute);
        await r.Driver.ExecuteAsync(new("probe.span"), new { width = 4 });
        for (int i = 0; i < 3; i++) Assert.True(r.Driver.Query(new("lc.dm.next")).HasResult);
        Assert.Empty(r.Purpose.Experience);
        var opened = await r.Open();
        Assert.Equal(2, opened.Turn);
        var paid = r.Valuation.Received!;
        Assert.Equal(2, paid.Version);
        Assert.Equal(30, paid.Delta);
        Assert.Equal(21, paid.Relief);
        Assert.Equal(25L, Assert.Single(r.Valuation.Readings).Remaining);
        Assert.Contains("增加了30格", opened.Text);
        Assert.Equal(opened, await r.Open());
        Assert.True(await r.Send(ScaleRig.See(4, 75)));
        await r.Open();
        Assert.Null(r.Valuation.Received);
        Assert.Equal(1, Assert.Single(r.Purpose.Experience).Attempts);
        Assert.Equal(69, Assert.Single(r.Dynamics.Needs).Internal);
    }

    /// <summary>真实成败、是否有报告、是否有外部变化是三种信息。未知结果不能成为零回报样本。</summary>
    /// <param name="code">真实活动的提供者终态。</param>
    /// <param name="change">提供者是否附有个人变动。</param>
    /// <returns>只有通过交接的个人成功才能更新收益。</returns>
    [Theory]
    [InlineData("OK", false)]
    [InlineData("No", false)]
    [InlineData("No", true)]
    public async Task MissingOrFailedCannotTeachAReward(string code, bool change)
    {
        await using var r = await ScaleRig.Start(result: code);
        Assert.True(await r.Send(ScaleRig.See(1, 0)));
        await r.Open();
        var proof = await ScaleRig.Attempt(r, 0);
        Assert.True(await r.Send(ScaleRig.See(2, 30, change ? proof : null)));
        await r.Reconcile();
        await r.Open();
        Assert.Null(r.Valuation.Received);
        Assert.Equal(90, Assert.Single(r.Dynamics.Needs).Internal);
        Assert.Equal(0, Assert.Single(r.Valuation.Choices).Samples);
        var experience = Assert.Single(r.Purpose.Experience);
        Assert.Equal(0, experience.Habit);
        Assert.Equal(code == "OK" ? 75 : 25, experience.Confidence);
    }
}
