// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：在本人看得见的做法中建立可比较的取舍，跟随原尝试核实结果。不能从建议和自述学习。
// ============================================================================

using Avls.Framework;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

public sealed partial class RecordedMindPlugin
{
    private const int MinimumIdentityPressure = 20;
    private const int ComparisonGap = 25;

    // 1. 借用真正排计划的候选集。落选、暂缓、准备、未知计量、原投入接续以及多重目的
    // 都不足以把决定归给一种价值。采用未加人格偏移的需要强度，避免用偏好证明偏好本身。
    private void CompareMethods(List<Approach>[] routes, Intentions state, MethodReview review, GoalReading[] readings,
        Suspended[] pending)
    {
        var self = review.Self;
        var available = review.Available;
        if (self.Guarded) return;
        for (int i = 0; i < routes.Length; i++)
        {
            int id = _valueOf[i];
            var need = review.Needs[i];
            if (id < 0 && review.Trades is null || need.Strength < MinimumIdentityPressure ||
                state.Resting(need.Key, self.At)) continue;
            var direct = routes[i].Where(a => !a.Deferred && !a.Preparation && !a.Indirect && !a.Recheck &&
                pending.All(p => p.Original.Item != a.Item)).ToArray();
            foreach (var approach in direct)
            {
                var item = approach.Item;
                int lane = Array.FindIndex(_lanes, l => l.Port.Source == item.Source && l.Port.Topic == item.Topic);
                var links = _links[lane].Where(l => l.Option == item.Option.Key).ToArray();
                if (links.Length != 1 || links[0].Need != i || approach.Value is not null &&
                    !readings.Any(r => r.Need == need.Key && r.State == "Short")) continue;
                int pressure = need.Strength * links[0].Weight / 100;
                if (pressure < MinimumIdentityPressure) continue;
                // 新原则按实际需要建立，也可在初始价值没有覆盖或合并的两项需要之间产生。
                if (review.Trades is { } trades && pressure >= _profile.Formation!.MinimumPressure)
                    trades.Add(new(item.Option.Phrase, need.Key, pressure));
                if (id < 0) continue;
                var binding = Identify(item);
                bool known = state.Lessons.Any(l => l.Step.Link == binding && Remembered(l, self.At));
                available.Add(new(item.Option.Phrase, need.Key, _values[id].Key, pressure, known));
            }

            // 2. 只有同一目的下熟悉和生疏两种做法都存在时，才让尝新倾向影响方法选择。
            // 它只改变相对顺序，不补造收益、熟练度或完成概率。
            var methods = available.Where(o => o.Need == need.Key).ToArray();
            int shift = self.Positions[^1].Applied;
            if (shift == 0 || !methods.Any(o => o.Known) || !methods.Any(o => !o.Known)) continue;
            for (int j = 0; j < routes[i].Count; j++)
            {
                var route = routes[i][j];
                if (route.Preparation || route.Indirect || route.Deferred || route.Recheck) continue;
                var method = methods.SingleOrDefault(o => o.Phrase == route.Item.Option.Phrase);
                if (method is { Known: false } && methods.Any(o => o.Known && o.Pressure >= method.Pressure - ComparisonGap))
                    routes[i][j] = route with { Score = route.Score + shift };
            }
        }
    }

