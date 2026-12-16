// ============================================================================
// 模块分层：Domain / Plugin - 健康（Avls.Life.Health）
// 文件职责：注册私有阈值事务，按主体过滤重症工具，同根协调离散损伤。
// ============================================================================

using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Avls.Framework;

namespace Avls.Life.Health;

/// <summary>健康子系统向验收主体提供的客观状态。普通认知调用者只能取得已知部分。</summary>
/// <param name="HealthValue">虚拟指数，范围为零至一百。</param>
/// <param name="Severe">是否已进入严重区间。</param>
/// <param name="KnownSevere">是否有诊断证据。</param>
/// <param name="MedicineActive">药效计时是否尚未结束。</param>
/// <param name="MedicineExpiredCount">私有到期事务结算次数。</param>
/// <param name="HospitalVisits">已接受的就医次数。</param>
/// <param name="IcuRequestCount">已接受的重症请求次数。</param>
/// <param name="InTreatment">是否正按恢复速率演化。</param>
/// <param name="RecoveredAt">上穿恢复线的绝对逻辑刻度，未发生时为空。</param>
public sealed record HealthReport(double HealthValue, bool Severe, bool KnownSevere, bool MedicineActive,
    int MedicineExpiredCount, int HospitalVisits, int IcuRequestCount, bool InTreatment, long? RecoveredAt);

/// <summary>主体能够感知的内容，排除未确诊病因和真实指数。</summary>
/// <param name="KnownSevere">已明确诊断的严重状态。</param>
/// <param name="PerceivedSummary">最近一次不适信号。</param>
/// <param name="MedicineActive">常规药效是否生效。</param>
/// <param name="IcuRequestCount">已知治疗请求数。</param>
/// <param name="HospitalVisits">已就医次数。</param>
public sealed record KnownConditions(bool KnownSevere, string PerceivedSummary, bool MedicineActive,
    int IcuRequestCount, int HospitalVisits);

/// <summary>把连续下降、离散冲击与治疗统一到一组私有边界事务。</summary>
/// <remarks>数值与时间仅供仿真验收。跨插件只使用名称、查询和显式授权，普通字段只保存配置。</remarks>
/// <param name="fast">采用九十秒下穿的短时演示参数。</param>
/// <param name="journey">采用通勤场景，重症立即确诊，但必须实际到诊所才开始恢复。</param>
[Plugin("health")]
public sealed partial class HealthPlugin(bool fast = false, bool journey = false) : IAvlsPlugin
{
    // 为不同情境保留不同初值。符号不包含运行时身份，也不在实例中缓存解码对象。
    private readonly StateRef<double> _value = StateRef.Define("value", fast ? 80d : 60d, "健康指数", 0, 100);
    private static readonly StateRef<bool> Severe = StateRef.Define("severe", false);
    private static readonly StateRef<bool> Known = StateRef.Define("known", false);
    private static readonly StateRef<bool> Treatment = StateRef.Define("treatment", false);
    private static readonly StateRef<bool> Medicine = StateRef.Define("medicine", false);
    private static readonly StateRef<int> Expired = StateRef.Define("expired", 0);
    private static readonly StateRef<int> Visits = StateRef.Define("visits", 0);
    private static readonly StateRef<int> Requests = StateRef.Define("requests", 0);
    private static readonly StateRef<long> Recovered = StateRef.Define("recovered", -1L);

    private double Threshold => fast ? 30d : 50d;

