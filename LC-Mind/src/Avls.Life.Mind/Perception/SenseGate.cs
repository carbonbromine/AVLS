// ============================================================================
// 模块分层：Domain / Plugin Layer - Mind（Avls.Life.Mind.Perception）
// 文件职责：核验通道身份、回执窗口和覆盖区间，计算普通触发与强制保护。
//           不读取现实时间，不访问推理器，队列变化与原子提交由调用方处理。
// ============================================================================

namespace Avls.Life.Mind.Perception;

/// <summary>按同一受信通道的上次快照判定观测能否接纳和触发。</summary>
/// <remarks>所有操作仅读取显式入参，不跨角色缓存。单次最多复制 16 个回执引用。</remarks>
public static class SenseGate
{
    /// <summary>最近有效回执数量上限，框架存储和纯计算使用同一窗口长度。</summary>
    public const int ReceiptCapacity = 16;

    /// <summary>对一次投递进行身份、重放、连续性和关注判定。</summary>
    /// <remarks>先查权限，再回放相同投递。缺口可被接纳但不触发普通提问。对返回的状态和保护标记按同一事务处理。</remarks>
    /// <param name="state">当前角色该通道最新提交的快照，首次传 <see cref="SenseState.Empty"/>。</param>
    /// <param name="policy">按当前通道取得的宿主配置。</param>
    /// <param name="caller">调用帧确认的直接主体，不能取自投递正文。</param>
    /// <param name="input">由当前主体交付的观测。</param>
    /// <param name="now">非负的逻辑受理时刻，与观测使用相同单位。</param>
    /// <param name="features">默认全零，仅由宿主提供的局部评分分项。</param>
    /// <returns>带处理原因的候选结果。拒收或重放时接纳、触发和保护均为假。</returns>
    /// <exception cref="ArgumentException">门槛超出 1 至 100、代次非正或绑定标识为空白。</exception>
    public static SenseResult Apply(SenseState state, SensePolicy policy, string caller,
        SenseInput input, long now, SenseFeatures features = default)
    {
        // 拒收与重放共用原快照，避免失败路径推进水位或重新触发保护。
        SenseResult Skip(string status, int score = 0) => new(state, status, false, false, false, score);

        if (policy.Threshold is < 1 or > 100 || policy.Epoch <= 0 ||
            string.IsNullOrWhiteSpace(policy.Source) || string.IsNullOrWhiteSpace(policy.Channel) ||
            string.IsNullOrWhiteSpace(policy.Subject))
            throw new ArgumentException("感知绑定或门槛无效。", nameof(policy));

        // 1. 先核对主体和代次，未授权者不能利用重放查询另一个绑定的投递记录。
        if (policy.Source != caller || policy.Epoch != input.Epoch ||
            (input.Kind == "Hard" && !policy.AllowHard) ||
            (state.Sequence != 0 && (state.Source != caller || state.Epoch != policy.Epoch ||
                                   state.Channel != policy.Channel || state.Subject != policy.Subject)))
            return Skip("Denied");
        if (input.Sequence <= 0) return Skip("Invalid");
        if (input.Sequence <= state.Sequence)
        {
            foreach (var receipt in state.Receipts)
                if (receipt.Input.Sequence == input.Sequence)
                    return receipt.Input == input ? Skip(receipt.Status, receipt.Score) : Skip("Conflict");
            return Skip("Expired");
        }

        // 2. 先排除未来观测、非法区间和过期内容，旧事实不得通过更大的投递号篡改当前状态。
        bool noProof = input.CoverageFrom == -1 && input.CoveredUntil == -1;
        if (input.Version <= 0 || input.At < 0 || input.At > now || input.ExpiresAt <= input.At ||
            input.Value is < 0 or > 100 || input.Cursor < 0 ||
            input.Kind is not ("Level" or "Pulse" or "Stopped" or "Lost" or "Fast" or "Hard") ||
            (!noProof && (input.CoverageFrom < 0 || input.CoverageFrom >= input.CoveredUntil ||
                          input.CoveredUntil > now || input.Kind == "Lost")))
            return Skip("Invalid");
        if (input.ExpiresAt <= now) return Skip("Expired");
        if (input.Version == state.Version)
            return Skip(state.Receipts[0].Input == (input with { Sequence = state.Sequence })
                ? "Stale" : "Conflict");
        if (input.Version < state.Version || input.At < state.At ||
            (input.Cursor != 0 && input.Cursor <= state.Cursor) ||
            (!noProof && input.CoveredUntil < state.CoveredUntil))
            return Skip("Stale");

        // 3. 投递号允许跳号，连续性使用独立的游标和半开覆盖区间。
        bool gap = input.Kind == "Lost" ||
                   (policy.RequireCoverage && (noProof || input.Cursor == 0)) ||
                   (input.Cursor != 0 && input.Cursor - state.Cursor != 1) ||
                   (!noProof && state.CoveredUntil >= 0 && input.CoverageFrom > state.CoveredUntil);
        long from = -1, until = -1;
        if (!gap && !noProof)
        {
            // 断点后只建立新基准。普通恢复通知不能补写断点以前的历史。
            from = state.CoverageFrom >= 0
                ? state.CoverageFrom
                : Math.Max(input.CoverageFrom, state.At);
            until = input.CoveredUntil;
            if (from >= until)
            {
                gap = true;
                from = until = -1;
            }
        }

        // 4. 保护独立于关注分。失联或旧观测失效时重置滞回，避免把不连续的变化算作漂移。
        bool protect = input.Kind == "Hard" || (gap && policy.ProtectOnGap);
        bool reset = state.ExpiresAt <= input.At || state.Gap || input.Kind == "Lost";
        int baseline = reset ? -1 : state.Baseline;
        int peak = reset ? 0 : state.Peak;
        bool armed = reset || state.Armed;
        bool trigger = false;
        int score = 0;
        if (input.Kind == "Level")
        {
            if (baseline < 0) baseline = input.Value;
            int change = policy.TrackDrift ? Math.Abs(input.Value - baseline) : input.Value;
            score = Score(change, features);
            if (score <= Math.Max(0, policy.Threshold - 10)) armed = true;
            peak = armed ? input.Value : Math.Max(peak, input.Value);
            trigger = armed && score >= policy.Threshold;
            if (trigger)
            {
                // 漂移一旦越界就重新定基。绝对强度要先回落，才会重新触发。
                baseline = input.Value;
                armed = policy.TrackDrift;
            }
        }
        else if (input.Kind is "Pulse" or "Stopped")
        {
            score = Score(input.Value, features);
            trigger = score >= policy.Threshold;
        }

        // 5. 复制有效回执后返回新快照。后续入队若失败，调用方仍持有原通道的完整水位。
        string status = gap ? "Gap" : "Applied";
        var receipts = new SenseReceipt[Math.Min(ReceiptCapacity, state.Receipts.Length + 1)];
        receipts[0] = new(input, status, score);
        Array.Copy(state.Receipts, 0, receipts, 1, receipts.Length - 1);
        var next = new SenseState(caller, policy.Channel, policy.Subject, input.Epoch,
            input.Sequence, input.Version, input.At, input.ExpiresAt, input.Value, input.Kind,
            baseline, peak, armed, Math.Max(input.Cursor, state.Cursor), from, until, gap, receipts);
        return new(next, status, true, trigger && !gap, protect, score);
    }

