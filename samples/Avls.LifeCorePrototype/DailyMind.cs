// ============================================================================
// 模块分层：Sample - 模型边界（Avls.LifeCorePrototype）
// 文件职责：绑定可信感知及回合，按主体和规范化语义原子复核模型意图。
// ============================================================================

using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Avls.Framework;

namespace Avls.LifeCorePrototype;

/// <summary>模型能拿到的完整观测。时刻均为绝对模拟 tick，没有客观版本与工作标识。</summary>
/// <param name="Turn">该角色的观察轮次。</param>
/// <param name="Target">本轮可操作对象。</param>
/// <param name="Source">获知渠道。</param>
/// <param name="Evidence">直接获得的信息。</param>
/// <param name="ObservedAt">获得证据的时刻。</param>
/// <param name="Earliest">允许执行的最早时刻，包含该 tick。</param>
/// <param name="Expires">回合到期时刻，不含该 tick。</param>
public sealed record SubjectiveView(long Turn, string Target, string Source, string Evidence, long ObservedAt,
    long Earliest, long Expires);

/// <summary>经授权的模型输入。没有可透传的命令名、参数表或世界版本。</summary>
/// <param name="Turn">来自观察的回合标识。</param>
/// <param name="Key">本次回包的稳定键，区分大小写。</param>
/// <param name="Action">领域动作。</param>
/// <param name="Target">观察到的对象。</param>
public sealed record LifeIntent(long Turn, string Key, string Action, string Target)
{
    internal LifeIntent Normalize() => new(Turn, Key.Trim(), Action.Trim().ToLowerInvariant(), Target.Trim().ToLowerInvariant());
}

/// <summary>只登记成功结算的决定。拒绝不在草稿中留下可重放的记录。</summary>
/// <param name="Role">由执行上下文提供的角色。</param>
/// <param name="Input">规范化输入。</param>
public sealed record Decision(string Role, LifeIntent Input);

/// <summary>隔离模型不可见的局部依赖、计费和有限重放历史。</summary>
/// <param name="View">最后一次观察。</param>
/// <param name="Version">当时目标版本。</param>
/// <param name="Active">是否尚未到期。</param>
/// <param name="Charges">成功决定次数。</param>
/// <param name="Decisions">最近十六次已提交的决定。</param>
public sealed record DecisionLog(SubjectiveView View, long Version, bool Active, long Charges, List<Decision> Decisions);

/// <summary>角色观察与唯一意图入口，模型无法选择实际调用的命令。</summary>
[Plugin("mind")]
public sealed partial class DailyMindPlugin : IAvlsPlugin
{
    private const long Minute = TimeSpan.TicksPerMinute;
    private const long Start = 9 * TimeSpan.TicksPerHour;

    // 夹具开始前一分钟已看到稿件，九点正好是第一轮最早可执行时间。
    private static readonly StateRef<DecisionLog> Log = StateRef.Define("log", new DecisionLog(
        new(1, "desk", "place", "桌上的稿件", Start - Minute, Start, Start + 5 * Minute), 1, true, 0, []));

    /// <summary>可信事件主体单独获授排期。写作者只能查询观察并立即提交。</summary>
    /// <param name="builder">认知插件装配器。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Require("agenda");
        builder.Require("place");
        builder.Grant("notice", "routine", Access.Invoke);
        builder.Grant("notice", "place", Access.Invoke);
        builder.Grant("observe", "writer", Access.Query);
        builder.Grant("submit", "writer", Access.Execute);
        builder.Grant("submit", "events", Access.Schedule);
        builder.Grant("inspect", "audit", Access.Query);
        builder.Predict((ctx, horizon) =>
        {
            var log = ctx.States.Get(Log);
            return log.Active && log.View.Expires <= horizon.Ticks
                ? [new Prediction(TimeSpan.FromTicks(log.View.Expires), "expire", new { turn = log.View.Turn })]
                : [];
        });
    }

    [Transaction("expire", Modes = Access.Predict)]
    private void Expire(PluginTransactionContext ctx, long turn)
    {
        // 同一边界也可能刚交付新证据，旧回合到期不得使新证据失效。
        var log = ctx.States.Get(Log);
        if (log.View.Turn == turn) ctx.States.Set(Log, log with { Active = false });
    }

    [Transaction("notice", Description = "登记受信感知证据。")]
    [Export]
    private void Notice(PluginTransactionContext ctx, [Description("本次观察对象")] string target, [Description("可见证据")] string evidence, [Description("局部客观版本")] long version)
    {
        var log = ctx.States.Get(Log);
        long now = ctx.Now.Ticks;
        var view = new SubjectiveView(checked(log.View.Turn + 1), target, ctx.Caller, evidence, now,
            now + Minute, now + 6 * Minute);
        ctx.States.Set(Log, log with { View = view, Version = version, Active = target is "report" or "desk" or "clinic" or "river" });
    }

    private bool Open(PluginReadContext ctx)
    {
        var log = ctx.States.Get(Log);
        return log.Active && ctx.Now.Ticks >= log.View.Earliest && ctx.Now.Ticks < log.View.Expires;
    }

    [Transaction("submit", Modes = Access.Execute | Access.Schedule, Description = "提交本轮的一项生活意图。", Consumable = true)]
    [Export, AvailableWhen(nameof(Open))]
    private void Submit(PluginTransactionContext ctx, [Description("观察轮次")] long turn,
        [Description("回包键"), StringLength(48, MinimumLength = 1)] string key,
        [Description("领域动作"), StringLength(24, MinimumLength = 1)] string action,
        [Description("观察目标"), StringLength(24, MinimumLength = 1)] string target)
    {
        var log = ctx.States.Get(Log);
        var input = new LifeIntent(turn, key, action, target).Normalize();
        if (!Open(ctx) || turn != log.View.Turn || input.Key.Length == 0 || ctx.Caller is not ("writer" or "events"))
            ctx.Reject("STALE", "主体、回合或有效期不符。");
        var previous = log.Decisions.Find(d => d.Input.Turn == turn);
        if (previous != null)
        {
            if (previous.Role != ctx.Caller || previous.Input != input)
                ctx.Reject("CONFLICT", "本轮已经完成其他决定。");
            return;
        }

        // 下面每个分支只构造固定能力所需的参数。来源取自先前的可信感知，永远不接受客户端自报。
        if (input.Target != log.View.Target) ctx.Reject("TARGET", "目标不属于当前证据。");
        switch (log.View.Source, input.Target, input.Action)
        {
            case ("place" or "routine", "desk", "write" or "pack"):
                ctx.Invoke(new("agenda.start"), new { activity = input.Action });
                break;
            case ("routine", "clinic", "move"):
                ctx.Invoke(new("place.move"));
                break;
            case ("place", "report", "read"):
                ctx.Invoke(new("place.read"), new { version = log.Version });
                break;
            case ("place", "river", "fish"):
                ctx.Invoke(new("place.fish"));
                break;
            default:
                ctx.Reject("UNSUPPORTED", "动作与观察不匹配。");
                return;
        }

        Retention.Append(log.Decisions, new(ctx.Caller, input), 16);
        ctx.States.Set(Log, log with { Charges = checked(log.Charges + 1) });
    }

    [Query("observe", Description = "读取已获取的主观观察。")]
    [Export]
    private SubjectiveView Observe(PluginQueryContext ctx) => ctx.States.Get(Log).View;

    [Query("inspect", Description = "审计实际采用的决定。")]
    [Export]
    private DecisionLog Inspect(PluginQueryContext ctx) => ctx.States.Get(Log);
}
