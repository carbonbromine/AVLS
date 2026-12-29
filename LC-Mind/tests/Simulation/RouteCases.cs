// ============================================================================
// 模块分层：Test / Mind 能力规划反例（全局命名空间）
// 文件职责：由 R01–R32 验证能力选择、真实投影视图、虚拟超时和有限依赖搜索。
// ============================================================================

using Avls.Life.Mind.Planning;

/// <summary>固定能力替身。延时、截止和轮间隔均使用问题起点后的模拟毫秒。</summary>
/// <remarks>每次试验独立装配候选。真实同步入口不执行延后能力，虚拟延时只传入模拟接口。</remarks>
public static class RouteCases
{
    // 主题和对象限定可共享范围，跨对象材料即使内容相同也不得复用。
    private const string Topic = "trip.compare";
    private const string Subject = "R17";
    // 原始事实不包含待求解的耗时与建议，额外的缓存由各反例单独提供。
    private static readonly Material[] Initial =
    [
        new("booking", Subject, "09:00"), new("pair", Subject, "A/B"),
        new("traffic", Subject, "normal"), new("map", Subject, "M"),
        new("weather", Subject, "sunny"), new("profile", Subject, "A")
    ];

    // 仅配置能力与前置材料，由实际规划器决定执行次序和重试路径。
    private static PlanReport Trip(PlanPreference policy = PlanPreference.QualityFirst,
        int deadline = 2000, int budget = 8, int minimum = 2, int delay = 200,
        bool realtime = true, bool tied = false, bool allowPreference = true,
        bool fallback = true, ReplyKind response = ReplyKind.Answer, bool shuffle = false,
        Material[]? facts = null)
    {
        // 1. 目标、证据等级和预算同时生效，避免只看单个提供者的报价。
        var topic = new TopicPolicy(Topic, new("choice", minimum),
            [new("window", 3), new("times", minimum)], policy, 8, deadline,
            AllowTimeoutFallback: fallback);
        var packages = new List<Capability>
        {
            new("W", Topic, "window", [new("booking")], q => new(q.Inputs["booking"])),
            new("B", Topic, "segments", [new("pair"), new("map")], _ => new("12/20"), Grade: 2),
            new("L", Topic, "times", [new("segments"), new("weather")],
                q => new(tied ? "12/12" : q.Inputs["segments"]), Grade: 2),
            new("J0", Topic, "choice", [new("window", 3), new("times", minimum)],
                q => q.Inputs["times"] == "12/12"
                    ? new(Kind: ReplyKind.Need, RequestedKey: "preference") : new("A"),
                MayRequest: "preference"),
            new("J1", Topic, "choice", [new("window", 3), new("times", minimum), new("preference")],
                q => new(q.Inputs["preference"]), OnNeed: "preference")
        };
        // 2. 切换实时与偏好来源时保留相同的比较目标。
        if (realtime)
            packages.Add(new("P", Topic, "times", [new("pair"), new("traffic")],
                q => q.Inputs.Count == 2 && !q.Inputs.ContainsKey("window")
                    ? new(tied ? "12/12" : "12/20", response, delay)
                    : throw new InvalidOperationException("P 看到了未授权材料"),
                Cost: 3, MaxWaitMs: 300));
        if (allowPreference)
            packages.Add(new("H", Topic, "preference", [new("profile")], q => new(q.Inputs["profile"])));
        // 3. 无关绑定只影响目录大小，任何意外派发都必须立即失败。
        if (shuffle)
        {
            for (int i = 0; i < 1000; i++)
                packages.Add(new($"unused{i}", Topic, $"other{i}", [new("pair")],
                    _ => throw new InvalidOperationException("调用了无关包")));
            packages.Reverse();
        }
        return new PlanningReasoner([topic], packages).Simulate(Topic, Subject, facts ?? Initial, budget);
    }

    // 同轮先显示窗口便于对照手册，不改变报告内的真实执行顺序。
    private static string Path(PlanReport r) => string.Join(" → ", r.Rounds.Select(round =>
        string.Join("+", round.Bindings.OrderByDescending(id => id == "W"))));

