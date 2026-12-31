// ============================================================================
// 模块分层：Plugin / 结果反馈（Avls.Life.Psyche）
// 文件职责：只消费可披露且有效的摘要，按授权的本地修订去重，禁止重放续期。
// ============================================================================

using Avls.Framework;
using Avls.Life.Mind.Sdk;

namespace Avls.Life.Psyche;

// 一份可撤销的临时贡献。过期后仍保留最后消费的修订，拒绝旧结果重新激活。
internal sealed record ResultFeedback(ReadKey? Key = null, long Revision = 0, long At = 0, long Until = 0)
{
    private const long Lifetime = 15 * TimeSpan.TicksPerMinute;

    private static ResultView? Read(PluginQueryContext ctx, ReadKey key)
    {
        var response = ctx.Query(new("lc.mind.problem_result"), new ReadArgs(key), FailureMode.Optional);
        if (!response.HasResult) return null;
        var value = response.Result.ReadAs<ResultView>();
        return value is { Status: "View", Answer: "feasible", Revision: > 0 } && value.ExpiresAt > ctx.Now.Ticks
            ? value : null;
    }

    internal ResultFeedback Consume(PluginTransactionContext ctx, ReadKey key)
    {
        if (Key is not null && (key.ProposalNo < Key.ProposalNo ||
            (key.ProposalNo == Key.ProposalNo && key.Version < Key.Version))) return this;
        var value = Read(ctx, key);
        if (value is null) return key == Key ? Invalidate() : this;
        if (key == Key && value.Revision <= Revision) return this;
        long now = ctx.Now.Ticks;
        return new(key, value.Revision, now, now + Math.Min(Lifetime, value.ExpiresAt - now));
    }

    internal ResultFeedback Invalidate() => this with { Until = 0 };

    internal double Relief(PluginQueryContext ctx)
    {
        long now = ctx.Now.Ticks;
        if (Key is null || now >= Until || Read(ctx, Key)?.Revision != Revision) return 0;
        return 24 * Math.Pow(.5, TimeSpan.FromTicks(now - At).TotalMinutes / 25);
    }
}
