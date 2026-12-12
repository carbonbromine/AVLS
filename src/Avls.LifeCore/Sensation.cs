// ============================================================================
// 模块分层：Domain / Plugin - LC 感知连接（Avls.LifeCore）
// 文件职责：将有出处的刺激交给感知插件，按顺序更新个人记忆和心境，强刺激可撤销尚未完成的活动。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.LifeModel;

namespace Avls.LifeCore;

public sealed partial class LifePlugin
{
    [Transaction("stimulate", Description = "身体阈值或身边人物产生的新信号。"), Export]
    private void Stimulate(PluginTransactionContext ctx, [Description("当事人")] string actor,
        [Description("结构化刺激")] Signal signal, [Description("客观事件编号")] long cause)
    {
        var before = ctx.States.Get(_people[actor]);
        var p = Notice(ctx, actor, before, ctx.Caller, signal, cause);
        if (p == before) return;
        if (p.Active is not { } active)
        {
            var last = p.Recent[^1];
            Wake(ctx, actor, p, last.View.Text, last.Evidence);
            return;
        }

        // 同刻到期的单元归结算者处理。不能为了新决定抹掉刚刚已经付出的整个单元。
        var salience = Attention.Evaluate(Self(ctx, actor), p.Recent, p.Since, ctx.Now.Ticks);
        if (salience.Urgent && active.Due > ctx.Now.Ticks &&
            active.Choice.Offer.Mode is ActivityMode.Focused or ActivityMode.Relaxed)
        {
            if (!ctx.CancelReservation(active.Reservation))
                throw new InvalidOperationException("打断时应能撤销当前活动的预约。");
            long interrupt = ctx.Invoke<long>("trace.add", new Evidence(actor, "interrupt",
                $"暂停{active.Choice.Offer.Title}，未完成的单元不结算", [active.Start, p.Recent[^1].Evidence]));
            Reconsider(ctx, actor, p, salience, interrupt);
        }
        else ctx.States.Set(_people[actor], p);
    }

    private void Reconsider(PluginTransactionContext ctx, string actor, Mind p, Salience s, long cause)
    {
        long proof = ctx.Invoke<long>("trace.add", new Evidence(actor, "attention",
            $"刺激合分 {s.Score}，达到唤醒线 {s.Threshold}", [cause, .. s.Causes.Select(n => n.Evidence)]));
        Wake(ctx, actor, p, string.Join(" ", s.Causes.Select(n => n.View.Text)), proof);
    }

    private static Mind Notice(PluginTransactionContext ctx, string actor, Mind p, string source, Signal signal, long cause)
    {
        // 1. 感知门槛先于记忆和情绪。未察觉的客观事件只能在审计视角出现。
        var view = ctx.Query<Observation?>("perception.interpret", new
        {
            source, signal, busy = p.Active?.Choice.Offer.Mode == ActivityMode.Focused,
            sleeping = p.Active is { Choice.Offer.Mode: ActivityMode.Asleep } sleep && sleep.Due > ctx.Now.Ticks,
            traits = Self(ctx, actor).Card.Traits
        });
        if (view is null)
        {
            ctx.Invoke<long>("trace.add", new Evidence(actor, "filtered", $"{signal.Kind} 未进入意识", [cause]));
            return p;
        }

        // 2. 记录可引用的感知，并保留持续需要。喝水、进食、睡醒和身体好转会分别解除相应提示。
        long memoryId = ctx.Invoke<long>("memory.remember", new { actor, view });
        long id = ctx.Invoke<long>("trace.personal", new { actor, kind = "perceived", detail = view.Text, parent = cause, memoryId });
        ctx.Invoke("persona.react", new { actor, view });
        var noticed = new Noticed(view, id);
        var standing = signal.Kind == "slept" ? [] : p.Standing;
        if (signal.Kind is "dry" or "hungry" or "tired" or "chill" or "ache" or "drink" or "meal" or "slept" or "better")
        {
            standing = standing.Where(n => n.View.Signal.Topic != signal.Topic).ToArray();
            if (signal.Kind is "dry" or "hungry" or "tired" or "chill" or "ache")
                standing = [.. standing, noticed];
        }
        return p with { Recent = p.Recent.Append(noticed).TakeLast(12).ToArray(), Standing = standing };
    }
}
