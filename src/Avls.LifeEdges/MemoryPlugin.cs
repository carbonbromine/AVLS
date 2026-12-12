// ============================================================================
// 模块分层：Domain / Plugin - LC 边缘记忆（Avls.LifeEdges）
// 文件职责：每人维护有限经历流、个人前情和可追溯的印象，区分亲历与模型自己的推测。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.LifeModel;

namespace Avls.LifeEdges;

/// <summary>个人记忆簿。只接收感知和信念，不允许直接读取世界、工作、病程或因果日志。</summary>
/// <remarks>在各自的状态槽内裁剪，召回不写状态。不同人物可能记得同一件事的不同侧面。</remarks>
/// <param name="background">各人物自己知道的前情。</param>
/// <param name="start">导入前情的逻辑时刻，不虚构事情实际发生的时间。</param>
[Plugin("memory")]
public sealed partial class MemoryPlugin(IReadOnlyDictionary<string, Backstory[]> background, TimeSpan start) : IAvlsPlugin
{
    private readonly Dictionary<string, StateRef<Diary>> _books = background.ToDictionary(p => p.Key,
        p => StateRef.Define(p.Key, Diary.Open(p.Value, start.Ticks)));

    /// <summary>每人一份独立记忆；审计端只能读，人物经核心获得筛选后的部分。</summary>
    /// <param name="builder">装配期声明入口。</param>
    public void Configure(PluginBuilder builder)
    {
        foreach (var state in _books.Values) builder.RegisterState(state);
        builder.Grant("remember", "life", Access.Invoke);
        builder.Grant("believe", "life", Access.Invoke);
        builder.Grant("recall", "life", Access.Query);
        builder.Grant("inspect", "audit", Access.Query);
    }

    [Transaction("remember", Description = "把一次已通过感知门槛的经历写入个人记忆。"), Export]
    private long Remember(PluginTransactionContext ctx, [Description("当事人")] string actor,
        [Description("个人观察")] Observation view)
    {
        var state = _books[actor];
        var prior = ctx.States.Get(state);
        ctx.States.Set(state, prior.Experience(view));
        // 一次感知先写入亲历，也可能再形成一条印象。给调用方的是亲历序号，不能误指向印象。
        return checked(prior.Serial + 1);
    }

    [Transaction("believe", Description = "记录可错的个人判断，不能改写世界或替代经历。"), Export]
    private long Believe(PluginTransactionContext ctx, [Description("当事人")] string actor,
        [Description("当下目标")] string topic, [Description("本人想法")] string text)
    {
        var state = _books[actor];
        var next = ctx.States.Get(state).Add(ctx.Now.Ticks, MemoryKind.Belief, topic, "belief", text, 28, []);
        ctx.States.Set(state, next);
        return next.Serial;
    }

    [Query("recall", Description = "按当事人已接触的情境选取部分个人记忆。"), Export]
    private Memory[] Recall(PluginQueryContext ctx, [Description("当事人")] string actor,
        [Description("已经知道的线索")] string[] cues) => ctx.States.Get(_books[actor]).Recall(ctx.Now.Ticks, cues);

    [Query("inspect", Description = "核对保留中的经历和来源。"), Export]
    private Memory[] Inspect(PluginQueryContext ctx, [Description("当事人")] string actor) =>
        ctx.States.Get(_books[actor]).Entries;
}
