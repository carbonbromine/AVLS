// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：把明确推迟的决定与未完成的个人尝试保留为有期限的打算，只在认知窗口内提醒。
// ============================================================================

using System.ComponentModel;
using System.Text;
using Avls.Framework;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

public sealed partial class RecordedMindPlugin
{
    // 保留对象身份只用于核对是否为同一件事。没有机会版本、授权、正文、回执、命令名或自动执行入口。
    private sealed record Aim(long Id, string Source, string Topic, string Key, string Target, string Phrase,
        long Created, long Due, long Until, int Shown, bool HoldUntilReminder);
    private readonly StateRef<Aim[]> _aims = StateRef.Define<Aim[]>("aims", []);

    private static bool IsSame(Aim aim, Grounding item) =>
        aim.Source == item.Source && aim.Topic == item.Topic && aim.Key == item.Option.Key &&
        aim.Target == item.Option.Target && aim.Phrase == item.Option.Phrase;

    private Aim[] LiveAims(PluginReadContext ctx) =>
        ctx.States.Get(_aims).Where(a => a.Until > ctx.Now.Ticks).ToArray();

    // 四个位置用完时拒绝新打算，不默默替角色放弃旧事。同一件事再次主动推迟时重置提醒间隔。
    private bool Remember(PluginTransactionContext ctx, Grounding item, bool immediate = false,
        bool holdUntilReminder = true)
    {
        var remaining = LiveAims(ctx).Where(a => !IsSame(a, item)).ToArray();
        if (remaining.Length >= 4) return false;
        long now = ctx.Now.Ticks;
        Aim aim = new(ctx.States.Get(_attention).Serial, item.Source, item.Topic, item.Option.Key, item.Option.Target,
            item.Option.Phrase, now, immediate ? now : End(now, 30 * TimeSpan.TicksPerMinute),
            End(now, 14 * TimeSpan.TicksPerDay), 0, holdUntilReminder);
        ctx.States.Set(_aims, [.. remaining, aim]);
        return true;
    }

    [Transaction("plan", Description = "仅在角色确认后保留打算或放下本轮展示的一件事"), Export]
    private bool Plan(PluginTransactionContext ctx, [Description("原窗口中明确推迟的选择")] Grounding? item,
        [Description("角色明确放下的打算，登记时为零")] long reminder)
    {
        var a = ctx.States.Get(_attention);
        if (a.Active is not null || a.Serial <= 0 || (item is null) != (reminder > 0))
            throw new InvalidOperationException("打算必须来自已消费的窗口。");
        if (item is not null) return Remember(ctx, item);
        var live = LiveAims(ctx);
        ctx.States.Set(_aims, live.Where(entry => entry.Id != reminder).ToArray());
        return live.Any(entry => entry.Id == reminder);
    }

    // 只有核对完成才移除未完成的同一件事。未确认的业务结果不会到达此处，失败的消息不自动保存正文。
    private ResultCue? RecordResult(PluginTransactionContext ctx, PersonalResult result)
    {
        ObserveAttempt(ctx, result);
        if (result.Succeeded)
            ctx.States.Set(_aims, LiveAims(ctx).Where(a => !IsSame(a, result.Item)).ToArray());
        // 本人中断后仍可记得日后再想。自动推荐的短暂停顿由本次中断的策略单独掌管，
        // 否则固定的半小时提醒会吞掉更短的重试间隔。
        else if (result.Reconsider) Remember(ctx, result.Item, holdUntilReminder: !result.Voluntary);
        if (result.Voluntary || _profile.Planning is not null && !result.Attempted) return null;
        return new(result.Item.Source, result.Item.Topic, result.Succeeded, result.Item.Option.Phrase);
    }

    // 到点最多出现一条。当前真正有同一机会时优先，不能靠打算扩大注意宽度或取回已经撤销的做法。
    private static Aim? Reminder(Aim[] aims, List<Grounding> options, long now, bool deliberate) =>
        aims.Where(a => deliberate || a.Due <= now)
            .OrderByDescending(a => options.Any(item => IsSame(a, item)))
            .ThenBy(a => a.Due).ThenBy(a => a.Id).FirstOrDefault();

    // 等到窗口真正消费才后移提醒。推理中断、失能、换版都不会吞掉尚未处理的提醒。
    private void Acknowledge(PluginTransactionContext ctx, long id)
    {
        if (id == 0) return;
        var live = LiveAims(ctx);
        for (int i = 0; i < live.Length; i++)
        {
            var aim = live[i];
            if (aim.Id != id || ctx.Now.Ticks < aim.Due) continue;
            long interval = aim.Shown == 0 ? 6 * TimeSpan.TicksPerHour : TimeSpan.TicksPerDay;
            live[i] = aim with { Due = End(ctx.Now.Ticks, interval), Shown = Math.Min(2, aim.Shown + 1) };
        }
        ctx.States.Set(_aims, live);
    }

    private static string Ago(long now, long at)
    {
        long hours = (now - at) / TimeSpan.TicksPerHour;
        if (hours >= 24) return FormattableString.Invariant($"约{hours / 24}天前");
        return hours > 0 ? FormattableString.Invariant($"约{hours}小时前") : "不久前";
    }

    private static void DescribeHistory(StringBuilder story, long now, LastingImpression? memory)
    {
        if (memory is null) return;
        story.Append("我还记得").Append(Ago(now, memory.First.At)).Append("的一段经历（");
        if (memory.Strength > 1) story.Append("后来又有过相似经历，");
        if (memory.Changed) story.Append("后来对同一件事有过不同印象，");
        story.Append("不能当作现状）：").AppendLine(memory.First.Text);
    }

    private static void DescribeAim(StringBuilder story, long now, Aim? aim, List<Grounding> options)
    {
        if (aim is null) return;
        story.Append("我还惦记着").Append(Ago(now, aim.Created)).Append("想做的“").Append(aim.Phrase).Append("”。");
        story.Append(options.Any(item => IsSame(aim, item)) ? "现在可以重新考虑。" : "现在能不能做还不清楚。");
        story.AppendLine("这只是一件挂心的事，若不再惦记，可以说“放下这件事”。");
    }
}
