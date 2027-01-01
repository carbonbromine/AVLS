// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：描述长期看重的方向、自我认识的形成依据和行为取向。受信视图与角色原话分开。
// ============================================================================

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

/// <summary>一个人可以通过多种需要实践同一项价值。关联使用个人需要的稳定键。</summary>
/// <param name="Key">价值方向的唯一键，最长四十八个英文数字、横线或下划线。</param>
/// <param name="Wish">本人能够理解的愿望，单行，最长三十二个字符。</param>
/// <param name="Needs">归入同一价值的一组需要。每项需要至多归入一个方向。</param>
/// <param name="Anchor">稳定的初始偏重，负十二至十二分。经历不会改写这个起点。</param>
public sealed record PersonalValue(string Key, string Wish, string[] Needs, int Anchor = 0);

/// <summary>控制自我概念的更新速度及固有偏向，依赖能够核对原尝试的反思机制。</summary>
/// <remarks>一次观察期从相应方向的首次有效取舍算起，长二十四个逻辑小时。休息日不构成新的证据。</remarks>
/// <param name="MemoryDays">近期取舍保留天数，三至九十天，至少覆盖连续确认所需的观察期。</param>
/// <param name="AgreementDays">长期偏移所需的连续同向完整观察期数，二至五。</param>
/// <param name="Influence">经验影响判断的程度，零至一百。零时只沿用初始偏好，仍可核查学习。</param>
/// <param name="Curiosity">面对同一需要时对生疏方法的初始倾向，负十二至十二。负值更偏重熟悉方法。</param>
/// <param name="Values">最多八项个人价值。省略时沿用每项需要的愿望，初始偏重为零。</param>
public sealed record IdentityPolicy(int MemoryDays = 30, int AgreementDays = 2, int Influence = 80,
    int Curiosity = 0, PersonalValue[]? Values = null);

/// <summary>最近一次长期取向改变的依据。只保留这次改变的起止、双向收益计数和一条实际尝试索引。</summary>
/// <param name="Since">本次用到的第一期起点。</param>
/// <param name="At">最后一期完成的逻辑时刻。不会因延后查询而推迟。</param>
/// <param name="Before">改变前的长期偏移。</param>
/// <param name="After">改变后的长期偏移。</param>
/// <param name="Supported">参与本次印证的完整各期内，本方向得到正面结果的总次数。</param>
/// <param name="Opposed">参与印证的完整各期内，另一方向得到正面结果的总次数。</param>
/// <param name="Example">最近一期内，支持本次变化方向的最后一个真实尝试键。</param>
public sealed record IdentityShift(long Since, long At, int Before, int After, long Supported, long Opposed, long Example);

/// <summary>对本人一个价值方向或尝新倾向的判断。经历、长期认识和此刻实际采用的偏移分别列出。</summary>
/// <param name="Value">价值方向的键。为空时表示在熟悉方法与生疏方法之间的取舍。</param>
/// <param name="Anchor">不可变的初始偏重。</param>
/// <param name="Core">由多个完整观察期形成的偏移，负十二至十二。空等不会清除。</param>
/// <param name="Periods">尚有证据的观察期数，最多八期，含当前尚未结束的一期。</param>
/// <param name="Chosen">近期选择本方向的实际尝试数。尝新维度为选择生疏办法的次数。</param>
/// <param name="Passed">近期优先选择可比较的另一方向的次数。</param>
/// <param name="Supported">选择本方向后有本人可确认的进展或缓解的次数。</param>
/// <param name="Opposed">选择另一方向后有实际改善的次数。不表示本方向失败。</param>
/// <param name="Recent">近期有依据的相对取向，负六至六。</param>
/// <param name="Applied">初始偏重加上经采纳的近期与长期偏移，限于正负二十四分。</param>
/// <param name="Tension">近期有凭据的取舍与原有稳定取向相反。</param>
/// <param name="Shift">最近一次改变长期偏移的摘要。近期细节过期后仍能追溯其根据。没有变化时为空。</param>
public sealed record SelfPosition(string? Value, int Anchor, int Core, int Periods, long Chosen, long Passed,
    long Supported, long Opposed, int Recent, int Applied, bool Tension, IdentityShift? Shift);

