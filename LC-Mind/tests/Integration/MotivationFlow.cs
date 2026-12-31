// ============================================================================
// 模块分层：Test / 心理、动机、认知虚拟回放
// 文件职责：通过真实手动时钟、公开命令和监督查询采集已提交读数，分开记录登记与实际求解。
// ============================================================================

using System.Globalization;
using Avls.Framework;
using Avls.Life.Mind.Framework;
using Avls.Life.Mind.Sdk;
using Avls.Life.Motivation;
using Avls.Life.Psyche;

namespace IntegrationTests;

/// <summary>从三个插件的授权投影取得一次已提交观测，原始刻度用于复现同秒的先后关系。</summary>
public sealed record MotivationStep(long Ticks, string Time, string Event, double Pressure, double Attention,
    bool Focused, double Relief, double Drive, string Question, long ProposalNo, long Submitted, long Withdrawn,
    string Status, long Turns, long Calls, int Pending, string Answer, long Intent);

/// <summary>对真实调用路径的单条检查。</summary>
public sealed record TraceCheck(string Label, bool Passed);

/// <summary>单个隔离角色的逐步快照和检查列表。</summary>
public sealed record MotivationScenario(string Name, string Description, MotivationStep[] Steps, TraceCheck[] Checks);

/// <summary>全部场景及本次运行的总体判定。</summary>
public sealed record MotivationReport(bool Passed, MotivationScenario[] Scenarios);

public sealed partial class IntegrationCases
{
    private const long Minute = TimeSpan.TicksPerMinute;
    private const long Begin = 14 * TimeSpan.TicksPerHour;

    /// <summary>撤权后私有回想照常发生，但已在途中和随后产生的线索均不可读。Mind 的提案授权未变化。</summary>
    public static async Task<bool> RevokeCueAsync(bool after)
    {
        var sample = Samples().Single(s => s.Name == "自主回想");
        await using var app = ReportAssembly.Create(sample);
        await app.StartAsync();
        long due = Begin + 200 * Minute;
        foreach (var fact in new Avls.Life.Mind.Sdk.Material[]
        {
            new("facts", 3, "goal_due", 8, due.ToString(CultureInfo.InvariantCulture), due),
            new("facts", 3, "scope", 1, "allowed", due)
        })
            if ((await Run<WriteAck>(app, "report.source.publish", new MaterialArgs(fact))).Status != "Recorded")
                return false;
        async Task Observe(int sequence)
        {
            var obs = new PsycheInput(sequence, "R17", due, sequence == 1 ? 0 : 50, 40, true);
            var goal = new GoalObservation(sequence, due, 8, 5, 240, 260, 40, true,
                TrimmedMinutes: 25, ScopeVersion: 1);
            await Run<WriteAck>(app, "report.source.observe", new ObservationArgs(obs));
            await Run<WriteAck>(app, "report.source.compare", new GoalArgs(goal));
        }
        await Observe(1);
        await At(app, Begin + 56 * Minute - (after ? 0 : 1));
        if (!await Run<bool>(app, "psy.state.revoke_cue")) return false;
        await At(app, Begin + 56 * Minute + 2);
        await Observe(2);
        await At(app, Begin + 56 * Minute + 3);
        return Read<PsycheView>(app, "psy.state.inspect") is { Recalls: 1, Focused: true } &&
            Read<MotiveView>(app, "motive.goal.inspect") is { Status: "NoCue", Submitted: 0 } &&
            Read<MindView>(app) is { Pending: 0, Turns: 0, Calls: 0 };
    }

    /// <summary>以相同事实重放不同偏好，另对照读取许可、派生用途、动态撤权和安静回想。</summary>
    public static async Task<MotivationReport> MotivationAsync()
    {
        var runs = new List<MotivationScenario>();
        foreach (var sample in Samples()) runs.Add(await Play(sample));
        return new(runs.All(s => s.Checks.All(c => c.Passed)), [..runs]);
    }

