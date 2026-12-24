// ============================================================================
// 模块分层：Test - Activity（Avls.Life.Activity.Tests）
// 文件职责：验证 A05 的审批、通知、五秒阅读和实际获知。三个插件分别持有各自的证据。
// ============================================================================

using Avls.Framework;
using System.ComponentModel;

namespace Avls.Life.Activity.Tests;

internal sealed record Letter(int Requests, string RequestId, string MessageId, long Version, bool? Approved);
internal sealed record ReadInput(string MessageId, long OperationKey);
internal sealed record Reading(string Id, string MessageId, long Version, long Key, long Ticks);
internal sealed record Perception(string Alert, string Candidate, long AlertAt, string? Body = null,
    long SeenAt = 0, long Version = 0, int Deliveries = 0);

/// <summary>审批结果写入私有信件，通知只携带消息号和送达时刻。</summary>
[Plugin("office")]
internal sealed partial class Office(bool approve) : IAvlsPlugin
{
    private readonly StateRef<Letter> _letter = StateRef.Define<Letter>("letter", new(0, "R17", "M1", 0, null));
    internal static ActionBinding Apply => ActionBinding.For<StartInput, Started>(new("apply", "office.apply",
        [new("send", 0, 0, Awake: true)], [new("Sent", Effect.Done)], IdPath: "sessionId", Outputs: ["sessionId"]));

    /// <summary>只允许阅读插件核对正文。测试主体单独检查客观审批状态。</summary>
    /// <param name="builder">测试世界的绑定表。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Grant("apply", "lc.activity", Access.Invoke);
        builder.GrantRead(_letter, "phone");
        builder.Grant("audit", "tester", Access.Query);
        builder.Grant("revise", "tester", Access.Execute);
    }

    [Transaction("apply", Description = "提交本次唯一申请"), Export]
    private Started Send(PluginTransactionContext ctx, [Description("申请键")] long operationKey)
    {
        var item = ctx.States.Get(_letter);
        if (item.Requests == 0)
        {
            ctx.States.Set(_letter, item with { Requests = 1 });
            ctx.Schedule("reply", ctx.Now + TimeSpan.FromMinutes(12));
        }
        return new("Sent", item.RequestId);
    }

    [Transaction("reply", Modes = Access.Schedule)]
    private void Reply(PluginTransactionContext ctx)
    {
        var item = ctx.States.Get(_letter);
        ctx.States.Set(_letter, item with { Version = 1, Approved = approve });
        ctx.Invoke(new("reader.notify"), new { messageId = item.MessageId });
    }

    [Transaction("revise", Modes = Access.Execute, Description = "更新信件正文并递增版本"), Export]
    private void Revise(PluginTransactionContext ctx)
    {
        var item = ctx.States.Get(_letter);
        if (item.Approved is bool old)
            ctx.States.Set(_letter, item with { Version = checked(item.Version + 1), Approved = !old });
    }

    [Query("audit", Description = "供测试比对真实审批"), Export]
    private Letter Audit(PluginQueryContext ctx) => ctx.States.Get(_letter);
}

/// <summary>观察方仅在阅读插件核验完毕后得知正文。通知不构成阅读证据。</summary>
[Plugin("reader")]
internal sealed partial class MindStub : IAvlsPlugin
{
    private readonly StateRef<Evidence> _evidence = StateRef.Define<Evidence>("evidence", new([], []));
    private readonly StateRef<Perception> _known = StateRef.Define<Perception>("known", new("", "", 0));

    /// <summary>发布独立的已读与已知批准事实，不取得电话操作或活动控制权。</summary>
    /// <param name="builder">本插件声明表。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.GrantRead(_evidence, "lc.activity");
        builder.Grant("notify", "office", Access.Invoke);
        builder.Grant("deliver", "phone", Access.Invoke);
        builder.Grant("visible", "tester", Access.Query);
    }

    [Transaction("notify", Description = "收到不带正文的提示"), Export]
    private void Notify(PluginTransactionContext ctx, [Description("消息编号")] string messageId) =>
        ctx.States.Set(_known, new("有新消息", messageId, ctx.Now.Ticks));

    [Transaction("deliver", Description = "接收实际读完的消息"), Export]
    private void Deliver(PluginTransactionContext ctx, [Description("已核验信件")] Letter letter)
    {
        var old = ctx.States.Get(_known);
        if (old.Candidate != letter.MessageId || old.Version >= letter.Version || letter.Approved is not bool approved)
            return;
        // 1. 先保存实际获知时间和全部可见事实，拒绝回复也属于已读。
        ctx.States.Set(_known, old with { Body = approved ? "批准" : "拒绝", SeenAt = ctx.Now.Ticks,
            Version = letter.Version, Deliveries = old.Deliveries + 1 });
        string[] names = approved ? ["ReplySeen", "ApprovalSeen"] : ["ReplySeen"];
        // 此处发布每份申请的最新已读版本。新回复为拒绝时，旧批准不能继续充当当前批准。
        var facts = ctx.States.Get(_evidence).Facts.Where(f => f.Subject != letter.RequestId);
        ctx.States.Set(_evidence, new([.. facts, .. names.Select(name =>
            new Fact(name, letter.RequestId, letter.Version))], []));
        // 2. 只提示当前已写出的版本，审批本身永远不能直接唤醒等待。
        foreach (string fact in names)
            ctx.Invoke(new("lc.activity.signal"), new { fact, subject = letter.RequestId, version = letter.Version });
    }

    [Query("visible", Description = "仅查看提示、可读对象及已获知内容"), Export]
    private Perception Visible(PluginQueryContext ctx) => ctx.States.Get(_known);
}

