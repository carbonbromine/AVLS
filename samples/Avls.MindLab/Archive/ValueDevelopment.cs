// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：给个人新形成的原则、真实让步、回顾与整合留下独立于原人设的可核对记录。
// ============================================================================

using Avls.Framework;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

/// <summary>从零开始观察可比较的两难。没有预置原则表，跨期要求和记忆寿命沿用本人的自我认识。</summary>
/// <param name="Influence">采纳百分比，零时仅记录，不影响表态或评分。</param>
/// <param name="ReturnHours">放下一方后再主动顾及它的有效时限，一至二十四小时。</param>
/// <param name="MinimumPressure">双方各自至少要有的原始压力，二十至八十。</param>
public sealed record FormationPolicy(int Influence = 80, int ReturnHours = 6, int MinimumPressure = 30);

/// <summary>本人此刻确实能直接选择的一项手段。</summary>
/// <param name="Phrase">本窗口内含义唯一的表述。</param>
/// <param name="Need">唯一直接关联的需要。</param>
/// <param name="Pressure">未叠加任何人格偏好的实际关联压力。</param>
public sealed record ValueOption(string Phrase, string Need, int Pressure);

/// <summary>沿用提出选择时的竞争条件，实际发起后才会产生本记录。</summary>
/// <param name="Turn">最初提议的本人轮号。</param>
/// <param name="At">最初机会的逻辑时刻。</param>
/// <param name="FromTurn">实际发起轮号。</param>
/// <param name="OperationKey">真实尝试键。</param>
/// <param name="Chosen">选中的手段。</param>
/// <param name="Foregone">当时最有分量且可唯一归因的另一需要。</param>
/// <param name="Claim">原提议前已核实的让步尝试键。后来才发生的收获不能倒填。</param>
public sealed record ValueTrade(long Turn, long At, long FromTurn, long OperationKey, ValueOption Chosen,
    ValueOption Foregone, long? Claim);

/// <summary>本人经历的一次有其他选择的行动。核实后才能判断是否真的顾及了某一方。</summary>
/// <param name="Trade">绑定到行动的原决定。</param>
/// <param name="At">实际核实时刻。</param>
/// <param name="Basis">沿用自我认识的实际效果判据。</param>
/// <param name="Change">可归因的进展或内在缓解，量纲只属于本需要。</param>
/// <param name="ReturnedFor">另一次已经获益并留下让步的尝试键，本次实际补足后才出现。</param>
public sealed record ValueEvidence(ValueTrade Trade, long At, string Basis, long? Change, long? ReturnedFor);

/// <summary>有实际收获后仍然惦记的另一方。仅是主观牵挂。</summary>
/// <param name="Need">当时让位的需要。</param>
/// <param name="Since">先前那次收获核实时刻。</param>
/// <param name="Until">不包含在内的时限。</param>
/// <param name="OperationKey">首次留下本次牵挂的尝试键。</param>
public sealed record ValueClaim(string Need, long Since, long Until, long OperationKey);

/// <summary>跨期印证后发生的一次真实改变。两种分量可同时存在。</summary>
/// <param name="Since">这一段共同印证的期首。</param>
/// <param name="At">最后一期的闭合时刻。</param>
/// <param name="OldPriority">原先的相对侧重。</param>
/// <param name="OldCare">原先的兼顾意愿。</param>
/// <param name="Priority">新的相对侧重，正向为左。</param>
/// <param name="Care">新的兼顾意愿。</param>
/// <param name="First">最早印证期的代表尝试。</param>
/// <param name="Last">最近印证期的代表尝试。</param>
/// <param name="ReturnedFor">形成兼顾时最近一组中先获益的尝试键。</param>
public sealed record PrincipleChange(long Since, long At, int OldPriority, int OldCare, int Priority, int Care,
    long First, long Last, long? ReturnedFor);

/// <summary>由经历建立的需要间关系。未形成时仅为候选，首次和最近一次改变各保留一份。</summary>
/// <param name="Left">按稳定键排序的第一项需要。</param>
/// <param name="Right">第二项需要。</param>
/// <param name="Origin">首次形成时的依据，其末次尝试键也作为本人的稳定标识。</param>
/// <param name="Revision">最近实际变化。到达上限后不刷新。</param>
/// <param name="Priority">相对侧重，负四至正四。</param>
/// <param name="Care">兼顾程度，零至四。</param>
/// <param name="Periods">记忆中仍有依据的期数，最多八期。</param>
/// <param name="Pattern">最近一期观察到的取舍方向，含尚未结束的一期。</param>
/// <param name="Agreement">最近连续相符的完整期数。</param>
/// <param name="Reconsidering">新经验与已有原则暂时不符。</param>
/// <param name="Pending">在有效期限内仍可回头照顾的一方。</param>
/// <param name="Title">本人给予当前原则的简短名字，不参与分数与授权。</param>
/// <param name="Asked">最近一次已经消费的命名机会，方向改变后重新考虑。</param>
public sealed record PersonalPrinciple(string Left, string Right, PrincipleChange? Origin,
    PrincipleChange? Revision, int Priority, int Care, int Periods, string Pattern, int Agreement,
    bool Reconsidering, ValueClaim? Pending, string? Title, long? Asked);

