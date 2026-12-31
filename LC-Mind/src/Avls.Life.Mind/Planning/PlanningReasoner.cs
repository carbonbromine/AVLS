// ============================================================================
// 模块分层：Domain / Plugin Layer - Mind（Avls.Life.Mind.Planning）
// 文件职责：冻结主题与能力目录，按问题隔离工作空间并按轮派发、归并和裁决。
//           业务副作用和授权由调用者负责，推演中的延时不控制内核时钟。
// ============================================================================

using System.Collections.ObjectModel;
using System.Text;

namespace Avls.Life.Mind.Planning;

/// <summary>按已装配的主题与能力目录完成一次有界认知判断。</summary>
/// <remarks>目录构造后只读，每次调用独享预算、尝试集和材料。并发调用要求包委托自身可重入。同步入口排除带等待的绑定。</remarks>
public sealed class PlanningReasoner : IReasoner, ISnapshotReasoner
{
    // 键区分大小写，构造时复制附加条件，运行时只按宿主核准的主题查询。
    private readonly Dictionary<string, TopicPolicy> _topics = new(StringComparer.Ordinal);
    // 只索引同一主题的同类产出，绑定顺序在构造时固定，避免每题扫描无关能力。
    private readonly Dictionary<(string Topic, string Output), Capability[]> _index;

    /// <summary>验证并冻结本实例可使用的主题与能力集合。</summary>
    /// <remarks>按主题和输出建立索引，委托仍指向原回调，宿主须保证回调纯净。</remarks>
    /// <param name="topics">非空引用的受信主题序列，键不得重复。</param>
    /// <param name="bindings">受信能力序列，所属主题须已声明，同一主题内标识唯一。</param>
    /// <exception cref="ArgumentException">策略或绑定重复、声明超限、输入或读者不合法、主题不存在或缺少回调。</exception>
    public PlanningReasoner(IEnumerable<TopicPolicy> topics, IEnumerable<Capability> bindings)
    {
        // 1. 先固定每个主题的完成条件和硬上限，装配非法时不发布半套目录。
        foreach (var t in topics)
        {
            var required = t.Required?.ToArray() ?? [];
            if (!ValidKey(t.Topic) || !ValidKey(t.ObservationKey) ||
                t.Budget is < 1 or > 24 || t.MaxRounds is < 1 or > 4 || t.DeadlineMs is < 1 or > 10_000 ||
                !Enum.IsDefined(t.Preference) || !ValidRequirements(required.Append(t.Goal)) ||
                !_topics.TryAdd(t.Topic, t with { Required = required }))
                throw new ArgumentException("Invalid or duplicate topic policy.", nameof(topics));
        }
        // 2. 验证读者和条件分支后复制可变数组，避免装配者在运行中扩张读权。
        var ids = new HashSet<(string, string)>();
        var frozen = new List<Capability>();
        foreach (var b in bindings)
        {
            if (!ValidKey(b.Id) || !ValidKey(b.Output) || !_topics.ContainsKey(b.Topic) ||
                b.Grade is < 1 or > 3 || b.Cost is < 1 or > 24 || b.MaxWaitMs is < 0 or > 2_000 ||
                b.Query == null || b.Inputs == null || !ValidRequirements(b.Inputs) || b.Inputs.Length > 8 ||
                !ValidReaders(b.Readers) ||
                (b.OnNeed != null && !b.Inputs.Any(x => x.Key == b.OnNeed)) ||
                (b.MayRequest != null && !ValidKey(b.MayRequest)) ||
                !ids.Add((b.Topic, b.Id)))
                throw new ArgumentException("Invalid or duplicate capability binding.", nameof(bindings));
            frozen.Add(b with { Inputs = b.Inputs.ToArray(), Readers = FreezeReaders(b.Readers) });
        }
        // 3. 用稳定标识排序，反转注册顺序也能得到相同搜索前缀。
        _index = frozen.GroupBy(b => (b.Topic, b.Output))
            .ToDictionary(g => g.Key, g => g.OrderBy(c => c.Id, StringComparer.Ordinal).ToArray());
    }

    // 材料和主题键用同一个长度上限，拒绝空白且不修剪以免改变身份。
    private static bool ValidKey(string s) => !string.IsNullOrWhiteSpace(s) && s.Length <= 128;
    // 读者清单按原始项数限流，先防止超限输入再做集合归一化。
    private static bool ValidReaders(string[]? readers) =>
        readers == null || (readers.Length <= 128 && readers.All(ValidKey));

