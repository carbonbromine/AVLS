// ============================================================================
// 模块分层：Domain - 世界借还（Avls.WorldCore）
// 文件职责：处理询问、借出、婉拒和归还，两人分别感知同一结果，只搬动一份实物并保留原所有权。
// ============================================================================

using Avls.LifeModel;

namespace Avls.WorldCore;

internal sealed partial class Interaction
{
    private Outcome Exchange(string peer, long cause, Signal here, Signal there)
    {
        ctx.Invoke("life.stimulate", new { actor = peer, signal = there, cause });
        return new(cause, [here]);
    }

    private Outcome Ask(Act act)
    {
        string peer = act.Where;
        var type = atlas.Types[act.Target];
        long cause = Record("ask", $"向 {peer} 提出借用 {type.Name}，尚未同意");
        world.Requests.Add(new(actor, peer, type.Kind, (ctx.Now + TimeSpan.FromMinutes(15)).Ticks, cause));
        return Exchange(peer, cause,
            new("asked", 54, type.Name, Topic: type.Purpose(), Where: atlas.People[peer].Name),
            new("request", 91, type.Name, Topic: type.Purpose(), Where: atlas.People[actor].Name));
    }

    private Outcome Reply(Act act, Item? item)
    {
        // 应答者从自己的现场选择特定实物。对方仅能询问种类，不能借此窥探或挑选背包内容。
        var request = world.Requests.Single(r => r.Peer == actor && r.Asker == act.Where);
        var type = atlas.Types[request.Kind];
        string asker = request.Asker;
        string name = atlas.People[asker].Name;
        string lender = atlas.People[actor].Name;
        world.Requests.Remove(request);
        if (item is null)
            return Exchange(asker, Record("refused", "本人婉拒", request.Cause),
                new("declined", 51, type.Name, Topic: type.Purpose(), Where: name),
                new("refused", 60, type.Name, Topic: type.Purpose(), Where: lender));
        // 同意也可能交接失败。借方知道自己的背包已满，不能把装不下误记成对方拒绝。
        if (!world.Room(asker, atlas))
            return Exchange(asker, Record("blocked", "已同意，借方背包已满，未转移", request.Cause),
                new("unavailable", 51, type.Name, Topic: type.Purpose(), Where: name),
                new("handoff", 60, type.Name, Topic: type.Purpose(), Where: lender));
        long loan = Transfer(item, $"bag:{asker}", "loan", $"{item.Id} 借给 {asker}，仍属 {actor}", request.Cause);
        return Exchange(asker, loan,
            new("loan", 53, type.Name, Topic: type.Purpose(), Where: name, Reference: item.Id),
            new("borrow", 68, type.Name, Topic: type.Purpose(), Where: lender, Reference: item.Id));
    }

    private Outcome Return(Item item, ItemType type)
    {
        if (!world.Room(item.Owner, atlas))
            return Result("blocked", "对方暂时拿不下，物件仍由借用者保管", new("unavailable", 55));
        long proof = Transfer(item, $"bag:{item.Owner}", "returned", $"{item.Id} 物归 {item.Owner}");
        return Exchange(item.Owner, proof,
            new("returned", 50, type.Name, Topic: type.Purpose(), Where: atlas.People[item.Owner].Name, Reference: item.Id),
            new("received", 57, type.Name, Topic: type.Purpose(), Where: atlas.People[actor].Name, Reference: item.Id));
    }
}
