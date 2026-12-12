// ============================================================================
// 模块分层：Test - 活动扩展（Avls.Town.Tests）
// 文件职责：从独立程序集只安装一个活动，验收授权、来源、回滚与存档兼容性。
// ============================================================================

using System.ComponentModel;
using System.Text.Json;
using Avls.Framework;
using Avls.LifeModel;

namespace Avls.Town.Tests;

// 同一份插件可切换为故障实现。它有权陈述自己完成的活动，无权伪造仪器读数。
[Plugin("stretch")]
internal sealed partial class Stretch(bool forge) : IAvlsPlugin
{
    /// <summary>同时声明对地点和专注的依赖，缺少任一授权都应在构建时失败。</summary>
    /// <param name="builder">本次独立装配的受限声明入口。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Grant("offer", "life", Access.Query);
        builder.Grant("finish", "life", Access.Invoke);
        builder.RequireQuery<ActorRef, string>("world.place");
        builder.RequireQuery<ActorRef, Capacity>("life.focus");
        builder.RequireCommand<Evidence, long>("trace.add");
    }

    [Query("offer", Description = "办公间隙活动肩膀。"), Export]
    private static Offer[] Offer(PluginQueryContext ctx, [Description("活动者")] string actor) =>
        ctx.Query<string>("world.place", new ActorRef(actor)) == "office" ?
            [new(new("stretch"), "工位拉伸", 3, "rest", Mode: ActivityMode.Relaxed)] : [];

    [Transaction("finish", Description = "只记录已完成的拉伸。"), Export]
    private Outcome Finish(PluginTransactionContext ctx, [Description("活动者")] string actor,
        [Description("动作")] Act act, [Description("开始的依据")] long start)
    {
        var capacity = ctx.Query<Capacity>("life.focus", new ActorRef(actor));
        var id = ctx.Invoke<long>("trace.add", new Evidence(actor, act.Verb, $"拉伸时可用专注 {capacity.Focus}",
            [start, capacity.Cause]));
        return new(id, [forge ? new("reading", 80, "虚构设备", 389) : new("activity", 55, "工位拉伸")]);
    }
}

/// <summary>不修改已安装插件的源码即可接入有独立权限的行动提供者。</summary>
public sealed class ModuleTests
{
    private static ActivityModule Module(bool forge = false) =>
        new("stretch", () => new Stretch(forge), NeedsPlace: true, NeedsFocus: true);

    /// <summary>机会、耗时、体验以及外部扩展的版本都参与重放与分叉。</summary>
    [Fact]
    public async Task IsolatedActivityCanBeInstalledAndReplayed()
    {
        var module = Module();
        await using var town = await TownSession.StartAsync(Scenario.Office(), module);
        var view = Assert.IsType<Perspective>(town.Observe("lin"));
        var choice = Assert.Single(view.Offers, o => o.Act.Verb == "stretch");
        Assert.True(await town.TryAsync(view, new(choice.Act)));
        await town.RunUntilAsync(Exercise.At(9, 2));
        Assert.Null(town.Observe("lin"));
        Assert.DoesNotContain(town.Events, e => e.Fact.Kind == "stretch");
        await town.RunUntilAsync(Exercise.At(9, 3));
        Assert.Contains(town.Memories("lin"), m => m.Event == "activity" && m.Text.Contains("工位拉伸"));
        Assert.Single(town.Events, e => e.Fact.Kind == "stretch");

        var json = JsonSerializer.Serialize(town.Record(), Recording.Json());
        var archive = Assert.IsType<Recording>(JsonSerializer.Deserialize<Recording>(json, Recording.Json()));
        await Assert.ThrowsAsync<InvalidDataException>(() => archive.ReplayAsync());
        await Assert.ThrowsAsync<InvalidDataException>(() => archive.ReplayAsync([module with { Revision = 2 }]));
        await using var replay = await archive.ReplayAsync([module]);
        Assert.Equal(archive.Digest, replay.Record().Digest);
        await using var fork = await archive.ReplayBeforeAsync(1, [module]);
        Assert.Empty(fork.Events);
        Assert.Contains(Assert.IsType<Perspective>(fork.Observe("lin")).Offers, o => o == choice);
    }

    /// <summary>运行前即核对扩展依赖，不能让未授权插件带着半套能力运行。</summary>
    [Fact]
    public async Task ExtensionGrantsAreOptIn()
    {
        var module = Module();
        var scene = Scenario.Office();
        await Assert.ThrowsAsync<InvalidOperationException>(() => TownSession.StartAsync(scene, module with { NeedsPlace = false }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => TownSession.StartAsync(scene, module with { NeedsFocus = false }));
        await Assert.ThrowsAsync<ArgumentException>(() => TownSession.StartAsync(scene, module, module));
    }

    /// <summary>设备专属感知不能由普通活动提供。即便追加过审计，整根失败也只留下之前已提交的开始记录。</summary>
    [Fact]
    public async Task CannotForgeMeasurementThroughSignals()
    {
        await using var town = await TownSession.StartAsync(Scenario.Office(), Module(forge: true));
        var view = Assert.IsType<Perspective>(town.Observe("lin"));
        Assert.True(await town.TryAsync(view, new(new("stretch"))));
        await Assert.ThrowsAsync<InvalidOperationException>(() => town.RunUntilAsync(Exercise.At(9, 3)));
        Assert.DoesNotContain(town.Memories("lin"), m => m.Event == "reading");
        Assert.Equal("decision", Assert.Single(town.Events).Fact.Kind);
    }
}
