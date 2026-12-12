// ============================================================================
// 模块分层：Domain / Plugin - 观察图卡（Avls.Activities）
// 文件职责：复用手记中的真实素材，保留跨日的线稿，并在两人真正碰面时允许展示已完成的电子图卡。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.LifeModel;

namespace Avls.Activities;

/// <summary>手记作者的数字图册。一次绘一张，旧作品留在提交历史，当前只保留在制品和最近成品。</summary>
/// <param name="Subject">正在绘制的鸟，尚未取材时为空。</param>
/// <param name="Page">作为依据的手记页事件，没有在制品时为零。</param>
/// <param name="Outline">最近完成的线稿事件，尚未勾线时为零。</param>
/// <param name="Cards">累计成品数量。</param>
/// <param name="Latest">最近成品的鸟名，尚无成品时为空。</param>
/// <param name="Card">最近完成的图卡事件，未完成过为零。</param>
/// <param name="Shared">最近成品是否已经当面展示，不说明对方一定察觉或喜欢。</param>
public sealed record Album(string Subject = "", long Page = 0, long Outline = 0, int Cards = 0,
    string Latest = "", long Card = 0, bool Shared = false);

public sealed partial class FieldNotesPlugin
{
    [Query("album", Description = "核对个人图卡来源和进度。"), Export]
    private Album InspectAlbum(PluginQueryContext ctx, [Description("作者")] string actor) =>
        ctx.States.Get(_albums[actor]);

    // 家里没有其他居民。离开家后只询问当面可见的同伴，不从别人的行程预判能否展示。
    private Offer? ArtOffer(PluginQueryContext ctx, string actor, string place)
    {
        var album = ctx.States.Get(_albums[actor]);
        if (place == "home" && album.Page > 0)
            return album.Outline == 0
                ? new(new("sketch"), $"照着手记勾出{album.Subject}的轮廓", 55, "draw", Mode: ActivityMode.Focused)
                : new(new("paint"), $"为{album.Subject}线稿上色做成图卡", 70, "draw", Mode: ActivityMode.Focused);
        if (album.Card == 0 || album.Shared || place == "home") return null;
        string peer = ctx.Query<string>("world.companion", new ActorRef(actor));
        return peer.Length == 0 ? null : new(new("show", peer), $"把{album.Latest}图卡给{_names[peer]}看", 3, "share");
    }

    private Outcome CompleteArt(PluginTransactionContext ctx, string actor, string place, Act act, long start)
    {
        // 1. 上次选择后，对方可能已经离开。没有碰面就没有送达，也不能在听众记忆里留下印象。
        if (ArtOffer(ctx, actor, place)?.Act != act)
        {
            var failed = ctx.Invoke<long>("trace.add", new Evidence(actor, "blocked", "展示条件已改变，未送达", [start]));
            return new(failed, [new("unavailable", 55)]);
        }
        var state = _albums[actor];
        var album = ctx.States.Get(state);
        if (act.Verb == "show")
        {
            string peer = act.Target;
            long shown = ctx.Invoke<long>("trace.add", new Evidence(actor, "show",
                $"向{_names[peer]}展示了{album.Latest}图卡", [start, album.Card]));
            ctx.States.Set(state, album with { Shared = true });
            var signal = new Signal("viewcard", 36, album.Latest, Topic: "social", Where: _names[actor]);
            ctx.Invoke("life.stimulate", new { actor = peer, signal, cause = shown });
            return new(shown, [new("sharedcard", 45, album.Latest, Topic: "social", Where: _names[peer])]);
        }

        // 2. 只有完整的一个创作阶段才发布进度。打断上色不丢线稿，后来新写的一页也不覆盖它。
        if (act.Verb == "sketch")
        {
            long outline = ctx.Invoke<long>("trace.add", new Evidence(actor, "sketch",
                $"照着手记勾完了{album.Subject}线稿", [start, album.Page]));
            ctx.States.Set(state, album with { Outline = outline });
            return new(outline, [new("sketch", 46, album.Subject, Topic: "art")]);
        }

        int total = checked(album.Cards + 1);
        long card = ctx.Invoke<long>("trace.add", new Evidence(actor, "card",
            $"完成第 {total} 张电子图卡，画的是{album.Subject}", [start, album.Outline]));
        ctx.States.Set(state, new Album(Cards: total, Latest: album.Subject, Card: card));
        return new(card, [new("card", 70, album.Subject, total, "art")]);
    }
}
