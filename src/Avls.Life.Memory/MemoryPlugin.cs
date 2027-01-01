// ============================================================================
// 模块分层：Domain / Memory（Avls.Life.Memory）
// 文件职责：按注意经历维护情景记忆与版本水位，在同根完成历史联想和长期巩固。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Mind;

namespace Avls.Life.Memory;

/// <summary>独立的单角色记忆，仅向 Mind 提供有限的近期经历与长期印象。</summary>
/// <remarks>没有世界读权。重复展示不刷新年龄，主动回忆允许跨主题。遗忘在下次联想时结算。</remarks>
[Plugin("lc.memory")]
public sealed partial class MemoryPlugin : IAvlsPlugin
{
    // 单槽至多三十二条短经历。即使用最坏的中文转义，大小仍在单值限额内。
    private readonly StateRef<Experience[]> _past = StateRef.Define<Experience[]>("past", []);

    // 只保留每条感知线路和自身反馈的版本上界。即使短期记录已经淘汰，也不能靠反复开窗复活。
    private sealed record Seen(string Source, string Topic, long Version);
    private readonly StateRef<Seen[]> _seen = StateRef.Define<Seen[]>("seen", []);
    private readonly StateRef<LastingImpression[]> _long = StateRef.Define<LastingImpression[]>("lasting", []);

    /// <summary>只授予认知所有者调用权，禁止模型直接搜索或改写。</summary>
    /// <param name="builder">当前记忆实例的声明作用域。</param>
    public void Configure(PluginBuilder builder) => builder.Grant("associate", "lc.mind", Access.Invoke);

    // 自身反馈可能同名。不同提供者的同名行动不能互相增强，也不能提供同一条联想依据。
    private static bool SameContent(Experience left, Experience right) =>
        left.Source == right.Source && left.Topic == right.Topic && left.Text == right.Text && left.Result == right.Result;

    private static long Minutes(Experience e, long now) => (now - e.At) / TimeSpan.TicksPerMinute;

    // 只检索已存原文。感受按原线路，个人结果再按当时的具体做法区分，完全没有命中也不拿无关经历凑数。
    private static bool Matches(Experience e, RecallSubject? subject) => subject is null ||
        (e.Result is { } result ? result.Source == subject.Source && result.Topic == subject.Topic &&
            result.Phrase == subject.Phrase : e.Source == subject.Source && e.Topic == subject.Topic);

    [Transaction("associate", Description = "唤回相关旧经历并记住新近关注的内容"), Export]
    private Recollection Associate(PluginTransactionContext ctx,
        [Description("本轮进入焦点的体验")] Experience[] present, [Description("是否主动跨主题回忆")] bool deliberate,
        [Description("限定本次回想的来源、主题及原做法")] RecallSubject? subject)
    {
        long now = ctx.Now.Ticks;
        if (subject is not null && !deliberate) throw new InvalidOperationException("仅主动回想可指定主题。");
        if (present.Length > 5 || present.Any(e => e.At > now || e.At < 0 || e.Version <= 0 ||
            e.Salience is < 1 or > 100 || e.Source.Length > 64 || e.Topic.Length > 48 || e.Text.Length > 160))
            throw new InvalidOperationException("记忆输入超出感知协议。");

        // 1. 短期保留一小时加显著度对应的小时数。两个时间尺度都只在真实注意新证据时更新。
        var live = ctx.States.Get(_past).Where(e => Minutes(e, now) < 60L * (1 + e.Salience)).ToList();
        var marks = ctx.States.Get(_seen).ToList();
        var learned = ctx.States.Get(_long).Where(e => Alive(e, now)).ToList();
        List<Experience> fresh = [];
        foreach (var e in present)
        {
            int index = marks.FindIndex(m => m.Source == e.Source && m.Topic == e.Topic);
            if (index >= 0 && marks[index].Version >= e.Version) continue;
            var mark = new Seen(e.Source, e.Topic, e.Version);
            if (index < 0) marks.Add(mark);
            else marks[index] = mark;
            fresh.Add(e);
            Consolidate(learned, live, e);
        }
        // 水位按来源和主题长期去重。即使近期经历已淘汰，个人线路及本人反馈仍须各留一个位置。
        if (marks.Count > SensePort.MaxPerMind + 1)
            throw new InvalidOperationException("记忆来源多于感知线路与自身反馈之和。");

        // 2. 新近学到的事实不能立即作为往事被捞回来。长期回忆另占一个位置，不重复短期原文。
        bool Related(Experience e) => present.Any(p => e.Source == p.Source && e.Topic == p.Topic);
        var retained = Retain(learned.Where(e => Alive(e, now)).ToList(), now);
        var distant = Retrieve(retained, present, deliberate, now, subject);
        if (distant is not null)
            retained[Array.IndexOf(retained, distant)] = distant with { RecalledAt = now };
        // 已转入长期检索的材料不能从短期列表绕过展示间隔。同一条经历只占一个位置。
        var recall = live.Where(e => Matches(e, subject) && (deliberate || Related(e)) && !present.Any(p => SameContent(p, e)) &&
                !retained.Any(entry => SameContent(entry.First, e) &&
                    (entry.RecalledAt == now || now - entry.LastAt >= TimeSpan.TicksPerDay)))
            .OrderByDescending(e => subject is not null && e.Result is not null)
            .ThenByDescending(e => e.Salience - Minutes(e, now) / 5 + (Related(e) ? 35 : 0))
            .ThenByDescending(e => e.At).ThenByDescending(e => e.Version)
            .ThenBy(e => e.Source, StringComparer.Ordinal).ThenBy(e => e.Topic, StringComparer.Ordinal)
            .DistinctBy(e => (e.Source, e.Topic, e.Text)).Take(2).ToArray();

        // 3. 记忆与本轮窗口属于同一个事务根。预读、从模型重试和只读查询均不会再次强化经历。
        ctx.States.Set(_past, live.Concat(fresh.Where(e => Minutes(e, now) < 60L * (1 + e.Salience)))
            .TakeLast(32).ToArray());
        ctx.States.Set(_seen, marks.ToArray());
        ctx.States.Set(_long, retained);
        return new(recall, distant);
    }
}
