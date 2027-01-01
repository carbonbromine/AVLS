// ============================================================================
// 模块分层：Domain / Conductor（Avls.Life.Conductor）
// 文件职责：按全体居民下一次感知和活动边界驱动同一个世界。真实服务并发，逻辑时间只由集体驱动推进。
// ============================================================================

using Avls.Framework;
using Avls.Life.Dm;

namespace Avls.Life.Conductor;

/// <summary>受信侧事件。本人的主观文字不会在居民间广播。</summary>
/// <param name="Member">产生该记录的唯一组名。</param>
/// <param name="Event">本人独立的交接、途中感知或决定。</param>
public sealed record ResidentEvent(string Member, LifeEvent Event);

/// <summary>共享世界每个有界片段的确定停止位置。</summary>
/// <param name="Stop">停止类型。</param>
/// <param name="Detail">受信侧细节。</param>
/// <param name="Now">已推进到的统一时钟。</param>
/// <param name="Target">绝对上界。</param>
/// <param name="Steps">已处理的推进、核对、观察和决定数。</param>
/// <param name="Batches">有角色需要表态的时刻批数。</param>
/// <param name="Turns">真实决定尝试总数。</param>
/// <param name="Events">先按时刻，再按触发顺序保存，同批决定按成员名排序。</param>
public sealed record CommunityRun(LifeStop Stop, string Detail, TimeSpan Now, TimeSpan Target, int Steps,
    int Batches, int Turns, IReadOnlyList<ResidentEvent> Events);

public sealed partial class MindSession
{
    /// <summary>共同推进同一手动应用的全体居民。某个居民休息、出行、工作或尚无动因均不阻塞其他人。</summary>
    /// <remarks>先清空同刻事件、交接和感知。达到表态时刻的成员分别并发决定，所有原话均返回后才允许时间继续。</remarks>
    /// <param name="sessions">每组恰好一个已绑定会话，不得缺席或重复。</param>
    /// <param name="target">包含当前刻度的模拟上界。</param>
    /// <param name="maxBatches">每段最多若干个决策批次。零允许推进至下一次感知。</param>
    /// <param name="maxSteps">推进与提交的总预算。不会只允许同批前几名决定。</param>
    /// <param name="cancellation">取消未提交的决定，不撤回真实效果。</param>
    /// <returns>本段受信事件和实际停止原因。</returns>
    public static Task<CommunityRun> RunTogetherAsync(IEnumerable<MindSession> sessions, TimeSpan target,
        int maxBatches = 16, int maxSteps = 1024, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        var group = sessions.Take(9).ToArray();
        if (group.Length is < 2 or > 8 || group.Any(s => s is null || s._member == ""))
            throw new ArgumentException("需要二至八名拥有独立作用域的角色。", nameof(sessions));
        Array.Sort(group, (a, b) => StringComparer.Ordinal.Compare(a._member, b._member));
        var app = group[0]._app;
        if (group.Any(s => !ReferenceEquals(s._app, app)) ||
            !group.Select(s => s._member).SequenceEqual(app.ModelScopes.Select(g => g.Name)))
            throw new ArgumentException("必须与同一世界实际安装的全部成员一一对应。", nameof(sessions));
        if (!app.IsManualClock) throw new InvalidOperationException("共同推进需要手动时钟。");
        if (target < app.Now) throw new ArgumentOutOfRangeException(nameof(target));
        if (maxBatches is < 0 or > 256) throw new ArgumentOutOfRangeException(nameof(maxBatches));
        if (maxSteps is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(maxSteps));

        // 每个会话仍通过原有入口取得独占权和释放保证。按同一顺序取得，冲突时前面已取得的名额也会退出。
        Task<CommunityRun> Join(int i) => i == group.Length
            ? DriveGroupAsync(app, group, target, maxBatches, maxSteps, cancellation)
            : group[i].StartOperation(() => Join(i + 1));
        return Join(0);
    }

    private sealed record Due(MindSession Owner, Direction Plan);
    private static async Task<CommunityRun> DriveGroupAsync(AvlsApplication app, MindSession[] group, TimeSpan target,
        int maxBatches, int maxSteps, CancellationToken cancellation)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(
            group.Select(g => g._stop.Token).Append(cancellation).Append(app.Stopping).ToArray());
        int steps = 0, batches = 0, turns = 0;
        List<ResidentEvent> log = [];
        CommunityRun Finish(LifeStop reason, string detail) =>
            new(reason, detail, app.Now, target, steps, batches, turns, log.AsReadOnly());
        CommunityRun Interrupted(string why) => Finish(app.Stopping.IsCancellationRequested ? LifeStop.Unavailable :
            stop.IsCancellationRequested ? LifeStop.Cancelled : why == "BudgetExhausted" ? LifeStop.Blocked :
            LifeStop.Incomplete, why);
        bool drain = true;
        async Task<CommunityRun?> Move(TimeSpan at, long? version = null)
        {
            var advance = await app.AdvanceOneAsync(at, version, stop.Token).ConfigureAwait(false);
            if (advance.Status == CallStatus.NotAvailable || advance.Steps != 0 || advance.Commits.Count != 0) steps++;
            drain = advance.CanContinue || advance.Status == CallStatus.NotAvailable;
            return advance.Status == CallStatus.Succeeded || drain ? null : Interrupted(advance.Status.ToString());
        }

