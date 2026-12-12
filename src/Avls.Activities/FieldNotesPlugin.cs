// ============================================================================
// 模块分层：Domain / Plugin - 河畔观察手记（Avls.Activities）
// 文件职责：按地点和日照提供观察机会，个人专注决定能否辨认，只有带回真实素材才能在家中整理成页。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.LifeModel;

namespace Avls.Activities;

/// <summary>随本人保存的电子手记。每种鸟只占一格索引，所有单页和形成过程可在审计中追溯。</summary>
/// <param name="LastVisit">最近一次完成观察的日期，从第零天开始，负一表示从未完成。</param>
/// <param name="Draft">亲眼辨认、尚未誊写的鸟名，没有时为空。</param>
/// <param name="Source">素材的出处，尚未有素材时为零。</param>
/// <param name="Pages">已经在家整理的总页数。</param>
/// <param name="Species">曾经整理入册的鸟名，不重复。</param>
public sealed record Notebook(int LastVisit, string Draft, long Source, int Pages, string[] Species);

/// <summary>不接触工作或病程的另一种长期活动。只读取位置、能力和自己的手记。</summary>
/// <remarks>公园当日可见的鸟由世界种子和日期决定，不同居民能否辨认分别抽样。休息或打断不会虚增成果。</remarks>
/// <param name="people">已登记的居民和公开称呼，仅在实际碰面后才向对方展示。</param>
/// <param name="seed">与街区相同的固定种子。</param>
[Plugin("notes")]
public sealed partial class FieldNotesPlugin(IReadOnlyDictionary<string, string> people, int seed) : IAvlsPlugin
{
    private static readonly string[] Birds = ["白鹭", "斑嘴鸭", "黑水鸡", "翠鸟", "白鹡鸰", "夜鹭", "小䴙䴘", "池鹭"];
    private readonly Dictionary<string, string> _names = new(people);
    private readonly Dictionary<string, StateRef<Notebook>> _books = people.Keys.ToDictionary(p => p,
        p => StateRef.Define($"book_{p}", new Notebook(-1, "", 0, 0, [])));
    private readonly Dictionary<string, StateRef<Album>> _albums = people.Keys.ToDictionary(p => p,
        p => StateRef.Define($"album_{p}", new Album()));

    /// <summary>注册手记与标准行动接口，不获得读取真实库存、疾病或其他记忆的权限。</summary>
    /// <param name="builder">插件声明作用域。</param>
    public void Configure(PluginBuilder builder)
    {
        foreach (var book in _books.Values) builder.RegisterState(book);
        foreach (var album in _albums.Values) builder.RegisterState(album);
        builder.Grant("offer", "life", Access.Query);
        builder.Grant("finish", "life", Access.Invoke);
        builder.Grant("inspect", "audit", Access.Query);
        builder.Grant("album", "audit", Access.Query);
        builder.RequireQuery<ActorRef, string>("world.place");
        builder.RequireQuery<ActorRef, string>("world.companion");
        builder.RequireQuery<ActorRef, Capacity>("life.focus");
        builder.RequireCommand<Evidence, long>("trace.add");
    }

    [Query("inspect", Description = "核对观察素材、明确的来源和已完成的手记。"), Export]
    private Notebook Inspect(PluginQueryContext ctx, [Description("记录者")] string actor) =>
        ctx.States.Get(_books[actor]);

    [Query("offer", Description = "白天可在公园观察鸟类，回家后可整理真实记录。"), Export]
    private Offer[] Offer(PluginQueryContext ctx, [Description("记录者")] string actor)
    {
        var book = ctx.States.Get(_books[actor]);
        var place = ctx.Query<string>("world.place", new ActorRef(actor));
        var offers = new List<Offer>();
        if (place == "home" && book.Source > 0)
            offers.Add(new(new("write"), $"把{book.Draft}的观察整理成手记", 65, "edit", Mode: ActivityMode.Focused));
        if (place == "park" && ctx.Now.Hours is >= 6 and < 19 && book.LastVisit != ctx.Now.Days && book.Source == 0)
            offers.Add(new(new("watch"), "在河边辨认今天的鸟", 40, "nature", Mode: ActivityMode.Focused));
        if (ArtOffer(ctx, actor, place) is { } extra) offers.Add(extra);
        return offers.ToArray();
    }

    [Transaction("finish", Description = "确认现场与实际素材，在完成时写入一次观察或一页手记。"), Export]
    private Outcome Finish(PluginTransactionContext ctx, [Description("记录者")] string actor,
        [Description("当时选择的动作")] Act act, [Description("开始凭据")] long start)
    {
        var state = _books[actor];
        var book = ctx.States.Get(state);
        var person = new ActorRef(actor);
        string place = ctx.Query<string>("world.place", person);
        if (act.Verb is "sketch" or "paint" or "show") return CompleteArt(ctx, actor, place, act, start);
        if (act.Verb == "write" && place == "home" && book.Source > 0)
        {
            int pages = checked(book.Pages + 1);
            string[] species = book.Species.Append(book.Draft).Distinct().ToArray();
            long page = ctx.Invoke<long>("trace.add", new Evidence(actor, "page",
                $"第 {pages} 页记录{book.Draft}，已收录 {species.Length} 种", [start, book.Source]));
            ctx.States.Set(state, book with { Draft = "", Source = 0, Pages = pages, Species = species });
            var album = ctx.States.Get(_albums[actor]);
            if (album.Page == 0) ctx.States.Set(_albums[actor], album with { Subject = book.Draft, Page = page });
            return new(page, [new("page", 65, book.Draft, pages, "nature")]);
        }
        if (act.Verb != "watch" || place != "park" || book.LastVisit == ctx.Now.Days || book.Source != 0)
            return new(start, [new("unavailable", 55)]);

        // 公园的当日鸟种只与日期有关。未辨认的名字停留在审计中，不能出现在当事人的体验里。
        int day = ctx.Now.Days;
        string bird = Birds[Sampling.Draw(seed, "park/bird", day) * Birds.Length / 10000];
        var capacity = ctx.Query<Capacity>("life.focus", person);
        int chance = 2000 + 75 * capacity.Focus;
        int roll = Sampling.Draw(seed, $"watch/{actor}", day);
        bool seen = roll < chance;
        long proof = ctx.Invoke<long>("trace.add", new Evidence(actor, "watch",
            $"河畔有{bird}，辨认机会 {chance}/10000，样本 {roll}，{(seen ? "辨认成功" : "未能辨认")}",
            [start, capacity.Cause, capacity.Distraction]));
        ctx.States.Set(state, book with { LastVisit = day, Draft = seen ? bird : "", Source = seen ? proof : 0 });
        return new(proof, [seen ? new("sighting", 62, bird, Topic: "nature") : new("glimpse", 48, Topic: "nature")]);
    }
}