    private IdentityOrigin? BindChoice(PluginReadContext ctx, Grounding item, long key, long turn)
    {
        if (_profile.Identity is null) return null;
        var use = ctx.States.Get(_selfUse);
        if (use.Used is not { Watching: false } used || used.Turn != turn)
            throw new InvalidOperationException("缺少真实取舍的原决定。");
        // 1. 确认本身不能凭空制造一次选择。只有原提议时就有的对照才可随本次行动进入记忆。
        var original = use.Confirmed == item.Option.Phrase ? use.Proposed : used;
        if (original is null || original.Guarded || used.Guarded) return null;
        var selected = original.Options.SingleOrDefault(o => o.Phrase == item.Option.Phrase);
        if (selected is null) return null;
        // 2. 同样的可比性要求适用于方法和价值。放弃明显不相关的做法不说明求稳或尝新。
        // 反过来，甘愿放下更强的竞争项而去照顾较弱的一项，本身就是一次有意义的取舍。
        var comparable = original.Options.Where(o => o.Pressure >= selected.Pressure - ComparisonGap).ToArray();
        var rivals = comparable.Where(o => o.Value != selected.Value)
            .OrderByDescending(o => o.Pressure).ToArray();
        var alternative = rivals.FirstOrDefault();
        // 并列的多个方向中，无法判断本人究竟放下了哪一个，不按字典序给某项扣分。
        if (alternative is not null && rivals.Any(o => o.Pressure == alternative.Pressure && o.Value != alternative.Value))
            alternative = null;
        var method = comparable.Where(o => o.Need == selected.Need && o.Known != selected.Known)
            .OrderByDescending(o => o.Pressure).FirstOrDefault();
        if (alternative is null && method is null) return null;
        return new(original.Turn, original.At, turn, key, selected, alternative, method);
    }

    // 成败由原尝试提供。一次完成不保证有个人收益。只以获准的同一量纲实收，
    // 或真实成功后该需要能够得到的内在缓解，作为这次取舍值得保留的依据。
    private (string Basis, long? Change) MeaningOfChoice(Inner state, string need, bool success, long now)
    {
        if (!success) return ("Failed", null);
        var actual = state.Pending ?? throw new InvalidOperationException("已核对的尝试没有对应结果。");
        int index = Array.FindIndex(_profile.Needs, n => n.Key == need);
        if (DirectCriterion(actual.Lane, actual.Option) is { } criterion)
        {
            if (actual.Return is not { } settled) return ("Unverified", null);
            long progress = criterion.Remaining(settled.Change.Before) - criterion.Remaining(settled.After);
            return (progress > 0 ? "Progress" : "NotAdvanced", progress);
        }
        var link = _links[actual.Lane].Single(l => l.Need == index && l.Option == actual.Option);
        if (link.Relief == 0) return ("Unverified", null);
        int relief = Math.Min(InternalLevel(state.Drives[index], index, now), link.Relief);
        return (relief > 0 ? "Relieved" : "NotAdvanced", relief);
    }

    private void RememberChoice(PluginTransactionContext ctx, Engagement active, PersonalResult result)
    {
        // 1. 只有原键核实的终态来到这里。途中询问、放弃、过期、技术性撤单以及未开工的计划都不能投票。
        if (active.Choice is not { } origin || !result.Attempted || result.Voluntary) return;
        var policy = _profile.Identity!;
        long now = ctx.Now.Ticks;
        var (basis, change) = MeaningOfChoice(ctx.States.Get(_inner), origin.Choice.Need, result.Succeeded, now);
        // 2. 同一次选择至多影响一对价值和一个方法倾向。在当前事务内复制更新，撤销时整组恢复。
        var tracks = ctx.States.Get(_traits).ToArray();
        if (tracks.Length == 0) tracks = Enumerable.Repeat(IdentityTrack.Empty, _values.Length + 1).ToArray();
        void Vote(int axis, bool selected) => tracks[axis] = tracks[axis].Note(policy, now, selected, change > 0,
            origin.OperationKey);
        if (origin.Alternative is { } other)
        {
            Vote(Array.FindIndex(_values, v => v.Key == origin.Choice.Value), true);
            Vote(Array.FindIndex(_values, v => v.Key == other.Value), false);
        }
        if (origin.Method is not null) Vote(_values.Length, !origin.Choice.Known);
        ctx.States.Set(_traits, tracks);
        ctx.States.Set(_choices, [.. RecentChoices(ctx, now).TakeLast(5), new(origin, now, basis, change)]);
    }
}
