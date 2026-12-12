// ============================================================================
// 模块分层：Domain - LC 个人记忆簿（Avls.LifeEdges）
// 文件职责：以时间、重要性和线索相关度召回有限记忆，保留长期位置线索并从多次亲历生成带引用的反思。
// ============================================================================

using Avls.LifeModel;

namespace Avls.LifeEdges;

internal sealed record Diary(long Serial, Memory[] Entries)
{
    internal static Diary Open(IEnumerable<Backstory> background, long at)
    {
        var initial = background.Select((story, i) => new Memory(i + 1, at, MemoryKind.Background,
            story.Topic, "background", story.Text, 72, [])).ToArray();
        return new(initial.Length, initial);
    }

    internal Diary Add(long at, MemoryKind kind, string topic, string name, string text, int importance, long[] sources,
        string reference = "", string where = "")
    {
        long id = checked(Serial + 1);
        var memory = new Memory(id, at, kind, topic, name, text, importance, sources, reference, where);
        var all = Entries.Append(memory).ToArray();
        if (all.Length <= 40) return new(id, all);

        // 1. 长期保留前情、最近的收纳地点和少数有出处的印象，避免几十条日常动作挤掉它们。
        var anchors = all.Where(m => m.Kind == MemoryKind.Background)
            .Concat(RecentOutcomes(all, at))
            .Concat(PlaceClues(all, at))
            .Concat(UnfinishedLoans(all))
            .Concat(all.Where(m => m.Event == "stored").GroupBy(m => m.Reference)
                .Select(g => g.Last()).OrderByDescending(m => m.Id).Take(4))
            .Concat(all.Where(m => m.Kind == MemoryKind.Reflection).TakeLast(4));
        // 2. 给近期经历预留位置，再用重要性和年龄填剩余空间。淘汰从不释放或复用个人编号。
        var kept = anchors.Concat(all.TakeLast(16)).Concat(all.OrderByDescending(m => Rank(m, at, []))
            .ThenByDescending(m => m.Id)).DistinctBy(m => m.Id).Take(40).OrderBy(m => m.Id).ToArray();
        return new(id, kept);
    }

    // 未了的借还比普通日常活动更值得保留。只看同一实例最新的交接，物归原主后立即释放位置。
    private static IEnumerable<Memory> UnfinishedLoans(Memory[] entries) =>
        entries.Where(m => m.Event is "loan" or "borrow" or "shared" or "received" or "returned")
            .GroupBy(m => m.Reference).Select(g => g.Last())
            .Where(m => m.Event is "loan" or "borrow" or "shared")
            .OrderByDescending(m => m.Id).Take(2);

    // 给跨日的地点线索留下三个位置。后来的发现取代同地同物的落空记录，旧线索仍可作为往事被回忆。
    private static IEnumerable<Memory> PlaceClues(Memory[] entries, long now) =>
        entries.Where(m => m.Event is "miss" or "found" or "scarce" or "soldout" &&
                now - m.At < 3 * TimeSpan.TicksPerDay)
            .GroupBy(m => (m.Reference, m.Where)).Select(g => g.Last()).Where(m => m.Event != "found")
            .OrderByDescending(m => m.Id).Take(3);

    // 完成过的目标与同一主题的后续步骤分开保留。例如收进药箱不应挤掉刚才的测量读数。
    private static IEnumerable<Memory> RecentOutcomes(Memory[] entries, long now) =>
        entries.Where(m => m.Kind == MemoryKind.Episode && m.Event switch
        {
            "paid" or "done" => now / TimeSpan.TicksPerDay == m.At / TimeSpan.TicksPerDay,
            "sighting" or "page" or "glimpse" => true,
            "reading" or "broken" or "relaxed" => now - m.At <= 4 * TimeSpan.TicksPerHour,
            "arrive" when m.Topic == "shop" => now - m.At <= 3 * TimeSpan.TicksPerHour,
            "miss" or "refused" or "asked" or "short" or "full" => now - m.At <= 90 * TimeSpan.TicksPerMinute,
            _ => false
        }).GroupBy(m => m.Topic == "nature" ? "nature" : m.Event)
            .Select(g => g.Last()).OrderByDescending(m => m.Id).Take(7);