    /// <summary>执行路线选择、图搜索、材料可见性和预算断言。</summary>
    /// <param name="check">接收用例编号、断言结果和实际路径的同步回调。</param>
    /// <exception cref="InvalidOperationException">无关能力被调用，或投影视图包含未获准材料。</exception>
    public static void Run(Action<string, bool, string> check)
    {
        void Verify(string id, string scenario, PlanReport r, string path,
            int cost, int elapsed, string outcome = "Resolved", int grade = 3)
        {
            string actual = Path(r);
            bool valid = actual == path && r.Result.Status == outcome &&
                r.Result.Cost == cost && r.ElapsedMs == elapsed &&
                r.Result.Calls == r.Rounds.Sum(x => x.Bindings.Length) &&
                (outcome != "Resolved" || (r.Grade == grade && r.Result.Conclusion == "A"));
            string flow = actual.Length == 0 ? "无调用" : actual;
            check(id, valid, $"{scenario}。{flow}，{r.Result.Status}，{r.Result.Calls} 次调用，" +
                $"{r.Result.Cost} 单位，{r.ElapsedMs} 模拟毫秒" + (r.Grade > 0 ? $"，G{r.Grade}" : ""));
        }

        // 1. 先固定标准输入，再单独改变优先级、容量和时限。
        var regular = Trip();
        Verify("R01", "优先依据等级", regular, "W+P → J0", 5, 210);
        Verify("R02", "优先节约", Trip(PlanPreference.EconomyFirst), "W+B → L → J0", 4, 20, grade: 2);
        Verify("R03", "实时包缺席", Trip(realtime: false), "W+B → L → J0", 4, 20, grade: 2);
        var late = Trip(delay: 300);
        Verify("R04", "恰在 300 毫秒回包，复用 W 改道", late, "W+P → B → L → J0", 7, 330, grade: 2);
        Verify("R05", "超时后预算仅剩 2", Trip(delay: 301, budget: 6), "W+P", 4, 300, "Unresolved");
        Verify("R06", "首次比较并列", Trip(tied: true), "W+P → J0 → H → J1", 7, 230);
        Verify("R07", "要求 G3 且无实时来源", Trip(minimum: 3, realtime: false), "", 0, 0, "Unresolved");
        Verify("R08", "截止等于实时路线完成上界", Trip(deadline: 310), "W+B → L → J0", 4, 20, grade: 2);
        Verify("R09", "并列但无偏好来源", Trip(tied: true, allowPreference: false), "W+P → J0", 5, 210, "NeedsChoice");
        Verify("R10", "本地比较并列且仅剩一轮", Trip(realtime: false, tied: true), "W+B → L → J0", 4, 20, "NeedsChoice");
        Material[] cache = [new("window", Subject, "09:00"), new("times", Subject, "12/20")];
        Verify("R11", "复用窗口与耗时", Trip(facts: cache), "J0", 1, 0);
        Verify("R12", "已有完整答案", Trip(facts: [..cache, new("choice", Subject, "A")]), "", 0, 0);
        Verify("R13", "明确反证不换包", Trip(response: ReplyKind.Contrary), "W+P", 4, 200, "Contested");
        Verify("R14", "无意见后走本地路径", Trip(response: ReplyKind.NoOpinion), "W+P → B → L → J0", 7, 230, grade: 2);
        Verify("R15", "策略禁止超时改道", Trip(delay: 300, fallback: false), "W+P", 4, 300, "Timeout");
        // 2. 反转装配顺序并加入噪声绑定，比较结果及实际检查量。
        var shuffled = Trip(shuffle: true);
        check("R16", Path(regular) == Path(shuffled) && regular.Result == shuffled.Result &&
            regular.Checks == shuffled.Checks && regular.Notes.SequenceEqual(shuffled.Notes),
            $"反转装配并增加 1,000 个无关包，绑定检查 {regular.Checks} → {shuffled.Checks}，路线 {Path(shuffled)}");
        Verify("R17", "跨对象缓存不混用", Trip(facts: [cache[0], cache[1] with { Subject = "R18" }]),
            "", 0, 0, "Unresolved");
        Verify("R18", "实时包无权读取路况", Trip(facts: Initial.Select(x =>
            x.Key == "traffic" ? x with { Readers = [] } : x).ToArray()), "W+B → L → J0", 4, 20, grade: 2);
        Verify("R19", "输入在预测完成前失效", Trip(facts: Initial.Select(x =>
            x.Key == "traffic" ? x with { ExpiresAtMs = 300 } : x).ToArray()), "W+B → L → J0", 4, 20, grade: 2);
        Verify("R20", "优先短时路径", Trip(PlanPreference.DeadlineFirst), "W+B → L → J0", 4, 20, grade: 2);
        check("R21", late.Rounds.Select(x => x.StartMs).SequenceEqual([0, 310, 320, 330]) &&
            late.Rounds[0].Outcomes.Contains("Timeout"),
            "改道各轮开始时刻为 " + string.Join("、", late.Rounds.Select(x => x.StartMs)) + " 模拟毫秒");
        // 3. 路径相同仍可能存在可见性问题，继续直接核对投影和依赖。
        CheckGraph(check);
        CheckIsolation(check);
    }

