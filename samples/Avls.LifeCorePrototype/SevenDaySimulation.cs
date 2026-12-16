// ============================================================================
// 模块分层：Sample - L07 多尺度仿真（Avls.LifeCorePrototype）
// 文件职责：在框架上重复七日排期、每日复位和能量阈值预测，保持真实事件规模。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;

namespace Avls.LifeCorePrototype;

/// <summary>七日不同时间尺度的观测计数。</summary>
/// <param name="Seconds">短时突发事件数。</param>
/// <param name="Minutes">半小时标记数。</param>
/// <param name="Hours">整点检查数。</param>
/// <param name="Days">日重置数。</param>
/// <param name="Recharges">低能量预测动作数。</param>
public sealed record EventCounts(int Seconds, int Minutes, int Hours, int Days, int Recharges);

/// <summary>用统一的宿主排期与连续模型重现七天验收负载。</summary>
[Plugin("week")]
public sealed partial class SevenDayPlugin : IAvlsPlugin
{
    private static readonly StateRef<double> Energy = StateRef.Define("energy", 100d, "能量", 0, 100);
    private static readonly StateRef<EventCounts> Counts = StateRef.Define("counts", new EventCounts(0, 0, 0, 0, 0));

    /// <summary>声明每分钟消耗半点，低于二十时重新充能。</summary>
    /// <param name="builder">声明收集器。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Grant("event", "events", Access.Schedule);
        builder.Grant("read", "events", Access.Query);
        builder.Linear(Energy, _ => -0.5 / 60).OnCrossBelow(20, "charge");
    }

    [Transaction("event", Modes = Access.Schedule, Description = "登记秒、分、时、日四类计划事件。")]
    [Export]
    private void Event(PluginTransactionContext ctx, [Description("事件类型")] string kind)
    {
        var counts = ctx.States.Get(Counts);
        var next = kind switch
        {
            "second" => counts with { Seconds = checked(counts.Seconds + 1) },
            "minute" => counts with { Minutes = checked(counts.Minutes + 1) },
            "hour" => counts with { Hours = checked(counts.Hours + 1) },
            "day" => counts with { Days = checked(counts.Days + 1) },
            _ => throw new InvalidOperationException("未知事件类型。")
        };
        ctx.States.Set(Counts, next);
        if (kind == "day") ctx.States.Set(Energy, 100d);
    }

    [Transaction("charge", Modes = Access.Predict)]
    private void Charge(PluginTransactionContext ctx)
    {
        var counts = ctx.States.Get(Counts);
        ctx.States.Set(Counts, counts with { Recharges = checked(counts.Recharges + 1) });
        ctx.States.Set(Energy, 100d);
    }

    [Query("read", Description = "查询四类事件与预测命中统计。")]
    [Export]
    private EventCounts Read(PluginQueryContext ctx) => ctx.States.Get(Counts);
}

/// <summary>七日负载脚本，逐项核验接纳结果，避免把丢失排期误作性能提升。</summary>
public static class SevenDaySimulation
{
    /// <summary>在独立实例上执行完整七天。</summary>
    /// <returns>四类事件计数和预测次数。</returns>
    /// <exception cref="InvalidOperationException">存在拒绝、跳步或查询失败。</exception>
    public static async Task<EventCounts> RunAsync()
    {
        await using var app = AvlsApplication.CreateBuilder().UseManualClock().StartAt(TimeSpan.Zero)
            .AddPrincipal("events").AddPlugin<SevenDayPlugin>().Build();
        await app.StartAsync();
        var client = app.Client("events");
        async Task Schedule(TimeSpan at, string kind)
        {
            var receipt = await client.ScheduleAsync("week.event", at, new { kind });
            if (receipt.Status != CallStatus.Accepted) throw new InvalidOperationException("七天负载排期被拒绝。");
        }

        // 1. 逐日提交秒级突发、整点检查、每小时三十分的标记和日重置，保留二十三点同刻事件。
        for (int day = 0; day < 7; day++)
        {
            var start = TimeSpan.FromDays(day);
            await Schedule(start + TimeSpan.FromHours(23), "day");
            for (int i = 1; i <= 10; i++) await Schedule(start + TimeSpan.FromSeconds(i * 5), "second");
            for (int h = 0; h < 24; h++)
            {
                var hour = start + TimeSpan.FromHours(h);
                if (h > 0) await Schedule(hour, "hour");
                await Schedule(hour + TimeSpan.FromMinutes(30), "minute");
            }
        }
        // 2. 跨七天只提交一个目标，期间的真实边界由内核选择。
        var result = await app.AdvanceToAsync(TimeSpan.FromDays(7));
        if (result.Status != CallStatus.Succeeded || app.Now != TimeSpan.FromDays(7))
            throw new InvalidOperationException("七天仿真没有抵达预期终点。");
        return client.Query(new("week.read")).Result.ReadAs<EventCounts>() ?? throw new InvalidOperationException("查询七天结果失败。");
    }
}
