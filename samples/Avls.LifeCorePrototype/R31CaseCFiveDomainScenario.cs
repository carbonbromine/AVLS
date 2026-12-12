// ============================================================================
// 模块分层：Domain / Plugin - 通勤与环境（Avls.LifeCorePrototype）
// 文件职责：封路和站点变化由世界触发，出行按里程预测到站，抵达后共同更新治疗与向量分配。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;

namespace Avls.LifeCorePrototype;

/// <summary>执行、听觉、运动三个不可互相补偿的容量。</summary>
/// <param name="Executive">执行容量。</param>
/// <param name="Auditory">听觉容量。</param>
/// <param name="Locomotion">运动容量。</param>
public readonly record struct CapacityVector(double Executive, double Auditory, double Locomotion);

/// <summary>向量分配的单个活动及其暂停锁。</summary>
/// <param name="Id">活动名称。</param>
/// <param name="Priority">小值优先。</param>
/// <param name="Demand">完整需求。</param>
/// <param name="Minimum">可降级执行的下限。</param>
/// <param name="Allocated">实际分配。</param>
/// <param name="Mode">生命周期阶段。</param>
/// <param name="Locked">是否需要显式恢复。</param>
public sealed record VectorActivity(string Id, int Priority, CapacityVector Demand, double Minimum,
    CapacityVector Allocated, ActivityMode Mode, bool Locked);

/// <summary>有来源的三维容量变化，按来源独立撤销。</summary>
/// <param name="Key">来源，替换同名旧值。</param>
/// <param name="Delta">各维度的容量增量。</param>
public sealed record VectorEffect(string Key, CapacityVector Delta);

/// <summary>向量计划的完整验收投影。</summary>
/// <param name="EffectiveCapacity">容量上限。</param>
/// <param name="Activities">按优先级分配后的活动。</param>
/// <param name="Effects">影响执行、运动或听觉的生效来源。</param>
public sealed record VectorPlan(CapacityVector EffectiveCapacity, List<VectorActivity> Activities, List<VectorEffect> Effects);

/// <summary>通勤场景中的向量容量计划，不能由外部模型擅自增加容量。</summary>
[Plugin("attention")]
public sealed partial class VectorAttentionPlugin : IAvlsPlugin
{
    private static readonly StateRef<VectorPlan> Current = StateRef.Define("plan", new VectorPlan(new(100, 100, 100),
    [
        new("commute", 1, new(10, 0, 20), 10, new(10, 0, 20), ActivityMode.Active, false),
        new("work", 2, new(70, 0, 0), 50, new(70, 0, 0), ActivityMode.Active, false),
        new("music", 3, new(0, 30, 0), 0, new(0, 30, 0), ActivityMode.Active, false)
    ], []));

