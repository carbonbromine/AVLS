// ============================================================================
// 模块分层：Domain / Payments（Avls.Life.Payments）
// 文件职责：约定双边结算的最小凭据，不授予发起支付、读取余额或读取库存的权力。
// ============================================================================

namespace Avls.Life.Payments;

/// <summary>一次终局交割在一方的分录。业务插件只核自己的部分，协调者逐项配对。</summary>
/// <param name="Number">同一世界内递增的成交事件号，零表示未发生。</param>
/// <param name="Agreement">最后一次双方认可的报价号。</param>
/// <param name="Member">这张分录的所有人。</param>
/// <param name="Peer">另一位当事人。</param>
/// <param name="Site">实际交接地。</param>
/// <param name="Asset">实物批次或双人委托编号。</param>
/// <param name="Units">买入一份为正一，卖出一份为负一，双人委托分账为零。</param>
/// <param name="Fen">以本人为视角的现金净增量，按分记账。</param>
/// <param name="At">交割的逻辑时刻。</param>
public sealed record PeerReceipt(long Number, long Agreement, string Member, string Peer, string Site,
    string Asset, int Units, int Fen, long At)
{
    /// <summary>尚无成交的哨兵，不是一张有效分录。</summary>
    public static PeerReceipt None => new(0, 0, "", "", "", "", 0, 0, -1);

    /// <summary>只核本方身份、单调性、时刻、方向和金额。物权与支付能力仍由各自的所有者检查。</summary>
    /// <param name="member">受信装配的本方名字。</param>
    /// <param name="previous">此前成功入账的最后一笔。</param>
    /// <param name="now">当前逻辑时刻。</param>
    public bool Follows(string? member, PeerReceipt previous, long now) =>
        Member == member && !string.IsNullOrEmpty(Peer) && Peer != Member && Number > previous.Number &&
        Agreement > 0 && Agreement < Number && At == now && !string.IsNullOrEmpty(Site) && Site != "enroute" &&
        !string.IsNullOrEmpty(Asset) && Units is >= -1 and <= 1 &&
        (Units == 1 ? Fen is >= -10000000 and < 0 : Fen is > 0 and <= 10000000);
}

/// <summary>先对所有参与者预检，再在同一事务中按完全相同的内容落账。</summary>
/// <param name="Receipt">本方不可改写的分录。</param>
/// <param name="Commit">为假时不得更改任何状态。</param>
public sealed record PeerPost(PeerReceipt Receipt, bool Commit);
