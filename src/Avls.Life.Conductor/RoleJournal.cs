// ============================================================================
// 模块分层：Domain / Conductor（Avls.Life.Conductor）
// 文件职责：在应用私域暂存一轮角色原文，通过 DM 回执确认后才加入该主体的下一次请求。
// ============================================================================

using Avls.Framework;
using Avls.Life.Agent;
using Avls.Life.Mind;

namespace Avls.Life.Conductor;

public sealed partial class MindSession
{
    // 同一应用的每个成员独占一份历史。驱动换连接或分段恢复时仍指向该成员的历史，应用释放后弱键不使其常驻。
    // 清空全部原文也不能改变目标、回执、任务进度、权限或已发生的世界事实。
    private readonly HistoryBudget? _historyBudget;
    private RoleJournal? _initialJournal;
    private readonly bool _thinking;
    private MindPrompts? _prompts;

    private MindPrompts Prompts()
    {
        if (_prompts is not null) return _prompts;
        var result = _director.Query(new("lc.mind.prompts"));
        if (!result.HasResult) throw new InvalidDataException("无法读取本角色的提示定义。");
        return _prompts = result.Result.ReadAs<MindPrompts>();
    }

    private sealed class RoleJournal(HistoryBudget budget, bool thinking)
    {
        private readonly PromptHistory _history = new(budget);
        private readonly HistoryBudget _budget = budget;
        private readonly bool _thinking = thinking;
        private sealed record Candidate(long Turn, long At, string Text, PromptTurn Messages);
        private Candidate? _candidate;
        private readonly object _gate = new();

        internal bool Matches(HistoryBudget policy, bool native) => _budget == policy && _thinking == native;

        internal void Stage(long turn, long at, string text, PromptTurn messages)
        {
            lock (_gate) _candidate = new(turn, at, text, messages);
        }

        // 查询在下一次确实要请求角色时发生。解释重试、便签已暂存的续交和空闲轮均不会重复追加。
        // 过期或拒绝的窗口即使曾产生合法回答也不跨轮保存。计龄从产生当时开始，迟来的回执不能续期。
        internal PromptPrefix Read(CapabilityClient director, long now)
        {
            lock (_gate)
            {
                if (_candidate is { } c)
                {
                    var receipt = director.Query(new("lc.dm.was_accepted"), new { turn = c.Turn, text = c.Text });
                    if (!receipt.HasResult) throw new InvalidDataException("无法核对此前的窗口。");
                    if (receipt.Result.GetBoolean()) _history.Append(c.At, c.Messages);
                    _candidate = null;
                }
                return _history.Snapshot(now);
            }
        }
    }

    private RoleJournal? OpenJournal()
    {
        // 只在持有应用驱动权时选择历史。旧会话切回时重新匹配当前策略，不能复活已断开的私有前缀。
        if (_historyBudget is null) return _driver.Journal = null;
        if (_driver.Journal is { } prior && prior.Matches(_historyBudget, _thinking)) return prior;
        var journal = _initialJournal ?? new(_historyBudget, _thinking);
        _initialJournal = null;
        return _driver.Journal = journal;
    }
}
