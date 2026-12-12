// ============================================================================
// 模块分层：Domain / Plugin - LC 因果记录（Avls.LifeCore）
// 文件职责：记录直接调用者和前因。事务草稿回滚时编号与记录同时撤销，不参与人物记忆召回。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.LifeModel;

namespace Avls.LifeCore;

/// <summary>审计用的有界事务日志。已发布的批次由应用在每个内核边界收集。</summary>
/// <remarks>只保留最后一个有记录的根，最多四十八条。应用每步收取一次，若读取过慢必须报告缺口。</remarks>
/// <param name="writers">有权陈述本域事实的插件名，不能包含模型主体。</param>
[Plugin("trace")]
public sealed partial class Chronicle(IEnumerable<string> writers) : IAvlsPlugin
{
    private readonly string[] _writers = writers.Distinct(StringComparer.Ordinal).ToArray();
    private readonly StateRef<long> _cursor = StateRef.Define("cursor", 0L);
    private readonly StateRef<List<Entry>> _entries = StateRef.Define("window", new List<Entry>());

    /// <summary>限定追加者和唯一读取端。</summary>
    /// <param name="builder">本实例的声明器。</param>
    public void Configure(PluginBuilder builder)
    {
        foreach (var writer in _writers) builder.Grant("add", writer, Access.Invoke);
        builder.Grant("personal", "life", Access.Invoke);
        builder.Grant("since", "audit", Access.Query);
    }

    [Transaction("add", Description = "添加当前插件所能证明的事实。"), Export]
    private long Add(PluginTransactionContext ctx,
        [Description("受影响的人物")] string actor, [Description("事件类别")] string kind,
        [Description("发生的变化")] string detail, [Description("引用的前因")] long[] parents) =>
        Append(ctx, actor, kind, detail, parents, 0);

    // 业务插件可以举证本域事实，只有核心能把记忆簿刚返回的编号与当次感知或判断绑定。
    [Transaction("personal", Description = "关联本人的记忆和产生它的感知或判断。"), Export]
    private long Personal(PluginTransactionContext ctx, [Description("当事人")] string actor,
        [Description("感知或判断")] string kind, [Description("本人表述")] string detail,
        [Description("来源事件")] long parent, [Description("个人记忆序号")] long memoryId)
    {
        if (memoryId <= 0 || kind is not ("perceived" or "belief"))
            throw new InvalidOperationException("个人记忆必须对应一次感知或判断。");
        return Append(ctx, actor, kind, detail, [parent], memoryId);
    }

    private long Append(PluginTransactionContext ctx, string actor, string kind, string detail, long[] parents, long memoryId)
    {
        // 前后游标相同表示本根第一次追加。避免每条新记录都反复编解码旧事务的大块历史。
        long cursor = ctx.States.Get(_cursor);
        var log = cursor == ctx.States.GetBefore(_cursor) ? [] : ctx.States.Get(_entries);
        long next = checked(cursor + 1);
        if (parents.Length > 16 || parents.Any(id => id < 0 || id >= next) ||
            actor.Length > 16 || kind.Length > 48 || detail.Length > 144)
            throw new InvalidOperationException("因果引用必须指向过去，记录不能超过审计窗口的单条限制。");

        var fact = new Evidence(actor, kind, detail, parents.Where(id => id > 0).Distinct().ToArray());
        log.Add(new(next, ctx.Now.Ticks, ctx.Caller, fact, memoryId));
        if (log.Count > 48) throw new InvalidOperationException("单根审计上限为四十八条。");
        ctx.States.Set(_cursor, next);
        ctx.States.Set(_entries, log);
        return next;
    }

    [Query("since", Description = "读取上次已接收序号之后的记录，接收端必须检查连续性。"), Export]
    private Entry[] Since(PluginQueryContext ctx, [Description("上次接收的序号")] long after) =>
        ctx.States.Get(_cursor) == after ? [] : ctx.States.Get(_entries).Where(x => x.Id > after).ToArray();
}