        try
        {
            while (true)
            {
                if (stop.IsCancellationRequested) return Interrupted("Cancelled");
                if (steps >= maxSteps) return Finish(LifeStop.StepLimit, "Steps");
                if (drain)
                {
                    if (await Move(app.Now).ConfigureAwait(false) is { } end) return end;
                    if (drain) continue;
                }

                // 全部预测必须来自同一个版本。外部输入改变快照时废弃本轮读取，不能依旧预测越过中间时刻。
                long version = app.Revision;
                var now = app.Now;
                List<Due> plans = [];
                foreach (var person in group)
                {
                    if (!person.PreviousSettled()) return Interrupted("Unsettled");
                    var result = person._director.Query(new("lc.dm.next"));
                    if (!result.HasResult) return Finish(LifeStop.Unavailable, result.Status.ToString());
                    if (result.Revision != version || result.Now != now) break;
                    plans.Add(new(person, result.Result.ReadAs<Direction>()));
                }
                if (plans.Count != group.Length || version != app.Revision) { drain = true; steps++; continue; }
                if (plans.FirstOrDefault(d => d.Plan.Mode == DriveMode.ReviewRequired) is { } blocked)
                    return Finish(LifeStop.ReviewRequired, blocked.Plan.Cause);

                // 先交接再观察。没有身体意识的居民仍有手头行动的终态需要核对。
                if (plans.FirstOrDefault(d => d.Plan.Mode == DriveMode.Reconcile) is { } due)
                {
                    steps++;
                    var r = await due.Owner.ReconcileCoreAsync().ConfigureAwait(false);
                    if (r.Status == CallStatus.Rejected) return Finish(LifeStop.ReviewRequired, "UnconfirmedHandoff");
                    if (r.Status != CallStatus.Committed || !r.HasResult) return Interrupted(r.Status.ToString());
                    var review = r.Result.ReadAs<Review>();
                    log.Add(new(due.Owner._member, new(now, due.Plan.Cause, review)));
                    if (review.Stage == "OperatorReview") return Finish(LifeStop.ReviewRequired, review.Stage);
                    drain = true;
                    continue;
                }
                if (plans.FirstOrDefault(d => d.Plan.Mode == DriveMode.Observe && d.Plan.At <= now.Ticks) is { } watch)
                {
                    steps++;
                    var person = watch.Owner;
                    var r = await person._director.ExecuteAsync(new("lc.dm.observe_action")).ConfigureAwait(false);
                    if (r.Status != CallStatus.Committed || !r.HasResult)
                    {
                        if (r.Work is { } work && r.Status != CallStatus.Rejected)
                            person._driver.Unsettled = new(person._director, work);
                        return Interrupted(r.Status.ToString());
                    }
                    var action = r.Result.ReadAs<ActionObservation>();
                    if (action.Moment is { } m)
                        log.Add(new(person._member, new(TimeSpan.FromTicks(m.At), m.Cause, action.Review, Watch: m)));
                    drain = true;
                    continue;
                }

                var ready = plans.Where(d => d.Plan.Mode is DriveMode.Mind or DriveMode.Reconsider &&
                    d.Plan.At <= now.Ticks).ToArray();
                if (ready.Length > 0)
                {
                    if (batches >= maxBatches) return Finish(LifeStop.TurnLimit, "Batches");
                    if (maxSteps - steps < ready.Length) return Finish(LifeStop.StepLimit, "Steps");
                    batches++;
                    turns += ready.Length;
                    steps += ready.Length;
                    // 不向任何角色传入其他人的输出。每个会话仍按原窗口、原权限和原语义复核进行提交。
                    var cycles = await DecideTogetherAsync(ready, stop.Token).ConfigureAwait(false);
                    string? failure = null;
                    foreach (var (choice, cycle) in ready.Zip(cycles))
                    {
                        var r = choice.Owner._director.Query(new("lc.dm.inspect"));
                        log.Add(new(choice.Owner._member, new(now, choice.Plan.Cause,
                            r.HasResult ? r.Result.ReadAs<Review>() : choice.Plan.Latest, cycle)));
                        if (!r.HasResult) failure ??= r.Status.ToString();
                        if (cycle.Status != "Committed") failure ??= cycle.Status;
                    }
                    if (failure is not null) return Interrupted(failure);
                    drain = true;
                    continue;
                }
                if (now == target) return Finish(LifeStop.Horizon, "Target");
                long tick = plans.Min(d => Math.Min(target.Ticks, d.Plan.At ?? target.Ticks));
                if (tick <= now.Ticks) return Interrupted("NoProgress");
                if (await Move(TimeSpan.FromTicks(tick), version).ConfigureAwait(false) is { } reached) return reached;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return Interrupted("Cancelled"); }
        catch (InvalidOperationException) when (app.Stopping.IsCancellationRequested)
        {
            return Finish(LifeStop.Unavailable, "Closed");
        }
    }
}
