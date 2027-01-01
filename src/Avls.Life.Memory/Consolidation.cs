// ============================================================================
// 模块分层：Domain / Memory（Avls.Life.Memory）
// 文件职责：从确实注意到的原文和个人结果形成可追溯的长期印象，限制重复、保持与唤回。
// ============================================================================

using Avls.Life.Mind;

namespace Avls.Life.Memory;

public sealed partial class MemoryPlugin
{
    // 这些是可复现实验参数，不是对人的记忆时长的推断。用差值判定右端点，避免接近时钟上限时溢出。
    private const long Day = TimeSpan.TicksPerDay;
    private const long Interval = TimeSpan.TicksPerHour;
    private static bool Alive(LastingImpression entry, long now) =>
        now - entry.LastAt < (14L + 7L * (entry.Strength - 1)) * Day;

    private static void Consolidate(List<LastingImpression> learned, List<Experience> live, Experience incoming)
    {
        // 1. 只有实际进入注意的同源新版才能标记旧印象发生过变化。个人经历是过去事件，不互相改写。
        if (incoming.Source != "lc.mind")
        {
            for (int i = 0; i < learned.Count; i++)
            {
                var entry = learned[i];
                if (entry.First.Source == incoming.Source && entry.First.Topic == incoming.Topic &&
                    entry.First.Text != incoming.Text && entry.LastVersion < incoming.Version)
                    learned[i] = entry with { Changed = true };
            }
        }
        else if (incoming.Result is null) return; // 澄清、未遂愿望和回想提示不巩固成个人成果。

        // 2. 原文、结果和来源必须一致。短间隔的新包及反复看见同一版本都不延长寿命。
        int at = learned.FindIndex(e => SameContent(e.First, incoming));
        if (at >= 0)
        {
            var old = learned[at];
            if (incoming.At - old.LastAt >= Interval && incoming.Version > old.LastVersion)
                learned[at] = old with { LastAt = incoming.At, LastVersion = incoming.Version,
                    Strength = Math.Min(8, old.Strength + 1), Changed = false, RecalledAt = -1 };
            return;
        }

        // 3. 强刺激和已核对的结果可以一次形成。普通印象需要至少两次独立且间隔充分的观察。
        var prior = live.FirstOrDefault(previous => SameContent(previous, incoming) &&
            previous.Version < incoming.Version && incoming.At - previous.At >= Interval);
        if (prior is null && incoming.Salience < 85 && incoming.Result is null) return;
        learned.Add(new(prior ?? incoming, incoming.At, incoming.Version, prior is null ? 1 : 2, false));
    }

    // 容量竞争按来源证据、独立印证和年龄决定。最后的稳定排序消除同刻输入顺序的影响。
    private static long Weight(LastingImpression e, long now) =>
        e.First.Salience + (e.First.Result is null ? 0 : 30) + 10 * e.Strength -
        (now - e.LastAt) / (Day / 2) - (e.Changed ? 15 : 0);

    private static LastingImpression[] Retain(List<LastingImpression> items, long now) =>
        items.OrderByDescending(e => Weight(e, now)).ThenByDescending(e => e.LastAt)
            .ThenBy(e => e.First.Source, StringComparer.Ordinal).ThenBy(e => e.First.Topic, StringComparer.Ordinal)
            .ThenByDescending(e => e.LastVersion).Take(16).ToArray();

    private static LastingImpression? Retrieve(LastingImpression[] items, Experience[] present, bool deliberate, long now,
        RecallSubject? subject)
    {
        // 成功、失败都可联想到当时的感知主题。不会向原提供者追问，也不向角色泄露关联键。
        bool Relevant(LastingImpression e) => present.Any(p =>
            (e.First.Result?.Source ?? e.First.Source) == p.Source &&
            (e.First.Result?.Topic ?? e.First.Topic) == p.Topic);

        // 同一段旧事六小时内不反复提示。主动回忆可以打破间隔，先考虑近期没有提过的材料。
        bool Recent(LastingImpression e) => e.RecalledAt >= 0 && now - e.RecalledAt < 6 * Interval;
        return items.Where(e => Matches(e.First, subject) && now - e.LastAt >= (deliberate ? Interval : Day) &&
                (deliberate || Relevant(e) && !Recent(e)) && !present.Any(p => SameContent(e.First, p)))
            .OrderByDescending(e => subject is not null && e.First.Result is not null)
            .ThenBy(Recent).ThenByDescending(Relevant).ThenByDescending(e => Weight(e, now)).FirstOrDefault();
    }
}
