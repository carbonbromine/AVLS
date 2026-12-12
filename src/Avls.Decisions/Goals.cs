// ============================================================================
// 模块分层：Adapter - 人物动机（Avls.Decisions）
// 文件职责：从个人经历和倾向提出带优先级的需要，不选择具体物品，不读取模拟真值或匹配中文旁白。
// ============================================================================

using Avls.LifeModel;

namespace Avls.Decisions;

// 所有判断只使用自己收到的视角。信念或反思可以改变偏好，不得单靠它们证明某个动作已成功。
internal sealed class Situation(Perspective view)
{
    internal readonly Perspective View = view;
    internal readonly Traits Traits = view.Self.Card.Traits;
    internal readonly TimeSpan Time = TimeSpan.FromTicks(view.At);

    internal long Last(string kind, string? topic = null) => View.Observations
        .Where(x => x.Signal.Kind == kind && (topic is null || x.Signal.Topic == topic)).Select(x => x.At)
        .Concat(View.Memories.Where(m => m.Kind == MemoryKind.Episode && m.Event == kind &&
            (topic is null || m.Topic == topic)).Select(m => m.At)).DefaultIfEmpty(-1).Max();

    internal bool Recent(string kind, int minutes, string? topic = null) =>
        Last(kind, topic) is >= 0 and var at && View.At - at < minutes * TimeSpan.TicksPerMinute;

    // 只把亲自发现的故障或搜寻结果关联到对应对象。一支坏仪器不能排除另一支的使用机会。
    internal bool Experienced(string kind, string reference, int minutes, string? where = null) =>
        View.Observations.Any(o => o.Signal.Kind == kind && o.Signal.Reference == reference &&
            (where is null || o.Signal.Where == where) && View.At - o.At < minutes * TimeSpan.TicksPerMinute) ||
        View.Memories.Any(m => m.Kind == MemoryKind.Episode && m.Event == kind && m.Reference == reference &&
            (where is null || m.Where == where) && View.At - m.At < minutes * TimeSpan.TicksPerMinute);

    internal bool Available(string purpose) => View.Scene.Items.Any(i =>
        i.Purpose == purpose && !Experienced("broken", i.Id, 180));

    internal bool Feels(string topic) => View.Needs.Any(n => n.Signal.Topic == topic);
    internal bool IllAtEase() => Feels("health");
    internal bool Checked() => Recent("reading", 180) && Last("reading") > Last("chill");

    internal bool WaitingForReply() => Recent("asked", 15) &&
        Last("asked") > Math.Max(Math.Max(Last("borrow"), Last("handoff")), Math.Max(Last("refused"), Last("timeout")));

    internal bool CompletedToday()
    {
        long last = Math.Max(Last("paid"), Last("done"));
        return last >= 0 && TimeSpan.FromTicks(last).Days == Time.Days;
    }
}

internal sealed record Goal(string Purpose, int Value, string Belief = "");

// 优先级代表主观意愿，可同时成立。路径成本、当前地点与真实行动目录会改变最后胜出的目标。
internal sealed class Goals(Situation s)
{
    internal IEnumerable<Goal> Current()
    {
        var view = s.View;
        var traits = s.Traits;
        int hour = s.Time.Hours;
        bool cold = s.IllAtEase();
        bool checkedRecently = s.Checked();
        bool off = !OfficeHours.CanWork(s.Time) || s.CompletedToday();
        bool late = hour is < 6 or >= 22 || (hour >= 21 && s.Feels("sleep"));
        bool wantsRest = cold && (checkedRecently || traits.Sensitivity >= 46);
        bool repeated = view.Memories.Any(m => m.Kind == MemoryKind.Reflection && m.Event == "accuracy"
            && view.At - m.At <= 30 * TimeSpan.TicksPerMinute);
        bool tiredYesterday = view.Memories.Any(m => m.Kind == MemoryKind.Background && m.Topic == "sleep")
            && s.Last("slept") < 0 && s.Time.Days == 0;

        yield return new("reply", 185);
        yield return new("rest", 29);
        if (s.WaitingForReply()) yield return new("wait", 156, "等等对方的答复吧。");
        if (late) yield return new("sleep", 159, "今天就到这儿，想好好睡一觉。");
        if (s.Feels("hydrate"))
            yield return new("hydrate", 143, tiredYesterday && s.Recent("mistake", 15)
                ? "会不会是昨夜睡得太晚了？先喝点水。" : "嗓子有点干，想喝口水。");
        if (s.Feels("food")) yield return new("food", 117, "想先吃点东西。");
        if (!cold && view.Offers.Any(o => o.Purpose == "share") && traits.Sociability + view.Self.Trust >= 100)
            yield return new("share", 43 + traits.Sociability / 2, "正好碰上了，想给对方看看我画的鸟。");

        if (cold)
        {
            if (!view.Scene.Items.Any(i => i.Container == "worn"))
                yield return new("warm", 147, "先让自己暖和一点。");
            if (!checkedRecently)
                yield return new("measure", 101 + traits.Sensitivity / 3,
                    "怎么越来越不舒服了？可能是生病了，想确认一下。");
            if (wantsRest)
            {
                yield return new("home", 88, "想回家缓一缓。");
                yield return new("rest", view.Scene.Place == "home" ? 95 : 53);
            }
        }

        if (repeated && !s.Recent("rested", 30) && !s.Recent("drink", 10))
            yield return new("rest", 55 + view.Self.Stress, "我好像有点走神，缓一会儿再继续。");
        if (!off && !wantsRest)
            yield return new("work", 48 + traits.Diligence / 3, "把手头的任务往前推一点。");
        if (off && hour >= 8)
        {
            yield return new("home", 61);
            long visit = Math.Max(s.Last("page"), Math.Max(s.Last("sighting"), s.Last("glimpse")));
            if (s.Last("sighting") > s.Last("page") || view.Offers.Any(o => o.Purpose == "edit"))
                yield return new("edit", 108, "趁还记得，把观察整理一下。");
            else if (!cold && traits.Openness >= 45 && hour < 19 && visit < s.Time.Days * TimeSpan.TicksPerDay)
                yield return new("nature", 90 + traits.Openness / 3, "去看看河边今天有什么鸟。");
            if (!cold && traits.Openness >= 40 && hour < 21 && view.Offers.Any(o => o.Purpose == "draw"))
                yield return new("draw", 81 + traits.Openness / 4, "想接着画我的那张鸟图。");
            if (!cold && hour < 21 && !s.Recent("relaxed", 240))
                yield return new("leisure", 71 + traits.Openness / 4, "想换换心情。");
        }
        if (view.Self.Stress >= 55 && !s.Recent("relaxed", 90))
            yield return new("leisure", 40 + view.Self.Stress, "换个环境也许会好一点。");
    }
}
