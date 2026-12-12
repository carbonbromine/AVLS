// ============================================================================
// 模块分层：Domain - 世界实体（Avls.WorldCore）
// 文件职责：在当前事务解码的独立副本上维护所有者、容器、发现范围、待答请求和公共柜的一次性生成。
// ============================================================================

using Avls.LifeModel;

namespace Avls.WorldCore;

/// <summary>可持续追踪的物件，所有权与当前位置分别维护。</summary>
/// <param name="Id">世界内永久唯一的实例标识。</param>
/// <param name="Kind">物品类型。</param>
/// <param name="Owner">所有者，公共柜和商店也是所有者。</param>
/// <param name="Container">唯一所在容器。消耗品使用后进入 spent。</param>
/// <param name="Working">设备是否完好，人物不能预读。</param>
/// <param name="LastMove">上次交付或移动的审计依据，开局物资为零。不会投影给人物。</param>
public sealed record Item(string Id, string Kind, string Owner, string Container, bool Working, long LastMove = 0);

// 找没找到是人物能知道的结果。实际库存、抽样和最近移动的依据只交给审计。
internal sealed record Discovery(bool Found, string Detail, long Cause);

/// <summary>人物所在地点与家中的有限餐食。</summary>
/// <param name="Actor">人物名。</param>
/// <param name="Place">当前地点，途中为 road。</param>
/// <param name="Meals">剩余份数。</param>
/// <param name="Destination">已经出发时的目的地，平时为空串。</param>
public sealed record Presence(string Actor, string Place, int Meals, string Destination = "");

/// <summary>同伴尚未回答的一次借用请求，本身不转移任何物品。</summary>
/// <param name="Asker">请求者。</param>
/// <param name="Peer">受请求者。</param>
/// <param name="Kind">想借的物品种类。</param>
/// <param name="Expires">到期刻度，右端点不再能答应。</param>
/// <param name="Cause">实际请求凭据。</param>
public sealed record Request(string Asker, string Peer, string Kind, long Expires, long Cause);

/// <summary>某人的一次或多次实地搜寻。</summary>
/// <param name="Actor">搜寻者。</param>
/// <param name="Kind">搜寻种类。</param>
/// <param name="Count">已经耗时的尝试次数。</param>
/// <param name="Seen">曾在公共柜实际发现该类型。</param>
public sealed record SearchHistory(string Actor, string Kind, int Count, bool Seen);

