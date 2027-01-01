// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：在真正开窗时评价已感知的变化与已核实的个人结果，按独立时间尺度保留情感余波。
// ============================================================================

using Avls.Framework;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

public sealed partial class RecordedMindPlugin
{
    private const int ArousalMinutes = 12;
    private const int NarrowAt = 55;

    // 只在受到新影响时改变相应的衰减起点。重读、普通回顾和空白区间不刷新年龄。
    private static int Fade(int value, long elapsed, int minutes)
    {
        long duration = minutes * TimeSpan.TicksPerMinute;
        return elapsed >= duration ? 0 : value - (int)(value * elapsed / duration);
    }

    private sealed record Pulse(int Value, long Since)
    {
        internal static Pulse Zero => new(0, 0);
        internal int At(long now, int minutes) => Fade(Value, now - Since, minutes);

        internal Pulse Add(long now, int change, int minutes, int floor = -100)
        {
            // 已有相同方向的强烈情感时，普通刺激的边际影响逐渐变小。相反的经历可以直接抵消。
            int current = At(now, minutes);
            if (Math.Sign(current) == Math.Sign(change)) change = change * (100 - Math.Abs(current)) / 100;
            return change == 0 ? this : new(Math.Clamp(current + change, floor, 100), now);
        }
    }

    private sealed record Mood(Pulse Valence, Pulse Arousal, Pulse Control)
    {
        internal static Mood Neutral => new(Pulse.Zero, Pulse.Zero, Pulse.Zero);
        internal Affect At(long now) => new(Valence.At(now, 30), Arousal.At(now, ArousalMinutes), Control.At(now, 60));
        internal Mood Respond(long now, int valence, int arousal, int control, int sensitivity) =>
            new(Valence.Add(now, valence * sensitivity / 100, 30),
                Arousal.Add(now, arousal * sensitivity / 100, ArousalMinutes, 0),
                Control.Add(now, control * sensitivity / 100, 60));
    }

    // 直到主动撤回的投影也必须有结束点。撤回只停止相应的持续压力，不能给角色凭空添上一段好心情。
    private void EndFeeling(PluginTransactionContext ctx, int lane)
    {
        var state = ctx.States.Get(_inner);
        if (state.History.Length == 0 || state.History[lane].Until <= ctx.Now.Ticks) return;
        var history = state.History.ToArray();
        history[lane] = history[lane] with { Until = ctx.Now.Ticks };
        ctx.States.Set(_inner, state with { History = history });
    }

    // DM 先在结算根中核对本人真实结果。睡眠中只保留尚未感受的结果，不提前产生主观奖惩。
    private string HoldOutcome(PluginTransactionContext ctx, PersonalResult result)
    {
        var state = ReadInner(ctx);
        int lane = Array.FindIndex(_lanes, l => l.Port.Source == result.Item.Source && l.Port.Topic == result.Item.Topic);
        if (lane < 0 || state.Pending is not null) throw new InvalidOperationException("结果没有唯一的感知来源。");
        // 持有已核实做法的身份和收益凭据，不保留许可、来信或可能发送的正文。
        var step = new Step(result.Item.Option.Phrase, Identify(result.Item));
        // ObserveAttempt 已在同一根核验本人记录。开窗到决定间可能经过逻辑时间，练习间隔取后者。
        var decision = ctx.States.Get(_board).Entries[^1];
        var origin = ctx.States.Get(_watch).Current?.Origin;
        var pending = new Outcome(lane, step, result.Item.Option.Prepares, result.Succeeded, result.Attempted,
            origin?.Decided ?? decision.At, ctx.Now.Ticks, result.Item.Option.Estimate, TakeSettlement(ctx, lane, result),
            result.Voluntary, origin);
        ctx.States.Set(_inner, state with { Pending = pending });
        return ReceiptWords(pending);
    }