    /// <summary>健康和出行只能调用其职责所需的事务。</summary>
    /// <param name="builder">声明与约束收集器。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Require("work");
        builder.Require("health");
        builder.Require("travel");
        builder.Grant("apply_capacity_effect", "health", Access.Invoke);
        builder.Grant("enter_clinic", "travel", Access.Invoke);
        builder.Grant("inspect", "audit", Access.Query);
        builder.Constraint(ctx =>
        {
            var plan = ctx.States.Get(Current);
            var cap = plan.EffectiveCapacity;
            if (plan.Activities.Sum(a => a.Allocated.Executive) > cap.Executive ||
                plan.Activities.Sum(a => a.Allocated.Auditory) > cap.Auditory ||
                plan.Activities.Sum(a => a.Allocated.Locomotion) > cap.Locomotion)
                throw new InvalidOperationException("三维分配超过容量。");
        });
    }

    [Transaction("apply_capacity_effect", Description = "更新健康造成的执行容量损耗。")]
    [Export]
    private void Apply(PluginTransactionContext ctx, [Description("影响来源")] string effectKey,
        [Description("执行容量变化")] double executiveDelta, [Description("听觉容量变化")] double auditoryDelta,
        [Description("运动容量变化")] double locomotionDelta)
    {
        var plan = ctx.States.Get(Current);
        plan.Effects.RemoveAll(e => e.Key == effectKey);
        var delta = new CapacityVector(executiveDelta, auditoryDelta, locomotionDelta);
        if (delta != default) plan.Effects.Add(new(effectKey, delta));
        var capacity = new CapacityVector(
            Math.Max(0, 100 + plan.Effects.Sum(e => e.Delta.Executive)),
            Math.Max(0, 100 + plan.Effects.Sum(e => e.Delta.Auditory)),
            Math.Max(0, 100 + plan.Effects.Sum(e => e.Delta.Locomotion)));
        Replan(ctx, plan with { EffectiveCapacity = capacity });
    }

    [Transaction("enter_clinic", Description = "结束通勤并登记治疗占用。")]
    [Export]
    private void EnterClinic(PluginTransactionContext ctx)
    {
        var plan = ctx.States.Get(Current);
        int index = plan.Activities.FindIndex(a => a.Id == "commute");
        plan.Activities[index] = plan.Activities[index] with { Mode = ActivityMode.Completed, Allocated = default };
        plan.Activities.Add(new("clinic_treatment", 1, new(10, 0, 0), 5, default, ActivityMode.Paused, false));
        Replan(ctx, plan);
    }

    private static void Replan(PluginTransactionContext ctx, VectorPlan plan)
    {
        // 1. 显式稳定顺序防止同优先级活动因容器迭代次序不同而互相抢占。
        var remaining = plan.EffectiveCapacity;
        var sorted = plan.Activities.OrderBy(a => a.Priority).ThenBy(a => a.Id, StringComparer.Ordinal);
        var next = new List<VectorActivity>();
        foreach (var entry in sorted)
        {
            if (entry.Locked || entry.Mode == ActivityMode.Completed)
            {
                next.Add(entry);
                continue;
            }
            var need = entry.Demand;
            double executive = Math.Min(need.Executive, remaining.Executive);
            if (remaining.Auditory < need.Auditory || remaining.Locomotion < need.Locomotion ||
                (executive < need.Executive && (entry.Minimum <= 0 || executive < entry.Minimum)))
            {
                // 2. 不能安全执行时同步停止 Work。恢复容量不能越过显式暂停锁。
                if (entry.Id == "work") ctx.Invoke("work.pause");
                next.Add(entry with { Allocated = default, Mode = ActivityMode.Paused, Locked = entry.Id == "work" });
                continue;
            }
            next.Add(entry with
            {
                Allocated = need with { Executive = executive },
                Mode = executive < need.Executive ? ActivityMode.Degraded : ActivityMode.Active
            });
            remaining = new(remaining.Executive - executive, remaining.Auditory - need.Auditory, remaining.Locomotion - need.Locomotion);
        }
        ctx.States.Set(Current, plan with { Activities = next });
    }

    [Query("inspect", Description = "验收三维分配。")]
    [Export]
    private VectorPlan Inspect(PluginQueryContext ctx) => ctx.States.Get(Current);
}

/// <summary>客观交通状态，变更后不允许先前路线的回包继续生效。</summary>
/// <param name="RoadClosed">道路是否已封闭。</param>
/// <param name="StopAClosed">站点是否已关闭。</param>
/// <param name="AmbientWeatherTick">无关天气事件数。</param>
public sealed record WorldReport(bool RoadClosed, bool StopAClosed, int AmbientWeatherTick);

/// <summary>计划事件由应用授予的外部事件主体提交，模型无此权限。</summary>
[Plugin("world")]
public sealed partial class WorldPlugin : IAvlsPlugin
{
    private static readonly StateRef<WorldReport> State = StateRef.Define("state", new WorldReport(false, false, 0));

    /// <summary>声明路况与站点变更的排期权限。</summary>
    /// <param name="builder">本插件声明收集器。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Require("travel");
        builder.Grant("road_closure", "events", Access.Schedule);
        builder.Grant("close_stop", "events", Access.Schedule);
        builder.Grant("weather", "events", Access.Execute);
        builder.Grant("inspect", "audit", Access.Query);
    }

    [Transaction("road_closure", Modes = Access.Schedule, Description = "封路并触发绕行。")]
    [Export]
    private void CloseRoad(PluginTransactionContext ctx)
    {
        ctx.States.Set(State, ctx.States.Get(State) with { RoadClosed = true });
        ctx.Invoke("travel.detour", new { remaining = 12d, speed = 0.5 });
    }

    [Transaction("close_stop", Modes = Access.Schedule, Description = "关闭甲站并切换下一站。")]
    [Export]
    private void CloseStop(PluginTransactionContext ctx)
    {
        ctx.States.Set(State, ctx.States.Get(State) with { StopAClosed = true });
        ctx.Invoke("travel.close_stop");
    }

    [Transaction("weather", Modes = Access.Execute, Description = "登记不影响路线的天气事件。")]
    [Export]
    private void Weather(PluginTransactionContext ctx)
    {
        var current = ctx.States.Get(State);
        ctx.States.Set(State, current with { AmbientWeatherTick = checked(current.AmbientWeatherTick + 1) });
    }

    [Query("inspect", Description = "核对已发生的客观事件。")]
    [Export]
    private WorldReport Inspect(PluginQueryContext ctx) => ctx.States.Get(State);
}

