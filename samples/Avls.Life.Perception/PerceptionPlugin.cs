// ============================================================================
// 模块分层：Domain / Plugin - 感知（Avls.Life.Perception）
// 文件职责：保存主观线索，向健康模块提供只读摘要，转发需要复核的感知。
// ============================================================================

using System.ComponentModel;
using System.Text;
using Avls.Framework;

namespace Avls.Life.Perception;

/// <summary>感知仅记录主观不适，并在通勤时向认知模块提交请求。</summary>
/// <param name="journey">为真时转发信号，否则只留存线索。</param>
[Plugin("perception")]
public sealed partial class PerceptionPlugin(bool journey = false) : IAvlsPlugin
{
    // 不共享健康对象或调用者的消息列表。每次读出和提交都经过自己的状态契约。
    private static readonly StateRef<List<string>> Signals = StateRef.Define<List<string>>("signals", []);

    /// <summary>授权健康插件写入线索和查询摘要，验收主体只读。</summary>
    /// <param name="builder">本插件的声明收集器。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Require("health");
        builder.Grant("record_symptom", "health", Access.Invoke);
        builder.Grant("latest", "health", Access.Query);
        builder.Grant("signals", "audit", Access.Query);
        if (journey)
        {
            builder.Require("cognition");
            builder.Grant("record_symptom", "events", Access.Execute);
        }
    }

    [Transaction("record_symptom", Modes = Access.Invoke | Access.Execute, Description = "登记不适或外部提示。")]
    [Export]
    private void Record(PluginTransactionContext ctx, [Description("主体能够感知的摘要")] string summary)
    {
        var list = ctx.States.Get(Signals);
        if (list.Count == 32) list.RemoveAt(0);
        list.Add(string.Concat(summary.EnumerateRunes().Take(64)));
        ctx.States.Set(Signals, list);
        if (journey) ctx.Invoke(new("cognition.create_request"), new { reason = summary });
    }

    [Query("latest", Description = "返回最近一次信号，无信号时返回 none。")]
    [Export]
    private string Latest(PluginQueryContext ctx) => ctx.States.Get(Signals).LastOrDefault() ?? "none";

    [Query("signals", Description = "按时间顺序检查信号。")]
    [Export]
    private List<string> ReadSignals(PluginQueryContext ctx) => ctx.States.Get(Signals);
}