    // 用最小依赖图复核无环备选、共享前置和扫描总额，不依赖路线领域知识。
    private static void CheckGraph(Action<string, bool, string> check)
    {
        var policy = new TopicPolicy(Topic, new("a"));
        PlanReport Graph(IEnumerable<Capability> bindings) =>
            new PlanningReasoner([policy], bindings).Simulate(Topic, Subject, Initial);
        static Capability Node(string id, string output, params string[] inputs) =>
            new(id, Topic, output, inputs.Select(k => new Requirement(k)).ToArray(), _ => new("ok"));
        // 1. 先构造死环，再仅添加一条独立来源，检查规划能否退出和恢复。
        Capability[] cycle = [Node("A", "a", "b"), Node("B", "b", "a")];
        var blocked = Graph(cycle);
        var alternative = Graph([..cycle, Node("C", "b", "map")]);
        check("R22", blocked.Result.Status == "Unresolved" && blocked.Result.Calls == 0 && Path(alternative) == "C → A",
            $"依赖环单独存在时 {blocked.Result.Status}，加入无环来源后 {Path(alternative)}");

        var shared = Graph([Node("A","a","b","c"), Node("B","b","d"), Node("C","c","d"),
            Node("D","d","pair"), Node("E","a","x"), Node("X","x","map") with { Cost = 6 }]);
        check("R23", shared.Result.Cost == 4 && Path(shared) == "D → B+C → A",
            $"两个缺口共用 D，按整条路径筛选得到 {Path(shared)}，共 {shared.Result.Cost} 单位");

        // 2. 比较翻页后恰有资格与总检查数耗尽，未查项不能等同于不存在。
        var candidates = Enumerable.Range(1, 160).Select(i => Node($"node{i:000}", "a", "map")
            with { Allowed = i == 33 }).ToArray();
        var paged = Graph(candidates[..33]);
        var exhausted = Graph(candidates.Select(c => c with { Allowed = false }));
        check("R24", paged.Result.Status == "Resolved" && paged.Checks == 33 &&
            paged.Notes.Contains("SearchContinued:32") && exhausted.SearchLimited && exhausted.Checks == 128 &&
            exhausted.Result.Status == "SearchLimited",
            $"续查到第 {paged.Checks} 项成功。另一题累计检查 {exhausted.Checks} 项后 {exhausted.Result.Status}");

        var observed = PlanningReasoner.Single([Topic], (_, _, value) => value);
        var unknown = observed.Think("missing", Subject, "ok", 1);
        var zero = observed.Think(Topic, Subject, "ok", 0);
        var ok = observed.Think(Topic, Subject, "ok", 1);
        check("R25", unknown.Status == "UnknownTopic" && zero.Calls == 0 &&
            ok == new ReasonResult("Resolved","ok",1,1),
            $"无匹配主题 {unknown.Status}，零预算调用 {zero.Calls} 次，正常 {ok.Status}");

        // 3. 未声明缺口和真实同步入口上的虚拟延迟都不允许额外派发。
        var invalid = Graph([Node("A", "a", "pair") with
            { Query = _ => new(Kind: ReplyKind.Need, RequestedKey: "secret") }]);
        check("R26", invalid.Result.Status == "InvalidReply" && invalid.Result.Calls == 1,
            $"未声明的补充请求被拒，{invalid.Result.Status}");
        var delayed = new PlanningReasoner([policy], [Node("A", "a", "observation") with { MaxWaitMs = 1 }])
            .Think(Topic, Subject, "input", 1);
        check("R27", delayed.Calls == 0 && delayed.Status == "Unresolved",
            $"真实同步入口排除虚拟延后包，{delayed.Calls} 次调用");
    }