    /// <summary>仅为有需要的角色开放相应模式，并声明与感知的双向依赖。</summary>
    /// <param name="builder">本插件的声明收集器，尚未建立运行时绑定。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Require("attention");
        builder.Require("perception");
        if (journey)
        {
            builder.Require("travel");
            builder.Grant("begin_recovery", "travel", Access.Invoke);
            builder.Grant("request_icu", "cognition", Access.Invoke);
        }
        foreach (string principal in new[] { "llm", "emergency" })
        {
            builder.Grant("request_icu", principal, Access.Execute);
            builder.Grant("get_known_conditions", principal, Access.Query);
            builder.Grant("go_to_hospital", principal, Access.Execute);
            builder.Grant("take_medicine", principal, Access.Execute | Access.Schedule);
        }
        builder.Grant("confirm_diagnosis", "emergency", Access.Execute);
        builder.Grant("inspect", "audit", Access.Query);
        builder.Grant("apply_damage", "events", Access.Execute);
        builder.Grant("recover_then_request", "events", Access.Execute);

        // 1. 严重且未治疗时停止下降。治疗开始后从下一段 Before 积分，避免回算已经走完的区间。
        builder.Linear(_value, ctx =>
        {
            if (ctx.States.Get(Treatment)) return 5d / 60;
            if (ctx.States.Get(Severe) || ctx.States.Get(Recovered) >= 0) return 0;
            return fast ? -50d / 90 : -2d / 60;
        }).OnCrossBelow(Threshold, "serious").OnCrossAbove(80, "recover");

