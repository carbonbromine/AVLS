// ============================================================================
// 模块分层：Test / Mind 感知反例（全局命名空间）
// 文件职责：用 S01–S14 核对窗口归并、上下行门槛、覆盖证明、授权和恢复重放。
// ============================================================================

using System.Text.Json;
using Avls.Life.Mind.Perception;

/// <summary>核对感知丢失、旧投递、越权、跨窗口边沿与慢漂移等反例。</summary>
/// <remarks>每组从独立状态开始。随机对照使用固定种子，完整读数只在测试中保存。</remarks>
public static class PerceptionCases
{
    // 共享策略仅作初始模板。变更权限和门槛时创建副本，避免不同反例互相污染。
    private static readonly SensePolicy Policy = new("room", "sound", "fan");

    // 默认投递号、对象版本与发生刻度相同，便于逐个改变字段复核错误原因。
    private static SenseInput Read(int n, int value, string kind = "Level") =>
        new(n, n, n, n + 100, value, kind);

    // 固定直接来源和受理时刻，涉及迟到或越权的检查另走显式参数入口。
    private static SenseResult Send(SenseState state, SenseInput input, SensePolicy? policy = null) =>
        SenseGate.Apply(state, policy ?? Policy, "room", input, input.At);

    /// <summary>执行感知和来源归并的所有独立反例。</summary>
    /// <param name="check">按检查编号接收是否通过和现场观测的同步回调。</param>
    public static void Run(Action<string, bool, string> check)
    {
        Windows(check);
        Attention(check);
        Coverage(check);
        Replay(check);
        CrossCheckWindows(check);
    }

    // 对比稳定样本和短脉冲，验证末值不能复原整段边沿。
    private static void Windows(Action<string, bool, string> check)
    {
        var window = SignalWindow.Start(20, 40);
        for (int i = 1; i < 120; i++) window = window.Add(20);
        var stable = Send(SenseState.Empty, Read(1, window.Last));
        check("S01", window.Count == 120 && window.Up == 0 && window.Down == 0 &&
            stable.State.Sequence == 1 && !stable.Trigger,
            $"同一来源的 {window.Count} 次稳定读数合成 1 次投递，触发思考 {(stable.Trigger ? 1 : 0)} 次。");
        var blip = SignalWindow.Start(20, 40).Add(45).Add(20);
        var edge = Send(SenseState.Empty, Read(1, blip.Peak, "Pulse"), Policy with { Threshold = 40 });
        var atLimit = SignalWindow.Start(39, 40).Add(40).Add(40).Add(39);
        check("S02", blip.Last == 20 && blip.Peak == 45 && blip.Minimum == 20 &&
            blip.Up == 1 && blip.Down == 1 && edge.Trigger && atLimit.Up == 1 && atLimit.Down == 1,
            $"20 → 45 → 20，末值 {blip.Last}，峰值 {blip.Peak}，上穿 {blip.Up}，下穿 {blip.Down}。");
    }

    // 每个分支都只用已交付的局部事实，强制变化单独核对权限。
    private static void Attention(Action<string, bool, string> check)
    {
        // 1. 滞回只能抑制连续通道，独立事件在高位仍能触发。
        var state = SenseState.Empty;
        List<int> fired = [];
        int n = 0;
        foreach (int value in new[] { 59, 61, 62, 58, 61, 49, 61 })
        {
            var result = Send(state, Read(++n, value));
            if (result.Trigger) fired.Add(n);
            state = result.State;
        }
        var pulse = Send(state, Read(8, 70, "Pulse"));
        check("S03", fired.SequenceEqual([2, 7]) && !state.Armed && pulse.Trigger,
            $"门槛 60 / 50，连续信号在第 {string.Join("、", fired)} 次触发。独立敲门触发 {(pulse.Trigger ? 1 : 0)} 次。");

        state = SenseState.Empty;
        // 2. 更换基线后再算累计差，独立观察慢漂移能否被发现。
        fired.Clear();
        var drift = Policy with { Threshold = 12, TrackDrift = true };
        for (int i = 1; i <= 7; i++)
        {
            var result = Send(state, Read(i, 10 + (i - 1) * 4), drift);
            state = result.State;
            if (result.Trigger) fired.Add(i);
        }
        check("S04", fired.SequenceEqual([4, 7]) && state.Baseline == 34,
            $"从 10 起每次上升 4，按累计差 12 触发 {fired.Count} 次，最后基准 {state.Baseline}。");

        var salience = SenseGate.Score(38, new(Deviation: 74, Relevance: 10, Novelty: 30));
        var adjusted = SenseGate.Score(38, new(74, 10, 30, 20, 40, 10));
        check("S05", salience == 74 && adjusted == 59 &&
            SenseGate.Score(98, new(WaitIntervals: 1)) == 100 &&
            SenseGate.Score(0, new(RepeatDiscount: 10)) == 0,
            $"四个分项 38、74、10、30 取最大值得 {salience}，补偿与扣分后为 {adjusted}。");

        // 3. 合法撤销在极端门槛下也生效，重复投递不得二次保护。
        var hard = Read(1, 0, "Hard");
        var owner = Policy with { AllowHard = true, Threshold = 100 };
        var revoked = Send(SenseState.Empty, hard, owner);
        var replay = Send(revoked.State, hard, owner);
        check("S06", Send(SenseState.Empty, hard).Status == "Denied" && revoked.Protect &&
            !revoked.Trigger && !replay.Protect && !replay.Accepted,
            $"门槛 100、强度 0。受权撤销执行保护 {(revoked.Protect ? 1 : 0)} 次，重放再次保护 {(replay.Protect ? 1 : 0)} 次。");
    }

