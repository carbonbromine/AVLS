// ============================================================================
// 模块分层：Domain / Plugin - 损伤与复核（Avls.LifeCorePrototype）
// 文件职责：连续、突发损伤共享协调函数，复核请求通过私有到期动作结算。
// ============================================================================

using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Avls.Framework;

namespace Avls.LifeCorePrototype;

/// <summary>历史场景采用的连续健康值与失能标记。</summary>
/// <param name="Health">客观健康指数。</param>
/// <param name="Severe">是否已处于严重状态。</param>
public sealed record InjuryStatus(double Health, bool Severe);

/// <summary>预测损伤与外部突发损伤复用相同的协调动作。</summary>
/// <param name="initialHealth">初始健康，必须高于严重阈值。</param>
[Plugin("health")]
public sealed partial class InjuryPlugin(double initialHealth) : IAvlsPlugin
{
    private readonly StateRef<double> _health = StateRef.Define("health", initialHealth, "基础健康", 0, 100);
    private static readonly StateRef<bool> Severe = StateRef.Define("severe", false);

    /// <summary>零点单独作为停止边界，防止大跨度推进时读到负值。</summary>
    /// <param name="builder">声明收集器。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Require("attention");
        builder.Require("mind");
        builder.Grant("injure", "events", Access.Execute);
        builder.Grant("inspect", "audit", Access.Query);
        builder.Linear(_health, ctx => ctx.States.Get(_health) > 0 ? -1d / 60 : 0)
            .OnCrossBelow(30, "threshold").OnCrossBelow(0, "zero");
        builder.Constraint(ctx =>
        {
            if (ctx.States.Get(_health) <= 30 && !ctx.States.Get(Severe))
                throw new InvalidOperationException("严重状态必须已同步协调。");
        });
    }

    [Transaction("zero", Modes = Access.Predict)]
    private void Stop(PluginTransactionContext ctx) => ctx.States.Set(_health, 0d);

    [Transaction("threshold", Modes = Access.Predict)]
    private void Cross(PluginTransactionContext ctx) => Apply(ctx, 0, "predicted-decay");

    [Transaction("injure", Modes = Access.Execute, Description = "提交即时健康损伤。")]
    [Export]
    private void Injure(PluginTransactionContext ctx, [Description("损伤量")][Range(0, 100)] double amount) =>
        Apply(ctx, amount, "external-execute");

    private void Apply(PluginTransactionContext ctx, double amount, string source)
    {
        double after = Math.Max(0, ctx.States.Get(_health) - amount);
        ctx.States.Set(_health, after);
        if (after > 30 || ctx.States.Get(Severe)) return;
        ctx.States.Set(Severe, true);
        ctx.Invoke("attention.apply", new { key = "health.severe_injury", delta = -60, cognition = 0 });
        ctx.Invoke("mind.stimulus", new { source = "health.severe_injury", severity = 0.95, summary = source, minutes = 10 });
    }

    [Query("inspect", Description = "核对健康指数与失能状态。")]
    [Export]
    private InjuryStatus Inspect(PluginQueryContext ctx) => new(ctx.States.Get(_health), ctx.States.Get(Severe));
}

/// <summary>感知到的刺激。</summary>
/// <param name="Source">来源。</param>
/// <param name="Severity">强度。</param>
/// <param name="Summary">主体可感知的摘要。</param>
/// <param name="ObservedAt">观测刻度。</param>
public sealed record Stimulus(string Source, double Severity, string Summary, long ObservedAt);

/// <summary>记录已感知刺激、等待的建议及处置统计。</summary>
/// <param name="Generation">当前上下文代次。</param>
/// <param name="Stimuli">可感知刺激。</param>
/// <param name="Requests">各次请求和处置。</param>
/// <param name="Keys">应用过的响应键。</param>
/// <param name="FallbackCount">到期兜底次数。</param>
/// <param name="IncapableFallbackCount">无认知容量时的处置次数。</param>
public sealed record MindReport(int Generation, List<Stimulus> Stimuli, List<AdviceRequest> Requests, List<string> Keys,
    int FallbackCount, int IncapableFallbackCount);

/// <summary>在逻辑世界内管理建议生命周期，异步等待始终位于应用外侧。</summary>
[Plugin("mind")]
public sealed partial class MindPlugin : IAvlsPlugin
{
    private static readonly StateRef<MindReport> Ledger = StateRef.Define("ledger", new MindReport(1, [], [], [], 0, 0));

