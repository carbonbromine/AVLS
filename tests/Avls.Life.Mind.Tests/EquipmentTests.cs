// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：把岗位、真实持有、时钟和钱包交叉验证，特别检查无关开支不能冲掉已完成的投入。
// ============================================================================

using Avls.Framework;
using Avls.Life.Commerce;
using Avls.Life.Dm;
using Avls.Life.Mind;
using Avls.Life.World;
using Avls.MindLab;
using static Avls.Life.Mind.Tests.HabitatRig;

namespace Avls.Life.Mind.Tests;

/// <summary>工具是可替换的实物条件，余额、实际资格与原会话分别核对。</summary>
public sealed class EquipmentTests
{
    private static Goods Pen => new("item", "便携绘图笔", "a", 2, 180, Tool: "数位笔",
        Price: new("retail", "文具行", 300), PickupSeconds: 20);
    private static Job Art => new("art", "图案设计", "绘画", 0, 2, 4, 850, RequiredTool: "数位笔");
    private static Job Plain => new("plain", "排版", "编排", 0, 2, 4, 500);
    private const string Get = "花3.00元买一份便携绘图笔";
    private const string Draw = "做一份图案设计";
    private const string Work = "做一份排版";
    private static Accounts Audit(Rig r) => Check<Accounts>(r, "commerce.audit");

    private static async Task<Rig> Office(long cash, Goods g, Job[] jobs, bool reverse, bool pauses = false)
    {
        var env = Map(g) with { Economy = new(cash, 3000) };
        var profile = pauses ? new MindProfile([new("a", "专注眼前的事务", 90)],
            [new("a", "commerce", "desk", 100, "work"), new("a", "world", "item_item", 90)])
            { During = new(ReviewMinutes: 1) } : MindProfile.Baseline;
        var app = LifeAssembly.Build(environment: env, jobs: jobs, profile: profile, reverse: reverse);
        await app.StartAsync();
        await LifeAssembly.OrientAsync(app);
        return new(app);
    }

    // 必须等角色真正看到工作机会才表态。此处不向任何领域直接投递结果。
    private static async Task<Observation> Inspect(Rig r, string text)
    {
        for (int i = 0; i < 8; i++)
        {
            var view = await r.Open();
            if (view.Turn > 0 && view.Text.Contains(text)) return view;
            if (view.Turn > 0) Assert.Equal(CallStatus.Committed, await r.Say(view.Turn, "先等等"));
            var next = Check<Direction>(r, "lc.dm.next");
            await r.At(Math.Max(r.App.Now.Ticks + 2 * Second, next.At ?? 0));
        }
        throw new InvalidOperationException($"没有看到{text}。最后的观察是{r.Seen.Text}");
    }

    private static async Task<long> Suspend(Rig r, string phrase)
    {
        Assert.Equal("Running", await Choose(r, phrase));
        long key = r.Review.OperationKey;
        await r.At(r.App.Now.Ticks + Minute);
        var check = await r.Driver.ExecuteAsync(new("lc.dm.observe_action"));
        var watch = Assert.IsType<WatchMoment>(check.Result.ReadAs<ActionObservation>().Moment);
        Assert.Equal(Minute, watch.Pulse.Effective);
        Assert.Equal(CallStatus.Committed, await r.Say(watch.Turn, ActionChoice.Pause));
        Assert.Equal("Paused", r.Review.Stage);
        await r.At(r.App.Now.Ticks + 2 * Second);
        return key;
    }

    /// <summary>未付费、带在身上、放回当地和取回有不同的工作许可，工具不会随结算消耗。</summary>
    /// <param name="reverse">反向安装插件。</param>
    /// <returns>技能达标后还须有工具，专业工作始终从实际劳动获得收入。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcquireStoreAndRetrieve(bool reverse)
    {
        await using var r = await Office(0, Pen, [Plain, Art], reverse);
        await Inspect(r, "需随身带数位笔");
        Assert.DoesNotContain(Draw, r.Desk.Choices);
        await Complete(r, Work, 4 * Minute);
        await Complete(r, Get, 20 * Second);
        Assert.Equal(200, Audit(r).Balance);
        Assert.Equal(180, Space(r).Grams);
        await Complete(r, Draw, 4 * Minute);
        Assert.Equal(1050, Audit(r).Balance);
        await Complete(r, "把便携绘图笔放在这里", 30 * Second);
        Assert.Equal(0, Space(r).Grams);
        await Inspect(r, "需随身带数位笔");
        Assert.DoesNotContain(Draw, r.Desk.Choices);
        await Complete(r, "带上便携绘图笔", 30 * Second);
        await Complete(r, Draw, 4 * Minute);
        Assert.Equal(1900, Audit(r).Balance);
        Assert.Equal(800, Audit(r).Treasury);
        Assert.Equal(300, Audit(r).Market!.Spent);
        Assert.Equal(1, Item(r, "item").Left);
        Assert.Equal(0, Item(r, "item").Used);
        Assert.Equal(1, Item(r, "item").Shelf!.Sold);
        Assert.Equal(0, VitalsOf(r).State.IngestedWater);
    }

