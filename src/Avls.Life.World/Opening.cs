// ============================================================================
// 模块分层：Domain / World（Avls.Life.World）
// 文件职责：从同一批实物分配期初私人产权，装配时核对公开剩余量、本人持有量及负重。
// ============================================================================

namespace Avls.Life.World;

/// <summary>本轮世界开始前就已持有的物品，从同批总件数扣除，不伪造本轮商户收入。</summary>
/// <param name="Id">可转让的随身实物批次。</param>
/// <param name="Units">归本人所有的可用件数。</param>
public sealed record OpeningLot(string Id, int Units)
{
    internal static OpeningLot[] Freeze(Habitat map, OpeningLot[]? lots)
    {
        if (lots is null) return [];
        if (lots.Length > map.Goods.Length || lots.Any(l => l is null || l.Units <= 0 ||
                !map.Goods.Any(g => g.Id == l.Id && g.Portable && g.Price is not null && g.Count >= l.Units)) ||
            lots.DistinctBy(l => l.Id).Count() != lots.Length)
            throw new ArgumentException("期初个人物品只能从可转让的有限批次中分配一次。", nameof(lots));
        return lots.OrderBy(x => x.Id, StringComparer.Ordinal).ToArray();
    }
}
