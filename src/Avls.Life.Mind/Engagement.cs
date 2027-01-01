// ============================================================================
// 模块分层：Domain / Mind（Avls.Life.Mind）
// 文件职责：区分在办进度和受限表态。只保留旧档所需的诊断字段，不为角色计算下一步。
// ============================================================================

namespace Avls.Life.Mind;

/// <summary>由 DM 按原尝试和提供者证据绑定的本人参与情况。</summary>
/// <param name="OperationKey">内部配对键，只能指向仍在办理的同一次尝试。</param>
/// <param name="Passive">已经受理的被动过程。</param>
/// <param name="Engaged">此刻是否实际获得了主动投入。</param>
/// <param name="CanInterrupt">本次能否请求提前结束。</param>
/// <param name="Effective">已投入刻度，未知则为空。</param>
/// <param name="Expected">本人能知道的预期总投入，未知则为空。</param>
public sealed record ActionPulse(long OperationKey, bool Passive, bool Engaged, bool CanInterrupt,
    long? Effective, long? Expected)
{
    /// <summary>业务方明确愿意保留进度到何时。DM 已检查原授权及本人是否还有搁置位置。</summary>
    /// <value>空值不允许本人暂时让出投入。</value>
    public long? FinishBy { get; init; }

    /// <summary>仅供途中复核一致性判断的保留承诺版本。</summary>
    /// <value>不向本人展示。不能据此取得控制权。</value>
    public long? SessionVersion { get; init; }
}

/// <summary>历史实验的预期价值和未来时间成本。当前 Mind 不构造这项估值。</summary>
/// <param name="Phrase">本人认出的做法。</param>
/// <param name="Need">所服务的需要。</param>
/// <param name="Pressure">被本人感受到的需要强度。</param>
/// <param name="Benefit">按当前条件、经验和可靠性折算的预期效益。</param>
/// <param name="Cost">从现在开始仍需支付的时间成本。</param>
/// <param name="Risk">本人经历的收益偏差和耗时未知带来的不确定性。</param>
/// <param name="Net">考虑效益、时间和风险后的取值。</param>
/// <param name="Effort">尚需投入的刻度。未知时不由逻辑经过时间猜测。</param>
public sealed record Prospect(string Phrase, string Need, int Pressure, int Benefit, int Cost, int Risk,
    int Net, long? Effort);

/// <summary>若继续当前安排，推迟一个可见替代项的损失。只保留最有竞争力的一项。</summary>
/// <param name="Other">此刻的可见手段，不保留操作权限。</param>
/// <param name="Until">本人所见机会的半开截止点。</param>
/// <param name="AtRisk">按预计剩余投入，等到下一次可作决定时是否已来不及。</param>
/// <param name="DelayCost">因等待而错过的价值或延迟满足的代价。</param>
/// <param name="Advantage">先改做其他事相对继续的净优势，尚未扣掉坚持原决定的余量。</param>
public sealed record Opportunity(Prospect Other, long Until, bool AtRisk, int DelayCost, int Advantage)
{
    /// <summary>曾看见相同替代项、让位后又未改做别的事便接回的次数。只折减推迟满足的损失。</summary>
    /// <value>本次纳入估计的一至四次反复。没有适用经历、压力明显升高或机会即将失去时为空。</value>
    public int? Reversals { get; init; }
}

/// <summary>角色在办时能知道的内容。原参与读数保存在 Pulse，未来投入与收尾时刻均不作保证。</summary>
/// <param name="Action">本人当时选择的做法。</param>
/// <param name="LatestStart">只有提供者确认可暂停且时间足够时才有最晚接回时刻。</param>
public sealed record TaskInView(string Action, long? LatestStart);

/// <summary>行动中的一次真实注意。与原行动的决定和结算分开，零轮号表示无需征求新表态。</summary>
/// <param name="Turn">只接受本次在办表态的独立窗口号，零表示仅观察。</param>
/// <param name="FromTurn">原行动所属的决定。</param>
/// <param name="At">注意发生的逻辑刻度。</param>
/// <param name="Cause">本次着眼的原因。</param>
/// <param name="Pulse">已核准的参与证据。</param>
/// <param name="Width">本人能够注意的主题上限。</param>
/// <param name="Selected">真正入选的主题。</param>
/// <param name="Feeling">此刻感情。</param>
/// <param name="Current">旧版仅从现在算起的在办价值，新协议为空。</param>
/// <param name="Best">旧版提供的首选替代项，新协议为空。</param>
/// <param name="Friction">旧版的转向成本与短期惯性之和。</param>
/// <param name="Margin">旧版防止反复切换的保留余量。</param>
/// <param name="PreferSwitch">旧版的个人权衡倾向，仅用于还原历史。</param>
/// <param name="Voice">实际展示的进展、余时和可保留条件。</param>
public sealed record WatchMoment(long Turn, long FromTurn, long At, string Cause, ActionPulse Pulse, int Width,
    AttentionWeight[] Selected, Affect Feeling, Prospect? Current = null, Opportunity? Best = null, int Friction = 0, int Margin = 0,
    bool PreferSwitch = false, string Voice = "")
{
    /// <summary>历史搁置估值。当前能否保留只看 Progress 的最晚接回时刻。</summary>
    /// <value>没有可靠的进度、时限或恢复条件时为空。</value>
    public PauseOption? Pause { get; init; }

    /// <summary>新协议只保留当事人的进度事实。旧版 Current、Best、Pause 和比较分仅用于复现。</summary>
    /// <value>旧实验不填此项。</value>
    public TaskInView? Progress { get; init; }
}

/// <summary>只在真实展示的窗口识别的控制表态。普通意图和引语不在这里解释。</summary>
public static class ActionChoice
{
    /// <summary>维持原键和原安排。</summary>
    public const string Continue = "我决定继续当前行动";
    /// <summary>请求提前结束，后续做法仍须本人另行表态。</summary>
    public const string Interrupt = "我决定中断当前行动";

    /// <summary>暂停本人投入并保留原进度。何时接着做仍由普通窗口另行决定。</summary>
    public const string Pause = "我决定暂时搁下当前行动";

    /// <summary>普通窗口明确放弃自己仍能辨认的搁置事项，与放下计划、取消提醒分开。</summary>
    public const string Discard = "我决定放弃搁置的进度";

    /// <summary>按本轮明确展示的原做法指明放弃哪一项。仅生成表态，不能据此操作活动。</summary>
    /// <param name="phrase">唯一可辨认的原做法原文。</param>
    /// <returns>须与当前窗口完整比对的个人表态。</returns>
    public static string DiscardFor(string phrase) => $"{DiscardPrefix}{phrase}」";

    private const string DiscardPrefix = "我决定放弃搁置的「";

    /// <summary>只识别独立放弃语句的完整格式。实际控制仍要求与本轮展示的整句逐字匹配。</summary>
    /// <param name="text">去掉句尾句号的本人表态。</param>
    /// <returns>越权或同名请求仍须由编排方拒绝。</returns>
    public static bool IsDiscard(string text) => text == Discard ||
        text.StartsWith(DiscardPrefix, StringComparison.Ordinal) && text.EndsWith('」');
}
