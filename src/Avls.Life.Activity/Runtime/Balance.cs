// ============================================================================
// 模块分层：Domain / Plugin Layer - Activity（Avls.Life.Activity）
// 文件职责：只读权威快照试算投入，原子发布唯一总账和按提供者分隔的投影，最终约束只检查。
// ============================================================================

using Avls.Framework;

namespace Avls.Life.Activity;

internal sealed partial class Engine
{
    /// <summary>试算临时参与或既有会话。旧分配只提供偏好，硬条件与资格始终取自当前草稿。</summary>
    /// <param name="ctx">提供当前帧内的权限、决定、容量与业务证据。</param>
    /// <param name="plans">当前活动快照，包含正在执行的令牌。</param>
    /// <param name="preferences">可沿用的会话模式和手部，用于保护仍合法的在用资源。</param>
    /// <param name="candidate">额外试算的未启动活动编号，零表示只重算已参与者。</param>
    /// <returns>完整分配及各未获准活动的原因，试算本身不写状态。</returns>
    private Distribution Compute(PluginTransactionContext ctx, Plan[] plans, Allocation[] preferences, long candidate = 0)
    {
        var capacity = CapacityOf(ctx.States);
        List<Demand> demands = [];
        Dictionary<long, string> excluded = [];
        foreach (var p in plans)
        {
            if (p.Phase is Phase.Closed or Phase.Paused || p.Attempt is not { Passive: false } a ||
                a.SessionId is null && a.Token == 0 && candidate != p.Id) continue;
            var item = p.Queue[0];
            var action = _actions[item.Step.ActionKey];
            var spec = action.Spec;
            if (Authority(ctx, p.Controller, item.Decision, p.Id == candidate ? 1 : 0) is not { } decision ||
                Match(decision, item) is not { } choice)
            {
                excluded.Add(p.Id, "DecisionDenied");
                continue;
            }
            // 启动入口可在开工后立即关闭。执行令牌仅覆盖本次调用，正式会话另按提供方证据复核。
            string? reason = null;
            if (choice.Location is { } where && where != capacity.Location) reason = "Location";
            else if (a.SessionId is not null)
            {
                if (SessionOf(ctx.States, p) is not { Eligible: true, Completed: null }) reason = "Session";
            }
            else if (a.Token == 0 && !Available(ctx, spec)) reason = "NotAvailable";
            if (reason is not null)
            {
                excluded.Add(p.Id, reason);
                continue;
            }
            // 只沿用同一提供方的同一会话。临时编号转正时，还须匹配创建该会话的唯一尝试键。
            string session = a.SessionId ?? $"#{a.Key}";
            var old = preferences.FirstOrDefault(x => x.Id == p.Id && x.Provider == action.Provider &&
                (x.Grant.SessionId == session || x.Grant.SessionId == $"#{a.Key}"));
            demands.Add(new(p.Id, action.Provider, session, spec.Priority,
                decision.MayDegrade ? spec.Modes : [spec.Modes[0]],
                spec.Modes.FirstOrDefault(m => m.Name == old?.Grant.Mode), old?.Grant, decision.MayInterrupt));
        }
        var distribution = Allocator.Solve(capacity, demands);
        foreach (var (id, reason) in excluded) distribution.Blocked.Add(id, reason);
        return distribution;
    }

    private string? StartBlock(PluginTransactionContext ctx, Plan p) =>
        Compute(ctx, _store.All(ctx.States), ctx.States.Get(_store.Ledger).Allocations, p.Id)
            .Blocked.GetValueOrDefault(p.Id);

    /// <summary>只重算本地分配，不调用可拒绝的业务。恢复原会话仅改变投入，未启动者另排工作。</summary>
    internal void Balance(PluginTransactionContext ctx) => Balance(ctx, null);

