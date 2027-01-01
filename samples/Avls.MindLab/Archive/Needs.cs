// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：从角色配置和已注意经历计算需要强度、动因阈值及主导需要，所有时间均为逻辑时间。
// ============================================================================

using Avls.Framework;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

public sealed partial class RecordedMindPlugin
{
    private sealed record Link(int Need, int Weight, string? Option, int Relief);
    private readonly RecordedProfile _profile;
    private readonly Link[][] _links;
    private bool Motivated => _profile.Needs.Length != 0;

    // 只在装配时解析一次。关联绑定到实际来源、主题和已授权类别。文字相同的其他主题没有继承关系。
    private (RecordedProfile, Link[][]) BindProfile(RecordedProfile profile)
    {
        if (profile.Needs is null or { Length: > 8 } || profile.Links is null or { Length: > 64 } ||
            profile.Planning is { } policy && (profile.Needs.Length == 0 || !ValidPolicy(policy)) ||
            profile.Reflection is { } reflection && (profile.Engagement is null ||
                reflection.MemoryDays is < 1 or > 90 || reflection.MinimumSamples is < 2 or > 6 ||
                reflection.Adaptation is < 0 or > 100 || reflection.Optimism is < -30 or > 30) ||
            profile.Engagement is { } e && (profile.Planning is null || e.ReviewMinutes is < 1 or > 60 ||
                e.QuietSeconds is < 1 or > 300 || e.QuietSeconds > e.ReviewMinutes * 60 ||
                e.SwitchCost is < 0 or > 50 || e.Margin is < 0 or > 30 || e.RetryMinutes is < 1 or > 60 ||
                e.Resumption is { } r && (r.RemindMinutes is < 1 or > 60 || r.ReentryCost is < 0 or > 40 ||
                    r.BufferSeconds is < 1 or > 600 || r.Portfolio is { } group &&
                    (group.Capacity is < 1 or > PortfolioPolicy.Maximum || group.RecallWidth < 1 ||
                     group.RecallWidth > group.Capacity || group.RetentionMinutes is < 1 or > 1440 ||
                     group.RecallThreshold is < 1 or > 90))) ||
            profile.Breadth is < 1 or > 4 || profile.Persistence is < 0 or > 30 || profile.Reactivity is < 0 or > 100 ||
            profile.Needs.Any(n => n is null || string.IsNullOrEmpty(n.Key) || !Name(n.Key) ||
                !Sentence(n.Wish, 32) || n.Wish.Trim() != n.Wish || n.Importance is < 1 or > 100 ||
                n.Initial is < 0 or > 100 || n.Rise is { } rise && rise < TimeSpan.FromMinutes(1)) ||
            profile.Needs.DistinctBy(n => n.Key).Count() != profile.Needs.Length ||
            profile.Links.Any(l => l is null || l.Relevance is < 1 or > 100 || l.Relief is < 0 or > 100 ||
                l.Option is null && l.Relief != 0) ||
            profile.Links.DistinctBy(l => (l.Need, l.Source, l.Topic, l.Option)).Count() != profile.Links.Length)
            throw new ArgumentException("需要、累积时长、关联或气质超出允许范围。", nameof(profile));

        var needs = profile.Needs.OrderBy(n => n.Key, StringComparer.Ordinal).ToArray();
        var byLane = _lanes.Select(_ => new List<Link>()).ToArray();
        foreach (var link in profile.Links)
        {
            int index = Array.FindIndex(_lanes, l => l.Port.Source == link.Source && l.Port.Topic == link.Topic);
            int need = Array.FindIndex(needs, n => n.Key == link.Need);
            if (index < 0 || need < 0 || link.Option is not null && !_lanes[index].Port.Keys.Contains(link.Option))
                throw new ArgumentException("需要的关联必须属于本人的实际端口和已声明的机会类别。", nameof(profile));
            byLane[index].Add(new(need, link.Relevance, link.Option, link.Relief));
        }
        return (profile with { Needs = needs, Links = [.. profile.Links],
            Criteria = profile.Criteria is null ? null : [.. profile.Criteria] }, byLane.Select(l => l.ToArray()).ToArray());
    }

    // 从最近一次真正缓解的起点计算。反复查询或把一个长区间拆成短区间，都不丢掉小数部分。
    private sealed record Drive(int Level, long Since, int Noticed, bool Considered = false);
    private sealed record ImpressionHistory(long Seen, int Familiarity, int Tone, long Until, Pulse Expectation);
    private sealed record Outcome(int Lane, Step Step, string? Prepares, bool Success, bool Attempted,
        long Decided, long Settled, ActionEstimate? Quote = null, Settlement? Return = null, bool Voluntary = false,
        DecisionMemory? Origin = null)
    {
        internal string Option => Step.Link!.Key;
    }
    private sealed record Inner(Drive[] Drives, ImpressionHistory[] History, Mood Emotion, Outcome? Pending,
        MindMoment? Last, Intentions? Intentions = null);
    private readonly StateRef<long> _origin = StateRef.Define("origin", -1L);
    private readonly StateRef<Inner> _inner = StateRef.Define<Inner>("inner", new([], [], Mood.Neutral, null, null));

    // 首次正步长前，当前时刻就是起点。只保存一次真正的起点，不要求宿主从零时刻开始。
    private void AnchorStart(IntervalContext ctx)
    {
        if (ctx.Before.Get(_origin) < 0) ctx.Set(_origin, ctx.Start.Ticks);
    }