    // 把观察缺失和事实停止分开，验证恢复后的连续证明范围。
    private static void Coverage(Action<string, bool, string> check)
    {
        // 1. 从同一初态分别报告停止和中断，只有前者可以确认停转。
        var first = Send(SenseState.Empty, Read(1, 30, "Fast"));
        var stop = Send(first.State, Read(2, 74, "Stopped"), Policy with { Threshold = 75 });
        var lost = Send(first.State, Read(2, 0, "Lost"));
        var kind = SenseGate.EffectiveKind(stop.State, 2);
        var offline = SenseGate.EffectiveKind(lost.State, 2);
        check("S07", kind == "Stopped" && !stop.Trigger && offline == "Unknown" &&
            lost.Status == "Gap" && !lost.Trigger &&
            SenseGate.EffectiveKind(stop.State, stop.State.ExpiresAt) == "Unknown",
            $"门槛 75 时明确停止为 {kind}，失联为 {offline}。到期后旧值不可用。");

        // 2. 对比半开区间两侧到达的答复，未给出完整覆盖时只允许未知。
        var policy = Policy with { RequireCoverage = true, ProtectOnGap = true };
        static SenseInput Proof(long sequence, long cursor, long from, long until) =>
            new(sequence, sequence, until, until + 10, 0, "Fast",
                CoverageFrom: from, CoveredUntil: until, Cursor: cursor);
        var initial = Send(SenseState.Empty, Proof(1, 1, 0, 10), policy);
        var good = Send(initial.State, Proof(99, 2, 10, 20), policy);
        var onTime = SenseGate.Expectation(good.State, 0, 20, 20, receivedAt: 19);
        var atDue = SenseGate.Expectation(good.State, 0, 20, 20, receivedAt: 20);
        check("S08", good.Status == "Applied" && onTime == "Observed" && atDue == "Unobserved" &&
            SenseGate.Expectation(initial.State, 0, 20, 19) == "Pending" &&
            SenseGate.Expectation(initial.State, 0, 20, 20) == "Unknown",
            $"覆盖完整时，[0,20) 内在 19 接收为 {onTime}，20 接收为 {atDue}。无覆盖则未知。");

        // 3. 游标断裂后重建基准，恢复通知不能填平缺失的历史区间。
        var gap = Send(good.State, Proof(100, 4, 20, 30) with { Kind = "Level", Value = 90 }, policy);
        var reset = Send(gap.State, Proof(101, 5, 0, 40), policy);
        var resumed = Send(reset.State, Proof(102, 6, 0, 50), policy);
        check("S09", gap.Accepted && gap.Status == "Gap" && gap.Protect && !gap.Trigger &&
            SenseGate.EffectiveKind(gap.State, 30) == "Unknown" && gap.State.CoveredUntil < 0 &&
            SenseGate.Expectation(resumed.State, 0, 50, 50) == "Unknown" &&
            SenseGate.Expectation(resumed.State, 30, 50, 50) == "Unobserved",
            $"连续游标从 2 跳到 4 得到 {gap.Status}，恢复后可证明的区间仅为 [{resumed.State.CoverageFrom},50)。");
    }

