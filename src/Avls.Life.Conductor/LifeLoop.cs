// ============================================================================
// 模块分层：Domain / Conductor（Avls.Life.Conductor）
// 文件职责：沿实际逻辑边界自主驱动单角色，先清同刻、再核对在办行动，最后才允许经原会话思考。
// ============================================================================

using Avls.Framework;
using Avls.Life.Dm;

namespace Avls.Life.Conductor;

public sealed partial class MindSession
{
    /// <summary>在手动时钟应用中推进到指定时刻，包含目标本身的到期工作、行动交接和有动因的思考。</summary>
    /// <param name="target">绝对逻辑时间上界，允许等于当前时刻。</param>
    /// <param name="maxTurns">本段思考尝试预算，零至二百五十六。零允许在下一个思考点之前只推进环境。</param>
    /// <param name="maxSteps">本段非空推进、版本冲突、决定和核对预算，一至四千零九十六。</param>
    /// <param name="cancellation">停止下一步并取消在途服务等待，保留已提交的事务。</param>
    /// <returns>真实停止位置、原因、动因与回执。中断后不自动重放决定或补发活动。</returns>
    /// <remarks>运行期间由本方法独占显式推进。未来外部事件可经其所有者的授权排期送入。</remarks>
    /// <exception cref="ArgumentOutOfRangeException">目标早于当前时刻或任一预算越界。</exception>
    /// <exception cref="InvalidOperationException">应用使用自动时钟或已有其他驱动。</exception>
    /// <exception cref="ObjectDisposedException">会话已经关闭。</exception>
    public Task<LifeRun> RunUntilAsync(TimeSpan target, int maxTurns = 16, int maxSteps = 512,
        CancellationToken cancellation = default)
    {
        if (_member.Length > 0) throw new InvalidOperationException("多人应用由所有角色共同推进。");
        if (!_app.IsManualClock) throw new InvalidOperationException("自主运行需要手动时钟。");
        if (target < _app.Now) throw new ArgumentOutOfRangeException(nameof(target));
        if (maxTurns is < 0 or > 256) throw new ArgumentOutOfRangeException(nameof(maxTurns));
        if (maxSteps is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(maxSteps));
        return StartOperation(() => DriveAsync(target, maxTurns, maxSteps, cancellation));
    }