    private Inner ReadInner(PluginReadContext ctx)
    {
        var state = ctx.States.Get(_inner);
        if (state.Drives.Length > 0) return state;
        long origin = ctx.States.Get(_origin);
        if (origin < 0) origin = ctx.Now.Ticks;
        return state with
        {
            Drives = _profile.Needs.Select(n => new Drive(n.Initial, origin, 0)).ToArray(),
            History = _lanes.Select(_ => new ImpressionHistory(-1, 0, 0, 0, Pulse.Zero)).ToArray()
        };
    }

    private int InternalLevel(Drive drive, int index, long now)
    {
        if (_profile.Needs[index].Rise is not { } period) return drive.Level;
        long elapsed = now - drive.Since;
        return elapsed >= period.Ticks ? 100 : Math.Min(100, drive.Level + (int)((Int128)elapsed * 100 / period.Ticks));
    }

    private NeedLevel[] Levels(Inner state, long now)
    {
        var felt = new int[_profile.Needs.Length];
        // 同一不适被多个主题描述时取最大值。只读上次已经注意的感受，未入选的新投影不能改变内心叙述。
        for (int i = 0; i < state.History.Length; i++)
        {
            var known = state.History[i];
            if (known.Until <= now || known.Tone >= 0) continue;
            foreach (var link in _links[i])
                if (link.Option is null) felt[link.Need] = Math.Max(felt[link.Need], -known.Tone * link.Weight / 100);
        }
        var result = new NeedLevel[felt.Length];
        for (int i = 0; i < result.Length; i++)
        {
            var need = _profile.Needs[i];
            int level = InternalLevel(state.Drives[i], i, now);
            result[i] = new(need.Key, level, felt[i], Math.Max(felt[i], level) * need.Importance / 100);
        }
        return result;
    }

    // 只对自然增长的内在需要求解。外部感受由其提供者负责送达，不能把未来身体变化预写成记忆。
    private static int Band(int strength) => strength >= 80 ? 80 : strength >= 50 ? 50 : 0;

    // 感受在开窗时已经发生，提醒则要到回答被消费才核销。等待期间的新档留给下一轮。
    // 只使用当时的内在压力。外部感受可能暂时压过它，不能提前抵消日后的内生动因。
    private void AcknowledgeNeeds(PluginTransactionContext ctx, Window window)
    {
        var state = ctx.States.Get(_inner);
        if (state.Last is not { } last || last.Turn != window.Number)
            throw new InvalidOperationException("当前窗口缺少对应的注意记录。");
        ctx.States.Set(_inner, Considered(state, last.Needs));
    }

    private Inner Considered(Inner state, NeedLevel[] needs)
    {
        var drives = state.Drives.ToArray();
        for (int i = 0; i < drives.Length; i++)
        {
            int strength = needs[i].Internal * _profile.Needs[i].Importance / 100;
            drives[i] = drives[i] with
            {
                Noticed = Band(strength), Considered = _profile.Planning is { } policy && strength >= policy.FormAt
            };
        }
        return state with { Drives = drives };
    }

    private long NextPressure(Inner state, long earliest)
    {
        long next = long.MaxValue;
        for (int i = 0; i < state.Drives.Length; i++)
        {
            var drive = state.Drives[i];
            var need = _profile.Needs[i];
            int threshold = drive.Noticed switch { 0 => 50, 50 => 80, _ => 101 };
            // 自定义形成点可能在原有两档之前、之间或之后。按原窗口核销，避免卡在同一个信号。
            if (!drive.Considered && _profile.Planning is { } policy)
                threshold = Math.Min(threshold, policy.FormAt);
            if (need.Importance < threshold) continue;
            // 两次向上取整，分别求满足加权阈值的最小整数压力以及真正达到该值的最早刻度。
            int missing = (100 * threshold + need.Importance - 1) / need.Importance - drive.Level;
            if (missing <= 0) return earliest;
            if (need.Rise is not { } period) continue;
            long delta = (long)(((Int128)missing * period.Ticks + 99) / 100);
            next = Math.Min(next, Math.Max(earliest, End(drive.Since, delta)));
        }
        return next;
    }

    // 短暂的领先不必立刻改换重心。只对相近需要保留少量惯性，且随时间恢复开放。
    private (string Lead, string Rival) Compete(NeedLevel[] levels, MindMoment? last, long now)
    {
        var ordered = levels.Where(n => n.Strength >= 20).OrderByDescending(n => n.Strength)
            .ThenBy(n => n.Key, StringComparer.Ordinal).ToArray();
        if (ordered.Length == 0) return ("", "");
        var lead = ordered[0];
        if (last is not null && ordered.FirstOrDefault(n => n.Key == last.Lead) is { } prior)
        {
            int hold = Fade(_profile.Persistence / 2, now - last.At, 4);
            if (hold > 0 && lead.Strength - prior.Strength <= hold) lead = prior;
        }
        var rival = ordered.FirstOrDefault(n => n != lead && n.Strength >= 30 && lead.Strength - n.Strength <= 15);
        return (lead.Key, rival?.Key ?? "");
    }

    [Query("dynamics", Description = "核对本人已经注意的动机、情感余波和最近一次实际焦点"), Export]
    private MindDynamics Dynamics(PluginQueryContext ctx)
    {
        long now = ctx.Now.Ticks;
        if (!Motivated) return new(now, [], new(0, 0, 0), null);
        var state = ReadInner(ctx);
        return new(now, Levels(state, now), state.Emotion.At(now), state.Last);
    }
}
