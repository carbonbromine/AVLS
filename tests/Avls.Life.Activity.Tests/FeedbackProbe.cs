// ============================================================================
// 模块分层：Test - Activity（Avls.Life.Activity.Tests）
// 文件职责：提供最小只读观察者、独立消费游标及同根嵌套回滚反例。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;

namespace Avls.Life.Activity.Tests;

/// <summary>观察者自己的进度和最近一次明确登记的漏失区间。</summary>
internal sealed record Cursor(long After, long MissingFrom = 0, long MissingThrough = 0, int Count = 0);

/// <summary>只读取本角色的有限记录，消费和确认仅写观察者自身。</summary>
[Plugin("observer")]
internal sealed partial class FeedbackProbe : IAvlsPlugin
{
    private const string Window = "lc.activity.feedback";
    private readonly StateRef<Cursor> _cursor = StateRef.Define<Cursor>("cursor", new(0));

    /// <summary>测试客户端可验收观察结果，观察者自身没有控制权。</summary>
    /// <param name="builder">测试插件声明。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.RequireState<FeedbackWindow>(Window);
        builder.Grant("peek", "tester", Access.Query);
        builder.Grant("cursor", "tester", Access.Query);
        builder.Grant("consume", "tester", Access.Execute);
        builder.Grant("isolation", "tester", Access.Execute);
        builder.Grant("maximum", "tester", Access.Query);
        builder.Grant("outcome", "tester", Access.Query);
    }

    [Query("peek", Description = "无副作用的窗口快照"), Export]
    private FeedbackWindow Peek(PluginQueryContext ctx) => ctx.States.Get<FeedbackWindow>(Window);

    [Query("cursor", Description = "已消费进度"), Export]
    private Cursor Progress(PluginQueryContext ctx) => ctx.States.Get(_cursor);

    [Transaction("isolation", Modes = Access.Execute, Description = "检查角色观察权限"), Export]
    private bool Isolation(PluginTransactionContext ctx) =>
        !ctx.Discover().Any(c => c.Name.StartsWith("lc.activity.", StringComparison.Ordinal)) &&
        ctx.States.Discover().Where(s => s.Name.StartsWith("lc.activity.", StringComparison.Ordinal))
            .Select(s => s.Name).SequenceEqual([Window]) &&
        ctx.Query(new("lc.activity.handoff"), new { activityId = 1L }, FailureMode.Optional).Status == CallStatus.Unauthorized;

    [Transaction("consume", Modes = Access.Execute, Consumable = true, Description = "读取已提交页和可回滚的进度"), Export]
    private FeedbackPage Consume(PluginTransactionContext ctx, [Description("每页条数")] int limit,
        [Description("消费后拒绝本根")] bool rollback)
    {
        // 1. 固定取起点快照，缺口必须先保存范围才能从保留区间继续。
        var window = ctx.States.GetBefore<FeedbackWindow>(Window);
        var cursor = ctx.States.Get(_cursor);
        var page = window.ReadAfter(cursor.After, limit);
        if (page.Status == "Gap")
            cursor = cursor with { MissingFrom = cursor.After + 1, MissingThrough = window.FirstRetained - 1,
                After = window.FirstRetained - 1 };
        // 2. 按序消费。用计数表示本插件的处理效果，拒绝时与确认游标一同回滚。
        foreach (var fact in page.Items)
        {
            if (fact.Seq != cursor.After + 1) throw new InvalidOperationException("事件不连续。");
            cursor = cursor with { After = fact.Seq, Count = checked(cursor.Count + 1) };
        }
        ctx.States.Set(_cursor, cursor);
        if (rollback) ctx.Reject("UNDO", "回滚本次消费");
        return page;
    }

    [Query("maximum", Description = "最大长度标识和计数器通过真实输出编解码"), Export]
    private FeedbackWindow Maximum(PluginQueryContext ctx)
    {
        const long top = long.MaxValue;
        string text = new('Z', 48);
        return new(top - 63, top, [.. Enumerable.Range(0, 64).Select(i =>
            new ActionFact(top - 63 + i, top, text, top, text, "ConfirmedCompleted", top, top))]);
    }

    [Query("outcome", Description = "最长结果字段通过真实编解码"), Export]
    private OutcomeView Outcome(PluginQueryContext ctx)
    {
        string text = new('Z', 48);
        return new(text, text, long.MaxValue, "SessionFailed", text, text, long.MaxValue);
    }
}

/// <summary>同根先结算另一活动再返回，验证窗口续号与外层拒绝的原子性。</summary>
[Plugin("nested")]
internal sealed partial class Nested(bool reject) : IAvlsPlugin
{
    private readonly StateRef<Evidence> _evidence = StateRef.Define<Evidence>("evidence", new([], []));
    internal static ActionBinding Open => ActionBinding.For<StartInput, Started>(new("open", "nested.open",
        [new("idle", 0, 0)], [new("Pending", Effect.Accepted)], IdPath: "sessionId"));
    internal static ActionBinding Trigger => ActionBinding.For<StartInput, Started>(new("trigger", "nested.trigger",
        [new("idle", 0, 0)], [new("Sent", Effect.Done)]));

    /// <summary>业务只公开当前会话证据。</summary>
    /// <param name="builder">本插件绑定。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.GrantRead(_evidence, "lc.activity");
        builder.Grant("open", "lc.activity", Access.Invoke);
        builder.Grant("trigger", "lc.activity", Access.Invoke);
    }

    [Transaction("open", Description = "登记被动等待"), Export]
    private Started Begin(PluginTransactionContext ctx, [Description("防重键")] long operationKey)
    {
        ctx.States.Set(_evidence, new([], [new("N1", operationKey, 1, false)]));
        return new("Pending", "N1");
    }

    [Transaction("trigger", Description = "先提示结束再决定是否拒绝"), Export]
    private Started TriggerCompletion(PluginTransactionContext ctx, [Description("防重键")] long operationKey)
    {
        var old = ctx.States.Get(_evidence).Sessions.Single();
        ctx.States.Set(_evidence, new([], [old with { Completed = true, Version = 2 }]));
        for (int i = 0; i < 2; i++)
            ctx.Invoke(new("lc.activity.signal"), new { fact = "session", subject = old.Id, version = 2L });
        if (reject) ctx.Reject("UNDO", "嵌套提交后拒绝");
        return new("Sent", null);
    }
}
