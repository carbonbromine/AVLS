// ============================================================================
// 模块分层：Domain / Plugin - 损伤与复核（Avls.LifeCorePrototype）
// 文件职责：连续、突发损伤共享协调函数，复核请求通过私有到期动作结算。
// ============================================================================

using System.ComponentModel;
using System.Text;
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
    // 每点对应一分钟的逻辑刻度，外部小数只在进入世界时舍入一次。切分演化不再累积浮点误差。
    private const long PerPoint = TimeSpan.TicksPerMinute;
    private const long SevereLine = 30 * PerPoint;
    private readonly StateRef<long> _health = StateRef.Define("health", ToTicks(initialHealth), "健康余量刻度", 0, 100 * PerPoint);

    private static long ToTicks(double value) => checked((long)Math.Round(value * PerPoint, MidpointRounding.ToEven));
    private static readonly StateRef<bool> Severe = StateRef.Define("severe", false);

    /// <summary>用相同的整数刻度计算首个严重时刻和累计消耗，耗尽后钳制到零。</summary>
    /// <param name="builder">声明收集器。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Require("attention");
        builder.Require("mind");
        builder.Grant("injure", "events", Access.Execute);
        builder.Grant("inspect", "audit", Access.Query);
        builder.Grant("use_capacity", "events", Access.Schedule);
        builder.Predict((ctx, horizon) =>
        {
            // 每轮只需要当前值与严重线之间的精确差值，起点已达线时不再重复触发。
            var remaining = ctx.States.Get(_health) - SevereLine;
            if (remaining <= 0 || remaining > (horizon - ctx.Now).Ticks) return [];
            return [new Prediction(ctx.Now + TimeSpan.FromTicks(remaining), "threshold")];
        });
        builder.EvolveFromBefore(ctx =>
            ctx.Set(_health, Math.Max(0, ctx.Before.Get(_health) - ctx.Duration.Ticks)));
        builder.Constraint(ctx =>
        {
            if (ctx.States.Get(_health) <= SevereLine && !ctx.States.Get(Severe))
                throw new InvalidOperationException("严重状态必须已同步协调。");
        });
    }

    private bool Able(PluginReadContext ctx) => !ctx.States.Get(Severe);

    [Transaction("use_capacity", Modes = Access.Schedule, Description = "仅在具有执行能力时登记计划活动。", Consumable = true)]
    [Export, AvailableWhen(nameof(Able))]
    private void UseCapacity(PluginTransactionContext ctx)
    {
        if (!Able(ctx)) ctx.Reject("INCAPABLE", "当前活动无法执行。");
        ctx.Invoke(new("attention.apply"), new { key = "planned", delta = -1, cognition = 0 });
    }

    [Transaction("threshold", Modes = Access.Predict)]
    private void Cross(PluginTransactionContext ctx) => Apply(ctx, 0, "predicted-decay");

    [Transaction("injure", Modes = Access.Execute, Description = "提交即时健康损伤。")]
    [Export]
    private void Injure(PluginTransactionContext ctx, [Description("损伤量")][Range(0, 100)] double amount) =>
        Apply(ctx, amount, "external-execute");

    private void Apply(PluginTransactionContext ctx, double amount, string source)
    {
        long after = Math.Max(0, ctx.States.Get(_health) - ToTicks(amount));
        ctx.States.Set(_health, after);
        if (after > SevereLine || ctx.States.Get(Severe)) return;
        ctx.States.Set(Severe, true);
        ctx.Invoke(new("attention.apply"), new { key = "health.severe_injury", delta = -60, cognition = 0 });
        ctx.Invoke(new("mind.stimulus"), new { source = "health.severe_injury", severity = 0.95, summary = source, minutes = 10 });
    }

    [Query("inspect", Description = "核对健康指数与失能状态。")]
    [Export]
    private InjuryStatus Inspect(PluginQueryContext ctx) => new((double)ctx.States.Get(_health) / PerPoint, ctx.States.Get(Severe));
}

/// <summary>感知到的刺激。</summary>
/// <param name="Source">来源。</param>
/// <param name="Severity">强度。</param>
/// <param name="Summary">主体可感知的摘要。</param>
/// <param name="ObservedAt">观测刻度。</param>
public sealed record Stimulus(string Source, double Severity, string Summary, long ObservedAt);

/// <summary>仅管理记录长度，不持有第二份权威记录。进行中的建议永远不被历史挤掉。</summary>
internal static class Retention
{
    // 对单字段长度和列表大小同时设限，防止多个合法字符串合成一个超长状态槽。
    internal const int ActiveLimit = 16;
    internal static void Append<T>(List<T> list, T entry, int limit)
    {
        if (list.Count == limit) list.RemoveAt(0);
        list.Add(entry);
    }

    internal static void Trim(List<AdviceRequest> requests)
    {
        while (requests.Count(r => r.Status != CognitiveRequestStatus.Pending) > 16)
            requests.RemoveAt(requests.FindIndex(r => r.Status != CognitiveRequestStatus.Pending));
    }

