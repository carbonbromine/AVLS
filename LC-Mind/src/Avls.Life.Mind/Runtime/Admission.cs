// ============================================================================
// 模块分层：Domain / Plugin Layer - Mind（Avls.Life.Mind.Runtime）
// 文件职责：把感知判定转成可原子提交的队列变化，区分连续量、脉冲和保护。
//           只处理事件候选，提交、撤回意图及物理预约由相应宿主负责。
// ============================================================================

using Avls.Life.Mind.Perception;

namespace Avls.Life.Mind.Runtime;

/// <summary>为离线与框架宿主提供统一的有界感知接纳规则。</summary>
/// <remarks>输入快照按只读使用。若接纳失败，调用者必须同时保留原始通道水位和旧队列。</remarks>
public static class Admission
{
    /// <summary>一条观测的暂存排队决定。</summary>
    /// <param name="Agenda">成功时为拟提交日程，拒收时仍为原日程。</param>
    /// <param name="Status">处理原因，区分吸收、合并、保护、无覆盖、过晚和拒收。</param>
    /// <param name="Accepted">可连同新通道状态一并提交时为真，不表示完整思考已经启动。</param>
    /// <param name="Expired">本次清理的过期事项数，包含来不及首次派发的候选。</param>
    public readonly record struct Decision(Agenda Agenda, string Status, bool Accepted, int Expired);

    /// <summary>判断观测应吸收、撤销旧依据、合并或进入新一轮候选。</summary>
    /// <remarks>普通状态可以替换同对象的持续候选。独立脉冲按投递号区分，不能被安静读数覆盖。</remarks>
    /// <param name="before">当前角色最近提交的日程。</param>
    /// <param name="result">对同一次输入得到的门控结果。</param>
    /// <param name="input">与门控结果对应的原始投递。</param>
    /// <param name="topic">宿主为该通道绑定的问题主题。</param>
    /// <param name="now">非负逻辑受理时刻，须与观测使用同一单位。</param>
    /// <param name="delay">最早派发与受理的非负间隔。</param>
    /// <param name="screen">默认应用关注筛选。关闭时用于对照实验，仍保留强制保护和缺口检查。</param>
    /// <returns>成功时返回拟提交的队列与过期计数，容量不足等失败返回原队列。</returns>
    /// <exception cref="ArgumentOutOfRangeException">已经接纳的观测指定负延迟。</exception>
    /// <exception cref="OverflowException">需要修改日程时内容代次已耗尽。</exception>
    public static Decision Apply(Agenda before, SenseResult result, SenseInput input,
        string topic, long now, long delay, bool screen = true)
    {
        // 1. 拒收和重放不推进任何状态，只有新观测可触发过期清理。
        if (!result.Accepted) return new(before, result.Status, false, 0);
        ArgumentOutOfRangeException.ThrowIfNegative(delay);
        var pending = Scheduler.Prune(before, now);
        int expired = before.Jobs.Length - pending.Jobs.Length;
        var subject = result.State.Subject;
        // 2. 先阻断失效的感知候选，保持其他独立复核义务。
        if (result.Protect || result.State.Gap)
            return new(Scheduler.Invalidate(pending, subject, "Sense"),
                result.Protect ? "Protected" : "Unknown", true, expired);

        bool pulse = input.Kind == "Pulse";
        bool trigger = result.Trigger || (!screen && input.Kind is "Pulse" or "Level" or "Stopped");
        // 3. 新背景值可以取代持续量。瞬时事件以投递序号保留独立身份。
        Job? previous = null;
        if (!pulse)
        {
            foreach (var j in pending.Jobs)
                if (j.Kind == "Sense" && j.Subject == subject && j.Instance == "default")
                { previous = j; break; }
        }
        if (!trigger && !(previous != null && input.Kind == "Level" && !result.State.Armed))
        {
            if (previous != null) pending = Remove(pending, previous);
            return new(pending, "Absorbed", true, expired);
        }
        // 4. 延迟大于剩余有效期时不做可能溢出的加法，过期的候选不执行。
        long due = previous?.Due ?? (delay >= input.ExpiresAt - now ? input.ExpiresAt : now + delay);
        if (due >= input.ExpiresAt)
        {
            if (previous != null) pending = Remove(pending, previous);
            return new(pending, "TooLate", true, expired + 1);
        }
        string key = pulse ? FormattableString.Invariant($"pulse:{input.Sequence:D19}") : "default";
        var evidence = FormattableString.Invariant($"{input.Kind}:{input.Value}");
        // 5. 排队失败须交还旧快照，来源才能按同一序号重试。
        var next = Scheduler.Enqueue(pending, new("Sense", topic, subject, evidence, due,
            input.ExpiresAt, input.Version, key), out string status);
        return status is "Merged" or "Accepted"
            ? new(next, status, true, expired)
            : new(before, status, false, 0);
    }

    // 仅移除命中的持续候选，另建内容代次让旧预约失效，保留其余日程。
    private static Agenda Remove(Agenda pending, Job job) =>
        new(Array.FindAll(pending.Jobs, j => j != job), checked(pending.Generation + 1));
}