    // 空引用表示不附加限制，空集合拒绝所有能力。去重和排序后再交给当前工作空间。
    private static string[]? FreezeReaders(string[]? readers)
    {
        if (readers is null) return null;
        // 常见的短白名单已经有序。仍须复制，调用者不能在核验后修改本轮读权。
        for (int i = 1; i < readers.Length; i++)
            if (string.CompareOrdinal(readers[i - 1], readers[i]) >= 0)
                return readers.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return [.. readers];
    }

    // 仅比较已冻结的序列。空引用和空集合有不同的授权语义。
    private static bool SameReaders(string[]? a, string[]? b) =>
        a == null || b == null ? a == b : a.SequenceEqual(b, StringComparer.Ordinal);

    // 同一输入只能声明一次，等级必须可比较，数量受单题工作空间限制。
    private static bool ValidRequirements(IEnumerable<Requirement> requirements)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        return requirements.All(r => r != null && ValidKey(r.Key) && r.MinGrade is >= 1 and <= 3 &&
            keys.Add(r.Key) && keys.Count <= PlanSearch.Workspace);
    }

    /// <summary>为每个主题装配一项独立的单步同步判断能力。</summary>
    /// <remarks>每题的初始材料键为 observation，输出键为 assessment，成功派发一次耗费一个单位。</remarks>
    /// <param name="topics">不重复的合法主题键。</param>
    /// <param name="assess">接收主题、对象及获准观测，立即返回判断文本的纯函数。</param>
    /// <returns>可直接作为 <see cref="IReasoner"/> 注入的只读目录。</returns>
    /// <exception cref="ArgumentNullException">主题序列或判断委托为空引用。</exception>
    /// <exception cref="ArgumentException">主题键不合法或重复。</exception>
    public static PlanningReasoner Single(IEnumerable<string> topics, Func<string, string, string, string> assess)
    {
        ArgumentNullException.ThrowIfNull(assess);
        var policies = topics.Select(topic => new TopicPolicy(topic, new("assessment"))).ToArray();
        return new(policies, policies.Select(p => new Capability("assess", p.Topic, p.Goal.Key,
            [new(p.ObservationKey)], q => new(assess(q.Topic, q.Subject, q.Inputs[p.ObservationKey])))));
    }

    /// <summary>外部输入不能占用权威时钟、内部生产键或正式目标。</summary>
    public bool AcceptsInput(string topic, string alias) =>
        _topics.TryGetValue(topic, out var policy) && alias != policy.Goal.Key &&
        alias != "mind_now" && !_index.ContainsKey((topic, alias)) &&
        !_index.ContainsKey((topic, "mind_now")) && policy.Goal.Key != "mind_now";

    /// <summary>派发时加入真实模拟刻度，用与现有同步路径相同的有界规划器处理类型化快照。</summary>
    public ReasonResult Evaluate(string topic, string subject, IReadOnlyList<Material> inputs, long now, long budget)
    {
        if (!ValidKey(topic) || !_topics.TryGetValue(topic, out var policy) || now < 0 ||
            inputs is not { Count: > 0 and < PlanSearch.Workspace } ||
            inputs.Any(m => m is null || m.Subject != subject || !AcceptsInput(topic, m.Key)))
            return new("InvalidInput", "", 0, 0);
        var clock = new Material("mind_now", subject, now.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return Run(policy, subject, inputs.Append(clock), budget, false).Result;
    }

    /// <summary>仅使用无需等待的已授权能力处理单条观测。</summary>
    /// <remarks>以单条初始材料进入本题工作空间。回调异常向调用方传播，事务宿主负责回滚，方法本身不发起动作。</remarks>
    /// <param name="topic">已装配的主题键，最长 128 个代码单元。</param>
    /// <param name="subject">非空对象标识，最长 4096 个代码单元。</param>
    /// <param name="evidence">当前已获准的观测正文，UTF-8 编码至多 4096 字节。</param>
    /// <param name="budget">本次允许的成本，限制在零和主题上限之间。</param>
    /// <returns>成功时包含结论，无法满足要求时返回未决或具体原因。未知主题不执行能力。</returns>
    public ReasonResult Think(string topic, string subject, string evidence, long budget)
    {
        if (!ValidKey(topic)) return new("InvalidInput", "", 0, 0);
        if (!_topics.TryGetValue(topic, out var policy)) return new("UnknownTopic", "", 0, 0);
        return Run(policy, subject, [new(policy.ObservationKey, subject, evidence)], budget, false).Result;
    }

    /// <summary>允许受信测试绑定提供虚拟延迟，推演一条或多条材料的处理路径。</summary>
    /// <remarks>延迟按模拟毫秒结算，到达排他截止即超时。所有包仍同步调用，回调异常向外传播。</remarks>
    /// <param name="topic">已装配的主题键。</param>
    /// <param name="subject">唯一的当前对象，其他对象的材料跳过。</param>
    /// <param name="materials">最多 16 条初始材料，计数包含重复和跳过的项目。</param>
    /// <param name="budget">可用成本单位，默认 24，同时受主题上限约束。</param>
    /// <returns>含实际调用、虚拟轮次、预算与搜索受限标记的结果，输入不合格时有明确失败状态。</returns>
    public PlanReport Simulate(string topic, string subject, IEnumerable<Material> materials, long budget = 24)
    {
        if (!ValidKey(topic) || materials == null)
            return new(new("InvalidInput", "", 0, 0), 0, 0, 0, false, [], []);
        if (!_topics.TryGetValue(topic, out var policy))
            return new(new("UnknownTopic", "", 0, 0), 0, 0, 0, false, [], []);
        return Run(policy, subject, materials, budget, true);
    }

    // 一次调用只保留当前对象的工作空间。未决或异常不会把本题缓存泄漏给下一题。
    private PlanReport Run(TopicPolicy policy, string subject, IEnumerable<Material> materials, long budget, bool virtualTime)
    {
        // 1. 每题只创建一份搜索计数与尝试集，改道不能重置预算，也不能重复执行旧绑定。
        var known = new Dictionary<string, Material>(StringComparer.Ordinal);
        // 仅模拟回放需要诊断明细。实际求解只保留控制轮次，不拼接未对外提供的说明。
        List<string>? notes = virtualTime ? [] : null;
        List<RoundReport>? history = virtualTime ? [] : null;
        int rounds = 0;
        var attempted = new HashSet<string>(StringComparer.Ordinal);
        var search = new PlanSearch(_index, policy, virtualTime, notes);
        int now = 0, cost = 0, count = 0;
        int limit = (int)Math.Clamp(budget, 0, policy.Budget);
        string? need = null;
        Queue<Capability[]>? pending = null;

        // 统一封存已经派发的轮次和费用，未派发的推演路线不计费。
        PlanReport End(string status, string value = "", int grade = 0) =>
            new(new(status, value, attempted.Count, cost), grade, now, search.Checks,
                search.Limited, history is null ? [] : history.AsReadOnly(), notes is null ? [] : notes.AsReadOnly());

        // 2. 核对对象和有效期后归并同键材料。冲突的读权不能合并成更宽的读权。
        if (string.IsNullOrWhiteSpace(subject) || subject.Length > 4096) return End("InvalidInput");
        foreach (var m in materials)
        {
            if (++count > PlanSearch.Workspace) return End("Capacity");
            if (m == null) return End("InvalidInput");
            if (m.Subject != subject || m.ExpiresAtMs <= 0) continue;
            if (!ValidKey(m.Key) || !ValidReaders(m.Readers) || m.Grade is < 1 or > 3 ||
                m.Value == null || m.Value.Length > 4096 || Encoding.UTF8.GetByteCount(m.Value) > 4096)
                return End("InvalidInput");
            var readers = FreezeReaders(m.Readers);
            if (known.TryGetValue(m.Key, out var previous))
            {
                if (m.Value != previous.Value || m.Grade != previous.Grade ||
                    m.ExpiresAtMs != previous.ExpiresAtMs || !SameReaders(readers, previous.Readers))
                    return End("Contested");
            }
            else known.Add(m.Key, m with { Readers = readers });
        }

        while (true)
        {
            // 3. 先检查目标及全部附加条件，合格缓存可免去调用和下一轮的等待。
            if (PlanSearch.Satisfies(known, policy.Goal, now) &&
                policy.Required!.All(g => PlanSearch.Satisfies(known, g, now)))
            {
                var answer = known[policy.Goal.Key];
                int grade = policy.Required!.Select(g => known[g.Key].Grade).Append(answer.Grade).Min();
                return End("Resolved", answer.Value, grade);
            }
            // 4. 由上次封存时刻确定最早下一轮。仅在既有路径已耗尽或失效时重新搜索。
            int start = now + (rounds > 0 ? PlanSearch.IntervalMs : 0);
            if (rounds >= policy.MaxRounds || start >= policy.DeadlineMs)
                return End(need == null ? "Unresolved" : "NeedsChoice");
            if (pending == null || pending.Count == 0)
            {
                var best = search.Find(known, attempted, need, limit - cost, start, policy.MaxRounds - rounds);
                if (best == null)
                    return End(need != null ? "NeedsChoice" : search.Limited ? "SearchLimited" : "Unresolved");
                pending = new(best.Layers);
            }

            var batch = pending.Dequeue();
            int charge = batch.Sum(b => b.Cost);
            if (charge + cost > limit) return End("Unresolved");
            // 5. 先冻结全部投影并逐份校验读权和字节数，避免先派发的回调改变同轮后继可见内容。
            var projections = new Projection[batch.Length];
            for (int n = 0; n < batch.Length; n++)
            {
                var b = batch[n];
                if (!b.Allowed || attempted.Contains(b.Id)) return End("InvalidPlan");
                var view = new Dictionary<string, string>(b.Inputs.Length, StringComparer.Ordinal);
                int bytes = 0;
                foreach (var input in b.Inputs)
                {
                    if (!PlanSearch.CanRead(known, input, b.Id, start)) return End("InvalidPlan");
                    string value = known[input.Key].Value;
                    bytes += Encoding.UTF8.GetByteCount(input.Key) + Encoding.UTF8.GetByteCount(value);
                    view.Add(input.Key, value);
                }
                if (bytes > 4096) return End("Capacity");
                projections[n] = new(policy.Topic, subject, new ReadOnlyDictionary<string, string>(view));
            }
            // 6. 已派发的调用即占用成本。虚拟答复按最慢一项封存，不能让最快结果代替整轮。
            cost += charge;
            var responses = new PackageReply[batch.Length];
            int wait = 0;
            for (int n = 0; n < batch.Length; n++)
            {
                var b = batch[n];
                attempted.Add(b.Id);
                var reply = b.Query(projections[n]) ?? new PackageReply(DelayMs: -1);
                responses[n] = reply;
                wait = Math.Max(wait, Math.Min(reply.DelayMs, b.MaxWaitMs));
            }

            // 7. 先区分截止、非法回执和反证，再归并成功材料。无意见或可改道超时保留其他有效结果。
            now = start + wait;
            var outcomes = virtualTime ? new string[batch.Length] : Array.Empty<string>();
            string? failure = null;
            for (int n = 0; n < batch.Length; n++)
            {
                var b = batch[n];
                var r = responses[n];
                if (b.MaxWaitMs > 0 && r.DelayMs >= b.MaxWaitMs)
                {
                    if (virtualTime) outcomes[n] = "Timeout";
                    if (!policy.AllowTimeoutFallback) failure ??= "Timeout";
                    pending = null;
                    continue;
                }
                if (virtualTime) outcomes[n] = r.Kind.ToString();
                if (r.DelayMs < 0 || (b.MaxWaitMs == 0 && r.DelayMs != 0) || r.Value == null ||
                    r.Value.Length > 4096 || Encoding.UTF8.GetByteCount(r.Value) > 4096 ||
                    (r.Kind != ReplyKind.Need && r.RequestedKey != null))
                {
                    failure ??= "InvalidReply";
                    continue;
                }
                switch (r.Kind)
                {
                    case ReplyKind.Answer:
                        known[b.Output] = PlanSearch.Derive(b, known, subject, r.Value);
                        break;
                    case ReplyKind.Need when r.RequestedKey != null && r.RequestedKey == b.MayRequest:
                        if (need != null) failure ??= "NeedsChoice";
                        need = r.RequestedKey;
                        pending = null;
                        break;
                    case ReplyKind.NoOpinion:
                        pending = null;
                        break;
                    case ReplyKind.Contrary:
                        failure ??= "Contested";
                        break;
                    default:
                        failure ??= "InvalidReply";
                        break;
                }
            }
            rounds++;
            history?.Add(new(start, now, batch.Select(c => c.Id).ToArray(), outcomes, charge));
            if (failure != null) return End(failure);
        }
    }
}