/// <summary>手机在固定五秒窗口内只累计目标会话的真实投入，窗口结束后重新验证消息版本。</summary>
[Plugin("phone")]
internal sealed partial class Phone : IAvlsPlugin
{
    private const string View = "lc.activity.alloc_phone";
    private readonly StateRef<Evidence> _sessions = StateRef.Define<Evidence>("evidence", new([], []));
    private readonly StateRef<Reading[]> _windows = StateRef.Define<Reading[]>("windows", []);

    internal static ActionBinding ReadAction => ActionBinding.For<ReadInput, Started>(new("read_message", "phone.read",
        [new("visual", 20, 40, Hands.Either, Awake: true, Screen: true)],
        [new("Started", Effect.Running), new("Gone", Effect.Choose), new("Busy", Effect.Choose)],
        TargetField: "messageId", IdPath: "sessionId"));

    /// <summary>手机只能读本方分配。正文不进入会话状态或 Activity 反馈。</summary>
    /// <param name="builder">受限状态与执行入口。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.RequireState<GrantView>(View);
        builder.RequireState<Capacity>("health.capacity");
        builder.RequireState<Letter>("office.letter");
        builder.GrantRead(_sessions, "lc.activity");
        builder.Grant("read", "lc.activity", Access.Invoke);
        builder.Grant("audit", "tester", Access.Query);
        builder.EvolveFromBefore(ctx =>
        {
            var grants = ctx.Before.Get<GrantView>(View).Items;
            var windows = ctx.Before.Get(_windows);
            if (grants.Length != 0)
                ctx.Set(_windows, windows.Select(r => grants.Any(g => g.SessionId == r.Id && g.Mode == "visual")
                    ? r with { Ticks = checked(r.Ticks + ctx.Duration.Ticks) } : r).ToArray());
        });
    }

    [Transaction("read", Description = "开始阅读指定消息"), Export]
    private Started Read(PluginTransactionContext ctx, [Description("消息号")] string messageId,
        [Description("防重键")] long operationKey)
    {
        var letter = ctx.States.Get<Letter>("office.letter");
        var capacity = ctx.States.Get<Capacity>("health.capacity");
        var evidence = ctx.States.Get(_sessions);
        if (evidence.Sessions.SingleOrDefault(s => s.OperationKey == operationKey) is { } existing)
            return new("Started", existing.Id);
        if (letter.Approved is null || messageId != letter.MessageId || capacity.Location is not ("home" or "cabin"))
            return new("Gone", null);
        // 故意安排迟到的重复回调，验证单次交付不受后继会话影响。
        var due = ctx.Now + TimeSpan.FromSeconds(5);
        if (ctx.TryScheduleBatch(new ScheduleItem("finish", due, new { operationKey }),
            new ScheduleItem("finish", due + TimeSpan.FromSeconds(1), new { operationKey })).Status != BatchStatus.Accepted)
            return new("Busy", null);
        string id = $"P{operationKey}";
        ctx.States.Set(_sessions, evidence with { Sessions = [.. evidence.Sessions, new(id, operationKey, 1, true)] });
        ctx.States.Set(_windows, [.. ctx.States.Get(_windows), new(id, messageId, letter.Version, operationKey, 0)]);
        return new("Started", id);
    }

    [Transaction("finish", Modes = Access.Schedule)]
    private void Finish(PluginTransactionContext ctx, long operationKey)
    {
        // 1. 同一会话、同一版本、整段实际参与缺一不可。
        var evidence = ctx.States.Get(_sessions);
        var session = evidence.Sessions.Single(s => s.OperationKey == operationKey);
        if (session.Completed is not null) return;
        var read = ctx.States.Get(_windows).Single(r => r.Key == operationKey);
        var letter = ctx.States.Get<Letter>("office.letter");
        bool ok = read.Ticks == 5 * TimeSpan.TicksPerSecond && letter.MessageId == read.MessageId &&
            read.Version == letter.Version && letter.Approved.HasValue;
        // 2. 终结、内容交付和事实通知在同一根完成，重复到点没有副作用。
        ctx.States.Set(_sessions, evidence with { Sessions = evidence.Sessions.Select(s => s == session ?
            s with { Version = 2, Eligible = false, Completed = ok } : s).ToArray() });
        if (ok) ctx.Invoke(new("reader.deliver"), new { letter });
        ctx.Invoke(new("lc.activity.signal"), new { fact = "session", subject = session.Id, version = 2L });
    }

    [Query("audit", Description = "核对各窗口累计投入"), Export]
    private Reading[] Audit(PluginQueryContext ctx) => ctx.States.Get(_windows);
}