/// <summary>两个有分量的方向此刻同时可行。只在本次计算中有效。</summary>
/// <param name="Left">第一项需要。</param>
/// <param name="Right">第二项需要。</param>
/// <param name="LeftPressure">第一项未经调整的压力。</param>
/// <param name="RightPressure">第二项未经调整的压力。</param>
/// <param name="Principle">已经形成的原则标识，如有。</param>
/// <param name="Reason">原有取向、重新斟酌、留有余地或回顾另一方。</param>
/// <param name="Prior">本人在两端原有的取向差，左减右，包含初始偏重。</param>
/// <param name="Proposed">该原则在本次主张的分量，正数偏左。</param>
/// <param name="Overlap">两端的习得偏移中，已有的同向对称分量，保留符号。</param>
/// <param name="Shift">抵扣重合分量后再给左方的分数，右方取相反数。</param>
public sealed record ValueConflict(string Left, string Right, int LeftPressure, int RightPressure,
    long? Principle, string Reason, int Prior, int Proposed, int Overlap, int Shift);

/// <summary>一个需要同时处于多次权衡中时，合并后的有界影响。</summary>
/// <param name="Need">实际需要键。</param>
/// <param name="Count">参与计算的有效原则数。</param>
/// <param name="Points">本次参与排序的净分。</param>
/// <param name="Divided">是否出现彼此相反的主张，或新主张与原有轻重相反。</param>
public sealed record ValueAdjustment(string Need, int Count, int Points, bool Divided);

/// <summary>本次决定实际使用的价值判断。复核中的手段不能作为一次新选择。</summary>
/// <param name="Turn">对应的本人轮号。</param>
/// <param name="At">发生判断的时刻。</param>
/// <param name="Watching">是否为途中选择。</param>
/// <param name="Guarded">急迫状态是否暂停价值学习和应用。</param>
/// <param name="Principles">当时已经能从历史推断的原则和候选。</param>
/// <param name="Options">当前可比范围。</param>
/// <param name="Conflicts">当时的各组两难。</param>
/// <param name="Adjustments">按需要合并后的实际影响。</param>
/// <param name="Naming">只允许在这一次给一项已形成的原则命名。</param>
/// <param name="Voice">这次实际说给自己的话。</param>
public sealed record ValueFrame(long Turn, long At, bool Watching, bool Guarded, PersonalPrinciple[] Principles,
    ValueOption[] Options, ValueConflict[] Conflicts, ValueAdjustment[] Adjustments, long? Naming, string Voice);

/// <summary>读取时刻的实际取舍与目前持有的原则。与决定前的整份判断分别传输。</summary>
/// <param name="At">受信读取时刻。</param>
/// <param name="Principles">当前各对需要的原则及候选。</param>
/// <param name="Current">仍在投入的取舍。</param>
/// <param name="Recent">近期已核实或有行为记录的取舍。</param>
public sealed record ValueState(long At, PersonalPrinciple[] Principles, ValueTrade? Current, ValueEvidence[] Recent);

/// <summary>已消费的决定前快照。与后来核实的结果相互独立。</summary>
/// <param name="Last">尚未消费过有效窗口时为空。</param>
public sealed record ValueDecision(ValueFrame? Last);

/// <summary>只读的价值形成记录。决定之后核实的新证据不能倒填到之前的决定中。</summary>
/// <param name="At">本次受信读取时刻。</param>
/// <param name="Principles">各自独立形成的取向和仍保留的候选。</param>
/// <param name="Last">最近已消费的判断。</param>
/// <param name="Current">正在进行且有价值取舍依据的行动。</param>
/// <param name="Recent">最多八次在时限内的实际经历。</param>
public sealed record ValueDevelopment(long At, PersonalPrinciple[] Principles, ValueFrame? Last,
    ValueTrade? Current, ValueEvidence[] Recent)
{
    /// <summary>由外部受信驱动在同一已提交版本读取决定前后的两份独立契约。</summary>
    /// <param name="director">已获准查看两份价值诊断的客户端。</param>
    /// <returns>同一逻辑时刻、同一提交版本的完整对照，未截短任何原则。</returns>
    /// <exception cref="InvalidOperationException">一项读取失败或读取期间版本发生变化，不能拼接不同进度的记录。</exception>
    public static ValueDevelopment Read(CapabilityClient director)
    {
        // 同时有二十八项关系时，两个时期的依据合并后可能超过单个契约的字节上限。
        // 两次读取都只用原客户端权限。时间相同也可能有新提交，因此还要核对版本。
        var actual = director.Query(new("lc.mind.values"));
        var before = director.Query(new("lc.mind.value_decision"));
        if (actual is not { Status: CallStatus.Succeeded, HasResult: true } ||
            before is not { Status: CallStatus.Succeeded, HasResult: true } ||
            actual.Revision != before.Revision || actual.Now != before.Now)
            throw new InvalidOperationException("无法在同一提交版本读取本人的权衡与结果。");
        var state = actual.Result.ReadAs<ValueState>();
        return new(state.At, state.Principles, before.Result.ReadAs<ValueDecision>().Last, state.Current, state.Recent);
    }
}