    // 记录每次回调可见的键，额外核对材料身份、读权及继承的有效期。
    private static void CheckIsolation(Action<string, bool, string> check)
    {
        var policy = new TopicPolicy(Topic, new("answer"));
        // 1. 从真实回调观察首轮隔离，后继能力只读取已声明的两份产出。
        var seen = new List<string>();
        var first = new Capability("A", Topic, "left", [new("pair")], q =>
        {
            seen.Add("A=" + string.Join(",", q.Inputs.Keys));
            return new("1");
        });
        var second = new Capability("B", Topic, "right", [new("map")], q =>
        {
            seen.Add("B=" + string.Join(",", q.Inputs.Keys));
            return new("2");
        });
        var join = new Capability("C", Topic, "answer", [new("left"), new("right")], q =>
        {
            seen.Add("C=" + string.Join(",", q.Inputs.Keys));
            return new(q.Inputs["left"] + q.Inputs["right"]);
        });
        var engine = new PlanningReasoner([policy], [first, second, join]);
        var run = engine.Simulate(Topic, Subject, Initial);
        check("R28", run.Result.Conclusion == "12" && Path(run) == "A+B → C" &&
            seen.SequenceEqual(["A=pair", "B=map", "C=left,right"]),
            $"首轮各读一份投影，下一轮才共享产出。{string.Join("，", seen)}");

        // 2. 读者顺序可以不同，但内容或授权集合不同必须拒绝合并。
        var x = new Material("left", Subject, "1", Readers: ["C", "A"]);
        var y = new Material("right", Subject, "2", Readers: ["C"]);
        var equal = engine.Simulate(Topic, Subject, [x, y, x with { Readers = ["A", "C"] }]);
        check("R29", equal.Result is { Status: "Resolved", Conclusion: "12", Calls: 1 },
            $"等价读者集合顺序不影响去重，{equal.Result.Status}，调用 {equal.Result.Calls} 次");
        var conflict = engine.Simulate(Topic, Subject, [x, y, x with { Value = "3" }]);
        var grant = engine.Simulate(Topic, Subject, [x, y, x with { Readers = [] }]);
        var hidden = engine.Simulate(Topic, Subject, [x, y with { Readers = [] }]);
        check("R30", conflict.Result.Status == "Contested" && grant.Result.Status == "Contested" &&
            hidden.Result.Status == "Unresolved" && conflict.Result.Calls + grant.Result.Calls + hidden.Result.Calls == 0,
            $"冲突内容 {conflict.Result.Status}，不一致读权 {grant.Result.Status}，未授权投影 {hidden.Result.Status}");

        // 3. 派生结果同样会过期，比较下一轮恰逢截止与尚余一刻的行为。
        var expired = engine.Simulate(Topic, Subject, [new("pair", Subject, "p", ExpiresAtMs: 10), new("map", Subject, "m")]);
        var valid = engine.Simulate(Topic, Subject, [new("pair", Subject, "p", ExpiresAtMs: 11), new("map", Subject, "m")]);
        check("R31", expired.Result.Status == "Unresolved" && expired.Result.Calls == 0 &&
            valid.Result.Status == "Resolved" && valid.ElapsedMs == 10,
            $"推导有效期传到下一轮，10 毫秒过期时 {expired.Result.Status}，11 毫秒过期时 {valid.Result.Status}");

        var oversized = engine.Simulate(Topic, Subject, [new("pair", Subject, new string('甲', 1400))]);
        var invalid = engine.Simulate(Topic, Subject, [new("pair", Subject, "x", Grade: 4)]);
        var grades = new PlanningReasoner([policy with { Goal = new("answer", 3) }],
            [first, second with { Grade = 2 }, join]).Simulate(Topic, Subject, Initial);
        var upgraded = new PlanningReasoner([policy with { Goal = new("answer", 3) }],
            [first, second, join]).Simulate(Topic, Subject,
            [.. Initial, x with { Grade = 1, Value = "old" }, y]);
        check("R32", oversized.Result.Status == "InvalidInput" && invalid.Result.Status == "InvalidInput" &&
            grades.Result.Status == "Unresolved" && grades.Result.Calls == 0 &&
            upgraded.Grade == 3 && upgraded.Result.Conclusion == "12" && Path(upgraded) == "A → C",
            $"拒收超长和非法等级，低等级不能冒充 G3。存在合格新来源时只补缺口，{Path(upgraded)}");
    }
}