/// <summary>在当时有限视野中确实可供比较的直接手段。跨需要的含混解释不参加取证。</summary>
/// <param name="Phrase">当时在选择集中唯一的做法。</param>
/// <param name="Need">本次直接指向的个人需要。</param>
/// <param name="Value">该需要所属的价值方向。</param>
/// <param name="Pressure">当时的需要强度按关联折算后的分值，不含自我评价加分。</param>
/// <param name="Known">在做决定前是否仍记得该对象、该做法的实际尝试。</param>
public sealed record IdentityOption(string Phrase, string Need, string Value, int Pressure, bool Known);

/// <summary>真实开始时冻结的取舍。多次确认、暂停及接续都沿用首次作出选择时的依据。</summary>
/// <param name="Turn">最初产生可比选择的感知轮次，语义确认时可能早于实际发起轮次。</param>
/// <param name="At">最初的选择时刻。</param>
/// <param name="FromTurn">本人实际发起行动的决定轮次。</param>
/// <param name="OperationKey">活动实际发放的尝试键。</param>
/// <param name="Choice">本人采用的直接手段。</param>
/// <param name="Alternative">有竞争力的另一项价值。仅有方法差异或归属不明时为空。</param>
/// <param name="Method">同一需要下熟悉程度相反的可选做法，没有时为空。</param>
public sealed record IdentityOrigin(long Turn, long At, long FromTurn, long OperationKey, IdentityOption Choice,
    IdentityOption? Alternative, IdentityOption? Method);

/// <summary>一次有真实对照的选择及已核实的后果。</summary>
/// <param name="Origin">行动前已经看到的比较条件。</param>
/// <param name="At">核实本次尝试终态的时刻。</param>
/// <param name="Basis">已取得进展、需要得到缓解、未见进展、没有凭据或尝试失败。</param>
/// <param name="Change">个人实际缺口缩小量或内在缓解量，按各自原单位。不可判断时为空。</param>
public sealed record IdentityExperience(IdentityOrigin Origin, long At, string Basis, long? Change);

/// <summary>普通或在办窗口消费前形成的认识。只有提供了真实新行动选择的普通窗口才列出比较机会。</summary>
/// <param name="Turn">被消费的轮次。</param>
/// <param name="At">开窗时刻。</param>
/// <param name="Watching">是否为途中复核。</param>
/// <param name="Guarded">当前感受过强，暂不据此选择推断稳定偏好，取舍不采用价值偏移。</param>
/// <param name="Positions">各价值判断及尝新倾向。</param>
/// <param name="Options">普通窗口可用于学习的直接做法。独自出现不构成取舍。</param>
/// <param name="Voice">进入角色本轮体验的自然语言，允许为空。</param>
public sealed record IdentityMoment(long Turn, long At, bool Watching, bool Guarded, SelfPosition[] Positions,
    IdentityOption[] Options, string Voice);

/// <summary>受信侧按逻辑时刻复核本人对自己的认识。</summary>
/// <remarks>只投影有效经历。最近使用过的窗口仍按当时的认识展示，不随查询反复更新。</remarks>
/// <param name="At">查询的逻辑时刻。</param>
/// <param name="Positions">当前认识。没有启用时为空数组。</param>
/// <param name="Last">上一个真正消费的判断。</param>
/// <param name="Current">正在进行且起初有真实取舍的原尝试。</param>
/// <param name="Recent">最近六次有效取舍，不能用来代替按期累计的完整证据。</param>
public sealed record IdentityView(long At, SelfPosition[] Positions, IdentityMoment? Last,
    IdentityOrigin? Current, IdentityExperience[] Recent);
