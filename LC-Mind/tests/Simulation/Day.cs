// ============================================================================
// 模块分层：Test / Mind 离线日程（全局命名空间）
// 文件职责：推进 A01–A13 的单角色模拟，记录单次接纳、唤醒、思考和漏提统计。
// ============================================================================

using Avls.Life.Mind.Perception;
using Avls.Life.Mind.Planning;
using Avls.Life.Mind.Runtime;
using TaskOption = Avls.Life.Mind.Runtime.Option;

/// <summary>一次事件处理或唤醒结束后的诊断投影。</summary>
/// <param name="Time">本次处理的模拟时分。</param>
/// <param name="Event">外部事件名、空闲对象名或已派发的主体。</param>
/// <param name="Raw">来源读数数量，内部检查为零。</param>
/// <param name="Handling">接纳去向或派发类型，区分同刻的入队与思考。</param>
/// <param name="Score">参与关注筛选时的分数，其他情况为空。</param>
/// <param name="Question">本次提交给推理器的问题，没有提问时为空串。</param>
/// <param name="Status">来源回执或处理结果，不代表业务交付。</param>
/// <param name="Calls">本次实际调用的认知能力数。</param>
/// <param name="Cost">本次认知计算的成本单位，非墙钟时间。</param>
/// <param name="NextWake">当前已登记的最近时刻，没有预约时显示横线。</param>
public sealed record TraceRow(string Time, string Event, int Raw, string Handling, int? Score, string Question,
    string Status, int Calls, long Cost, string NextWake);

/// <summary>一个模拟日的独立计数器，输出后只读。</summary>
/// <remarks>由当前回放线程累加。一次空闲回顾可以不开题，一次规划也可能调用多个能力。</remarks>
public sealed class DayTotals
{
    /// <summary>来源归并前的原始读数总量。</summary>
    public int Raw;
    /// <summary>宿主成功接纳的外部交付数。</summary>
    public int Delivered;
    /// <summary>参与打分的普通变化次数。</summary>
    public int Scored;
    /// <summary>外部变化触发的完整思考次数。</summary>
    public int External;
    /// <summary>内在条件到期后进入思考的次数。</summary>
    public int Due;
    /// <summary>空闲回顾实际派发次数，包含无增量的回顾。</summary>
    public int Reviews;
    /// <summary>由回顾产生的新题数。</summary>
    public int Autonomous;
    /// <summary>不依赖普通兴趣门槛的保护处理数。</summary>
    public int Protected;
    /// <summary>当前情境独立标注的应提问总数。</summary>
    public int Marked;
    /// <summary>应提问清单中没有启动推理的对象数。</summary>
    public int Missed;
    /// <summary>未形成可用回顾窗口的线索数，含关闭回顾的情形。</summary>
    public int Expired;
    /// <summary>本日实际进入能力回调的次数。</summary>
    public int Calls;
    /// <summary>已进入推理但未得到解决状态的题数。</summary>
    public int Failed;
    /// <summary>完整思考启动次数，包含未决结果。</summary>
    public int Starts;
    /// <summary>所有推理结果报告的成本单位之和。</summary>
    public long Cost;
}

/// <summary>把输入配置、累计结果和诊断轨迹绑定在同一次回放上。</summary>
/// <param name="Config">驱动这一轮运行的配置。</param>
/// <param name="Totals">本轮独立累计的统计，不复用其他情境的数据。</param>
/// <param name="Trace">按处理先后排序的记录，关闭轨迹时为空列表。</param>
public sealed record DayResult(Scenario Config, DayTotals Totals, List<TraceRow> Trace);

/// <summary>输入带与预期标签分开。标注仅在接收/思考之后计分，不作为判定特征。</summary>
/// <remarks>每次运行重新创建角色、游标和计数。共享能力仅由已冻结的纯函数构成。</remarks>
public sealed class Day
{
    // 各主题共用无副作用的单次回答，保持不同计算策略下的包负载相同。
    private static readonly PlanningReasoner Reasoner = PlanningReasoner.Single(
        ["observe", "consider", "need", "verify"], (_, subject, data) => $"{subject} / {data}");

    // 三项只读装配按情境创建。后续回放不通过输入数组回写状态。
    private readonly Scenario _config;
    private readonly Source[] _bindings;
    private readonly Sample[] _samples;
    // 公开窗口起止为半开区间，所需及可用分钟是复查时刻的预估时长。
    private static readonly (int Start, int End, string Name, string Step, int Need, int Free)[] Seeds =
    [
        (431, 620, "未完成的画稿", "试画草图", 12, 20),
        (731, 1020, "已考虑的草稿", "整理草稿", 10, 15),
        (1031, 1380, "旧草稿的新用途", "试做书签", 8, 20)
    ];

    /// <summary>为一个模拟日建立来源权限和外部事件带。</summary>
    /// <param name="config">本次运行的门槛、采样、回顾间隔及对照选项。</param>
    public Day(Scenario config)
    {
        _config = config;
        _bindings = new[] { "ambient", "cup", "fan", "steps", "door", "charge", "body" }
            .Select(id => new Source(new("sensor", id, id, config.Threshold, AllowHard: id is "charge" or "body"), "observe"))
            .ToArray();
        _samples = DayFixture.Tape(config);
    }

