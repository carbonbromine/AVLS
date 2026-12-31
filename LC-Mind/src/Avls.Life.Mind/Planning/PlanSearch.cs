// ============================================================================
// 模块分层：Domain / Plugin Layer - Mind（Avls.Life.Mind.Planning）
// 文件职责：按目标缺口逆推依赖，再按有效输入和时限正向验证候选路径。
//           搜索过程仅读取能力声明，回调执行与材料正文归并由规划器负责。
// ============================================================================

namespace Avls.Life.Mind.Planning;

/// <summary>单题内跨轮共享的有限搜索状态。</summary>
/// <remarks>搜索不调用能力。累计检查次数和受限标记会随本题改道保留。</remarks>
/// <param name="index">按主题与产出分组的只读能力目录。</param>
/// <param name="policy">本题的完成条件、排序与时限。</param>
/// <param name="virtualTime">是否允许选择声明了等待上限的能力。</param>
/// <param name="notes">仅本题可写的路径和截断说明。</param>
internal sealed class PlanSearch(
    IReadOnlyDictionary<(string Topic, string Output), Capability[]> index,
    TopicPolicy policy, bool virtualTime, List<string>? notes)
{
    // 同题相邻两轮间的正间隔，单位为模拟毫秒，不延长总截止。
    internal const int IntervalMs = 10;
    // 限制当前单题材料和生产者总数，搜索不会分配无界中间表。
    internal const int Workspace = 16;
    // 每 32 项标记一次续查，一题累计至多检查 128 个绑定，每次搜索最多保留 4 条完整路径。
    private const int Page = 32, CheckLimit = 128, PlanLimit = 4;
    // 只对实际查看的绑定计数，包含资格不合格的候选。
    internal int Checks { get; private set; }
    // 一旦遇到截断就保留到本题结束，防止把搜索不全当作证明无解。
    internal bool Limited { get; private set; }
    // 各轮就绪能力与预计完成上界。稳定路径键只负责消除排序歧义，不授予执行权。
    internal sealed record Path(Capability[][] Layers, int Grade, int Cost, int FinishMs, string Key);

    // 每个缺口在一条分支上只选一个生产者。按整条合法路径回溯，多个消费者可复用同一前置材料。
    internal Path? Find(Dictionary<string, Material> known, HashSet<string> attempted,
        string? requested, int budget, int start, int roundsLeft)
    {
        // 1. 从全部目标的并集展开当前分支，改道时沿用原题的检查总量。
        var selected = new Dictionary<string, Capability>(StringComparer.Ordinal);
        var paths = new List<Path>(PlanLimit);
        int initialChecks = Checks;
        bool stop = false;
        var goals = policy.Required!.Append(policy.Goal).ToArray();
        Expand(0);
        if (paths.Count == 0) return null;
        if (paths.Count == 1 && notes is null) return paths[0];

        // 2. 先按配置比较整条路径，再按轮数与稳定标识破同分。受限时仅比较已找到的合法方案。
        IOrderedEnumerable<Path> ordered = policy.Preference switch
        {
            PlanPreference.EconomyFirst => paths.OrderBy(x => x.Cost)
                .ThenByDescending(x => x.Grade).ThenBy(x => x.FinishMs),
            PlanPreference.DeadlineFirst => paths.OrderBy(x => x.FinishMs)
                .ThenByDescending(x => x.Grade).ThenBy(x => x.Cost),
            _ => paths.OrderByDescending(x => x.Grade)
                .ThenBy(x => x.Cost).ThenBy(x => x.FinishMs)
        };
        var choice = ordered.ThenBy(x => x.Layers.Length).ThenBy(x => x.Key, StringComparer.Ordinal).First();
        notes?.Add($"Plan:{choice.Key} G{choice.Grade} cost={choice.Cost} by={choice.FinishMs}ms");
        return choice;

        // 展开一个待满足键。每次递归退出时撤回该选择，让兄弟分支从同一前态重算。
        void Expand(int cost)
        {
            // 1. 合格的现有材料不再查包。缺口补齐后仍须验证真实的依赖顺序和时效。
            var missing = FindGap(goals, selected, known, start);
            if (missing is null)
            {
                var path = Schedule(selected, known, goals, cost, start, roundsLeft);
                if (path != null) paths.Add(path);
                return;
            }
            // 2. 只查同主题、同产出。目录缺项结束本分支，其他生产者仍可继续。
            if (!index.TryGetValue((policy.Topic, missing.Key), out var options)) return;
            foreach (var c in options)
            {
                if (stop) return;
                if (Checks >= CheckLimit || paths.Count == PlanLimit)
                {
                    Limited = stop = true;
                    notes?.Add("SearchLimited");
                    return;
                }
                // 3. 本地续查消耗检查名额，不执行能力也不占用一次答复轮次。
                if (Checks > initialChecks && (Checks - initialChecks) % Page == 0)
                    notes?.Add($"SearchContinued:{Checks}");
                Checks++;
                if (!c.Allowed || attempted.Contains(c.Id) || c.Grade < missing.MinGrade ||
                    (!virtualTime && c.MaxWaitMs > 0) || c.Cost + cost > budget ||
                    (c.OnNeed != null && c.OnNeed != requested))
                    continue;
                if (selected.Count >= Workspace || selected.Count >= roundsLeft * 8)
                {
                    Limited = true;
                    continue;
                }
                // 4. 可用额度按当前完整分支累计，回溯只移除暂选生产者，不返还已做的检查。
                selected.Add(c.Output, c);
                Expand(cost + c.Cost);
                selected.Remove(c.Output);
            }
        }
    }

    // 输出等级不高于任一必要输入。共享前置取最严要求，避免低等级缓存绕过最终目标的等级下限。
    private static Requirement? FindGap(Requirement[] goals, Dictionary<string, Capability> selected,
        Dictionary<string, Material> known, int start)
    {
        if (selected.Count == 0)
            return goals.FirstOrDefault(g => !Satisfies(known, g, start));

        // 1. 先按契约键归并最低要求，同一材料即使有多个消费者也只保留最严格等级。
        var grades = new Dictionary<string, int>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        void Require(Requirement r, int inherited)
        {
            // 2. 只有等级严格提高才入队，每键最多提高三次，依赖成环也能停止。
            int grade = Math.Max(r.MinGrade, inherited);
            if (grades.GetValueOrDefault(r.Key) >= grade) return;
            grades[r.Key] = grade;
            queue.Enqueue(r.Key);
        }
        foreach (var g in goals) Require(g, 1);
        while (queue.TryDequeue(out var key))
            if (selected.TryGetValue(key, out var producer))
                foreach (var input in producer.Inputs) Require(input, grades[key]);
        // 3. 仅返回既无生产者又无合格缓存的缺口，已选生产者的可执行性留给正向排程核对。
        foreach (var (key, minGrade) in grades)
            if (!selected.ContainsKey(key) &&
                (!known.TryGetValue(key, out var m) || m.Grade < minGrade || m.ExpiresAtMs <= start))
                return new(key, minGrade);
        return null;
    }

    // 在临时材料表中模拟依赖层，只有封存后的上一层输出可供后继使用。
    private Path? Schedule(Dictionary<string, Capability> selected, Dictionary<string, Material> known,
        Requirement[] goals, int cost, int start, int roundsLeft)
    {
        // 1. 复制当前材料并移除准备重新生成的键，防止旧缓存提前喂给后继。
        var available = new Dictionary<string, Material>(known, StringComparer.Ordinal);
        foreach (var key in selected.Keys) available.Remove(key);
        if (available.Count + selected.Count > Workspace) return null;
        var remaining = selected.Values.OrderBy(c => c.Id, StringComparer.Ordinal).ToList();
        var layers = new List<Capability[]>();
        int finish = start;
        while (remaining.Count > 0)
        {
            if (layers.Count >= roundsLeft) return null;
            if (layers.Count != 0) finish += IntervalMs;
            // 2. 按稳定次序只选输入齐备的节点，限制每轮总调用数和延后请求数。
            int delayed = 0;
            var ready = new List<Capability>(8);
            foreach (var c in remaining)
            {
                if (ready.Count == 8) break;
                if (c.MaxWaitMs > 0 && delayed == 2) continue;
                if (!c.Inputs.All(i => CanRead(available, i, c.Id, finish))) continue;
                ready.Add(c);
                if (c.MaxWaitMs > 0) delayed++;
            }
            if (ready.Count == 0) return null; // 依赖成环、权限不足或材料无效时没有可推进节点。
            // 3. 按最慢等待上界拒绝赶不上截止的路径，避免用未来才取得的依据完成早先任务。
            finish += ready.Max(c => c.MaxWaitMs);
            if (finish >= policy.DeadlineMs) return null;
            foreach (var c in ready)
            {
                var simulated = Derive(c, available, "", "");
                if (simulated.ExpiresAtMs <= finish) return null;
                available.Add(c.Output, simulated);
                remaining.Remove(c);
            }
            layers.Add(ready.ToArray());
        }
        // 4. 终点复核全部必要结果，最弱依据决定整条路线的等级。
        if (!goals.All(g => Satisfies(available, g, finish))) return null;
        int grade = goals.Min(g => available[g.Key].Grade);
        return new(layers.ToArray(), grade, cost, finish,
            string.Join(">", layers.Select(layer => string.Join("+", layer.Select(c => c.Id)))));
    }

    // 缺口匹配同时检查类型键、等级与半开有效期，不将过期缓存视为答案。
    internal static bool Satisfies(Dictionary<string, Material> known, Requirement requirement, int now) =>
        known.TryGetValue(requirement.Key, out var m) &&
        m.Grade >= requirement.MinGrade && now < m.ExpiresAtMs;

    // 投影需在材料合格之外验证该消费者读权，未获授权时不能通过同轮转发。
    internal static bool CanRead(Dictionary<string, Material> known, Requirement requirement, string reader, int now) =>
        Satisfies(known, requirement, now) &&
        (known[requirement.Key].Readers is not { } readers || readers.Contains(reader, StringComparer.Ordinal));

    // 规划与执行共享同一条权限传播规则。缺省清单不扩权，空清单禁止继续转交。
    internal static Material Derive(Capability c, Dictionary<string, Material> inputs, string subject, string value)
    {
        int grade = c.Grade, expiry = int.MaxValue;
        var readers = c.Readers;
        foreach (var input in c.Inputs)
        {
            var parent = inputs[input.Key];
            grade = Math.Min(grade, parent.Grade);
            expiry = Math.Min(expiry, parent.ExpiresAtMs);
            if (parent.Readers is { } permitted)
                readers = readers is null ? permitted : readers.Intersect(permitted, StringComparer.Ordinal).ToArray();
        }
        return new(c.Output, subject, value, grade, expiry, readers);
    }
}
