// ============================================================================
// 模块分层：Domain / Plugin Layer - Mind（Avls.Life.Mind.Runtime）
// 文件职责：按授权和空闲约束组合有限线索，控制同一机会的重复提问。
//           只生成当前可核验的问题，正式活动安排和持续进展由行为层负责。
// ============================================================================

using System.Globalization;

namespace Avls.Life.Mind.Runtime;

/// <summary>描述可供角色回顾的一项已知工作及其下一步。</summary>
/// <param name="Subject">宿主准许检查的对象键。</param>
/// <param name="NextStep">非空的下一步名称，不得含竖线分隔符。</param>
/// <param name="Minutes">这一步预计所需的正整数分钟数。</param>
/// <param name="Revision">目标的正版本，实质变化时更新。</param>
/// <param name="Permitted">宿主是否允许本次考察，默认允许。</param>
public sealed record Option(string Subject, string NextStep, int Minutes, long Revision, bool Permitted = true);
/// <summary>描述一次有明确截止时间的可用空档。</summary>
/// <param name="Id">稳定机会键，长度为 1 至 32 个代码单元。</param>
/// <param name="Minutes">预计在复查点仍可使用的正整数分钟数，由宿主负责换算。</param>
/// <param name="Available">已可用的非负逻辑起点。</param>
/// <param name="Until">排他失效时刻，须晚于实际复查点。</param>
/// <param name="Revision">本次机会的正版本，改变时与目标版本共同形成新的去重身份。</param>
public sealed record FreeTime(string Id, int Minutes, long Available, long Until, long Revision);

/// <summary>按本地授权材料匹配空闲机会并构造可复核的问题。</summary>
/// <remarks>仅作有界比较，不读取外部历史，不预约动作，输入的时长和权限须由宿主保证。</remarks>
public static class ReviewRule
{
    /// <summary>复核线索中时间与新颖标记能否支持提问。</summary>
    /// <remarks>分钟数按无符号十进制文本解析，不使用机器的时间或区域推断空档。</remarks>
    /// <param name="subject">待考察的非空对象名称。</param>
    /// <param name="evidence">依次为下一步名称、所需分钟、可用分钟和 new 标记，以竖线分隔。</param>
    /// <returns>返回供后续规划的提问。缺项、非法时长、已考虑或窗口不足时返回空引用。</returns>
    public static string? Propose(string subject, string evidence)
    {
        if (string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(evidence)) return null;
        var parts = evidence.Split('|');
        if (parts.Length != 4 || parts[3] != "new" || string.IsNullOrWhiteSpace(parts[0])
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int need)
            || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out int free)
            || need < 1 || need > free) return null;
        return $"空闲 {free} 分钟，是否为「{subject}」安排「{parts[0]}」（预计 {need} 分钟）？";
    }

    /// <summary>按宿主固定次序挑选首个可用组合，至多形成一个回顾候选。</summary>
    /// <remarks>前四项中至多尝试两个合格组合。只产生待接纳候选，队列仍需检查键和证据长度。</remarks>
    /// <param name="window">当前可用的空档及其授权版本。</param>
    /// <param name="options">按稳定优先级给出的已知事项，仅查看前四项。</param>
    /// <param name="interval">从当前时刻到复查点的正逻辑间隔，零表示关闭自由回顾。</param>
    /// <param name="now">当前逻辑时刻，与间隔和窗口边界使用同一单位。</param>
    /// <returns>有机会时返回 consider 主题的 Review 项，窗口失效或没有合格组合时为空引用。</returns>
    public static Job? Match(FreeTime window, ReadOnlySpan<Option> options, long interval, long now)
    {
        // 1. 先比较当前时刻与剩余区间，避免排入已到期或相加后溢出的复查。
        if (interval <= 0 || window.Available < 0 || window.Minutes < 1 || window.Revision < 1
            || window.Until <= now || window.Available > now || window.Id.Length is < 1 or > 32
            || interval >= window.Until - now) return null;
        // 2. 将授权与格式检查放在时间比较之前，未授权项目不占两个合法组合的名额。
        int attempts = 0;
        foreach (var item in options[..Math.Min(4, options.Length)])
        {
            if (!item.Permitted || item.Minutes <= 0 || item.Revision <= 0
                || string.IsNullOrWhiteSpace(item.NextStep) || item.NextStep.Contains('|')) continue;
            if (++attempts > 2) break;
            if (item.Minutes > window.Minutes) continue;
            // 3. 固定数值格式并记录工作与机会版本，防止同一材料在后续回顾中反复启动。
            var data = FormattableString.Invariant($"{item.NextStep}|{item.Minutes}|{window.Minutes}|new");
            return new("Review", "consider", item.Subject, data, now + interval, window.Until,
                item.Revision, $"{window.Id}:{window.Revision}");
        }
        return null;
    }
}

/// <summary>以固定长度的标识窗口避免重复考察相同材料。</summary>
/// <remarks>角色私有，宿主顺序使用。仅保留最近 16 次登记的身份，窗口以外无法证明已考察过。</remarks>
public sealed class ReviewBook
{
    // 仅存对象、机会实例与版本，不复制原始证据。按登记顺序淘汰最早身份。
    private readonly Queue<(string Subject, string Instance, long Version)> _seen = new();
    /// <summary>登记一个已经考察的组合。</summary>
    /// <remarks>完成答复核验后再写入，避免异常重试被误认为此前已考察。</remarks>
    /// <param name="job">原回顾任务，使用对象、实例和工作版本作为去重键。</param>
    public void Remember(Job job)
    {
        if (_seen.Count == 16) _seen.Dequeue();
        _seen.Enqueue((job.Subject, job.Instance, job.Version));
    }

    /// <summary>在不改变已审窗口的情况下复核一项回顾。</summary>
    /// <remarks>调用者成功处理后另行登记，失败无需撤销标记。</remarks>
    /// <param name="job">当前有效且获准查看的回顾任务。</param>
    /// <returns>相同组合已审或无法组成问题时返回空引用，否则返回提问。</returns>
    public string? Check(Job job)
    {
        if (_seen.Contains((job.Subject, job.Instance, job.Version))) return null;
        return ReviewRule.Propose(job.Subject, job.Evidence);
    }
}
