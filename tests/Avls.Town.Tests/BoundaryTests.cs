// ============================================================================
// 模块分层：Test - 街区事务边界（Avls.Town.Tests）
// 文件职责：通过正式装配追加测试约束，在结算的最后时刻制造故障。另验收情绪、感知和营业条件的边界。
// ============================================================================

using Avls.Activities;
using Avls.Decisions;
using Avls.Framework;
using Avls.LifeModel;
using Avls.WorldCore;

namespace Avls.Town.Tests;

// 故障只能发生在经过正时间推进后的第一个离散事务。初始验证、启动购买、抵达时刻的演化均正常。
[Plugin("veto")]
internal sealed partial class SettlementVeto : IAvlsPlugin
{
    private static readonly StateRef<bool> Moved = StateRef.Define("moved", false);

    /// <summary>仅读写本插件标志，不读交易对象。约束在所有结算回调完成以后否决最后的草稿。</summary>
    /// <param name="builder">只为本次测试装配的故障插件。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.EvolveFromBefore(ctx => ctx.Set(Moved, true));
        builder.ValidateTransition(ctx =>
        {
            if (ctx.Duration == TimeSpan.Zero && ctx.Current.Get(Moved))
                throw new InvalidOperationException("故意否决结算。");
        });
    }
}

/// <summary>测试由多个实际插件共同维持的语义与反例。</summary>
public sealed class BoundaryTests
{
    /// <summary>在付款和交货的最后一道约束失败时，已写入的账本、实体、人物与审计不能独立发布。</summary>
    [Fact]
    public async Task FailureAfterSettlementRollsBackEveryOwner()
    {
        var scene = WorldTests.Meter(0).Change(p => p with { Place = "shop" });
        await using var app = Composition.Configure(scene).AddPlugin<SettlementVeto>().Build();
        await app.StartAsync();
        var actor = app.Client("lin");
        var audit = app.Client("audit");
        var view = Assert.IsType<Perspective>(actor.Query<Perspective?>("life.observe").Result);
        var receipt = await actor.ExecuteAsync("life.intend", new { view.At, view.Turn, intent = new Intent(new("buy", "meter")) });
        Assert.Equal(CallStatus.Committed, receipt.Status);
        var first = Assert.Single(audit.Query<Entry[]>("trace.since", new { after = 0L }).Result!);
        Assert.Equal("decision", first.Fact.Kind);
        var end = Exercise.At(9, 3);
        await app.AdvanceToAsync(end);
        Assert.Equal(end, app.Now);
        var failure = await app.AdvanceToAsync(end);
        Assert.Equal(CallStatus.Faulted, failure.Status);
        var ledger = Assert.IsType<Ledger>(audit.Query<Ledger>("bank.inspect").Result);
        Assert.Equal(0, ledger.Count);
        Assert.Equal(view.Cash, ledger.Accounts.Single(a => a.Name == "lin").Cents);
        var world = Assert.IsType<Inventory>(audit.Query<Inventory>("world.inspect").Result);
        var product = Assert.Single(world.Items);
        Assert.Equal("shop", product.Owner);
        Assert.Equal("shelf", product.Container);
        Assert.Equal(0, product.LastMove);
        Assert.Empty(audit.Query<Entry[]>("trace.since", new { after = first.Id }).Result!);
        Assert.DoesNotContain(audit.Query<Memory[]>("memory.inspect", new ActorRef("lin")).Result!,
            m => m.Event == "purchase");
    }

    /// <summary>完成整批劳动也可能拿不到钱。企业余额不足时不生成虚构薪酬，当天不能重复交付。</summary>
    [Fact]
    public async Task WorkCompletedWithoutUnfundedWage()
    {
        var scene = Scenario.Office().Change(p => p with { Rows = 1 }) with { Payroll = 0 };
        await using var town = await TownSession.StartAsync(scene);
        await town.RunUntilAsync(Exercise.At(9, 6), new Planner());
        Assert.Equal(1, town.Job("lin").Checked);
        Assert.Empty(town.Accounts().Recent);
        Assert.Contains(town.Memories("lin"), m => m.Event == "done");
        Assert.DoesNotContain(town.Memories("lin"), m => m.Event == "paid");
        Assert.DoesNotContain(town.Observe("lin")!.Offers, o => o.Act.Verb == "work");
        await town.RunUntilAsync(TimeSpan.FromHours(32));
        Assert.Contains(town.Observe("lin")!.Offers, o => o.Act.Verb == "work");
    }

    /// <summary>同样的请求和可用物品，只改变同伴的友善程度，应能真实地拒绝或借出。</summary>
    /// <param name="kindness">同伴友善倾向。</param>
    /// <param name="expected">该人物独立做出的动作。</param>
    [Theory]
    [InlineData(10, "decline")]
    [InlineData(90, "lend")]
    public async Task PersonalityChangesConsent(int kindness, string expected)
    {
        var setup = Scenario.Colleagues();
        var zhou = setup.People[1];
        var card = zhou.Self.Card;
        var self = zhou.Self with { Card = card with { Traits = card.Traits with { Kindness = kindness } } };
        var scene = setup with { People = [setup.People[0], zhou with { Self = self }] };
        await using var town = await TownSession.StartAsync(scene);
        await town.Do(new("ask", "thermometer", "zhou"));
        var view = town.Observe("zhou")!;
        Assert.Contains(view.Offers, o => o.Act.Verb == "lend");
        var action = Planner.Rank(view)[0].First.Act;
        Assert.Equal(expected, action.Verb);
        await town.Do(action, "zhou");
        var meter = Assert.Single(town.World().Items, i => i.Owner == "zhou");
        Assert.Equal(expected == "lend" ? "bag:lin" : "bag:zhou", meter.Container);
    }