/// <summary>通勤路线按真实到站顺序转换的阶段。</summary>
public enum TravelPhase
{
    /// <summary>仍在公交车上。</summary>
    OnBus,
    /// <summary>已抵达乙站。</summary>
    AtStopB,
    /// <summary>离开公交后前往诊所。</summary>
    EnRouteToClinic,
    /// <summary>已抵达诊所。</summary>
    ArrivedAtClinic
}

/// <summary>供授权调用者读取的路线摘要，不暴露内部日志。</summary>
/// <param name="Phase">移动阶段。</param>
/// <param name="Location">当前位置。</param>
/// <param name="Destination">目标地点。</param>
/// <param name="RemainingKm">剩余千米数。</param>
/// <param name="SpeedKmPerMin">每分钟移动千米数。</param>
/// <param name="RouteGeneration">路线代次。</param>
/// <param name="AvailableStops">现有开放站点。</param>
public sealed record RouteView(TravelPhase Phase, string Location, string Destination, double RemainingKm,
    double SpeedKmPerMin, int RouteGeneration, List<string> AvailableStops);

/// <summary>路线私有状态和到站审计记录。</summary>
/// <param name="Route">面向模型的路线投影。</param>
/// <param name="MovedKm">已移动里程。</param>
/// <param name="NextStop">下一站名称。</param>
/// <param name="DistanceToNextStopKm">距下一站里程。</param>
/// <param name="RequestedExitStop">乘客要求的站点。</param>
/// <param name="StopBArrivedAt">乙站到达刻度。</param>
/// <param name="ClinicArrivedAt">诊所到达刻度。</param>
public sealed record TravelReport(RouteView Route, double MovedKm, string? NextStop, double? DistanceToNextStopKm,
    string? RequestedExitStop, long? StopBArrivedAt, long? ClinicArrivedAt);

/// <summary>按当前路线积分和预测，提前排入的道路事件可使旧预估失效。</summary>
[Plugin("travel")]
public sealed partial class TravelPlugin : IAvlsPlugin
{
    private static readonly StateRef<TravelReport> Trip = StateRef.Define("trip",
        new TravelReport(new(TravelPhase.OnBus, "OnBus", "Office", 10, 1, 1, ["StopA", "StopB"]), 0, null, null, null, null, null));