    private async Task<LifeRun> DriveAsync(TimeSpan target, int maxTurns, int maxSteps, CancellationToken cancellation)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _stop.Token, _app.Stopping);
        List<LifeEvent> events = [];
        int steps = 0, turns = 0;
        bool drain = true;
        LifeRun Finish(LifeStop reason, string detail, Direction? next = null) =>
            new(reason, detail, _app.Now, target, steps, turns, events.AsReadOnly(), next);
        LifeRun Interrupted(string detail) => Finish(_app.Stopping.IsCancellationRequested ? LifeStop.Unavailable :
            stop.IsCancellationRequested ? LifeStop.Cancelled : detail == "BudgetExhausted" ? LifeStop.Blocked :
            LifeStop.Incomplete, detail);

        // 每次最多处理一个核心步骤。抵达中间边界时必须先结清相同时刻的全部工作，不能观察到半组投递。
        async Task<LifeRun?> Advance(TimeSpan upper, long? version = null)
        {
            var moved = await _app.AdvanceOneAsync(upper, version, stop.Token).ConfigureAwait(false);
            if (moved.Status == CallStatus.NotAvailable)
            {
                // 并发输入先到。放弃旧预测，重读前先处理同刻工作。冲突也占一次预算，避免输入风暴导致空转。
                steps++;
                drain = true;
                return null;
            }
            if (moved.Steps != 0 || moved.Commits.Count != 0) steps++;
            drain = moved.CanContinue;
            if (moved.Status == CallStatus.Succeeded || drain) return null;
            return Finish(moved.Status == CallStatus.BudgetExhausted ? LifeStop.Blocked : LifeStop.Unavailable,
                moved.Status.ToString());
        }

        try
        {
            while (true)
            {
                if (stop.IsCancellationRequested) return Interrupted("Cancelled");
                if (drain)
                {
                    if (steps >= maxSteps) return Finish(LifeStop.StepLimit, "Steps");
                    if (await Advance(_app.Now).ConfigureAwait(false) is { } stopped) return stopped;
                    if (drain) continue;
                }

                // 1. 无原工作终态就停下。只读预测来自一个根，不能读业务插件或替 DM 解读回执。
                if (!PreviousSettled()) return Interrupted("Unsettled");
                var read = _director.Query(new("lc.dm.next"));
                if (!read.HasResult) return Finish(LifeStop.Unavailable, read.Status.ToString());
                var next = read.Result.ReadAs<Direction>();
                var now = read.Now;
                if (next.Mode == DriveMode.ReviewRequired) return Finish(LifeStop.ReviewRequired, next.Cause, next);
                bool due = next.At <= now.Ticks;
                if (!due && now == target) return Finish(LifeStop.Horizon, next.Cause, next);
                if (steps >= maxSteps) return Finish(LifeStop.StepLimit, next.Cause, next);
                if (stop.IsCancellationRequested) return Interrupted("Cancelled");

                // 2. 在办交接、失效原话只需一次核对。没有变化的在办行动随环境自然推进。
                if (next.Mode == DriveMode.Reconcile)
                {
                    steps++;
                    var settled = await ReconcileCoreAsync().ConfigureAwait(false);
                    // 未获业务方确认的释放会整根回滚。这里停止本段，不能连续重发、越过时限或
                    // 将拒绝写成已经发生的交接。仍可在原提供者独立收尾后沿同一尝试再次核对。
                    if (settled.Status == CallStatus.Rejected)
                        return Finish(LifeStop.ReviewRequired, "UnconfirmedHandoff", next);
                    if (settled.Status != CallStatus.Committed || !settled.HasResult)
                        return Interrupted(settled.Status.ToString());
                    var review = settled.Result.ReadAs<Review>();
                    events.Add(new(now, next.Cause, review));
                    if (review.Stage == "OperatorReview")
                        return Finish(LifeStop.ReviewRequired, review.Stage, next);
                    drain = true;
                    continue;
                }

                // 3. 在办感知本身不占对话轮次。只有 DM 核对后真实出现了取舍窗口，才消耗新的一轮。
                if (next.Mode == DriveMode.Observe && due)
                {
                    steps++;
                    var observed = await _director.ExecuteAsync(new("lc.dm.observe_action")).ConfigureAwait(false);
                    if (observed.Status != CallStatus.Committed || !observed.HasResult)
                    {
                        if (observed.Work is { } work && observed.Status != CallStatus.Rejected)
                            _driver.Unsettled = new(_director, work);
                        return Interrupted(observed.Status.ToString());
                    }
                    var action = observed.Result.ReadAs<ActionObservation>();
                    if (action.Moment is { } moment)
                        events.Add(new(TimeSpan.FromTicks(moment.At), moment.Cause, action.Review, Watch: moment));
                    drain = true;
                    continue;
                }

                if (next.Mode is DriveMode.Mind or DriveMode.Reconsider && due)
                {
                    if (turns >= maxTurns) return Finish(LifeStop.TurnLimit, next.Cause, next);
                    steps++;
                    turns++;
                    var cycle = await RunOnceAsync(stop.Token).ConfigureAwait(false);
                    var outcome = _director.Query(new("lc.dm.inspect"));
                    events.Add(new(now, next.Cause, outcome.HasResult ? outcome.Result.ReadAs<Review>() : next.Latest, cycle));
                    if (!outcome.HasResult) return Finish(LifeStop.Unavailable, outcome.Status.ToString());
                    if (cycle.Status != "Committed") return Interrupted(cycle.Status);
                    drain = true;
                    continue;
                }

                // 4. 预测只给出上界。中途可能有生理阈值、投递、参与结算或其他未知边界。
                var upper = next.At is { } at && at < target.Ticks ? TimeSpan.FromTicks(at) : target;
                if (upper <= now) return Finish(LifeStop.Incomplete, "NoProgress", next);
                if (await Advance(upper, read.Revision).ConfigureAwait(false) is { } end) return end;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return Interrupted("Cancelled"); }
        catch (InvalidOperationException) when (_app.Stopping.IsCancellationRequested)
        {
            return Finish(LifeStop.Unavailable, "Closed");
        }
    }
}