    /// <summary>日常身体需要在睡眠期间真实演化，未察觉的夜间变化不能写成已经起床的经历。</summary>
    [Fact]
    public async Task SleepingFiltersSignalsUntilWaking()
    {
        var scene = Scenario.Office().Change(p => p with
            { Place = "home", Growth = 0, Water = 15, Hunger = 15, Drowsiness = 10 }) with { StartMinute = 1320 };
        await using var town = await TownSession.StartAsync(scene);
        Assert.True(await town.TryAsync(town.Observe("lin")!, new(new("sleep"))));
        await town.RunUntilAsync(TimeSpan.FromHours(30));
        Assert.Null(town.Observe("lin"));
        Assert.DoesNotContain(town.Memories("lin"), m => m.Kind == MemoryKind.Episode);
        Assert.Contains(town.Events, e => e.Fact.Kind == "filtered");
        await town.RunUntilAsync(TimeSpan.FromHours(31));
        var view = town.Observe("lin")!;
        Assert.Contains(view.Needs, n => n.Signal.Kind == "dry");
        Assert.Contains(view.Needs, n => n.Signal.Kind == "hungry");
        Assert.DoesNotContain(view.Needs, n => n.Signal.Kind == "tired");
        Assert.All(view.Needs, n => Assert.Equal(town.Now.Ticks, n.At));
        Assert.DoesNotContain(town.Memories("lin"), m => m.Event is "drink" or "meal");
    }

    /// <summary>睡眠结束后依据真实分段恢复感觉。刚达到畏寒不能被描述成更晚才会出现的酸痛。</summary>
    [Fact]
    public async Task WakingRechecksTheActualBand()
    {
        var scene = Scenario.Office().Change(p => p with { Place = "home" }) with { StartMinute = 350 };
        await using var town = await TownSession.StartAsync(scene);
        await town.Do(new("sleep"));
        Assert.Equal(Exercise.At(7, 0), town.Now);
        Assert.Equal(55, town.Course("lin").Band);
        var needs = town.Observe("lin")!.Needs;
        Assert.Contains(needs, n => n.Signal.Kind == "chill");
        Assert.DoesNotContain(needs, n => n.Signal.Kind == "ache");
    }

    /// <summary>工作中没有察觉的轻微异常不写入经历，发现错误的客观数量仍然正确。</summary>
    [Fact]
    public async Task MutedPerceptionDoesNotEraseTheWorld()
    {
        var scene = Scenario.Office().Change(p => p with
            { Self = p.Self with { Card = p.Self.Card with { Traits = p.Self.Card.Traits with { Sensitivity = 0 } } } });
        await using var town = await TownSession.StartAsync(scene);
        await town.RunUntilAsync(Exercise.At(9, 49), new Planner());
        Assert.Equal(1, town.Job("lin").Detected);
        Assert.Contains(town.Events, e => e.Fact.Kind == "filtered");
        Assert.DoesNotContain(town.Memories("lin"), m => m.Event is "mistake" or "dry");
        Assert.Null(town.Observe("lin"));
    }

    /// <summary>工作日临近关门时已接的餐可以吃完，周末不会开启新任务，下周一恢复。</summary>
    [Fact]
    public async Task PublicHoursApplyAtAdmission()
    {
        var scene = Scenario.Office().Change(p => p with { Growth = 0 }) with { StartMinute = 1079 };
        await using var town = await TownSession.StartAsync(scene);
        await town.Do(new("use", "canteen"));
        Assert.Contains(town.Memories("lin"), m => m.Event == "meal");
        Assert.DoesNotContain(town.Observe("lin")!.Offers, o => o.Act.Target == "canteen");
        await town.RunUntilAsync(TimeSpan.FromDays(5) + TimeSpan.FromHours(10));
        var weekend = town.Observe("lin")!;
        Assert.DoesNotContain(weekend.Offers, o => o.Act.Target == "canteen" || o.Act.Verb == "work");
        Assert.DoesNotContain(Planner.Rank(weekend), p => p.Purpose == "work");
        await town.RunUntilAsync(TimeSpan.FromDays(7) + TimeSpan.FromHours(8));
        Assert.Contains(town.Observe("lin")!.Offers, o => o.Act.Verb == "work");
    }

    /// <summary>补货不等于进食，少一分钱也无法白拿储备。</summary>
    /// <param name="cash">余额，按分计算。</param>
    /// <param name="received">是否能拿到四份餐食。</param>
    [Theory]
    [InlineData(3600, true)]
    [InlineData(3599, false)]
    public async Task DeliveryIsNeitherCreditNorAMeal(int cash, bool received)
    {
        await using var town = await TownSession.StartAsync(Scenario.Office().Change(p => p with
            { Place = "home", Cash = cash, Meals = 0, Hunger = 5, Growth = 0 }));
        await town.Do(new("order", "provisions"));
        var view = town.Observe("lin")!;
        Assert.Equal(received ? 0 : cash, view.Cash);
        Assert.Equal(received ? 4 : 0, town.World().People[0].Meals);
        Assert.Equal(received ? 1 : 0, town.Accounts().Count);
        Assert.Contains(view.Needs, n => n.Signal.Kind == "hungry");
        Assert.Equal(received, view.Offers.Any(o => o.Act.Target == "kitchen"));
        if (!received) return;
        await town.Do(new("use", "kitchen"));
        Assert.DoesNotContain(town.Observe("lin")!.Needs, n => n.Signal.Kind == "hungry");
        Assert.Equal(3, town.World().People[0].Meals);
        Assert.Single(town.Accounts().Recent);
    }
}
