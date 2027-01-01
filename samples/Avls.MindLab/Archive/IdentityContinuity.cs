// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：将相对取舍按经历时间归期，区分短期印象、缓慢变化的倾向和不可改写的个人起点。
// ============================================================================

using Avls.Framework;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

public sealed partial class RecordedMindPlugin
{
    private readonly PersonalValue[] _values;
    private readonly int[] _valueOf;

    // 仅按装配时声明的需要关联。不能凭自然语言相似性推断一个人拥有什么价值观。
    private static (PersonalValue[], int[]) BindIdentity(RecordedProfile profile)
    {
        if (profile.Identity is not { } policy) return ([], []);
        var values = policy.Values ?? profile.Needs.Select(n => new PersonalValue(n.Key, n.Wish, [n.Key])).ToArray();
        if (profile.Reflection is null || policy.AgreementDays is < 2 or > 5 ||
            policy.MemoryDays is < 3 or > 90 || policy.MemoryDays < policy.AgreementDays ||
            policy.Curiosity is < -12 or > 12 || policy.Influence is < 0 or > 100 ||
            values.Length is < 1 or > 8 ||
            values.Any(v => v is null || !Name(v.Key) || !Sentence(v.Wish, 32) || v.Wish.Trim() != v.Wish ||
                v.Anchor is < -12 or > 12 || v.Needs is null or { Length: < 1 or > 8 }) ||
            values.DistinctBy(v => v.Key).Count() != values.Length)
            throw new ArgumentException("自我认识需要反思配置和合法、唯一的个人价值。", nameof(profile));

        var ordered = values.OrderBy(v => v.Key, StringComparer.Ordinal)
            .Select(v => v with { Needs = [.. v.Needs] }).ToArray();
        var mapping = new int[profile.Needs.Length];
        Array.Fill(mapping, -1);
        for (int i = 0; i < ordered.Length; i++)
        foreach (string key in ordered[i].Needs)
        {
            int index = Array.FindIndex(profile.Needs, n => n.Key == key);
            if (index < 0 || mapping[index] >= 0)
                throw new ArgumentException("每个价值关联必须指向本人一个未重复使用的需要。", nameof(profile));
            mapping[index] = i;
        }
        return (ordered, mapping);
    }

    // 每个价值方向独立计时，最后一条是尝新与沿用的倾向。失败能说明确实选择过，
    // 但不能证明放弃另一件事是值得的，更不能被解释成不再看重原来的目标。
    private sealed record IdentityPeriod(long At, long Chosen, long Passed, long Supported, long Opposed,
        long LastSupport = 0, long LastOpposition = 0)
    {
        internal int Direction => Supported.CompareTo(Opposed);

        internal IdentityPeriod Add(bool chose, bool helpful, long key) => this with
        {
            Chosen = checked(Chosen + (chose ? 1 : 0)), Passed = checked(Passed + (chose ? 0 : 1)),
            Supported = checked(Supported + (chose && helpful ? 1 : 0)),
            Opposed = checked(Opposed + (!chose && helpful ? 1 : 0)),
            LastSupport = chose && helpful ? key : LastSupport,
            LastOpposition = !chose && helpful ? key : LastOpposition
        };
    }

