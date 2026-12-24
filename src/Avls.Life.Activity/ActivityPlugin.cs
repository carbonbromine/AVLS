// ============================================================================
// 模块分层：Domain / Plugin Layer - Activity（Avls.Life.Activity）
// 文件职责：仅声明 lc.activity 的受限能力、共享读权与生命周期，业务效果由目标命令决定。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;

namespace Avls.Life.Activity;

/// <summary>向本角色公开的事实白名单。会话通知由动作配置自动登记。</summary>
/// <param name="Provider">拥有 evidence 状态的提供方。</param>
/// <param name="Facts">本角色可见的事实名称集合。</param>
public sealed record FactSource(string Provider, string[] Facts);

/// <summary>单角色活动插件，拥有编排、尝试与资源账，业务插件拥有各自的订单和进度。</summary>
/// <remarks>安装时只保存只读装配信息。所有运行数据均由 Framework 状态隔离，调度沿用同一事务根与逻辑时钟。</remarks>
[Plugin("lc.activity", Version = "1.0")]
public sealed partial class ActivityPlugin : IAvlsPlugin
{
    private readonly Engine _engine;

    /// <summary>建立一个独立的单角色活动目录。</summary>
    /// <param name="controllers">允许提交、控制和查询自身安排的插件名。</param>
    /// <param name="authority">拥有 decisions 状态和 claim 命令的决定提供者。</param>
    /// <param name="health">拥有 capacity 状态的容量提供者。</param>
    /// <param name="actions">已绑定的唯一动作清单。</param>
    /// <param name="sources">可选的事实来源白名单。</param>
    /// <exception cref="ArgumentException">控制者为空、名称重复或事实清单不合法。</exception>
    public ActivityPlugin(string[] controllers, string authority, string health, ActionBinding[] actions,
        FactSource[]? sources = null) => _engine = new(controllers, authority, health, actions, sources ?? []);

    /// <summary>装配一位受信观察者。旧构造器不注册反馈状态或演化回调。</summary>
    /// <param name="controllers">拥有本角色编排权限的插件。</param>
    /// <param name="authority">决定提供者。</param>
    /// <param name="health">身体容量提供者。</param>
    /// <param name="actions">已绑定的唯一动作清单。</param>
    /// <param name="sources">可选的可见事实来源。</param>
    /// <param name="feedback">受信读者与可观察动作的白名单。</param>
    /// <exception cref="ArgumentException">装配清单、读者或动作键不合法。</exception>
    public ActivityPlugin(string[] controllers, string authority, string health, ActionBinding[] actions,
        FactSource[]? sources, FeedbackAccess feedback) =>
        _engine = new(controllers, authority, health, actions, sources ?? [], feedback);

    /// <summary>绑定依赖和最小授权，安装实例内的状态、时间协调和最终约束。</summary>
    /// <param name="builder">框架授予当前插件的声明作用域。</param>
    /// <exception cref="InvalidOperationException">声明期已结束或契约不受支持。</exception>
    public void Configure(PluginBuilder builder) => _engine.Configure(builder);

    [Transaction("submit", Description = "提交一个已授权的有限段"), Export]
    private Receipt Submit(PluginTransactionContext ctx, [Description("含控制者序号的段")] SubmitRequest request) =>
        _engine.Submit(ctx, request);

    [Transaction("submit_since", Description = "提交带最低事实版本的等待段"), Export]
    private Receipt SubmitSince(PluginTransactionContext ctx, [Description("等待段")] SubmitRequest request,
        [Description("最低事实版本")] long minimumVersion) => _engine.Submit(ctx, request, minimumVersion);

    [Query("handoff", Description = "核对当前尝试和最近判定的来源"), Export]
    private HandoffView Handoff(PluginQueryContext ctx, [Description("活动编号")] long activityId) =>
        _engine.Handoff(ctx, activityId);

    [Transaction("control", Description = "控制自己的活动"), Export]
    private Receipt ControlPlan(PluginTransactionContext ctx, [Description("指定版本的控制操作")] ControlRequest request) =>
        _engine.ControlPlan(ctx, request);

    [Query("status", Description = "查询自己的活动进展"), Export]
    private Progress Status(PluginQueryContext ctx, [Description("活动编号")] long activityId) =>
        _engine.Status(ctx, activityId);

    [Transaction("signal", Description = "提示重新读取已授权事实或会话"), Export]
    private void Signal(PluginTransactionContext ctx, [Description("事实名或 session")] string fact,
        [Description("事实对象或会话编号")] string subject, [Description("发布版本")] long version) =>
        _engine.Signal(ctx, fact, subject, version);

    [Transaction("rebalance", Description = "按最新容量和委托重算投入"), Export]
    private void Rebalance(PluginTransactionContext ctx) => _engine.Balance(ctx);

    [Transaction("dispatch", Modes = Access.Schedule, Consumable = true)]
    private void Dispatch(PluginTransactionContext ctx, long activityId, long generation, string purpose) =>
        _engine.Dispatch(ctx, activityId, generation, purpose);

    /// <summary>只切分委托失效或补排到期时刻，协调阶段在同刻排期派发前统一处理。</summary>
    [Transaction("boundary", Modes = Access.Predict)]
    private void Boundary(PluginTransactionContext ctx) { }
}