    /// <summary>一般重算沿用当前账本，只有试占收尾可以传入本次调用前的偏好副本。</summary>
    private void Balance(PluginTransactionContext ctx, Allocation[]? preferences)
    {
        var states = ctx.States;
        var plans = _store.All(states);
        var book = states.Get(_store.Ledger);
        // 试占前的偏好只影响排序和资源保留。版本比较、投影和单调编号始终以当前草稿为准。
        var distribution = Compute(ctx, plans, preferences ?? book.Allocations);
        var next = distribution.Granted;
        long version = book.GrantVersion;
        // 1. 复用没有变化的向量版本。临时占用在当前草稿可见，根回滚时不会泄露。
        for (int i = 0; i < next.Length; i++)
        {
            var row = next[i];
            var previous = book.Allocations.FirstOrDefault(x => x.Id == row.Id);
            if (previous is not null && previous.Grant with { GrantVersion = 0 } == row.Grant)
                next[i] = previous;
            else next[i] = row with { Grant = row.Grant with { GrantVersion = checked(++version) } };
        }
        if (!book.Allocations.SequenceEqual(next))
        {
            states.Set(_store.Ledger, book with { Allocations = next, GrantVersion = version });
            int load = Workload(next);
            if (states.Get(_store.Workload) != load) states.Set(_store.Workload, load);
            foreach (var (provider, view) in _store.Views)
            {
                var items = Project(next, provider);
                if (!states.Get(view).Items.SequenceEqual(items)) states.Set(view, new(items));
            }
        }
        // 2. 纯投入变化不使安排版本过期。非自动恢复模式一旦失去已提交的投入必须重新确认。
        bool calling = plans.Any(p => p.Attempt is { Token: not 0 });
        var baseline = states.GetBefore(_store.Ledger);
        foreach (var p in plans)
        {
            if (p.Phase == Phase.Paused || p.Attempt is not { Passive: false, SessionId: not null }) continue;
            bool active = next.Any(x => x.Id == p.Id);
            var old = baseline.Allocations.FirstOrDefault(x => x.Id == p.Id);
            var prior = _actions[p.Queue[0].Step.ActionKey].Spec.Modes.FirstOrDefault(m => m.Name == old?.Grant.Mode);
            var updated = active ? p with { Phase = Phase.Running, Reason = "Running" } :
                !calling && prior is { AutoResume: false } ? p with { Phase = Phase.Paused, Reason = "ConfirmResume" } :
                p with { Phase = Phase.Waiting, Reason = "Resources", ResourceBlock = distribution.Blocked[p.Id] };
            if (updated != p) _store.Put(states, updated);
        }
        // 3. 临时分配不触发其他启动。已排者离开等待集合，每次执行还会重新试算。
        if (calling) return;
        foreach (var p in plans.Where(p => p.Phase == Phase.Waiting && p.Reason == "Resources" &&
                     p.Attempt is { SessionId: null }).OrderByDescending(p => _actions[p.Queue[0].Step.ActionKey].Spec.Priority)
                     .ThenBy(p => p.Id))
        {
            if (StartBlock(ctx, p) is not { } reason) _store.Put(states, Ready(ctx, p));
            else if (reason != p.ResourceBlock) _store.Put(states, p with { ResourceBlock = reason });
        }
    }

    // 不推断业务类型。注意力点数与实际占用的手形成匿名负荷，瞬时试占不会跨到下个区间。
    private static int Workload(Allocation[] rows) => (int)Math.Min(120L,
        rows.Sum(r => (long)r.Grant.Points + (r.Grant.Left ? 10 : 0) + (r.Grant.Right ? 10 : 0)));

    private static Grant[] Project(Allocation[] rows, string provider) =>
        [.. rows.Where(r => r.Provider == provider).Select(r => r.Grant)];

    /// <summary>初始和最终根均须满足容量、互斥、阶段和投影一致性。失败只阻止发布，不在约束里修复。</summary>
    private void Validate(ReadStates states)
    {
        var capacity = CapacityOf(states);
        var rows = states.Get(_store.Ledger).Allocations;
        var plans = _store.All(states);
        if (states.Get(_store.Workload) != Workload(rows))
            throw new InvalidOperationException("身体负荷投影与实际获配不一致。");
        if (rows.Sum(x => (long)x.Grant.Points) > capacity.Points ||
            rows.Count(x => x.Grant.Left) > (capacity.Left ? 1 : 0) ||
            rows.Count(x => x.Grant.Right) > (capacity.Right ? 1 : 0) ||
            rows.Select(x => (x.Provider, x.Grant.SessionId)).Distinct().Count() != rows.Length)
            throw new InvalidOperationException("分配超过容量或会话重复。");
        foreach (var p in plans)
        {
            if (p.Attempt is { Token: not 0 } || (p.Wake.State == "Armed") != (p.Wake.Reservation is not null) ||
                p.Phase == Phase.Closed &&
                (p.Queue.Length > 0 || p.Attempt is not null || p.Wake.State != "None") ||
                (p.Phase == Phase.Running) != rows.Any(x => x.Id == p.Id))
                throw new InvalidOperationException("活动阶段和资源不匹配。");
        }
        foreach (var row in rows)
        {
            var p = plans.Single(x => x.Id == row.Id);
            var action = _actions[p.Queue[0].Step.ActionKey];
            var mode = action.Spec.Modes.Single(m => m.Name == row.Grant.Mode);
            bool hands = mode.Hands switch
            {
                Hands.None => !row.Grant.Left && !row.Grant.Right,
                Hands.Left => row.Grant.Left && !row.Grant.Right,
                Hands.Right => !row.Grant.Left && row.Grant.Right,
                Hands.Either => row.Grant.Left != row.Grant.Right,
                Hands.Both => row.Grant.Left && row.Grant.Right,
                _ => false
            };
            if (p.Attempt?.SessionId != row.Grant.SessionId || action.Provider != row.Provider ||
                !hands || SessionOf(states, p) is not { Eligible: true, Completed: null } ||
                !Allocator.Meets(capacity, mode) || row.Grant.Points < mode.Minimum || row.Grant.Points > mode.Ideal)
                throw new InvalidOperationException("会话投入违反模式契约。");
        }
        foreach (var (provider, view) in _store.Views)
            if (!states.Get(view).Items.SequenceEqual(Project(rows, provider)))
                throw new InvalidOperationException("提供者投影不一致。");
    }
}
