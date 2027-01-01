// ============================================================================
// 模块分层：Domain / Society（Avls.Life.Society）
// 文件职责：区分提案、实际投入、事件与当事人回执，公共账只记元数据，不保存谈话正文和私人评价。
// ============================================================================

using Avls.Life.Payments;

namespace Avls.Life.Society;

/// <summary>一版完整条款。转手时甲为卖家，委托时甲为最初提议者。还价只换发起人及分配。</summary>
/// <param name="Number">本版的唯一编号，旧版不能再签收。</param>
/// <param name="Author">当前版本的提出者，无权代表另一方同意。</param>
/// <param name="First">实物交易的卖方或双人委托的最初提议者。</param>
/// <param name="Asset">物品或委托编号。</param>
/// <param name="FirstFen">卖家收款或甲分得的金额。</param>
/// <param name="SecondFen">买家支出的负数或乙分得的金额。</param>
/// <param name="Until">截止刻度，不含该时刻。</param>
/// <param name="Accepted">双方是否已经接下委托。</param>
/// <param name="FirstKey">甲实际完成投入的活动键，零表示未完成。</param>
/// <param name="SecondKey">乙实际完成投入的活动键，零表示未完成。</param>
public sealed record Terms(long Number, string Author, string First, string Asset, int FirstFen, int SecondFen,
    long Until, bool Accepted = false, long FirstKey = 0, long SecondKey = 0)
{
    internal bool Team => SecondFen > 0;
    internal int Share(string member) => member == First ? FirstFen : SecondFen;
    internal bool Contributed(string member) => (member == First ? FirstKey : SecondKey) != 0;
}

/// <summary>一对居民的客观互动记录，不含双方的信任判断。</summary>
/// <param name="A">按稳定身份排序的第一人。</param>
/// <param name="B">另一人。</param>
/// <param name="Session">当前连续共处号，零表示不在同一个清醒现场。</param>
/// <param name="Visits">累计共处次数。</param>
/// <param name="ToldA">甲是否主动做过自我介绍。</param>
/// <param name="ToldB">乙是否主动做过自我介绍。</param>
/// <param name="Trades">累计成功的实物交易。</param>
/// <param name="Jobs">累计共同交付的委托。</param>
/// <param name="Offer">尚待同意的版本或双方在办的委托。</param>
public sealed record Acquaintance(string A, string B, long Session = 0, long Visits = 0, bool ToldA = false,
    bool ToldB = false, long Trades = 0, long Jobs = 0, Terms? Offer = null)
{
    internal bool Involves(string who) => who == A || who == B;
    internal string Other(string who) => who == A ? B : A;
    internal bool Told(string who) => who == A ? ToldA : ToldB;
}

/// <summary>受信审计的最小事件。讲话只记录方向、长度和有效投入，原文留在双方。</summary>
/// <param name="Number">事件序号。</param>
/// <param name="At">终态时刻。</param>
/// <param name="Kind">已经发生的变化。</param>
/// <param name="From">本次主动方，失效时为甲。</param>
/// <param name="To">另一人。</param>
/// <param name="Site">内部现场编号。</param>
/// <param name="Key">实际活动键，自然失效为零。</param>
/// <param name="Effort">实际投入刻度。</param>
/// <param name="Characters">原文长度，非谈话为零。</param>
/// <param name="Offer">事件依据的条款。</param>
/// <param name="First">第一份已成交分录。</param>
/// <param name="Second">第二份已成交分录。</param>
public sealed record Encounter(long Number, long At, string Kind, string From, string To, string Site, long Key,
    long Effort, int Characters, Terms? Offer, PeerReceipt? First = null, PeerReceipt? Second = null);

/// <summary>委托的未支出预算包括已接未交付的资金。</summary>
/// <param name="Id">委托类型。</param>
/// <param name="Done">已经共同交付的单数。</param>
/// <param name="Held">双方已同意且未到期的在办单数。</param>
/// <param name="RemainingFen">实际剩下的委托金。</param>
public sealed record OrderBook(string Id, int Done, int Held, long RemainingFen);

/// <summary>只供受信观察者做公共结算核查。</summary>
/// <param name="High">最后事件号。</param>
/// <param name="Pairs">各对居民的双边承诺。</param>
/// <param name="Orders">订单与资金。</param>
/// <param name="Recent">最近三十二条变动。</param>
public sealed record EncounterView(long High, Acquaintance[] Pairs, OrderBook[] Orders, Encounter[] Recent);

internal sealed record Presence(string Member, string Place, long Visit, bool Awake);
internal sealed record Dispatch(Encounter Fact, string Words);
internal sealed record Scene(Acquaintance[] Present, string[] Open, Dispatch[] News);
internal sealed record Showing(Scene Scene);
internal sealed record Response(long Key, bool Success);
internal sealed record Gesture(string Peer, long Session, long Version, string Verb, string Asset, int Seconds);
internal sealed record Attempt(long Key, Gesture Gesture, int Fen, string Words, long Effort, bool Due);
internal sealed record Outbox(Attempt? Current);
