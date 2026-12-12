// ============================================================================
// 模块分层：Test - 生命与活动联调（Avls.Town.Tests）
// 文件职责：从真实框架入口推进到内核边界，验证身体、未检出的错误、感知、唤醒和模型权限之间的隔离。
// ============================================================================

using Avls.Framework;
using Avls.LifeModel;
using Avls.WorldCore;

namespace Avls.Town.Tests;

internal static class Exercise
{
    internal static TimeSpan At(int hour, int minute) => new(hour, minute, 0);

    internal static Scenario Change(this Scenario scene, Func<Citizen, Citizen> change) =>
        scene with { People = [change(scene.People[0]), .. scene.People.Skip(1)] };

    internal static async Task Do(this TownSession town, Act act, string actor = "lin", string belief = "")
    {
        var view = Assert.IsType<Perspective>(town.Observe(actor));
        var offer = Assert.Single(view.Offers, x => x.Act == act);
        Assert.True(await town.TryAsync(view, new(act, belief)));
        await town.RunUntilAsync(town.Now + TimeSpan.FromMinutes(offer.Minutes));
    }
}

/// <summary>核对可反驳的因果链，禁止把预期剧情写成初始事实。</summary>
public sealed class CausalityTests
{
    /// <summary>没有开始工作就没有错行。身体变化与当前地点和工作插件无关。</summary>
    [Fact]
    public async Task HospitalNeverInventsWork()
    {
        await using var town = await TownSession.StartAsync(Scenario.Office().Change(p => p with { Place = "hospital" }));
        await town.RunUntilAsync(Exercise.At(11, 0));
        Assert.True(town.Course("lin").Level > 0);
        Assert.Equal(0, town.Job("lin").Entered);
        Assert.DoesNotContain(town.Events, e => e.Source == "work");
        var view = Assert.IsType<Perspective>(town.Observe("lin"));
        Assert.Contains(view.Needs, o => o.Signal.Kind == "dry");
        Assert.DoesNotContain(view.Offers, o => o.Act.Verb == "work");
        Assert.DoesNotContain(town.Memories("lin"), m => m.Event is "mistake" or "reading" or "warm");
    }

    /// <summary>同一个错误在录入结束和核对完毕之间只能出现在审计端。</summary>
    [Fact]
    public async Task OnlyReviewCanRevealAnError()
    {
        var seed = Enumerable.Range(1, 100).First(i => Sampling.Draw(i, "entry/lin", 1) < 1000);
        var scene = Scenario.Office(seed).Change(p => p with { Skill = 0, Difficulty = 100, Growth = 0 });
        await using var town = await TownSession.StartAsync(scene);
        await town.Do(new("work"));
        Assert.True(town.Job("lin").Wrong);
        Assert.Equal(0, town.Job("lin").Detected);
        Assert.DoesNotContain(town.Memories("lin"), m => m.Event == "mistake");
        Assert.Null(town.Observe("lin"));
        await town.RunUntilAsync(Exercise.At(9, 6));
        Assert.Equal(1, town.Job("lin").Detected);
        Assert.Single(town.Memories("lin"), m => m.Event == "mistake");
        var entry = Assert.Single(town.Events, e => e.Fact.Kind == "error");
        var review = Assert.Single(town.Events, e => e.Fact.Kind == "detected");
        Assert.Contains(entry.Id, review.Fact.Parents);
        Assert.Equal(TimeSpan.FromMinutes(2).Ticks, review.At - entry.At);
    }

    /// <summary>伪造活动、附带身份、读取真值、排期和重放都不能得到第二次提交。</summary>
    [Fact]
    public async Task ModelHasOnlyTwoEndpoints()
    {
        await using var app = Composition.Build(Scenario.Office());
        await app.StartAsync();
        var client = app.Client("lin");
        Assert.Equal(["life.intend", "life.observe"], client.Discover().Select(x => x.Name).Order().ToArray());
        Assert.False(client.Query<Inventory>("world.inspect").HasResult);
        Assert.False(client.Query<Reading>("illness.read", new { actor = "lin" }).HasResult);
        Assert.NotEqual(CallStatus.Committed, (await client.ExecuteAsync("world.finish")).Status);
        var view = Assert.IsType<Perspective>(client.Query<Perspective?>("life.observe").Result);
        var move = new { view.Turn, view.At, intent = new Intent(new("move", "shop")) };
        var unknown = new { view.Turn, view.At, intent = new Intent(new("use", "ghost")) };
        Assert.Equal(CallStatus.Rejected, (await client.ExecuteAsync("life.intend", unknown)).Status);
        Assert.Equal(CallStatus.Rejected, (await client.ExecuteAsync("life.intend",
            new { move.Turn, move.At, move.intent, actor = "zhou" })).Status);
        Assert.Equal(CallStatus.Rejected, (await client.ScheduleAsync("life.intend", app.Now, move)).Status);
        Assert.Equal(0, app.PendingWorkCount);
        Assert.Equal(CallStatus.Committed, (await client.ExecuteAsync("life.intend", move)).Status);
        Assert.Equal(CallStatus.Rejected, (await client.ExecuteAsync("life.intend", move)).Status);
        Assert.Equal(1, app.PendingWorkCount);
    }
}
