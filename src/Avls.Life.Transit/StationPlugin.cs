// ============================================================================
// 模块分层：Domain / Transit（Avls.Life.Transit）
// 文件职责：提供能被打断的候车过程。站台只能读本地下一班的开放时刻，没有出行或收费权限。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Activity;
using Avls.Life.Participation;

namespace Avls.Life.Transit;

/// <summary>角色留在原地等候开门，投少量注意，可以主动离开。抵达候车终点后仍需本人另选上车。</summary>
[Plugin("station")]
public sealed partial class StationPlugin : IAvlsPlugin
{
    private readonly ParticipationClock _waiting = new("station", interruptible: true);

    /// <summary>候车期间保持清醒并关注站台。打断后不预留位置。</summary>
    /// <value>候车从来不会直接生成一趟行程。</value>
    public ActionBinding WaitAction => _waiting.Bind("waitride", "station.wait",
        new("watch", 5, 10, Awake: true));

    /// <summary>只使用 Transit 投影的本地开放信息。</summary>
    /// <param name="b">声明候车操作及原键控制。</param>
    public void Configure(PluginBuilder b)
    {
        _waiting.Register(b);
        b.RequireState<BoardingSlot[]>("transit.platform");
        b.Grant("wait", "lc.activity", Access.Invoke);
    }

    private static BoardingSlot? Slot(PluginReadContext ctx, string target) =>
        ctx.States.Get<BoardingSlot[]>("transit.platform").SingleOrDefault(s => s.Target == target);

    [Transaction("wait", Description = "实际留在站台等待指定班次开放登车"), Export]
    private EffectResult Wait(PluginTransactionContext ctx, [Description("原车次")] string target,
        [Description("候车原尝试键")] long operationKey)
    {
        if (Slot(ctx, target) is not { } next || next.OpensAt <= ctx.Now.Ticks) return EffectResult.Declined;
        // 车辆按时开门，候车时钟不能因为本人失去注意而把这班车推迟。
        return _waiting.Begin(ctx, target, operationKey, TimeSpan.FromTicks(next.OpensAt - ctx.Now.Ticks),
            TimeSpan.FromTicks(next.OpensAt));
    }

    [Transaction("interrupt", Description = "结束本次候车，不影响车辆班表"), Export]
    private bool Interrupt(PluginTransactionContext ctx, [Description("原会话号")] string sessionId,
        [Description("候车原尝试键")] long operationKey) => _waiting.Interrupt(ctx, sessionId, operationKey);

    [Transaction("finish", Modes = Access.Predict)]
    private void Finish(PluginTransactionContext ctx) => _waiting.Finish(ctx, target =>
        Slot(ctx, target)?.OpensAt == ctx.Now.Ticks);
}