/// <summary>世界拥有的物资、位置及公共柜状态。框架在调用和提交边界上复制整个值。</summary>
/// <remarks>所有变动只发生在本帧的解码副本上，调用方只有通过世界插件才能发布新状态。</remarks>
/// <param name="People">各人物当前位置。</param>
/// <param name="Items">全部实物，包括已消耗的凭据。</param>
/// <param name="Resolved">公共柜是否已揭晓，揭晓后空柜也不能重抽。</param>
/// <param name="History">按人物和种类独立的发现记录。</param>
/// <param name="Requests">未过期的真实请求。</param>
/// <param name="CabinetCause">公共柜初次揭晓依据，未揭晓或开局确定为空时为零。</param>
public sealed record Inventory(List<Presence> People, List<Item> Items, bool Resolved,
    List<SearchHistory> History, List<Request> Requests, long CabinetCause = 0)
{
    internal static Inventory Open(Atlas atlas)
    {
        List<Item> items = [];
        foreach (var t in atlas.Types.Values)
            for (int i = 1; i <= t.Stock; i++)
                items.Add(new($"stock-{t.Kind}-{i}", t.Kind, "shop", "shelf", t.Working));
        foreach (var p in atlas.People.Values)
            for (int i = 0; i < p.Packing.Length; i++)
            {
                var t = atlas.Types[p.Packing[i]];
                items.Add(new($"own-{p.Id}-{i}", t.Kind, p.Id, $"bag:{p.Id}", t.Working));
            }
        return new(atlas.People.Values.Select(p => new Presence(p.Id, p.Place, p.Meals)).ToList(),
            items, !atlas.Types.Values.Any(t => t.CabinetChance > 0), [], []);
    }

    // 对整个柜子做一次确定。取走、再次搜索或换人都不触发第二次生成。
    internal Inventory Resolve(Atlas atlas)
    {
        if (Resolved) return this;
        foreach (var type in atlas.Types.Values)
            if (type.CabinetChance is > 0 and var chance && Sampling.Draw(atlas.Seed, $"cabinet/{type.Kind}") < chance)
                Items.Add(new($"shared-{type.Kind}", type.Kind, "public", "cabinet", type.Working));
        return this with { Resolved = true };
    }

    internal Presence Person(string who) => People.Single(p => p.Actor == who);
    internal bool Together(string a, string b) => a != b && Person(a).Place is not ("home" or "road")
        && Person(a).Place == Person(b).Place;
    internal bool Room(string actor, Atlas atlas) => Items.Count(i => i.Container == $"bag:{actor}") < atlas.People[actor].Size;
    internal void Change(Presence p) => People[People.FindIndex(x => x.Actor == p.Actor)] = p;
    internal void Move(Item item, string container, long proof, string? owner = null) =>
        Items[Items.IndexOf(item)] = item with { Container = container, Owner = owner ?? item.Owner, LastMove = proof };

    internal Discovery Search(Atlas atlas, string actor, string kind)
    {
        var before = History.SingleOrDefault(x => x.Actor == actor && x.Kind == kind) ?? new(actor, kind, 0, false);
        int attempt = checked(before.Count + 1);
        var item = Items.SingleOrDefault(i => i.Kind == kind && i.Owner == "public");
        int sample = Sampling.Draw(atlas.Seed, $"search/{actor}/{kind}", attempt);
        bool found = item?.Container == "cabinet" && (before.Seen || sample < atlas.Visibility);
        History.Remove(before);
        History.Add(before with { Count = attempt, Seen = before.Seen || found });
        string detail = item switch
        {
            null => "柜内未配有该类物资",
            { Container: not "cabinet" } => "原有物资已移出",
            _ when before.Seen => "曾经发现，仍在柜内",
            _ => $"物品在柜内，发现率 {atlas.Visibility}/10000，样本 {sample}"
        };
        return new(found, detail, item?.LastMove ?? CabinetCause);
    }

    internal Scene Look(Atlas atlas, string actor)
    {
        var person = Person(actor);
        var visible = Items.Where(i => i.Container == $"bag:{actor}" || i.Container == $"hand:{actor}" ||
            i.Container == $"worn:{actor}" || (person.Place == "home" && i.Container == $"box:{actor}") ||
            (person.Place == "office" && i.Container == "cabinet" &&
                History.Any(h => h.Actor == actor && h.Kind == i.Kind && h.Seen)));
        var items = visible.OrderBy(i => i.Id, StringComparer.Ordinal).Select(i =>
        {
            var type = atlas.Types[i.Kind];
            return new SeenItem(i.Id, type.Name, type.Purpose(), i.Container.Split(':')[0], i.Owner);
        }).ToArray();
        return new(person.Place, atlas.Map, items,
            People.Where(p => Together(actor, p.Actor)).Select(p => atlas.People[p.Actor].Name).ToArray());
    }

    internal void Validate(Atlas atlas)
    {
        // 1. 物件只能在合法容器中。家庭药箱始终私有，公物和店货有各自的归属。
        if (Items.Select(i => i.Id).Distinct().Count() != Items.Count || People.Any(p => p.Meals < 0))
            throw new InvalidOperationException("重复物件或负库存。");
        foreach (var i in Items)
        {
            bool legal = i.Container switch
            {
                "cabinet" => i.Owner == "public" && Resolved,
                "shelf" => i.Owner == "shop",
                "spent" => !atlas.Types[i.Kind].Durable() && (i.Owner == "public" || atlas.People.ContainsKey(i.Owner)),
                _ => (atlas.People.ContainsKey(i.Owner) || i.Owner == "public") && People.Any(p =>
                    i.Container == $"bag:{p.Actor}" || i.Container == $"hand:{p.Actor}" ||
                    (i.Container == $"worn:{p.Actor}" && atlas.Types[i.Kind].Use == Use.Warm) ||
                    (i.Container == $"box:{p.Actor}" && p.Actor == i.Owner))
            };
            if (!legal) throw new InvalidOperationException("物件存放或归属不合法。");
        }
        // 2. 人物移动只改变其地点。随身容器不需要批量重写，单手、穿着和背包分别核对容量。
        foreach (var p in People)
            if (Items.Count(i => i.Container == $"bag:{p.Actor}") > atlas.People[p.Actor].Size ||
                Items.Count(i => i.Container == $"hand:{p.Actor}") > 1 ||
                Items.Count(i => i.Container == $"worn:{p.Actor}") > 1 ||
                (p.Place == "road" ? !atlas.Map.Any(m => m.Id == p.Destination)
                    : p.Destination.Length > 0 || !atlas.Map.Any(m => m.Id == p.Place)))
                throw new InvalidOperationException("携带超限或位置不合法。");
    }
}