    /// <summary>只认类别，不根据显示名或价格推断工具。免费取得的同类物件也满足要求。</summary>
    /// <param name="compatible">物件提供的类别是否与岗位匹配。</param>
    /// <returns>同一个可见名称下两种不同的物理条件。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CategoryIsNotAnAlias(bool compatible)
    {
        var unit = Pen with { Price = null, PickupSeconds = null, Tool = compatible ? "数位笔" : "触控板" };
        await using var r = await Office(0, unit, [Art], false);
        await Complete(r, "带上便携绘图笔", 30 * Second);
        await Inspect(r, "需随身带数位笔");
        Assert.Equal(compatible, r.Desk.Choices.Contains(Draw));
        Assert.Empty(Audit(r).Market!.Recent);
    }

    /// <summary>原工作中途买东西，收支和新工具资格不能冲掉仍有效的工作进度。</summary>
    /// <param name="equipment">购买的东西是否令另一份工作具备条件。</param>
    /// <param name="reverse">反向装配插件。</param>
    /// <returns>保留原尝试键，工资以原合同和剩下的三分钟结清。</returns>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SpendingWhilePausedKeepsValidWork(bool equipment, bool reverse)
    {
        await using var r = await Office(350, equipment ? Pen : Pen with { Tool = null },
            [Plain, Art], reverse, true);
        long first = await Suspend(r, Work);
        await Complete(r, Get, 20 * Second);
        Assert.Equal(50, Audit(r).Balance);
        Assert.Empty(Audit(r).Recent);
        var back = await Inspect(r, "接着做");
        Assert.DoesNotContain(Draw, r.Desk.Choices);
        Assert.Equal(CallStatus.Committed, await r.Say(back.Turn, Work));
        Assert.Equal("Resumed", r.Review.Stage);
        Assert.Equal(first, r.Review.OperationKey);
        await Advance(r, 3 * Minute - 1);
        Assert.Empty(Audit(r).Recent);
        await Advance(r, 1);
        Assert.Equal(first, Assert.Single(Audit(r).Recent).OperationKey);
        Assert.Equal(550, Audit(r).Balance);
        await Inspect(r, "累计工资5.00元");
        Assert.Equal(equipment, r.Desk.Choices.Contains(Draw));
    }

    /// <summary>真正失去要求的工具会撤回工作条件，旧进度和报酬都不能转移给一次新尝试。</summary>
    /// <returns>恢复装备后必须重新投入完整时长。</returns>
    [Fact]
    public async Task RemovingRequiredEquipmentWithdrawsSuspendedOffer()
    {
        await using var r = await Office(350, Pen, [Art], false, true);
        await Complete(r, Get, 20 * Second);
        long first = await Suspend(r, Draw);
        await Complete(r, "把便携绘图笔放在这里", 30 * Second);
        await Inspect(r, "需随身带数位笔");
        Assert.DoesNotContain(Draw, r.Desk.Choices);
        Assert.Empty(Audit(r).Recent);
        await Complete(r, "带上便携绘图笔", 30 * Second);
        Assert.Equal("Running", await Choose(r, Draw));
        Assert.NotEqual(first, r.Review.OperationKey);
        await Advance(r, 3 * Minute);
        Assert.Empty(Audit(r).Recent);
        await Advance(r, Minute);
        Assert.Equal(900, Audit(r).Balance);
        Assert.NotEqual(first, Assert.Single(Audit(r).Recent).OperationKey);
    }

    /// <summary>最长显示字段和最大安全合计仍能被完整投递，不截断价格或跳过末笔收支。</summary>
    /// <returns>初始付款、最大单价交付和重新查账均能用整数分复算。</returns>
    [Fact]
    public async Task FullSizeLabelsAndLongBalancesFit()
    {
        const int maximum = 10000000;
        const long opening = long.MaxValue - 3000;
        var gear = Pen with
        {
            Name = new string('字', 20), Tool = new string('笔', 8), Count = 100, Grams = 1500,
            Price = new(new string('x', 32), new string('商', 12), maximum), Hours = new(7, 22)
        };
        var job = Art with
        {
            Title = new string('绘', 10), Skill = new string('技', 10), RequiredTool = gear.Tool,
            PayFen = maximum, EstimatedPayFen = maximum
        };
        var env = Map(gear) with { Economy = new(opening, 3000, 1) };
        await using var app = LifeAssembly.Build(environment: env, profile: MindProfile.Baseline,
            jobs: [job, job with { Id = "other", Title = new string('图', 10) }]);
        await app.StartAsync();
        await LifeAssembly.OrientAsync(app);
        var r = new Rig(app);
        await Complete(r, $"花100000.00元买一份{gear.Name}", 20 * Second);
        Assert.Equal(opening - maximum, Audit(r).Balance);
        Assert.Equal(maximum, Assert.Single(Audit(r).Market!.Merchants).Fen);
        await Complete(r, "查看钱包收支", Second);
        Assert.Contains("92233720368447728.07元", (await r.Open()).Text);
        Assert.Equal(1500, Space(r).Grams);
    }

    /// <summary>工具条件需要明确的实物来源。食物、固定设施和失效批次都不能充当永久工具。</summary>
    [Fact]
    public void InvalidEquipmentFailsAtAssembly()
    {
        Assert.Throws<ArgumentException>(() => new CommercePlugin([Art], 1000));
        foreach (var bad in new[] { Pen with { LifeMinutes = 2 }, Pen with { Tool = "种类。换行" },
                     Pen with { Water = 100, Use = "喝一口" }, Pen with { Portable = false } })
            Assert.Throws<ArgumentException>(() => new WorldPlugin(Map(bad).World));
        Assert.Throws<ArgumentException>(() => LifeAssembly.Build(jobs: [Art], environment: Map(Pen)));
    }
}