    private sealed record IdentityTrack(int Core, IdentityPeriod[] Past, IdentityPeriod? Open,
        IdentityShift? Shift = null)
    {
        internal static IdentityTrack Empty => new(0, [], null);

        // 观察期从首次取舍开始，不以午夜分割。只在一个完整观察期结束后允许向同一方向走三分。
        // 长时间无人行动时，先按原先的结束时刻核对这一期，再排除已经过期的往事。空白天数不投票。
        internal IdentityTrack At(IdentityPolicy policy, long now)
        {
            const long day = TimeSpan.TicksPerDay;
            long life = policy.MemoryDays * day;
            var periods = Past;
            int core = Core;
            var shift = Shift;
            var current = Open;
            // 1. 闭合时沿用实际的截止时刻，因查询和下一次行动都可能发生在很久以后。
            if (current is not null && now - current.At >= day)
            {
                long closing = current.At + day;
                int required = policy.AgreementDays - 1;
                var previous = periods.TakeLast(required).ToArray();
                int target = Math.Clamp(core + current.Direction * 3, -12, 12);
                if (target != core && previous.Length == required &&
                    previous.All(p => closing - p.At <= life && p.Direction == current.Direction))
                {
                    // 只覆盖真正改变长期取向的那一次。在上限停留或空等时，不能把近期动作说成旧判断的来由。
                    shift = new(previous[0].At, closing, core, target, current.Supported + previous.Sum(p => p.Supported),
                        current.Opposed + previous.Sum(p => p.Opposed),
                        current.Direction > 0 ? current.LastSupport : current.LastOpposition);
                    core = target;
                }
                periods = [.. periods.TakeLast(7), current];
                current = null;
            }
            // 2. 重算保留范围但不改写已提交状态。下一次真实行动会从同一起点得到相同的投影。
            return new(core, periods.Where(p => now - p.At < life).ToArray(), current, shift);
        }

        internal IdentityTrack Note(IdentityPolicy policy, long now, bool chose, bool helpful, long key)
        {
            var track = At(policy, now);
            var period = track.Open ?? new IdentityPeriod(now, 0, 0, 0, 0);
            return track with { Past = track.Past.TakeLast(7).ToArray(), Open = period.Add(chose, helpful, key) };
        }

        // 每期最多贡献一份同等分量的方向证据，不能用一天内重复的小事压倒许多天的生活。
        // 只用实际见到改善的取舍估计近期偏好。两次以下仍可陈述经历，但不改变决定。
        internal SelfPosition Project(IdentityPolicy policy, string? value, int anchor, long now)
        {
            var track = At(policy, now);
            IdentityPeriod[] periods = track.Open is null ? track.Past : [.. track.Past, track.Open];
            long life = policy.MemoryDays * TimeSpan.TicksPerDay;
            int sum = 0, days = 0;
            long active = 0;
            foreach (var p in periods)
            {
                long total = p.Supported + p.Opposed;
                if (total == 0) continue;
                int fresh = (int)((life - (now - p.At)) * 100 / life);
                // 衰减至零的旧证据仍计入可复核总数，不作为新经历的第二次支持。
                if (fresh == 0) continue;
                active += total;
                sum += (int)((Int128)(p.Supported - p.Opposed) * fresh / total);
                days++;
            }
            long positive = periods.Sum(p => p.Supported), negative = periods.Sum(p => p.Opposed);
            int recent = active < 2 ? 0 : sum * 6 / (days * 100);
            int applied = Math.Clamp(anchor + (track.Core + recent) * policy.Influence / 100, -24, 24);
            int stable = anchor + track.Core * policy.Influence / 100;
            return new(value, anchor, track.Core, periods.Length, periods.Sum(p => p.Chosen),
                periods.Sum(p => p.Passed), positive, negative, recent, applied, recent * stable < 0, track.Shift);
        }
    }

    private readonly StateRef<IdentityTrack[]> _traits = StateRef.Define<IdentityTrack[]>("identity_traits", []);
    private readonly StateRef<IdentityExperience[]> _choices = StateRef.Define<IdentityExperience[]>("identity_choices", []);

    private SelfPosition[] Positions(PluginReadContext ctx, long now)
    {
        if (_profile.Identity is not { } policy) return [];
        var tracks = ctx.States.Get(_traits);
        SelfPosition Read(int i, string? key, int anchor) =>
            (tracks.Length > 0 ? tracks[i] : IdentityTrack.Empty).Project(policy, key, anchor, now);
        return [.. _values.Select((v, i) => Read(i, v.Key, v.Anchor)), Read(_values.Length, null, policy.Curiosity)];
    }

    private int ValueShift(SelfPosition[] positions, int need) =>
        positions.Length > 0 && _valueOf[need] >= 0 ? positions[_valueOf[need]].Applied : 0;
}