    /// <summary>绑定跨插件内部命令与公开路线查询。</summary>
    /// <param name="builder">收集出行声明和求解器。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Require("world");
        builder.Require("attention");
        builder.Require("health");
        builder.Require("cognition");
        builder.Grant("detour", "world", Access.Invoke);
        builder.Grant("close_stop", "world", Access.Invoke);
        builder.Grant("start_clinic", "cognition", Access.Invoke);
        builder.Grant("request_exit_at", "cognition", Access.Invoke);
        builder.Grant("request_exit_at", "llm", Access.Execute);
        builder.Grant("get_route_status", "llm", Access.Query);
        builder.Grant("get_route_status", "cognition", Access.Query);
        builder.Grant("inspect", "audit", Access.Query);
        builder.Evolve(Evolve);
        builder.Predict(Predict);
    }

    private void Evolve(PluginTransactionContext ctx, TimeSpan interval)
    {
        var trip = ctx.States.GetBefore(Trip);
        var route = trip.Route;
        if (route.Phase is not (TravelPhase.OnBus or TravelPhase.EnRouteToClinic)) return;
        var km = route.SpeedKmPerMin * interval.TotalMinutes;
        ctx.States.Set(Trip, trip with
        {
            Route = route with { RemainingKm = Math.Max(0, route.RemainingKm - km) },
            MovedKm = trip.MovedKm + km,
            DistanceToNextStopKm = trip.DistanceToNextStopKm is double left ? Math.Max(0, left - km) : null
        });
    }

    private IEnumerable<Prediction> Predict(PluginReadContext ctx, TimeSpan horizon)
    {
        // 1. 只求解当前有效的目的地，不缓存过去根的下一站和速度。
        var trip = ctx.States.Get(Trip);
        var route = trip.Route;
        var bus = route.Phase == TravelPhase.OnBus && trip.NextStop == "StopB";
        if (!bus && route.Phase != TravelPhase.EnRouteToClinic) yield break;
        if (route.SpeedKmPerMin <= 0) yield break;
        // 2. 分钟换算成首个满足里程的离散刻度，其他同刻任务交由宿主结算。
        double remaining = bus ? trip.DistanceToNextStopKm.GetValueOrDefault() : route.RemainingKm;
        long ticks = checked((long)Math.Ceiling(remaining / route.SpeedKmPerMin * TimeSpan.TicksPerMinute));
        var at = ctx.Now + TimeSpan.FromTicks(Math.Max(ticks, 1));
        if (at <= horizon) yield return new Prediction(at, bus ? "stop_arrival" : "clinic_arrival");
    }

    [Transaction("detour", Description = "应用绕行后的里程与车速。")]
    [Export]
    private void Detour(PluginTransactionContext ctx, [Description("剩余千米")] double remaining, [Description("千米每分钟")] double speed)
    {
        var trip = ctx.States.Get(Trip);
        ctx.States.Set(Trip, trip with { Route = trip.Route with { RemainingKm = remaining, SpeedKmPerMin = speed } });
    }

    [Transaction("close_stop", Description = "甲站关闭，改为乙站。")]
    [Export]
    private void Close(PluginTransactionContext ctx)
    {
        var trip = ctx.States.Get(Trip);
        trip.Route.AvailableStops.Remove("StopA");
        ctx.States.Set(Trip, trip with
        {
            Route = trip.Route with { RouteGeneration = checked(trip.Route.RouteGeneration + 1) },
            NextStop = "StopB", DistanceToNextStopKm = 1
        });
    }

    private bool OnBus(PluginReadContext ctx) => ctx.States.Get(Trip).Route.Phase == TravelPhase.OnBus;

    [Transaction("request_exit_at", Modes = Access.Invoke | Access.Execute, Description = "申请在开放的站点下车。", Consumable = true)]
    [Export, AvailableWhen(nameof(OnBus))]
    private void RequestExit(PluginTransactionContext ctx, [Description("要求停靠的站点")] string stop)
    {
        var trip = ctx.States.Get(Trip);
        if (!OnBus(ctx) || !trip.Route.AvailableStops.Contains(stop)) ctx.Reject("STOP_UNAVAILABLE", "站点不开放。");
        ctx.States.Set(Trip, trip with { RequestedExitStop = stop });
    }

    [Transaction("start_clinic", Description = "从乙站开始三千米就医行程。")]
    [Export]
    private void StartClinic(PluginTransactionContext ctx)
    {
        var trip = ctx.States.Get(Trip);
        if (trip.Route.Phase != TravelPhase.AtStopB) ctx.Reject("NOT_ARRIVED", "尚未到站。");
        ctx.States.Set(Trip, trip with
        {
            Route = trip.Route with
            {
                Phase = TravelPhase.EnRouteToClinic, Location = "EnRouteToClinic", Destination = "Clinic",
                RemainingKm = 3, SpeedKmPerMin = 0.5
            },
            NextStop = null, DistanceToNextStopKm = null
        });
    }

    [Transaction("stop_arrival", Modes = Access.Predict)]
    private void StopArrival(PluginTransactionContext ctx)
    {
        var trip = ctx.States.Get(Trip);
        if (!OnBus(ctx) || trip.NextStop != "StopB" || trip.DistanceToNextStopKm > 1e-9) return;
        ctx.States.Set(Trip, trip with
        {
            Route = trip.Route with { Location = "StopB", Phase = TravelPhase.AtStopB },
            DistanceToNextStopKm = 0, StopBArrivedAt = ctx.Now.Ticks
        });
    }

    [Transaction("clinic_arrival", Modes = Access.Predict)]
    private void ClinicArrival(PluginTransactionContext ctx)
    {
        var trip = ctx.States.Get(Trip);
        if (trip.Route.Phase != TravelPhase.EnRouteToClinic || trip.Route.RemainingKm > 1e-9) return;
        ctx.States.Set(Trip, trip with
        {
            Route = trip.Route with { Location = "Clinic", Phase = TravelPhase.ArrivedAtClinic, RemainingKm = 0, SpeedKmPerMin = 0 },
            ClinicArrivedAt = ctx.Now.Ticks
        });
        ctx.Invoke("attention.enter_clinic");
        ctx.Invoke("health.begin_recovery");
    }

    [Query("get_route_status", Description = "检查当前路线代次与可用站点。")]
    [Export]
    private RouteView Route(PluginQueryContext ctx) => ctx.States.Get(Trip).Route;

    [Query("inspect", Description = "验收到站时间和已移动里程。")]
    [Export]
    private TravelReport Inspect(PluginQueryContext ctx) => ctx.States.Get(Trip);
}