    // 开窗前先处理这次将真正交付的反馈。由原感知线路和原机会共同绑定，不能按字面相似度缓解需要。
    private Inner ReceiveOutcome(Inner state, long now)
    {
        if (state.Pending is not { } result) return state;
        // 本人放弃是对当时安排的修正。保留付出的时间与真实感受，不拿它更新成功率、负反馈或习惯。
        if (result.Voluntary)
        {
            var plans = state.Intentions!;
            var change = new LearningEvent(result.Origin?.Moment.Turn ?? state.Last!.Turn, result.Decided, result.Settled, result.Step.Phrase,
                "Interrupted", 0, 0, false);
            return state with { Pending = null, Intentions = plans with { Update = change, Trial = null, Received = null } };
        }
        var drives = state.Drives.ToArray();
        var history = state.History.ToArray();
        var before = Levels(state, now);
        var attributed = Attribute(state, result, now, before);
        int stake = 0;
        foreach (var link in _links[result.Lane].Where(l => l.Option == result.Option))
        {
            int i = link.Need;
            stake = Math.Max(stake, before[i].Strength * link.Weight / 100);
            if (!result.Success) continue;
            int relief = attributed?.Report.Need == before[i].Key ? attributed.Report.Relief : link.Relief;
            if (relief != 0) drives[i] = new(Math.Clamp(before[i].Internal - relief, 0, 100), now, 0);
        }

        // 保留旧策略的主题预期。长期学习只采用这个对象和做法的先验，避免陌生对象继承熟悉感。
        int sign = result.Success ? 1 : -1;
        var item = history[result.Lane];
        int expectation = 0;
        if (_profile.Planning is null)
        {
            expectation = item.Expectation.At(now, 45);
            history[result.Lane] = item with { Expectation = item.Expectation.Add(now, sign * (8 + stake / 10), 45) };
        }
        else if (result.Attempted && state.Intentions is { } intentions &&
            FindLesson(intentions, result.Step, now) is { } learned)
            expectation = Confidence(learned, now) - 50;
        // 越能预料到的结果，情感冲击越小。出乎意料的结果仍可能打破惯性。
        int surprise = 100 - Math.Clamp(sign * expectation, -35, 60);
        int pleasure = sign * (12 + stake / 3) * surprise / 100;
        int activation = ((result.Success ? 4 : 16) + stake / 6) * surprise / 100;
        // 操作得心应手仍可能失望。兑现偏差影响情绪，不改写客观的成败判定。
        if (attributed is { } gain)
        {
            var rule = DirectCriterion(result.Lane, result.Option)!;
            pleasure = gain.Benefit * (20 + stake / 4) / 100 + gain.Report.Surprise / 3 -
                EffortCost(rule, gain.Report.EffortTicks) / 2;
            activation += Math.Abs(gain.Report.Surprise) / 3;
        }
        var emotion = state.Emotion.Respond(now, pleasure, activation,
            sign * (20 + stake / 6) * surprise / 100, _profile.Reactivity);
        var received = state with { Drives = drives, History = history, Emotion = emotion, Pending = null };
        if (_profile.Planning is null) return received;
        return Learn(received, result, before, now, attributed);
    }

    // 只有入选的感觉改变本人状态。先汇总同一窗口的刺激，再一次性限幅，避免端口登记顺序变成个性。
    private string Attend(PluginTransactionContext ctx, Attention a, Selection selection, Candidate[] chosen)
    {
        if (selection.State is not { } state) return "";
        long now = ctx.Now.Ticks;
        state = CompareBenefit(state, chosen, now);
        state = Feel(state, chosen, now);
        var levels = Levels(state, now);
        var (lead, rival) = Compete(levels, state.Last, now);
        var affect = state.Emotion.At(now);
        string voice = InnerVoice(lead, rival, levels, affect, state.Last);
        var moment = new MindMoment(checked(a.Serial + 1), now, lead, rival, levels, affect, selection.Width,
            chosen.Select(c => c.Weight ?? throw new InvalidOperationException("焦点缺少评价依据。")).ToArray(), voice);
        ctx.States.Set(_inner, state with { Last = moment });
        return voice;
    }

    // 行动中也会产生情绪与熟悉感。保留行动发起时的 Last 和学习上下文。
    private Inner Feel(Inner state, Candidate[] chosen, long now)
    {
        var history = state.History.ToArray();
        int valence = 0, arousal = 0;
        foreach (var c in chosen)
        {
            var t = c.Trace;
            var known = history[c.Index];
            int familiar = known.Seen < 0 ? 0 : Fade(known.Familiarity, now - known.Seen, 10);
            int previousTone = known.Until > now ? known.Tone : 0;
            if (t.Shown < 0)
            {
                // 同等强度的持续不适仍是压力，却不会因每次看见而重复累加坏心情。
                int change = t.Tone - previousTone;
                valence += change / 2;
                arousal = Math.Max(arousal, Math.Abs(change) / 2 + Math.Max(0, t.Salience - 55 - familiar));
            }
            history[c.Index] = new(now, Math.Min(40, familiar + 12), t.Tone, t.Until, known.Expectation);
        }

        return state with
        {
            History = history,
            Emotion = state.Emotion.Respond(now, Math.Clamp(valence, -80, 80),
                Math.Min(arousal, 100), 0, _profile.Reactivity)
        };
    }

    // 本人的感受可以有矛盾，不能由此推出客观事实。话语不包含分数、内部标识、指令或未展示的机会。
    private string InnerVoice(string lead, string rival, NeedLevel[] levels, Affect feeling, MindMoment? last)
    {
        string Wish(string id) => _profile.Needs.Single(n => n.Key == id).Wish;
        string words = "";
        if (lead.Length > 0)
        {
            int strength = levels.Single(n => n.Key == lead).Strength;
            string emphasis = strength >= 80 ? "我迫切地想" : strength >= 50 ? "我很想" : "我有些想";
            if (last is { Lead.Length: > 0 } && last.Lead != lead) words = "我的心思有些变化。";
            words += emphasis + Wish(lead) + (rival.Length > 0 ? "，可我也想" + Wish(rival) + "，有些拿不定主意。" : "。");
        }
        words += feeling.Valence switch
        {
            <= -35 => "我心里挺不好受。", <= -12 => "我心里有点闷。",
            >= 35 => "我心里挺高兴。", >= 12 => "我觉得轻松了些。", _ => ""
        };
        if (feeling.Arousal >= NarrowAt)
            words += feeling.Valence > 10 ? "我有些激动，很难分神。" : "我有些紧绷，难以兼顾太多事。";
        words += feeling.Control switch
        {
            <= -18 => "我对自己能不能办好有点没底。", >= 18 => "我觉得自己还应付得来。", _ => ""
        };
        return words;
    }
}