    internal Diary Experience(Observation view)
    {
        var s = view.Signal;
        var topic = s.Topic.Length > 0 ? s.Topic : s.Kind;
        int importance = s.Kind switch
        {
            "stored" or "reading" or "purchase" or "received" or "paid" or "page" or "sighting" or "card" => 85,
            "arrive" or "wait" or "take" or "put" or "rested" => 18,
            _ => s.Strength
        };
        var next = Add(view.At, MemoryKind.Episode, topic, s.Kind, view.Text, importance, [], s.Reference, s.Where);

        // 仅从自己的亲历概括。信念不能反复写回并逐渐变成所谓的证据。
        if (s.Kind == "mistake")
        {
            var errors = next.Entries.Where(m => m.Kind == MemoryKind.Episode && m.Event == "mistake"
                && view.At - m.At <= 15 * TimeSpan.TicksPerMinute).TakeLast(2).ToArray();
            if (errors.Length == 2 && !next.Entries.Any(m => m.Event == "accuracy" && m.At >= errors[0].At))
                return next.Add(view.At, MemoryKind.Reflection, "work", "accuracy",
                    "短时间里核对出了几次错，下次不妨慢一点。", 78, errors.Select(m => m.Id).ToArray());
        }
        if (s.Kind == "received" && Entries.LastOrDefault(m => m.Event == "loan" &&
            m.Reference == s.Reference && m.Where == s.Where) is { } loan)
            return next.Add(view.At, MemoryKind.Reflection, "social", "reliable",
                "上回借出去的东西收回来了，或许可以再互相帮忙。", 74, [loan.Id, next.Serial], s.Reference, s.Where);
        if (s.Kind == "miss" && Entries.LastOrDefault(m => m.Event is "miss" or "found" &&
            m.Reference == s.Reference && m.Where == s.Where) is { Event: "miss" } prior)
            return next.Add(view.At, MemoryKind.Reflection, topic, "scarce",
                $"上两回在{ContainerNames.Display(s.Where)}找{s.Subject}都没找到，也许应该换个办法。", 65,
                [prior.Id, next.Serial], s.Reference, s.Where);
        return next;
    }

    // 整数衰减只依赖逻辑时间。用显式主题代替外部向量库，工作、身体与测量之间允许关联检索。
    private static int Rank(Memory m, long now, string[] cues)
    {
        long minutes = Math.Max(0, now - m.At) / TimeSpan.TicksPerMinute;
        int recency = (int)(50 * 60 / (60 + minutes));
        int relevance = cues.Contains(m.Topic) ? 80 :
            (m.Topic is "health" or "measure" or "sleep" or "work" &&
             cues.Any(c => c is "health" or "work" or "sleep" or "hydrate")) ? 45 : 0;
        return recency + m.Importance + relevance;
    }

    internal Memory[] Recall(long now, string[] cues)
    {
        // 让同一次活动的高频片段给其他线索留出空间。最后按亲历时间排列，避免把旧位置讲成当前事实。
        var ranked = Entries.OrderByDescending(m => Rank(m, now, cues)).ThenByDescending(m => m.Id).ToArray();
        var diverse = ranked.DistinctBy(m => (m.Topic, m.Kind));
        var clues = PlaceClues(Entries, now).Where(m => m.Event is "scarce" or "soldout");
        return RecentOutcomes(Entries, now).Concat(Entries.TakeLast(2).Reverse())
            .Concat(UnfinishedLoans(Entries)).Concat(clues).Concat(diverse).Concat(ranked)
            .DistinctBy(m => m.Id).Take(10).OrderBy(m => m.Id).ToArray();
    }
}