        // 2. 所有写入路线都必须维护这个关系。即使业务遗漏了同步协调也不能发布错误根。
        builder.Constraint(ctx =>
        {
            if (ctx.States.Get(_value) <= Threshold && !ctx.States.Get(Severe))
                throw new InvalidOperationException("越过严重线时必须同步更新能力限制。");
        });
    }

    [Transaction("serious", Modes = Access.Predict | Access.Invoke)]
    private void Serious(PluginTransactionContext ctx)
    {
        if (ctx.States.Get(Severe) || ctx.States.Get(_value) > Threshold) return;
        ctx.States.Set(Severe, true);
        ctx.States.Set(Known, journey);
        // 先修正客观能力，再报告主观信号。两次调用和本地写入共享一个根。
        ApplyCapacity(ctx, -60d);
        ctx.Invoke(new("perception.record_symptom"), new { summary = journey ? "acute-severe-illness-on-bus" : "severe-fatigue-unexplained" });
    }

    private void ApplyCapacity(PluginTransactionContext ctx, double delta)
    {
        // 通勤还需要听觉与运动容量。该场景沿用按来源合并的向量契约。
        if (journey)
            ctx.Invoke(new("attention.apply_capacity_effect"), new
            {
                effectKey = "health.severe", executiveDelta = delta, auditoryDelta = 0d, locomotionDelta = 0d
            });
        else
            ctx.Invoke(new("attention.apply_capacity_effect"), new { delta });
    }

    [Transaction("apply_damage", Modes = Access.Execute, Description = "施加离散损伤并立即处理越界。")]
    [Export]
    private void ApplyDamage(PluginTransactionContext ctx, [Description("损伤量")][Range(0, 100)] double amount)
    {
        double before = ctx.States.Get(_value);
        double after = Math.Max(0, before - amount);
        ctx.States.Set(_value, after);
        if (before > Threshold && after <= Threshold) ctx.Invoke(new("serious"));
    }

    [Transaction("recover", Modes = Access.Predict | Access.Invoke)]
    private void Recover(PluginTransactionContext ctx)
    {
        if (!ctx.States.Get(Severe) || ctx.States.Get(_value) < 80) return;
        ctx.States.Set(Severe, false);
        ctx.States.Set(Known, false);
        ctx.States.Set(Treatment, false);
        ctx.States.Set(Recovered, ctx.Now.Ticks);
        ApplyCapacity(ctx, 0d);
    }

    [Transaction("recover_then_request", Modes = Access.Execute, Consumable = true, Description = "验证同根恢复后不可再次申请。")]
    [Export]
    private void RecoverThenRequest(PluginTransactionContext ctx)
    {
        ctx.States.Set(_value, 80);
        ctx.Invoke(new("recover"));
        // 自身调用也要以当前草稿判断可用性。第二个动作失败须撤销刚刚恢复的注意力。
        ctx.Invoke(new("request_icu"));
    }

    [Transaction("expire_medicine", Modes = Access.Schedule)]
    private void ExpireMedicine(PluginTransactionContext ctx)
    {
        ctx.States.Set(Medicine, false);
        ctx.States.Set(Expired, checked(ctx.States.Get(Expired) + 1));
    }

    [Transaction("take_medicine", Modes = Access.Execute | Access.Schedule, Consumable = true, Description = "服药并安排十五分钟后结算。")]
    [Export]
    private void TakeMedicine(PluginTransactionContext ctx)
    {
        ctx.States.Set(Medicine, true);
        ctx.Schedule("expire_medicine", ctx.Now + TimeSpan.FromMinutes(15));
    }

    private bool Diagnosed(PluginReadContext ctx) => ctx.States.Get(Severe) && ctx.States.Get(Known);
    private bool Unconfirmed(PluginReadContext ctx) => ctx.States.Get(Severe) && !ctx.States.Get(Known);
    private bool CanRequest(PluginReadContext ctx) => ctx.States.Get(Severe) && (ctx.Caller == "emergency" || ctx.States.Get(Known));

    [Transaction("confirm_diagnosis", Modes = Access.Execute, Consumable = true, Description = "由急救主体确认当前病因。")]
    [Export, AvailableWhen(nameof(Unconfirmed))]
    private void Confirm(PluginTransactionContext ctx)
    {
        if (!ctx.States.Get(Severe)) ctx.Reject("NO_SEVERE_ILLNESS", "没有可确认的严重状态。");
        ctx.States.Set(Known, true);
    }

    [Transaction("go_to_hospital", Modes = Access.Execute, Consumable = true, Description = "确诊后登记就医。")]
    [Export, AvailableWhen(nameof(Diagnosed))]
    private void GoToHospital(PluginTransactionContext ctx)
    {
        if (!Diagnosed(ctx)) ctx.Reject("NOT_KNOWN_SEVERE", "尚未确诊。");
        ctx.States.Set(Visits, checked(ctx.States.Get(Visits) + 1));
    }

    [Transaction("request_icu", Modes = Access.Invoke | Access.Execute, Consumable = true, Description = "严重且确诊，或由急救主体申请重症照护。")]
    [Export, AvailableWhen(nameof(CanRequest))]
    private void Request(PluginTransactionContext ctx)
    {
        if (!CanRequest(ctx)) ctx.Reject("NOT_SEVERE", "不满足重症条件。");
        ctx.States.Set(Requests, checked(ctx.States.Get(Requests) + 1));
        if (!journey) ctx.States.Set(Treatment, true);
    }

    [Transaction("begin_recovery", Description = "实际抵达诊所后开始治疗。")]
    [Export]
    private void BeginRecovery(PluginTransactionContext ctx)
    {
        if (!ctx.States.Get(Severe)) ctx.Reject("NO_INDICATION", "当前无需治疗。");
        ctx.States.Set(Treatment, true);
    }

    [Query("get_known_conditions", Description = "返回已知病况与不适摘要。")]
    [Export]
    private KnownConditions Conditions(PluginQueryContext ctx) => new(ctx.States.Get(Known),
        ctx.Query(new("perception.latest")).Result.GetString()!, ctx.States.Get(Medicine), ctx.States.Get(Requests), ctx.States.Get(Visits));

    [Query("inspect", Description = "验收主体核对客观健康状态。")]
    [Export]
    private HealthReport Inspect(PluginQueryContext ctx) => new(ctx.States.Get(_value), ctx.States.Get(Severe),
        ctx.States.Get(Known), ctx.States.Get(Medicine), ctx.States.Get(Expired), ctx.States.Get(Visits),
        ctx.States.Get(Requests), ctx.States.Get(Treatment), ctx.States.Get(Recovered) is >= 0 and var t ? t : null);
}