    /// <summary>取局部最大显著性并加等待补偿、扣除重复与负载成本。</summary>
    /// <remarks>各项在相加前先限制范围，避免极端输入引发算术溢出。</remarks>
    /// <param name="change">变化强度或相对基准的绝对差，与其他主项一并限制在 0 至 100。</param>
    /// <param name="features">可信特征，省略时无补偿和折扣。</param>
    /// <returns>0 至 100 的关注分，仅决定是否申请计算。</returns>
    public static int Score(int change, SenseFeatures features = default)
    {
        int salience = Math.Max(Math.Max(change, features.Deviation),
            Math.Max(features.Relevance, features.Novelty));
        return Math.Clamp(Math.Clamp(salience, 0, 100)
            + 5 * Math.Clamp(features.WaitIntervals, 0, 3)
            - Math.Clamp(features.RepeatDiscount, 0, 20)
            - Math.Clamp(features.LoadPenalty, 0, 10), 0, 100);
    }

    /// <summary>按受理时间和覆盖缺口核对观测在指定时刻能否使用。</summary>
    /// <param name="state">绑定通道的最近快照。</param>
    /// <param name="now">待检查的宿主逻辑时刻。</param>
    /// <returns>未接纳、未来、失效或缺口状态返回 Unknown，其他情况返回当次观测种类。</returns>
    public static string EffectiveKind(SenseState state, long now) =>
        state.Sequence == 0 || state.At > now || state.ExpiresAt <= now || state.Gap
            ? "Unknown" : state.Kind;

    /// <summary>检查等待区间内是否观测到指定目标。</summary>
    /// <remarks>直接观测优先。缺席结论需要整个等待窗口的连续证明，仅代表没有观察到目标。</remarks>
    /// <param name="state">负责该预期的通道快照。</param>
    /// <param name="start">含边界的非负等待起点。</param>
    /// <param name="due">晚于起点的排他截止。</param>
    /// <param name="now">非负逻辑核验时刻。</param>
    /// <param name="receivedAt">已核对目标的实际受理时刻，默认 −1 表示未收到。</param>
    /// <returns>区间内已收到为 Observed，尚未截止为 Pending，截止后证明充分为 Unobserved，其他为 Unknown。</returns>
    /// <exception cref="ArgumentException">起点或当前时刻为负，或者截止不晚于起点。</exception>
    public static string Expectation(SenseState state, long start, long due, long now, long receivedAt = -1)
    {
        if (start < 0 || due <= start || now < 0) throw new ArgumentException("预期区间无效。");
        // 1. 先看受理刻度已到且落在窗口内的直接观测，截止点才到达的读数不属于旧窗口。
        if (receivedAt >= start && receivedAt < due && receivedAt <= now) return "Observed";
        if (now < due) return "Pending";
        // 2. 只有截止后才核验证明，不能把失联或未来提交的覆盖当作此前的沉默。
        return !state.Gap && state.CoverageFrom >= 0 && state.CoverageFrom <= start &&
               state.CoveredUntil >= due && state.CoveredUntil <= now && state.At <= now
            ? "Unobserved" : "Unknown";
    }
}