    // 主观摘要可能被多个槽引用，只保留前四十八个完整 Unicode 标量。
    internal static string Summary(string text) => string.Concat(text.EnumerateRunes().Take(48));
}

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
    private static readonly StateRef<int> LastId = StateRef.Define("last_id", 0);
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

    [Transaction("stimulus", Modes = Access.Execute | Access.Invoke, Description = "记录刺激并按强度发起复核。", Consumable = true)]
    [Export]
    private void Submit(PluginTransactionContext ctx, [Description("来源")] string source,
        [Description("强度")][Range(0, 1)] double severity, [Description("摘要")] string summary,
        [Description("超时分钟数")][Range(1, 1440)] int minutes)
    {
        var ledger = ctx.States.Get(Ledger);
        Retention.Append(ledger.Stimuli, new(Retention.Summary(source), severity, Retention.Summary(summary), ctx.Now.Ticks), 24);
        if (severity >= 0.7)
        {
            // 1. 零容量时不向未来工作队列插入无意义的超时项。
            bool capable = ctx.Query(new("attention.cognitive")).Result.GetDouble() > 0;
            if (capable && ledger.Requests.Count(r => r.Status == CognitiveRequestStatus.Pending) >= Retention.ActiveLimit)
            {
                // 内部严重伤病属于必达边界，不能因模型积压使健康演化回滚。
                // 保留刚记录的刺激，自动安全处置已由健康和注意力模块完成。
                if (ctx.Caller == "health")
                {
                    ctx.States.Set(Ledger, ledger);
                    return;
                }
                ctx.Reject("BUSY", "活跃复核已满。");
            }
            var id = checked(ctx.States.Get(LastId) + 1);
            ctx.States.Set(LastId, id);
            var at = capable ? ctx.Now + TimeSpan.FromMinutes(minutes) : ctx.Now;
            ledger.Requests.Add(new(id, ledger.Generation, Retention.Summary(source), ctx.Now.Ticks, at.Ticks,
                capable ? CognitiveRequestStatus.Pending : CognitiveRequestStatus.DeterministicIncapableHandled,
                capable ? null : "deterministic:incapable-safe-mode"));
            // 2. 请求与排期同根提交，不能因异步模型尚未开始工作而漏掉截止点。
            if (capable) ctx.Schedule("timeout", at, new { id });
            else ledger = ledger with { IncapableFallbackCount = checked(ledger.IncapableFallbackCount + 1) };
        }
        Retention.Trim(ledger.Requests);
        ctx.States.Set(Ledger, ledger);
    }

    [Transaction("timeout", Modes = Access.Schedule)]
    private void Timeout(PluginTransactionContext ctx, int id)
    {
        var ledger = ctx.States.Get(Ledger);
        int index = ledger.Requests.FindIndex(r => r.RequestId == id);
        if (index < 0) return;
        var request = ledger.Requests[index];
        if (request.Status != CognitiveRequestStatus.Pending) return;
        ledger.Requests[index] = request with { Status = CognitiveRequestStatus.TimedOutFallback, Resolution = "fallback:auto-stabilize" };
        Retention.Trim(ledger.Requests);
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
        [Description("请求的上下文代次")] int generation, [Description("响应幂等键")][StringLength(64, MinimumLength = 1)] string key,
        [Description("确认、暂停或恢复")] string action)
    {
        var ledger = ctx.States.Get(Ledger);
        if (ledger.Keys.Contains(key)) return "duplicate-idempotent";
        int index = ledger.Requests.FindIndex(r => r.RequestId == id);
        if (index < 0) ctx.Reject("request-not-found", "请求不存在。");
        var request = ledger.Requests[index];
        if (generation != ledger.Generation || generation != request.RouteGenerationSnapshot)
            ctx.Reject("stale-generation", "响应代次不匹配。");
        if (request.Status == CognitiveRequestStatus.TimedOutFallback || ctx.Now.Ticks > request.ExpiresAt)
            ctx.Reject("request-expired", "请求已过期。");
        if (request.Status != CognitiveRequestStatus.Pending) return "already-settled-idempotent";

        if (action.StartsWith("pause:", StringComparison.Ordinal)) ctx.Invoke(new("behavior.pause"), new { id = action[6..] });
        else if (action.StartsWith("resume:", StringComparison.Ordinal)) ctx.Invoke(new("behavior.resume"), new { id = action[7..] });
        else if (action != "ack") ctx.Reject("unsupported-action", "不支持的动作。");
        Retention.Append(ledger.Keys, key, 24);
        ledger.Requests[index] = request with { Status = CognitiveRequestStatus.Completed, Resolution = Retention.Summary(action) };
        Retention.Trim(ledger.Requests);
        ctx.States.Set(Ledger, ledger);
        return $"applied:{action}";
    }

    [Query("inspect", Description = "核验信号与请求生命周期。")]
    [Export]
    private MindReport Inspect(PluginQueryContext ctx) => ctx.States.Get(Ledger);
}