    private static ProfileCase[] Samples()
    {
        var baseCase = new ProfileCase("牵挂又拖延", new(92, 85, 30, 85), 55, 120, "deadline_fit");
        var quiet = new ProfileCase("自主回想", new(100, 50, 30, 100), 55, 56, "scope_fit", Quiet: true);
        return
        [
            baseCase,
            new("谨慎准备", new(85, 62, 76, 68), 18, 135, "start_fit"),
            new("自信从容", new(70, 22, 92, 48), 10, 170, "start_fit"),
            new("专心娱乐", new(72, 50, 65, 63), 42, 120, "deadline_fit"),
            baseCase with { Name = "私有缓解", Feedback = true },
            baseCase with { Name = "允许派生", Feedback = true, Derived = true },
            baseCase with { Name = "限制披露", Feedback = true, Hidden = true },
            baseCase with { Name = "反馈后撤权", Feedback = true, Revoke = true },
            baseCase with { Name = "无写权限", Write = false },
            quiet, quiet with { Name = "已知答案", Known = true },
            quiet with { Name = "沉浸娱乐", Pull = 90 }
        ];
    }

    private static async Task<MotivationScenario> Play(ProfileCase sample, Task? startSignal = null)
    {
        await using var app = ReportAssembly.Create(sample);
        if (startSignal != null) await startSignal;
        await app.StartAsync();
        var rows = new List<MotivationStep>();
        var checks = new List<TraceCheck>();
        bool quiet = sample.Quiet;
        long due = Begin + (quiet ? 200 : 240) * Minute;
        void Check(string label, bool actual) => checks.Add(new(label, actual));
        async Task Fact(string alias, long version, string value)
        {
            var ack = await Run<WriteAck>(app, "report.source.publish",
                new MaterialArgs(new("facts", 3, alias, version, value, due)));
            if (ack.Status != "Recorded") throw new InvalidOperationException($"{alias} {ack}");
        }

        // 原始结果只供独立获准的测试观察者。提问者本身没有任何结果查询权。
        MotivationStep Capture(string label)
        {
            var p = Read<PsycheView>(app, "psy.state.inspect");
            var m = Read<MotiveView>(app, "motive.goal.inspect");
            var mind = Read<MindView>(app);
            var answer = "Hidden";
            if (m.ProposalNo > 0)
            {
                var visible = app.Client("tester").Query(new("lc.mind.problem_result"),
                    new ReadArgs(new("r17", m.ProposalNo, m.Version))).Result.ReadAs<ResultView>();
                if (visible.Status == "View") answer = visible.Answer;
            }
            var row = new MotivationStep(app.Now.Ticks, app.Now.ToString(@"hh\:mm\:ss"), label,
                p.Pressure, p.Attention, p.Focused, p.Relief, m.Drive, m.Question, m.ProposalNo,
                m.Submitted, m.Withdrawn, m.Status, mind.Turns, mind.Calls, mind.Pending, answer, mind.IntentId);
            rows.Add(row);
            return row;
        }

        async Task Observe(long seq, int hint, int b, bool clock, bool missing)
        {
            var p = new PsycheInput(seq, "R17", due, hint, b, clock, missing ? 100 : 0);
            var receipt = await Run<WriteAck>(app, "report.source.observe", new ObservationArgs(p));
            if (receipt.Status != "Recorded") throw new InvalidOperationException($"心理输入失败 {receipt}");
            var goal = new GoalObservation(seq, due, 8, missing ? 6 : 5,
                quiet ? 240 : missing ? 75 : 45, quiet ? 260 : missing ? 120 : 105, b, clock,
                TrimmedMinutes: missing || quiet ? 25 : 0, ScopeVersion: missing || quiet ? 1 : 0,
                ScopeKnown: sample.Known);
            var acceptance = await Run<WriteAck>(app, "report.source.compare", new GoalArgs(goal));
            if (acceptance.Status != "Applied") throw new InvalidOperationException($"动机输入失败 {acceptance}");
        }

        await Fact("goal_due", 8, due.ToString(CultureInfo.InvariantCulture));
        await Fact("work_estimate", 5, quiet ? "245" : "60");
        await Fact("scope", 1, "allowed");
        string description;
        if (quiet)
        {
            description = "14:00 后停止投递外部变化，直接推进手动时钟。观察一次私有回想能否独立唤起动机，并只在许可未知时提问。";
            await Observe(1, 0, sample.Pull, true, false);
            var start = Capture("建立承诺后停止投递");
            var appointment = Read<PsycheView>(app, "psy.state.inspect").RecallAt;
            bool recalls = sample.Pull == 40, submit = recalls && !sample.Known;
            Check("初始压力 40，尚未形成问题", Math.Abs(start.Pressure - 40) < .001 && start.Submitted == 0);
            Check("按关注趋势预约一次或保持静默", recalls ? appointment == Begin + 56 * Minute : appointment is null);
            await At(app, Begin + 56 * Minute);
            var remembered = Capture("到达第 56 分钟");
            Check("私有回想仅发布线索，当前栈不求解", remembered.Turns == 0 &&
                Read<PsycheView>(app, "psy.state.inspect").Recalls == (recalls ? 1 : 0));
            await At(app, Begin + 56 * Minute + 1);
            var pending = Capture("下一刻度核对精简许可");
            Check("仅有选择差异时登记，独立派发前不执行", pending.Turns == 0 && pending.Pending == (submit ? 1 : 0));
            await At(app, Begin + 56 * Minute + 2);
            var answer = Capture("Mind 私有派发检查");
            Check("只有待核实的许可进入求解", submit ?
                answer is { Submitted: 1, Question: "scope_fit", Answer: "allowed", Turns: 1, Calls: 1 }
                : answer is { Submitted: 0, Turns: 0, Calls: 0 });
            await At(app, Begin + 120 * Minute);
            var end = Capture("安静两小时后复核");
            Check("旧结论已到期，无周期性反复求解", end.Turns == answer.Turns && end.Answer == "Hidden" &&
                Read<PsycheView>(app, "psy.state.inspect").Recalls == (recalls ? 1 : 0));
        }
        else
        {
            description = sample.Name switch
            {
                "私有缓解" => "获准的可行性结论只改变私有感受。线索仍按无反馈条件计算。",
                "允许派生" => "授予受限的派生用途。16:30 心理反馈同时改变对外关注线索。",
                "限制披露" => "已授予结果查询，但材料拥有者未授权向心理插件披露。独立观察员仍可核验结论。",
                "反馈后撤权" => "先确认短期缓解，再由管理员停用心理读取主体。使用时重验，旧摘要不再有效。",
                "无写权限" => "保留心理与动机计算，移除所有提案写权，观察本地疑问。",
                _ => "报告 18:00 截止，可信耗时区间 45 至 105 分钟。动机方只写提案，心理方无结论读取权。"
            };
            (int Minute, string Label, int Hint, int Pull, bool Clock)[] events =
            [
                (0,"答应交报告",0,60,true), (30,"受控回想机会",30,70,false), (80,"瞥见时钟",17,76,true),
                (100,"一局结束",24,28,false), (120,"看了一眼时间",20,72,true), (135,"同事提醒",25,65,true),
                (140,"核对反馈许可",0,65,false), (150,"娱乐正投入",1,90,false), (165,"再次看表",16,78,true),
                (170,"活动出现间隙",31,20,true), (190,"发现缺一份附件",38,16,true)
            ];
            long seq = 0;
            foreach (var e in events)
            {
                long t = Begin + e.Minute * Minute;
                if (t > Begin) await At(app, t);
                if (e.Minute == 140)
                {
                    if (sample.Feedback)
                    {
                        var key = new ReadArgs(new("r17", 41, 1));
                        await Run<WriteAck>(app, "report.source.consume", key);
                        var first = Capture("读取一次授权摘要");
                        await Run<WriteAck>(app, "report.source.consume", key);
                        Check("同版重复读取不能叠加缓解", Read<PsycheView>(app, "psy.state.inspect").Relief == first.Relief);
                        Check("反馈受材料披露限制", first.Relief == (sample.Hidden ? 0 : 24));
                        if (sample.Revoke)
                            Check("管理员停用读取主体", await Run<bool>(app, "lc.mind.disable_source", new { principal = "psy.state" }));
                    }
                    var feedback = Capture(e.Label);
                    Check("无许可或已撤权的读者不能借旧结果安心",
                        feedback.Relief == (sample.Feedback && !sample.Hidden && !sample.Revoke ? 24 : 0));
                    continue;
                }
                if (e.Minute == 190)
                {
                    await Run<WriteAck>(app, "report.source.invalidate", new InvalidateArgs(new("facts", 3, "work_estimate", 5)));
                    Check("旧材料不可继续披露", Capture("旧估时作废").Answer == "Hidden");
                    await Fact("work_estimate", 6, "100");
                }
                await Observe(++seq, e.Hint, e.Pull, e.Clock, e.Minute == 190);
                var point = Capture(e.Label);
                if (point.Pending > 0)
                {
                    await At(app, t + 1);
                    var next = Capture("下一刻度独立求解");
                    Check($"{e.Label}后只完成一题且无执行许可", next.Turns == point.Turns + 1 &&
                        next.Pending == 0 && next.Intent == 0 && next.Answer != "Hidden");
                }
            }
            if (sample.Write)
            {
                var first = rows.FirstOrDefault(x => x.Submitted == 1);
                Check("首题时刻和题型符合独立预期", first?.Ticks == Begin + sample.First * Minute &&
                    first.Question == sample.Question && first.Turns == 0 && first.Pending == 1);
                var firstAnswer = rows.FirstOrDefault(x => x.Turns == 1);
                Check("按实际时窗选包，核实首题答案", firstAnswer?.Calls == 2 &&
                    firstAnswer.Answer == (sample.First == 170 ? "at_risk" : "feasible"));
                Check("附件变化前反复关注不重复登记", rows.Single(r => r.Event == "活动出现间隙").Submitted == 1);
                if (sample.First == 135)
                {
                    Check("安全开工时刻的最后一刻仍可读",
                        rows.Single(r => r.Event == "再次看表").Answer == "feasible");
                    Check("安全开工时间已过，旧可行性判断不可读",
                        rows.Single(r => r.Event == "活动出现间隙").Answer == "Hidden");
                }
                Check("换题撤回原支持，按新题型独立登记", rows[^1] is
                    { Submitted: 2, Withdrawn: 1, ProposalNo: 42, Question: "scope_fit", Answer: "allowed", Turns: 2, Calls: 3 });
            }
            else Check("本地疑问没有越过写权限", rows.Any(s => s.Question == "deadline_fit") &&
                rows.All(s => s is { Submitted: 0, Pending: 0, Turns: 0, Calls: 0 }));
            var play = rows.Single(r => r.Event == "娱乐正投入");
            if (sample.Profile.Importance == 92)
            {
                bool calm = sample.Feedback && !sample.Hidden && !sample.Revoke;
                Check("16:30 压力与切换倾向独立", Math.Abs(play.Pressure - (calm ? 66.7 : 84.9)) < .06 &&
                    Math.Abs(play.Drive + 46.3) < .01);
                if (sample.Write) Check("私有反馈仅在额外授权后影响线索",
                    play.Status == (sample.Derived ? "NoCue" : "Unchanged"));
            }
            Check("短期缓解到期且不由重放续期", rows.Single(r => r.Event == "再次看表").Relief == 0);
            if (sample.Write)
            {
                await At(app, Begin + 200 * Minute + 1);
                Check("精简版的安全窗口结束，不再披露原答案",
                    Capture("17:20 已过可行窗口").Answer == "Hidden");
            }
        }
        Check("全程无隐式行为意图", rows.All(x => x.Intent == 0));
        return new(sample.Name, description, [..rows], [..checks]);
    }
}
