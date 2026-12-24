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
            Settle(ctx, Failed(ctx, p, "DecisionDenied", "Authority"));
            return;
        }
        if (!Available(ctx, action.Spec))
        {
            Settle(ctx, Failed(ctx, p, "NotAvailable"));
            return;
        }
        var args = Arguments.Compose(action, item, p.Done, choice, attempt.Key, false);
        if (args is null)
        {
            Settle(ctx, Failed(ctx, p, "InvalidInput"));
            return;
        }
        // 2. 试算成功后才开放临时投入。令牌随根回滚，拒绝后原预约仍可用于遗失检测。
        if (StartBlock(ctx, p) is { } reason)
        {
            _store.Put(ctx.States, p with { Phase = Phase.Waiting, Reason = "Resources", ResourceBlock = reason });
            return;
        }
        // 只记本次试占前的分配偏好。授权与业务子帧仍可在同根改变容量、资格和总账。
        var incumbents = ctx.States.Get(_store.Ledger).Allocations;
        _store.Put(ctx.States, p with { Attempt = attempt with { Token = attempt.Key } });
        Balance(ctx);
        var claim = ctx.Invoke(new($"{_authority}.claim"),
            new { decisionRef = decision.Id, operationKey = attempt.Key }, FailureMode.Optional);
        var current = Active(ctx, p.Id, attempt.Key);
        if (!claim.HasResult || !claim.Result.GetBoolean() ||
            !ctx.States.Get(_store.Ledger).Allocations.Any(x => x.Id == p.Id))
        {
            Settle(ctx, claim.HasResult ? Failed(ctx, current, "DecisionDenied", "Authority")
                : Failed(ctx, current, claim.Status.ToString()), incumbents);
            return;
        }
        // 3. 提供方可能在同根回调容量或事实入口。必须重读当前活动和最新总账。
        var reply = ctx.Invoke(new(action.Spec.Command, action.Spec.Version), args, FailureMode.Optional);
        current = Active(ctx, p.Id, attempt.Key);
        var outcome = reply.HasResult
            ? Interpret(ctx, current, action, JsonNode.Parse(reply.Result.GetRawText()), false)
            : Failed(ctx, current, reply.Status.ToString());
        Settle(ctx, outcome, incumbents);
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
        Settle(ctx, Interpret(ctx, p, action, body, true));
    }

    /// <summary>只投影已声明的业务码、短编号和有限标量。无法证明结果时，不推进游标。</summary>
    /// <returns>待统一收尾的活动。后继预约和新尝试键已在本根预留，随根提交或回滚。</returns>
    private Plan Interpret(PluginTransactionContext ctx, Plan p, ActionBinding action, JsonNode? body, bool checking)
    {
        var spec = action.Spec;
        var code = Arguments.Text(Arguments.Read(body, spec.StatusPath));
        var rule = spec.Rules.FirstOrDefault(r => r.Code == code);
        if (rule?.Effect == Effect.Choose) return Failed(ctx, p, rule.Code, "Choice");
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
            return checking ? pending : Arm(ctx, pending, "Check", ctx.Now.Ticks);
        }
        // 2. 启动成功只绑定会话，后续完成信号仍须读取提供者证据。早到的结果也在此核对。
        p = p with { Attempt = attempt, ReceiptRef = id, ResultCode = rule.Code };
        p = Record(ctx, p, rule.Effect.ToString(), rule.Code, id, checking);
        if (rule.Effect == Effect.Done) return Finish(ctx, p, [.. values]);
        bool passive = rule.Effect == Effect.Accepted;
        p = p with { Attempt = attempt with { SessionId = id, Passive = passive, Values = [.. values] },
            Phase = Phase.Waiting, Reason = passive ? "Receipt" : "Resources", Revision = checked(p.Revision + 1) };
        if (SessionOf(ctx.States, p) is not { Completed: bool success }) return p;
        return EndSession(ctx, p, success, checking);
    }

    /// <summary>统一收尾。按试占前的偏好和最新资格重算，避免临时换手影响其他合法会话。</summary>
    /// <param name="ctx">当前执行根的可写帧，保留业务调用期间发生的同根变更。</param>
    /// <param name="outcome">已撤销执行令牌的最新尝试结果。</param>
    /// <param name="incumbents">本次试占前的分配副本。预检失败和独立核对没有试占，传空。</param>
    private void Settle(PluginTransactionContext ctx, Plan outcome, Allocation[]? incumbents = null)
    {
        _store.Put(ctx.States, outcome);
        // 会话已建立时也可能失去硬条件或转入免手模式。只保护原有偏好，不恢复旧容量。
        Balance(ctx, incumbents);
    }

    /// <summary>需要新选择时丢弃未执行尾部，保留原决定以阻止借同一授权再次启动。</summary>
    private Plan Failed(PluginTransactionContext ctx, Plan p, string code, string stage = "Technical") =>
        Record(ctx, p, stage, code, p.Attempt?.SessionId) with
    {
        Phase = Phase.Waiting, Reason = "NeedDecision", Revision = checked(p.Revision + 1),
        LastStep = p.Queue[0].Step.StepId, LastDecision = p.Queue[0].Decision, LastKey = p.Attempt!.Key,
        Queue = [], Attempt = null, ResultCode = code
    };
}
