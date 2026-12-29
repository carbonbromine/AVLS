// ============================================================================
// 模块分层：Test / Mind 动态回顾（IntegrationTests）
// 文件职责：O01、O02 验证空档线索的来源限制、重放、撤回和时长不足，不授予执行动作的权限。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Mind.Framework;
using Avls.Life.Mind.Planning;

namespace IntegrationTests;

[Plugin("leisure")]
internal sealed partial class Leisure : IAvlsPlugin
{
    /// <summary>给测试者受限的更新入口，仅允许转交预先声明的线索契约。</summary>
    /// <param name="builder">当前空闲来源在装配期持有的能力声明器。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.RequireCommand<OfferEnvelope, OfferAck>("lc.mind.offer");
        builder.Grant("update", "tester", Access.Execute);
    }

    // 直接调用身份由框架建立，测试者不能在内容中替换授权来源。
    [Transaction("update", Modes = Access.Execute, Description = "交付已知的空闲和当前对象"), Export]
    private OfferAck Update(PluginTransactionContext ctx, [Description("当前线索")] Opportunity item) =>
        ctx.Invoke(new("lc.mind.offer"), new OfferEnvelope(item)).Result.ReadAs<OfferAck>();
}

internal static class OfferCases
{
    /// <summary>在真实手动时钟中从长时间静默恢复，检查版本和时限能否阻止旧线索重入。</summary>
    /// <param name="check">接收 O01、O02 结果及现场诊断的同步回调。</param>
    /// <returns>应用运行结束并完成资源回收的任务。</returns>
    public static async Task RunAsync(Action<string, bool, string> check)
    {
        // 1. 仅绑定一个对象，拒绝其他目标测试的结果不能泄露已知线索。
        var reasoning = PlanningReasoner.Single(["consider"], (_, _, text) => text);
        await using var app = AvlsApplication.CreateBuilder().UseManualClock().StartAt(TimeSpan.Zero)
            .AddPrincipal("tester").AddPlugin(new Leisure())
            .AddPlugin(new MindPlugin(reasoning, "tester", [],
                opportunities: [new("leisure", "草稿", TimeSpan.FromMinutes(5))])).Build();
        await app.StartAsync();
        var client = app.Client("tester");
        MindView View() => client.Query(new("lc.mind.inspect")).Result.ReadAs<MindView>();
        async Task<OfferAck> Post(Opportunity item)
        {
            var response = await client.ExecuteAsync(new("leisure.update"), new OfferEnvelope(item));
            if (response.Status != CallStatus.Committed || !response.HasResult)
                throw new InvalidOperationException($"空闲线索未提交，版本 {item.Version}，状态 {response.Status}。");
            return response.Result.ReadAs<OfferAck>();
        }
        // 2. 先让应用独处两小时，确认在没有已知条件时不产生预约。
        await IntegrationCases.At(app, TimeSpan.FromMinutes(120).Ticks);
        bool idle = View() is { Pending: 0, Turns: 0, WakeAt: null };
        var input = new Opportunity(1, "草稿", "画小样", 12, 20, TimeSpan.FromMinutes(150).Ticks, true);
        var denied = await Post(input with { Subject = "未绑定对象" });
        var first = await Post(input);
        var conflict = await Post(input with { Minutes = 3 });
        var duplicate = await Post(input);
        var scheduled = View();
        await IntegrationCases.At(app, TimeSpan.FromMinutes(125).Ticks);
        var result = View();
        check("O01", idle && denied.Status == "Denied" && first.Status == "Accepted" && duplicate == first &&
            conflict.Status == "Conflict" && scheduled.Pending == 1 && scheduled.WakeAt == TimeSpan.FromMinutes(125).Ticks
            && result.Turns == 1 && result.LastConclusion.Contains("画小样"),
            $"静默 120 分钟后登记线索，125 分钟时产生问题「{result.LastConclusion}」，重放未重复开题。");
        // 3. 已完成的回顾重放不得开题。用更高版本撤回新候选，再验证窗口容量。
        var again = await Post(input);
        var second = await Post(input with { Version = 2 });
        var cancel = await Post(input with { Version = 3, Active = false });
        var stale = await Post(input with { Version = 2 });
        var shortWindow = await Post(input with { Version = 4, Until = TimeSpan.FromMinutes(135).Ticks });
        await IntegrationCases.At(app, TimeSpan.FromHours(5).Ticks);
        check("O02", again == first && second.Status == "Accepted" && cancel.Status == "Withdrawn" &&
            stale.Status == "Stale" && shortWindow.Status == "NoWindow" && View() is { Turns: 1, WakeAt: null },
            $"撤回 {cancel.Status}，旧版本 {stale.Status}，剩余时长不足 {shortWindow.Status}，无多余唤醒。");
    }
}
