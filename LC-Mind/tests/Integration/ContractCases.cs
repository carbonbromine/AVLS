// ============================================================================
// 模块分层：Test / Mind 行为契约（IntegrationTests）
// 文件职责：在真实活动插件核实审批重放与冲突，在错误提供方核实请求类型的装配期拒绝。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Activity;
using Avls.Life.Mind.Framework;
using Avls.Life.Mind.Planning;

namespace IntegrationTests;

/// <remarks>活动契约反例使用独立应用实例，不写入既有十九项回放的结果集。</remarks>
public sealed partial class IntegrationCases
{
    /// <summary>向真实行为层提交一次写作许可，重放后分别更换许可和意图，读取最终状态。</summary>
    /// <returns>两次意图编号、首次接纳与三次后续请求的回执，以及最后一份监督投影。</returns>
    /// <exception cref="InvalidOperationException">感知未接纳、逻辑时间推进失败或框架未返回预期的查询和命令结果。</exception>
    public static async Task<(long FirstIntent, Receipt First, Receipt Replay, Receipt Changed,
        long NextIntent, Receipt Overlap, MindView Final)> ObserveActivityConflictsAsync()
    {
        // 1. 分别在零秒、两秒注入独立脉冲。发生时刻与序号一起推进，避免后一次被合并。
        await using var app = await Start(withWork: true);
        async Task<long> Identify(long sequence)
        {
            long now = (sequence - 1) * 2 * Second;
            var input = new SenseEnvelope("draft", new(sequence, sequence, now, 60 * Second, 80, "Pulse"));
            var ack = await Run<SenseAck>(app, "sensor.push", input);
            if (ack.Status != "Applied") throw new InvalidOperationException($"草稿脉冲 {sequence} 投递失败 {ack.Status}");
            await At(app, now + 2 * Second);
            return Read<IntentView>(app, "decider.inspect").TurnId;
        }

        Task<Receipt> Approve(long turnId, string decisionRef = "license") =>
            Run<Receipt>(app, "decider.approve", new { turnId, decisionRef });

        // 2. 原意图成功后先完整重放，再只改许可引用，区分幂等重放与同号异参。
        long firstIntent = await Identify(1);
        var first = await Approve(firstIntent);
        var replay = await Approve(firstIntent);
        var changed = await Approve(firstIntent, "other");

        // 3. 保持首个活动运行，生成新的待审意图，检查拒绝后哪一份活动和意图仍可见。
        long nextIntent = await Identify(2);
        var overlap = await Approve(nextIntent);
        return (firstIntent, first, replay, changed, nextIntent, overlap, Read<MindView>(app));
    }

    /// <summary>仅执行装配，提供名称和权限都正确、提交请求却为整数的替身。</summary>
    /// <returns>若框架未拒绝装配，释放意外建成的宿主后完成，由调用方判为失败。</returns>
    /// <exception cref="InvalidOperationException">装配器发现提交能力的请求类型不符合 Mind 所需契约。</exception>
    public static async Task BuildIncompatibleActivityAsync()
    {
        // 1. 保持来源、决定方、动作映射及状态查询有效，只替换提交请求的形状。
        var reasoner = PlanningReasoner.Single(["observe"], (_, _, _) => "write");
        var mind = new MindPlugin(reasoner, "tester",
            [new(new("sensor", "draft", "report"), "observe", TimeSpan.FromSeconds(1))],
            new("decider", "report", "write", "write"));

        // 2. 不启动应用、不执行命令，确保拒绝发生在能力装配时。
        await using var app = AvlsApplication.CreateBuilder().UseManualClock().StartAt(TimeSpan.Zero)
            .AddPrincipal("tester").AddPlugin(new Sensor()).AddPlugin(new Decider())
            .AddPlugin(mind).AddPlugin(new IncompatibleActivity()).Build();
    }
}

// 只在错误装配场景替换提供方。两个处理器都不应有机会运行。
[Plugin("lc.activity", Version = "1.0")]
internal sealed partial class IncompatibleActivity : IAvlsPlugin
{
    /// <summary>按原调用模式授权，排除因缺失权限而拒绝装配的情况。</summary>
    /// <param name="builder">框架分配给当前活动替身的装配期声明器。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Grant("submit", "lc.mind", Access.Invoke);
        builder.Grant("status", "lc.mind", Access.Query);
    }

    // 请求保留同名字段，但把结构化的请求改成整数。处理器异常和期望的装配异常必须能区分。
    [Transaction("submit", Description = "提交请求类型不兼容"), Export]
    private Receipt Submit(PluginTransactionContext ctx, [Description("整数请求")] int request) =>
        throw new NotSupportedException("不兼容的提交不应进入执行阶段。");

    [Query("status", Description = "查询活动进度"), Export]
    private Progress Status(PluginQueryContext ctx, [Description("活动编号")] long activityId) =>
        throw new NotSupportedException("错误的装配不应进入查询阶段。");
}
