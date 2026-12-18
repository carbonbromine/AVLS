// ============================================================================
// 模块分层：Domain / Plugin Layer - Activity（Avls.Life.Activity）
// 文件职责：执行单个动作并解释受限回执，重入后重读草稿，未知结果只走只读核对路径。
// ============================================================================

using System.Text.Json;
using System.Text.Json.Nodes;
using Avls.Framework;

namespace Avls.Life.Activity;

internal sealed partial class Engine
{
    /// <summary>每次只调用一个业务动作。拒绝与协议故障沿调用栈传播，绝不局部伪造结算。</summary>
    private void Start(PluginTransactionContext ctx, Plan p)
    {
        // 1. 授权、位置、可用性和引用全部在执行时复核，不能复用接纳帧的判断。
        var item = p.Queue[0];
        var attempt = p.Attempt ?? throw new InvalidOperationException("启动缺少尝试键。");
        var action = _actions[item.Step.ActionKey];
        if (Authority(ctx, p.Controller, item.Decision, 1) is not { } decision ||
            Match(decision, item) is not { } choice ||
            choice.Location is { } location && CapacityOf(ctx.States).Location != location)
        {
            StopForChoice(ctx, p, "DecisionDenied");
            return;
        }
        if (!Available(ctx, action.Spec))
        {
            StopForChoice(ctx, p, "NotAvailable");
            return;
        }
        var args = Arguments.Compose(action, item, p.Done, choice, attempt.Key, false);
        if (args is null)
        {
            StopForChoice(ctx, p, "InvalidInput");
            return;
        }
        // 2. 试算成功后才开放临时投入。令牌随根回滚，拒绝后原预约仍可用于遗失检测。
        if (StartBlock(ctx, p) is { } reason)
        {
            _store.Put(ctx.States, p with { Phase = Phase.Waiting, Reason = "Resources", ResourceBlock = reason });
            return;
        }
        _store.Put(ctx.States, p with { Attempt = attempt with { Token = attempt.Key } });
        Balance(ctx);
        var claim = ctx.Invoke(new($"{_authority}.claim"),
            new { decisionRef = decision.Id, operationKey = attempt.Key }, FailureMode.Optional);
        var current = Active(ctx, p.Id, attempt.Key);
        if (!claim.HasResult || !claim.Result.GetBoolean() ||
            !ctx.States.Get(_store.Ledger).Allocations.Any(x => x.Id == p.Id))
        {
            StopForChoice(ctx, current, claim.HasResult ? "DecisionDenied" : claim.Status.ToString());
            return;
        }
        // 3. 提供方可能在同根回调容量或事实入口。必须重读当前活动和最新总账。
        var reply = ctx.Invoke(new(action.Spec.Command, action.Spec.Version), args, FailureMode.Optional);
        current = Active(ctx, p.Id, attempt.Key);
        if (!reply.HasResult) StopForChoice(ctx, current, reply.Status.ToString());
        else Interpret(ctx, current, action, JsonNode.Parse(reply.Result.GetRawText()), false);
    }

    /// <summary>同根关联使用不可由请求指定的键，失配代表协议破坏，禁止写回旧快照。</summary>
    private Plan Active(PluginTransactionContext ctx, long id, long key) =>
        _store.Find(ctx.States, id) is { Attempt: { } a } plan && a.Key == key && a.Token == key
            ? plan : throw new InvalidOperationException("业务尝试令牌失配。");

    /// <summary>核对只发起同一提供方的查询，未知时保留原键并阻塞。</summary>
    private void Check(PluginTransactionContext ctx, Plan p)
    {
        var action = _actions[p.Queue[0].Step.ActionKey];
        JsonNode? body = null;
        if (action.Spec.CheckQuery is { } query)
        {
            var reply = ctx.Query(new(query, action.Spec.Version), new { operationKey = p.Attempt!.Key },
                FailureMode.Optional);
            if (reply.HasResult) body = JsonNode.Parse(reply.Result.GetRawText());
        }
        Interpret(ctx, p, action, body, true);
    }

    /// <summary>只投影已声明的业务码、短编号和有限标量。无法证明结果时，不推进游标。</summary>
    private void Interpret(PluginTransactionContext ctx, Plan p, ActionBinding action, JsonNode? body, bool checking)
    {
        var spec = action.Spec;
        var code = Arguments.Text(Arguments.Read(body, spec.StatusPath));
        var rule = spec.Rules.FirstOrDefault(r => r.Code == code);
        if (rule?.Effect == Effect.Choose)
        {
            StopForChoice(ctx, p, rule.Code);
            return;
        }
        // 1. 超出许可的结果按未知收束。收尾绝不把原始业务响应复制进有限状态。
        string? id = spec.IdPath is null ? null : Arguments.Text(Arguments.Read(body, spec.IdPath));
        List<Output> values = [];
        foreach (string path in spec.Outputs!)
        {
            if (Arguments.Read(body, path) is JsonValue value &&
                value.ToJsonString() is { Length: <= 128 } text &&
                JsonSerializer.SerializeToUtf8Bytes(text).Length <= 192)
                values.Add(new(path, text));
        }
        var attempt = p.Attempt! with { Token = 0 };
        if (rule is null || spec.IdPath is not null && !Arguments.Name(id) || values.Count != spec.Outputs.Length)
        {
            var pending = p with { Phase = Phase.Waiting, Reason = checking ? "Unconfirmed" : "PendingCheck",
                Attempt = attempt, Revision = checked(p.Revision + 1), ResultCode = null };
            _store.Put(ctx.States, checking ? pending : Arm(ctx, pending, "Check", ctx.Now.Ticks));
            Balance(ctx);
            return;
        }
        // 2. 启动成功只绑定会话，后续完成信号仍须读取提供者证据。早到的结果也在此核对。
        p = p with { Attempt = attempt, ReceiptRef = id, ResultCode = rule.Code };
        if (rule.Effect == Effect.Done) p = Finish(ctx, p, [.. values]);
        else
        {
            bool passive = rule.Effect == Effect.Accepted;
            p = p with { Attempt = attempt with { SessionId = id, Passive = passive, Values = [.. values] },
                Phase = Phase.Waiting, Reason = passive ? "Receipt" : "Resources", Revision = checked(p.Revision + 1) };
            if (SessionOf(ctx.States, p) is { Completed: bool success })
                p = success ? Finish(ctx, p, [.. values]) : Failed(p, "SessionFailed");
        }
        _store.Put(ctx.States, p);
        Balance(ctx);
    }

    private void StopForChoice(PluginTransactionContext ctx, Plan p, string code)
    {
        _store.Put(ctx.States, Failed(p, code));
        Balance(ctx);
    }

    /// <summary>需要新选择时丢弃未执行尾部，保留原决定以阻止借同一授权再次启动。</summary>
    private static Plan Failed(Plan p, string code) => p with
    {
        Phase = Phase.Waiting, Reason = "NeedDecision", Revision = checked(p.Revision + 1),
        LastStep = p.Queue[0].Step.StepId, LastDecision = p.Queue[0].Decision, LastKey = p.Attempt!.Key,
        Queue = [], Attempt = null, ResultCode = code
    };
}