    /// <summary>从零时起按输入和到期点推进到次日零时之前。</summary>
    /// <param name="trace">为真时保留逐项处理记录，不影响输入与调度。</param>
    /// <returns>已完成的日统计和本次可选轨迹。</returns>
    /// <exception cref="InvalidOperationException">应接纳的刺激或日程被拒，或日终仍有积压与过期。</exception>
    public DayResult Run(bool trace)
    {
        var stats = new DayTotals();
        var rows = new List<TraceRow>();
        var seq = new Dictionary<string, int>(StringComparer.Ordinal);
        var mind = new MindSession(_bindings, Reasoner, _config.Screen);
        var started = new HashSet<string>(StringComparer.Ordinal);
        int sample = 0, seed = 0;
        bool awaiting = !_config.Quiet;

        // 1. 内在需要和既有承诺独立登记，不能因缺少外部刺激而消失。
        MustRegister(new("Bound", "need", "hunger", "饥饿越过关注线", 690, 705));
        MustRegister(new("Bound", "verify", "commit", "复核已有承诺", 1085, 1100));

        void MustRegister(Job job)
        {
            if (mind.Register(job) != "Accepted") throw new InvalidOperationException($"不能登记 {job.Subject}");
        }

        // 2. 外部输入、条件起点与单一最近预约三者取最早时刻。静默期间不逐分钟轮询。
        while (true)
        {
            long stamp = Math.Min(sample < _samples.Length ? _samples[sample].At : long.MaxValue,
                seed < Seeds.Length ? Seeds[seed].Start : long.MaxValue);
            if (awaiting) stamp = Math.Min(stamp, 990);
            stamp = Math.Min(stamp, mind.NextWake ?? long.MaxValue);
            if (stamp >= 1440) break;
            int now = (int)stamp;
            if (seed < Seeds.Length && Seeds[seed].Start == now)
            {
                var item = Seeds[seed++];
                var opportunity = ReviewRule.Match(new($"free{seed}", item.Free, now, item.End, 1),
                    [new TaskOption("未获准的报告", "修改", 1, 1, false),
                     new TaskOption(item.Name, item.Step, item.Need, 1)], _config.Interval, now);
                if (opportunity != null)
                {
                    // 第二个空档的内容在场景开始前已经审过。
                    if (seed == 2) mind.RememberReview(opportunity);
                    MustRegister(opportunity);
                }
                else stats.Expired++;
                if (trace) rows.Add(new(Clock(now), item.Name, 0, opportunity == null ? "NoWindow" : "Registered",
                    null, "", "", 0, 0, Clock(mind.NextWake)));
            }
            // 3. 到期只核验此前区间的覆盖，没有证明时不能推断回复缺席。
            if (awaiting && now == 990)
            {
                awaiting = false;
                var proof = SenseGate.Apply(SenseState.Empty, new("inbox", "mail", "reply", RequireCoverage: true),
                    "inbox", new(1, 1, now, now + 1, 0, "Fast", CoverageFrom: 930, CoveredUntil: now, Cursor: 1), now);
                if (SenseGate.Expectation(proof.State, 930, now, now) == "Unobserved")
                    MustRegister(new("Bound", "verify", "reply", "等待窗口内未观察到回复，核对进度", now, now + 10));
            }
            // 4. 先提交当前刻度已知事实，再允许本刻度的待办读取。
            while (sample < _samples.Length && _samples[sample].At == now)
            {
                var s = _samples[sample++];
                // 回放同段相同的原始值。零间隔重复不产生新事实，只增加来源侧计数。
                var segment = SignalWindow.Start(s.Value, _config.Threshold);
                for (int i = 1; i < s.Count; i++) segment = segment.Add(s.Value);
                stats.Raw += segment.Count;
                int key = seq[s.Channel] = seq.GetValueOrDefault(s.Channel) + 1;
                var intake = mind.Receive(now, "sensor", s.Channel,
                    new(key, key, now, now + 12, segment.Last, s.Kind));
                if (!intake.Accepted) throw new InvalidOperationException(s.Channel + " " + intake.Status);
                stats.Delivered++;
                if (intake.Scored) stats.Scored++;
                if (intake.Protected) stats.Protected++;
                if (trace) rows.Add(new(Clock(now), s.Name, segment.Count, intake.Routing,
                    intake.Scored ? intake.Score : null, "", intake.Status, 0, 0, Clock(mind.NextWake)));
            }

            // 5. 一次派发只取一件工作。重取预约代次避免重复消费旧任务。
            while (mind.NextWake <= now)
            {
                var output = mind.Step(now, mind.Generation);
                if (output is null) continue;
                var job = output.Job;
                if (job.Kind == "Review") stats.Reviews++;
                if (output.Result is { } r)
                {
                    stats.Starts++;
                    stats.Calls += r.Calls;
                    stats.Cost += r.Cost;
                    if (r.Status != "Resolved") stats.Failed++;
                    if (job.Kind == "Review") stats.Autonomous++;
                    else if (job.Kind == "Bound") stats.Due++;
                    else stats.External++;
                    started.Add(job.Subject);
                }
                if (trace) rows.Add(new(Clock(now), job.Subject, 0, job.Kind, null, output.Question,
                    output.Status, output.Result?.Calls ?? 0, output.Result?.Cost ?? 0, Clock(mind.NextWake)));
            }
        }

        // 6. 独立的标注清单，避免“未登记的必要条件”从漏提分母消失。
        var labels = _samples.Where(s => s.Mark).Select(s => s.Channel)
            .Concat(_config.Quiet ? ["hunger", "commit"] : new[] { "hunger", "commit", "reply" }).ToArray();
        stats.Marked = labels.Length;
        stats.Missed = labels.Count(label => !started.Contains(label));
        if (mind.Pending != 0 || mind.MissedDeadlines != 0) throw new InvalidOperationException("一天结束仍有积压或过期。");
        return new(_config, stats, rows);
    }

    // 展示时才把分钟转为时分，不用格式化结果做时间比较。
    private static string Clock(long? minute) => minute.HasValue ? $"{minute / 60:00}:{minute % 60:00}" : "—";
}