    /// <summary>区分事件注入、模型回包与只读验收。</summary>
    /// <param name="builder">收集显式依赖和权限。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Require("health");
        builder.Require("behavior");
        builder.Require("attention");
        builder.Grant("stimulus", "health", Access.Invoke);
        builder.Grant("stimulus", "events", Access.Execute);
        builder.Grant("respond", "llm", Access.Execute);
        builder.Grant("advance_generation", "events", Access.Execute);
        builder.Grant("inspect", "audit", Access.Query);
    }

    [Transaction("stimulus", Modes = Access.Execute | Access.Invoke, Description = "记录刺激并按强度发起复核。")]
    [Export]
    private void Submit(PluginTransactionContext ctx, [Description("来源")] string source,
        [Description("强度")][Range(0, 1)] double severity, [Description("摘要")] string summary,
        [Description("超时分钟数")][Range(1, 1440)] int minutes)
    {
        var ledger = ctx.States.Get(Ledger);
        ledger.Stimuli.Add(new(source, severity, summary, ctx.Now.Ticks));
        if (severity >= 0.7)
        {
            // 1. 零容量时不向未来工作队列插入无意义的超时项。
            bool capable = ctx.Query<double>("attention.cognitive") > 0;
            var id = ledger.Requests.Count + 1;
            var at = capable ? ctx.Now + TimeSpan.FromMinutes(minutes) : ctx.Now;
            ledger.Requests.Add(new(id, ledger.Generation, source, ctx.Now.Ticks, at.Ticks,
                capable ? CognitiveRequestStatus.Pending : CognitiveRequestStatus.DeterministicIncapableHandled,
                capable ? null : "deterministic:incapable-safe-mode"));
            // 2. 请求与排期同根提交，不能因异步模型尚未开始工作而漏掉截止点。
            if (capable) ctx.Schedule("timeout", at, new { id });
            else ledger = ledger with { IncapableFallbackCount = checked(ledger.IncapableFallbackCount + 1) };
        }
        ctx.States.Set(Ledger, ledger);
    }

    [Transaction("timeout", Modes = Access.Schedule)]
    private void Timeout(PluginTransactionContext ctx, int id)
    {
        var ledger = ctx.States.Get(Ledger);
        var request = ledger.Requests[id - 1];
        if (request.Status != CognitiveRequestStatus.Pending) return;
        ledger.Requests[id - 1] = request with { Status = CognitiveRequestStatus.TimedOutFallback, Resolution = "fallback:auto-stabilize" };
        ctx.States.Set(Ledger, ledger with { FallbackCount = checked(ledger.FallbackCount + 1) });
    }

    [Transaction("advance_generation", Modes = Access.Execute, Description = "使旧认知代次的响应失效。")]
    [Export]
    private void AdvanceGeneration(PluginTransactionContext ctx)
    {
        var ledger = ctx.States.Get(Ledger);
        ctx.States.Set(Ledger, ledger with { Generation = checked(ledger.Generation + 1) });
    }

    [Transaction("respond", Modes = Access.Execute, Description = "核验异步响应并原子应用建议。", Consumable = true)]
    [Export]
    private string Respond(PluginTransactionContext ctx, [Description("请求编号")] int id,
        [Description("请求的上下文代次")] int generation, [Description("响应幂等键")] string key,
        [Description("确认、暂停或恢复")] string action)
    {
        var ledger = ctx.States.Get(Ledger);
        if (ledger.Keys.Contains(key)) return "duplicate-idempotent";
        if (id < 1 || id > ledger.Requests.Count) ctx.Reject("request-not-found", "请求不存在。");
        var request = ledger.Requests[id - 1];
        if (generation != ledger.Generation || generation != request.RouteGenerationSnapshot)
            ctx.Reject("stale-generation", "响应代次不匹配。");
        if (request.Status == CognitiveRequestStatus.TimedOutFallback || ctx.Now.Ticks > request.ExpiresAt)
            ctx.Reject("request-expired", "请求已过期。");
        if (request.Status != CognitiveRequestStatus.Pending) return "already-settled-idempotent";

        if (action.StartsWith("pause:", StringComparison.Ordinal)) ctx.Invoke("behavior.pause", new { id = action[6..] });
        else if (action.StartsWith("resume:", StringComparison.Ordinal)) ctx.Invoke("behavior.resume", new { id = action[7..] });
        else if (action != "ack") ctx.Reject("unsupported-action", "不支持的动作。");
        ledger.Keys.Add(key);
        ledger.Requests[id - 1] = request with { Status = CognitiveRequestStatus.Completed, Resolution = action };
        ctx.States.Set(Ledger, ledger);
        return $"applied:{action}";
    }

    [Query("inspect", Description = "核验信号与请求生命周期。")]
    [Export]
    private MindReport Inspect(PluginQueryContext ctx) => ctx.States.Get(Ledger);
}
