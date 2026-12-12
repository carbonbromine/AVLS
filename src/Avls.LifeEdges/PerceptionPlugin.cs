// ============================================================================
// 模块分层：Domain / Plugin - LC 边缘感知（Avls.LifeEdges）
// 文件职责：按睡眠、工作占用和敏感度筛选信号，依据有限证据生成中文体验，不生成归因。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.LifeModel;

namespace Avls.LifeEdges;

/// <summary>感知是纯投影。没有体温计读数就不可能凭身体刺激得到精确温度。</summary>
[Plugin("perception")]
public sealed partial class PerceptionPlugin : IAvlsPlugin
{
    /// <summary>仅允许生命核心在接收刺激时请求翻译。</summary>
    /// <param name="builder">当前插件的声明作用域。</param>
    public void Configure(PluginBuilder builder) => builder.Grant("interpret", "life", Access.Query);

    [Query("interpret", Description = "按人物当下的注意门槛解释刺激，未注意时返回空。"), Export]
    private Observation? Interpret(PluginQueryContext ctx, [Description("刺激提供者")] string source,
        [Description("已知证据")] Signal signal, [Description("是否专注工作")] bool busy,
        [Description("是否正在睡眠")] bool sleeping, [Description("个人倾向")] Traits traits)
    {
        if (signal.Strength is < 0 or > 100) throw new InvalidOperationException("刺激强度超出范围。");
        // 来源取自核心已绑定的提供者。先核对陈述权，低强度不能掩盖跨领域伪报。
        string text = Describe(source, signal);
        int threshold = (busy ? 42 : 24) - traits.Sensitivity / 5;
        if ((sleeping && signal.Kind != "slept") || signal.Strength < threshold) return null;
        return new(ctx.Now.Ticks, source, signal, text);
    }

    // 一条描述只翻译一条有出处的刺激。如何解释、是否生病和希望做什么，都留给人物。
    private static string Describe(string source, Signal s) => (source, s.Kind) switch
    {
        ("body", "dry") => s.Strength >= 60 ? "嗓子干得难受。" : "喉咙有些干。",
        ("world", "drink") => "喝了水，嗓子舒服些了。",
        ("body", "chill") => "身上一阵阵发冷。",
        ("body", "ache") => "肩背发酸，还是不太舒服。",
        ("body", "better") => "身上的不适缓和了。",
        ("world", "warm") => $"穿上了{s.Subject}。",
        ("body", "hungry") => "有些饿了。",
        ("world", "meal") => $"吃了{s.Subject}。",
        ("world", "provisions") => FormattableString.Invariant($"支付 {s.Value / 100m:F2} 元，四份餐食已经送到家里。"),
        ("body", "tired") => "眼皮越来越沉了。",
        ("body", "slept") => "睡了一觉，醒来了。",
        ("body", "rested") => "放下手头的事歇了一会儿。",
        ("world", "relaxed") => $"花了些时间{s.Subject}，心情轻松了些。",
        ("notes", "sighting") => $"在河边认出了{s.Subject}，记下了素材，回家可以整理。",
        ("notes", "glimpse") => "看了一阵，没能辨认出今天的鸟。",
        ("notes", "page") => $"整理好了第 {s.Value} 页手记，记的是{s.Subject}。",
        ("notes", "sketch") => $"{s.Subject}的线稿勾好了，还差上色。",
        ("notes", "card") => $"画完第 {s.Value} 张图卡了，这张画的是{s.Subject}。",
        ("notes", "viewcard") => $"{s.Where}给我看了一张{s.Subject}图卡。",
        ("notes", "sharedcard") => $"我把画好的{s.Subject}图卡给{s.Where}看了。",
        ("work", "mistake") when s.Value > 1 => $"刚核对过，已经连续有 {s.Value} 行数字看错了。",
        ("work", "mistake") => "核对时发现有一行数字看错了。",
        ("work", "paid") => FormattableString.Invariant($"这批数据核对完了，到账 {s.Value / 100m:F2} 元。"),
        ("work", "done") => "这批数据核对完了。",
        ("world", "arrive") => s.Topic == "home" ? "到家了。" : $"到了{s.Subject}。",
        ("world", "miss") => $"在{ContainerNames.Display(s.Where)}没找到{s.Subject}。",
        ("world", "found") => $"在{ContainerNames.Display(s.Where)}找到了{s.Subject}。",
        ("world", "take") => $"把{s.Subject}拿在手里了。",
        ("world", "put" or "stored") => $"把{s.Subject}放进了{s.Where}。",
        ("world", "borrow" or "shared") => $"从{s.Where}借到了{s.Subject}。",
        ("world", "timeout") => $"等了好一阵，没收到借用{s.Subject}的答复。",
        ("world", "loan") => $"把{s.Subject}借给了{s.Where}。",
        ("world", "returned") when s.Where == "公共柜" => $"把{s.Subject}放回了公共柜。",
        ("world", "returned") => $"把{s.Subject}还给了{s.Where}。",
        ("world", "received") => $"{s.Where}把{s.Subject}还给我了。",
        ("world", "request") => $"{s.Where}问我能不能借用{s.Subject}。",
        ("world", "asked") => $"向{s.Where}询问能否借用{s.Subject}。",
        ("world", "refused") => $"{s.Where}这次没能借给我{s.Subject}。",
        ("world", "handoff") => $"{s.Where}愿意借我{s.Subject}，但我的背包装不下。",
        ("world", "declined") => $"婉拒了{s.Where}的借用请求。",
        ("body", "wait") => "等了一会儿。",
        ("world", "purchase") => FormattableString.Invariant($"支付 {s.Value / 100m:F2} 元，买的{s.Subject}装进了背包。"),
        ("world", "short") => "结账时发现钱不够。",
        ("world", "soldout") => $"店里陈列{s.Subject}的货架空了。",
        ("world", "full") => "背包没有空位了。",
        ("world", "gone") => $"现在取不到{s.Subject}了。",
        ("world", "broken") => $"{s.Subject}没能正常使用。",
        ("world", "reading") => FormattableString.Invariant($"{s.Subject}显示 {s.Value / 10m:F1} ℃。"),
        (_, "unavailable") => "刚才的尝试没能完成。",
        (_, "activity") => $"完成了{s.Subject}。",
        _ => throw new InvalidOperationException($"{source} 无权提供刺激 {s.Kind} 或未登记其主观表达。")
    };
}