    // 按持久化环节隔离重放窗口和调用者权限，检查失败时原水位保持有效。
    private static void Replay(Action<string, bool, string> check)
    {
        var first = Read(1, 81, "Pulse");
        // 1. 重新反序列化使验证不依赖原对象的内存身份。
        var saved = Send(SenseState.Empty, first).State;
        var snapshot = JsonSerializer.Serialize(saved);
        var restored = JsonSerializer.Deserialize<SenseState>(snapshot)!;
        var repeated = Send(restored, first);
        var conflict = Send(restored, first with { Value = 82 });
        check("S10", repeated.Status == "Applied" && !repeated.Accepted && !repeated.Trigger &&
            conflict.Status == "Conflict" && ReferenceEquals(restored, conflict.State) &&
            Send(restored, first with { Sequence = 2 }).Status == "Stale",
            $"状态序列化恢复后重放回执 {repeated.Status}，同号改参 {conflict.Status}，旧版本不再触发。");
        // 2. 挤出最早回执后再试旧号，保留已提交版本的高水位。
        var state = saved;
        for (int i = 2; i <= 20; i++) state = Send(state, Read(i, 25)).State;
        check("S11", state.Receipts.Length == 16 && state.Sequence == 20 &&
            Send(state, first).Status == "Expired" && !Send(state, Read(5, 25)).Accepted &&
            JsonSerializer.Serialize(saved) == snapshot,
            $"连续 20 次投递保留 {state.Receipts.Length} 份回执，旧快照未变，窗口外重放过期。");
        // 3. 身份核验必须先于回放，非法请求不得得到旧回执。
        var foreign = SenseGate.Apply(saved, Policy, "other", first, 1);
        check("S12", foreign.Status == "Denied" && ReferenceEquals(foreign.State, saved) &&
            Send(saved, first with { Epoch = 2 }).Status == "Denied" &&
            Send(saved, first, Policy with { Subject = "other" }).Status == "Denied" &&
            Send(saved, first, Policy with { Channel = "other" }).Status == "Denied",
            "跨主体、对象、通道或来源代次的回放均无法取得原回执。");
        var next = Read(2, 20);
        check("S13", SenseGate.Apply(saved, Policy, "room", next, 1).Status == "Invalid" &&
            Send(saved, next with { CoverageFrom = 0, CoveredUntil = 3 }).Status == "Invalid" &&
            Send(saved, next with { Value = 101 }).Status == "Invalid" &&
            SenseGate.Apply(saved, Policy, "room", next, next.ExpiresAt).Status == "Expired" &&
            Send(saved, next).Accepted,
            "未来观测、未来覆盖、非法分值和过期输入被拒收，同序号合法重试能受理。");
    }

    // 独立参考值从完整原始序列回算。生产路径只允许保留窗口摘要。
    private static void CrossCheckWindows(Action<string, bool, string> check)
    {
        const int cases = 2048;
        // 1. 固定种子与遍历顺序，失败时给出精确原始序列。
        var random = new Random(721);
        int samples = 0;
        for (int i = 0; i < cases; i++)
        {
            int high = random.Next(1, 101), low = Math.Max(0, high - 10);
            var policy = Policy with { Threshold = high };
            int[] stream = Enumerable.Range(0, random.Next(1, 64)).Select(_ => random.Next(101)).ToArray();
            samples += stream.Length;
            var window = SignalWindow.Start(stream[0], high);
            var state = SenseState.Empty;
            int triggers = 0;
            for (int j = 0; j < stream.Length; j++)
            {
                if (j > 0) window = window.Add(stream[j]);
                var result = Send(state, Read(j + 1, stream[j]), policy);
                state = result.State;
                if (result.Trigger) triggers++;
            }

            // 2. 完整序列单独计算边沿，与只保存摘要的生产实现交叉核对。
            var edges = stream.Zip(stream.Skip(1)).ToArray();
            // 去掉中间带后，每段高位只应触发一次。首个样本高于门槛时也算一次。
            var bands = stream.Where(x => x <= low || x >= high).Prepend(0).ToArray();
            int expected = bands.Zip(bands.Skip(1)).Count(pair => pair.First <= low && pair.Second >= high);
            if (window.First == stream[0] && window.Last == stream[^1] && window.Count == stream.Length &&
                window.Minimum == stream.Min() && window.Peak == stream.Max() && triggers == expected &&
                window.Up == edges.Count(pair => pair.First < high && pair.Second >= high) &&
                window.Down == edges.Count(pair => pair.First >= high && pair.Second < high)) continue;
            check("S14", false, $"种子 721，第 {i + 1} 组，门槛 {high}。原始序列 {string.Join(",", stream)}");
            return;
        }
        check("S14", true, $"种子 721，{cases} 个窗口共 {samples} 次读数。极值、边沿数、滞回触发数与完整序列回算一致。");
    }
}
