// ============================================================================
// 模块分层：Test - Activity（Avls.Life.Activity.Tests）
// 文件职责：验收 T12–T14 的客观审批与知情边界，消息处理独立占用资源，不能控制行程。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;

namespace Avls.Life.Activity.Tests;

internal sealed record LeaveBook(int Requests, bool Approved);
internal sealed record Awareness(string? RequestId, long SeenAt, Grant[] Grants);

/// <summary>审批属于请假插件。测试读取客观结果不能令角色提前知晓。</summary>
[Plugin("leave")]
internal sealed partial class Leave : IAvlsPlugin
{
    private readonly StateRef<LeaveBook> _book = StateRef.Define<LeaveBook>("book", new(0, false));
    internal static ActionBinding Action => ActionBinding.For<StartInput, Started>(new("apply", "leave.send",
        [new("send", 0, 0, Awake: true)], [new("Sent", Effect.Done)], IdPath: "sessionId", Outputs: ["sessionId"]));

    /// <summary>审批结果只供 Mind 显式查阅和测试端核对。</summary>
    /// <param name="builder">请假业务声明表。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Grant("send", "lc.activity", Access.Invoke);
        builder.Grant("book", "tester", Access.Query);
        builder.Grant("book", "mind", Access.Query);
    }

    [Transaction("send", Description = "发出请假请求"), Export]
    private Started Send(PluginTransactionContext ctx, [Description("尝试键")] long operationKey)
    {
        ctx.States.Set(_book, new(ctx.States.Get(_book).Requests + 1, false));
        ctx.Schedule("approve", ctx.Now + TimeSpan.FromMinutes(12));
        return new("Sent", "R17");
    }

    [Transaction("approve", Modes = Access.Schedule)]
    private void Approve(PluginTransactionContext ctx) =>
        ctx.States.Set(_book, ctx.States.Get(_book) with { Approved = true });

    [Query("book", Description = "核对请求与客观审批结果"), Export]
    private LeaveBook Read(PluginQueryContext ctx) => ctx.States.Get(_book);
}

/// <summary>只发布已读事实。处理消息须取得手部和最低认知点，不能把审批自动当成已读。</summary>
[Plugin("mind")]
internal sealed partial class Mind : IAvlsPlugin
{
    private const string View = "lc.activity.alloc_mind";
    private readonly StateRef<Evidence> _evidence = StateRef.Define<Evidence>("evidence", new([], []));
    private readonly StateRef<long> _seen = StateRef.Define("seen", 0L);

    internal static ActionBinding Action => ActionBinding.For<StartInput, Started>(new("messages", "mind.start",
        [new("phone", 20, 40, Hands.Either, Awake: true)], [new("Started", Effect.Running)], IdPath: "sessionId"));

    /// <summary>公开测试查询与提示入口，角色模型没有决定权或隐藏审批的读权。</summary>
    /// <param name="builder">角色知识插件的授权表。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.RequireState<GrantView>(View);
        builder.GrantRead(_evidence, "lc.activity");
        builder.Grant("start", "lc.activity", Access.Invoke);
        builder.Grant("look", "tester", Access.Execute);
        builder.Grant("inject", "tester", Access.Execute);
        builder.Grant("known", "tester", Access.Query);
    }

    [Transaction("start", Description = "开始处理消息"), Export]
    private Started Begin(PluginTransactionContext ctx, [Description("尝试键")] long operationKey)
    {
        var evidence = ctx.States.Get(_evidence);
        ctx.States.Set(_evidence, evidence with { Sessions = [new("M1", operationKey, 1, true)] });
        return new("Started", "M1");
    }

    [Transaction("look", Modes = Access.Execute, Description = "主动查看消息"), Export]
    private bool Look(PluginTransactionContext ctx)
    {
        if (ctx.States.Get<GrantView>(View).Items.Length == 0) return false;
        var reply = ctx.Query(new("leave.book"));
        if (!reply.HasResult || !reply.Result.ReadAs<LeaveBook>().Approved) return false;
        Publish(ctx, 1, 1);
        return true;
    }

    [Transaction("inject", Modes = Access.Execute, Description = "测试先到事实和旧提示"), Export]
    private void Inject(PluginTransactionContext ctx, [Description("真实版本")] long actual,
        [Description("通知版本")] long sent) => Publish(ctx, actual, sent);

    private void Publish(PluginTransactionContext ctx, long actual, long sent)
    {
        var evidence = ctx.States.Get(_evidence);
        ctx.States.Set(_evidence, evidence with { Facts = [new("ReplySeen", "R17", actual)] });
        if (ctx.States.Get(_seen) == 0) ctx.States.Set(_seen, ctx.Now.Ticks);
        ctx.Invoke(new("lc.activity.signal"), new { fact = "ReplySeen", subject = "R17", version = sent });
    }

    [Query("known", Description = "只读角色已知事实和可用投入"), Export]
    private Awareness Read(PluginQueryContext ctx) => new(ctx.States.Get(_evidence).Facts.FirstOrDefault()?.Subject,
        ctx.States.Get(_seen), ctx.States.Get<GrantView>(View).Items);
}
