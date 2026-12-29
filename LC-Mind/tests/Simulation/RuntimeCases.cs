// ============================================================================
// 模块分层：Test / Mind 时间与调度反例（全局命名空间）
// 文件职责：执行 T01–T14 的同题合并、保护优先、主动提问、配额与异常重试场景。
// ============================================================================

using Avls.Life.Mind.Perception;
using Avls.Life.Mind.Planning;
using Avls.Life.Mind.Runtime;

/// <summary>以显式时刻驱动单角色待办和跨角色名额分配器。</summary>
/// <remarks>每个场景重新建立角色或队列，测试中注入的失败不会流入生产程序集。</remarks>
public static class RuntimeCases
{
    /// <summary>按固定顺序核对调度、回顾、预算与失败后的状态。</summary>
    /// <param name="check">接收反例编号、结果与可核对证据的同步回调。</param>
    public static void Run(Action<string, bool, string> check)
    {
        // 1. 以固定对象建立排队基准，再改变主题、版本、优先级与容量。
        var job = new Job("Sense", "observe", "door", "hear", 10, 20);
        Agenda queue = Scheduler.Enqueue(Agenda.Empty, job, out _);
        var merged = Scheduler.Enqueue(queue, job with { Until = 30 }, out var m);
        var separate = Scheduler.Enqueue(merged, job with { Topic = "lock" }, out _);
        var conflict = Scheduler.Enqueue(separate, job with { Evidence = "changed" }, out var c);
        check("T01", m == "Merged" && merged.Jobs[0].Until == 20 && separate.Jobs.Length == 2
            && c == "Conflict" && conflict == separate, "相同提议不刷新截止，同对象两个目标各自保留，同版异参隔离。");

        var urgent = job with { Kind = "Bound", Subject = "reply", Due = 9 };
        queue = Scheduler.Enqueue(queue, urgent, out _);
        var after = Scheduler.Take(queue, 10, out var first);
        var late = Scheduler.Take(after, 20, out var expired);
        check("T02", first == urgent && Scheduler.Next(after) == 10 && expired is null && Scheduler.Next(late) == null,
            "到期核对排在普通项前，截止时刻本身已失效。");
        queue = Agenda.Empty;
        for (int i = 0; i < Scheduler.MaxOrdinary; i++)
            queue = Scheduler.Enqueue(queue, job with { Subject = $"item{i}" }, out _);
        queue = Scheduler.Enqueue(queue, job, out var busy);
        queue = Scheduler.Enqueue(queue, urgent, out var ok);
        check("T03", busy == "Busy" && ok == "Accepted" && queue.Jobs.Length == 17,
            "填满 16 个普通槽后拒绝第 17 个普通项，到期核对仍能入场。");

        // 2. 引入单一只读能力。先覆盖旧预约，再检查代次与失联处理。
        var reasoner = PlanningReasoner.Single(["observe", "consider"], (_, _, text) => text);
        MindSession Create() => new([new(new("sensor","door","door", AllowHard: true), "observe")], reasoner);
        var brain = Create();
        brain.Receive(0, "sensor", "door", new(1, 1, 0, 20, 90));
        var generation = brain.Generation;
        var protect = brain.Receive(0, "sensor", "door", new(2, 2, 0, 20, 0, "Hard"));
        brain.Register(urgent);
        check("T04", protect.Protected && brain.Step(9, generation) == null && brain.Pending == 1
            && brain.NextWake == 9 && brain.Step(9, brain.Generation)?.Job == urgent,
            "保护作废旧推演，旧预约代次不能消费新的待办。");
        brain = Create();
        brain.Register(urgent with { Subject = "door" });
        brain.Receive(0, "sensor", "door", new(1, 1, 0, 20, 90));
        var lost = brain.Receive(1, "sensor", "door", new(2, 2, 1, 20, 0, "Lost"));
        check("T05", lost.Routing == "Unknown" && brain.NextWake == 9 && brain.Pending == 1,
            "失联清除旧判断，独立登记的必要复核仍在。");

        // 3. 以线索版本和时间窗口区分重复回顾和真正的新题。
        var option = new Avls.Life.Mind.Runtime.Option("破损衣物", "缝补", 12, 1);
        var free = new FreeTime("break", 30, 0, 20, 1);
        var found = ReviewRule.Match(free, [option with { Permitted = false }, option], 2, 0)!;
        brain = Create();
        brain.Register(found);
        var proposed = brain.Step(2, brain.Generation);
        brain.Register(found with { Due = 3 });
        var duplicate = brain.Step(3, brain.Generation);
        brain.Register(found with { Due = 4, Version = 2 });
        var renewed = brain.Step(4, brain.Generation);
        check("T06", proposed?.Question.Contains("缝补") == true && duplicate?.Status == "NoChange"
            && renewed?.Result?.Calls == 1 && brain.NextWake == null,
            "同一组合不自激，版本更新可再次提问。首题为" + proposed?.Question);
        check("T07", ReviewRule.Match(free with { Minutes = 3 }, [option], 1, 0) == null
            && ReviewRule.Match(free, [option], 20, 0) == null
            && ReviewRule.Match(free, [option with { Permitted = false }], 5, 0) == null,
            "时间不够、到点已失效或缺权限，不开题。");
        brain.Awake = false;
        brain.Register(found with { Due = 5, Version = 3 });
        brain.Register(urgent);
        check("T08", brain.Step(5, brain.Generation)?.Status == "Dormant" &&
            brain.Step(9, brain.Generation)?.Result?.Calls == 1 && brain.NextWake == null,
            "睡眠跳过可选回顾，必要复核仍执行一次，无积压。");

        brain = Create();
        // 4. 同窗修订不得返还消耗，跨窗时必要义务仍单独检查。
        brain.SetQuota(1, 1, 1, 1);
        Outcome? Knock(long n)
        {
            brain.Receive(n, "sensor", "door", new(n, n, n, n + 20, 85, "Pulse"));
            return brain.Step(n, brain.Generation);
        }
        var one = Knock(1);
        brain.SetQuota(1, 2, 1, 1);
        var two = Knock(2);
        brain.SetQuota(2, 1, 0, 0);
        brain.Register(urgent);
        var three = Knock(3);
        var four = brain.Step(9, brain.Generation);
        brain.SetQuota(3, 1, 1, 1);
        brain.SetQuota(2, 2, 0, 0);
        var five = Knock(10);
        check("T09", one?.Result?.Calls == 1 && two?.Status == "NoQuota" && three?.Status == "NoQuota"
            && four?.Result?.Calls == 1 && five?.Result?.Calls == 1 && brain.Budget.Spent == 1,
            "同窗修订不重置已用量，零额度停止普通调用，必要核对仍能运行，旧配额不会覆盖新窗口。");

        // 5. 用待申请标记单独验证轮转，避免把名额分配量误算为角色吞吐。
        bool[] waiting = Enumerable.Repeat(true, 1000).ToArray();
        var allocator = new FairShare();
        for (int window = 1; window <= 3; window++)
            foreach (var id in allocator.Allocate(waiting, 100)) waiting[id] = false;
        int left = waiting.Count(x => x);
        bool[] continuous = Enumerable.Repeat(true, 1000).ToArray();
        var all = Enumerable.Range(0, 10).SelectMany(_ => allocator.Allocate(continuous, 100)).Distinct().Count();
        check("T10", left == 700 && all == 1000,
            $"1,000 个待申请标记，每窗 100 个名额，3 窗后余 {left}。持续竞争 10 窗轮到 {all} 个不同编号。此项只测分配。");
        brain = Create();
        var idle = brain.NextWake == null;
        brain.Register(urgent);
        brain.Step(100, brain.Generation);
        check("T11", idle && brain.NextWake == null && brain.MissedDeadlines == 1,
            "无条件不预约，一次跳过截止不会补跑过期问题，登记一次错过。");
        brain = Create();
        // 6. 先使队列满载，再以原编号重试，核对拒收没有推进高水位。
        for (int n = 1; n <= 16; n++)
            brain.Receive(0, "sensor", "door", new(n, n, 0, 20, 90, "Pulse"));
        var extra = new SenseInput(17, 17, 0, 20, 90, "Pulse");
        var full = brain.Receive(0, "sensor", "door", extra);
        brain.Step(0, brain.Generation);
        var retry = brain.Receive(0, "sensor", "door", extra);
        check("T12", !full.Accepted && full.Status == "Busy" && retry.Accepted && brain.Pending == 16,
            "离线队列满时不推进水位，空出一个位置后第 17 条用原序号成功入队。");
        brain = Create();
        brain.Receive(0, "sensor", "door", new(1, 1, 0, 10, 95));
        brain.Receive(0, "sensor", "door", new(2, 2, 0, 10, 20));
        var cleared = brain.Pending == 0;
        brain.Receive(0, "sensor", "door", new(3, 3, 0, 5, 90));
        brain.Receive(5, "sensor", "door", new(4, 4, 5, 8, 99));
        check("T13", cleared && brain.Step(5, brain.Generation)?.Job.Version == 4 && brain.MissedDeadlines == 1,
            "回落撤销旧持续量，过期同题不阻止新版本。");
        // 7. 故意在认知调用时失败，复核重新派发仍能看见原问题。
        brain = new([], new FailOnce());
        brain.Register(found);
        bool thrown = false;
        try { brain.Step(2, brain.Generation); }
        catch (InvalidOperationException) { thrown = true; }
        check("T14", thrown && brain.Budget.Spent == 0 && brain.Step(2, brain.Generation)?.Result?.Calls == 1,
            "故意令推理器失败一次，重试仍可产生原问题，失败不计入已审或费用。");
    }

    private sealed class FailOnce : IReasoner
    {
        // 计数只在此单线程反例中生效，用于制造一次可重试错误。
        private int _attempt;

        /// <summary>第一次调用抛错，其余调用原样交还问题并计一个单位。</summary>
        /// <param name="topic">本次待审主题，故障夹具不据此选择分支。</param>
        /// <param name="subject">本次问题对象，保持原样传入。</param>
        /// <param name="evidence">成功重试时应保留的原始问题。</param>
        /// <param name="budget">由本反例提供的可用额度，至少为一。</param>
        /// <returns>重试成功时包含原始问题和一次调用的记录。</returns>
        /// <exception cref="InvalidOperationException">第一次调用时模拟能力失败。</exception>
        public ReasonResult Think(string topic, string subject, string evidence, long budget) =>
            ++_attempt == 1 ? throw new InvalidOperationException("注入故障") : new("Resolved", evidence, 1, 1);
    }
}
