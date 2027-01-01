// ============================================================================
// 模块分层：Domain / Plugin Layer - Activity（Avls.Life.Activity）
// 文件职责：定义编排方的线上契约和当前帧调用扩展，隔离内部队列、预约与业务账。
// ============================================================================

using Avls.Framework;

namespace Avls.Life.Activity;

/// <summary>安排变更的作用范围，由当前阶段和授权共同约束。</summary>
public enum Change
{
    /// <summary>分配新身份，预期版本必须为零。</summary>
    Create,
    /// <summary>在允许继续的段末追加，不跳过未满足的事实。</summary>
    Append,
    /// <summary>更改未来部分，保留已经启动的会话。</summary>
    ReplacePending
}

/// <summary>最后一步真正结束后的交接策略。</summary>
public enum StopKind
{
    /// <summary>正常结束，后续修改被拒绝。</summary>
    Complete,
    /// <summary>只在指定来源确认事实后继续。</summary>
    WaitFact,
    /// <summary>等待编排方补充下一段。</summary>
    NeedDM,
    /// <summary>等待新授权和显式替换。</summary>
    NeedDecision
}

/// <summary>控制者对现有安排的有限操作。</summary>
public enum Control
{
    /// <summary>停止主动投入，保存恢复点。</summary>
    Pause,
    /// <summary>重新核对参与条件。</summary>
    Resume,
    /// <summary>清除未来安排，不撤销业务单据。</summary>
    Withdraw,
    /// <summary>当前提供者明确支持时，按原键结束正在参与的业务并关闭本安排。</summary>
    Interrupt,
    /// <summary>按原键释放已暂停且承诺保留进度的会话。仍需提供者确认未完成终态。</summary>
    ReleasePaused
}

/// <summary>可见活动阶段，排期失败和业务阻塞由原因字段进一步区分。</summary>
public enum Phase
{
    /// <summary>等待独立事务执行下一步。</summary>
    Ready,
    /// <summary>持续业务当前有投入。</summary>
    Running,
    /// <summary>等待外部证据、选择或资源。</summary>
    Waiting,
    /// <summary>需要控制者显式恢复。</summary>
    Paused,
    /// <summary>已结束，不再获得资源或触发业务。</summary>
    Closed
}

/// <summary>把前序已完成步骤的单个标量填入允许的顶层参数。</summary>
/// <param name="StepId">同一活动中更早的步骤标识。</param>
/// <param name="Path">配置声明的固定输出路径。</param>
/// <param name="Field">接收字段的线上名称，禁止覆盖静态值。</param>
public sealed record Binding(string StepId, string Path, string Field);

/// <summary>受限动作请求，不能选择能力名称、主体或优先级。</summary>
/// <param name="StepId">活动内唯一的局部标识。</param>
/// <param name="ActionKey">装配清单中的动作键。</param>
/// <param name="Version">提供方精确版本。</param>
/// <param name="ArgsJson">最多 2048 字节的静态对象文本。</param>
/// <param name="Bindings">最多两项的受限结果引用，无引用传空数组。</param>
public sealed record StepSpec(string StepId, string ActionKey, string Version, string ArgsJson, Binding[] Bindings);

/// <summary>有限段末的停止条件，只有事实等待允许携带附加字段。</summary>
/// <param name="Kind">最后一步完成时采取的策略。</param>
/// <param name="Source">已装配的事实发布者，其他策略为空。</param>
/// <param name="Fact">公开给本角色的事实名。</param>
/// <param name="Subject">对象编号或形如 <c>$s1.ticket</c> 的字符串结果引用。</param>
/// <param name="RemindAtTicks">可选逻辑绝对时刻，到点仅标记提醒。</param>
public sealed record StopSpec(StopKind Kind, string? Source = null, string? Fact = null,
    string? Subject = null, long? RemindAtTicks = null);

/// <summary>在单个控制者的序号空间提交一个有限段。</summary>
/// <remarks>请求须显式传输全部字段，包括空值。身份取自直接调用帧，接纳不证明业务已执行。</remarks>
/// <param name="RequestNo">正数，与控制命令共用单调序列。</param>
/// <param name="ActivityId">创建时为空，修改时为目标标识。</param>
/// <param name="ExpectedRevision">读取提案时的版本，创建传零。</param>
/// <param name="Change">变更范围。</param>
/// <param name="DecisionRef">可信决定所有者发布的授权编号。</param>
/// <param name="Steps">一至八个按顺序执行的步骤。</param>
/// <param name="Stop">最后一步完成时的交接策略。</param>
public sealed record SubmitRequest(long RequestNo, long? ActivityId, long ExpectedRevision, Change Change,
    string DecisionRef, StepSpec[] Steps, StopSpec Stop);

/// <summary>指定版本的控制命令，不允许携带新安排。</summary>
/// <param name="RequestNo">所属控制者的新序号或重放序号。</param>
/// <param name="ActivityId">控制者自己的活动编号。</param>
/// <param name="ExpectedRevision">期望进展版本。</param>
/// <param name="Operation">暂停、恢复或撤回。</param>
public sealed record ControlRequest(long RequestNo, long ActivityId, long ExpectedRevision, Control Operation);

/// <summary>命令接纳结果，同号重放保留原版本。</summary>
/// <param name="Accepted">当前草稿是否接纳，须等外层根提交。</param>
/// <param name="Code">稳定结果或拒绝原因。</param>
/// <param name="ActivityId">接纳时为目标编号，失败为零。</param>
/// <param name="Revision">接纳时的新版本，失败为零。</param>
/// <param name="RequestNo">请求序号，便于定位重放。</param>
public sealed record Receipt(bool Accepted, string Code, long ActivityId, long Revision, long RequestNo);

/// <summary>控制者可见的单条进展。不可见和不存在返回相同空视图。</summary>
/// <remarks>不包含授权内容、预约凭据、其他活动或业务原始回执。</remarks>
/// <param name="ActivityId">可见编号，零表示隐藏。</param>
/// <param name="Revision">编排和进展的乐观版本。</param>
/// <param name="Phase">当前阶段，隐藏时为空。</param>
/// <param name="Reason">阻塞或结束原因。</param>
/// <param name="Cursor">已完成步骤数。</param>
/// <param name="StepId">当前或最后处理的步骤。</param>
/// <param name="OperationKey">最近一次业务尝试编号，尚无尝试时为零。</param>
/// <param name="ReceiptRef">已经获准可见的结果引用，未取得时为空。</param>
/// <param name="Scheduling">私有工作状态，不含取消能力。</param>
/// <param name="Reminded">当前等待的提醒是否已到点。</param>
/// <param name="ResultCode">获准公开的业务分类码，未取得确定结果时为空。</param>
/// <param name="ResourceBlock">等待投入的具体原因，其他阶段为空，不包含竞争者身份。</param>
public sealed record Progress(long ActivityId, long Revision, Phase? Phase, string Reason, int Cursor,
    string? StepId, long OperationKey, string? ReceiptRef, string Scheduling, bool Reminded,
    string? ResultCode = null, string? ResourceBlock = null)
{
    /// <summary>仅向所属控制者投影已核验的进行中会话。</summary>
    /// <value>空值表示未确认持续关系。不能据此推断已完成。</value>
    public ParticipationView? Participation { get; init; }
}

/// <summary>会话此刻的参与方式、可选控制与本人可获得的计时。</summary>
/// <param name="Passive">是否为已经受理、无需持续分配的过程。</param>
/// <param name="Engaged">主动行动此刻确实有正式分配。</param>
/// <param name="CanInterrupt">当前模式和提供者是否都允许主动放弃。</param>
/// <param name="Effort">来源明确的个人读数。</param>
public sealed record ParticipationView(bool Passive, bool Engaged, bool CanInterrupt, EffortReading? Effort)
{
    /// <summary>只有允许保留进度、分配模式允许停止且授权覆盖整个期限时才提供截止刻度。</summary>
    /// <value>空值不能用来推断会话可以主动搁置。</value>
    public long? FinishBy { get; init; }

    /// <summary>保留承诺所属的会话版本，连续投入不改变版本。</summary>
    /// <value>不支持保留进度时为空。恢复前后必须仍是同一版本。</value>
    public long? SessionVersion { get; init; }
}

/// <summary>某个尝试最近一次可核实的判定，不包含原始响应或其他步骤的单据。</summary>
/// <param name="StepId">判定时的步骤标识。</param>
/// <param name="ActionKey">已装配的动作键。</param>
/// <param name="OperationKey">与该结果直接关联的尝试键。</param>
/// <param name="Stage">判定阶段，区分技术错误、业务选择、受理、开工及终结。</param>
/// <param name="Code">该阶段的公开业务码或程序分类。</param>
/// <param name="ReceiptRef">本次有证据的引用，未取得则为空。</param>
/// <param name="AtTicks">获得判定的逻辑时刻。事后核对时只表示确认时间。</param>
public sealed record OutcomeView(string StepId, string ActionKey, long OperationKey, string Stage,
    string Code, string? ReceiptRef, long AtTicks);

/// <summary>控制者的只读交接视图。下一步建议不授予重试、扣款或读取其他活动的权限。</summary>
/// <param name="ActivityId">活动编号。隐藏时为零。</param>
/// <param name="Revision">当前进展版本，资源变化不一定改变此值。</param>
/// <param name="Next">处理建议，未知编号或非所属控制者为 Hidden。</param>
/// <param name="CurrentStepId">当前队首，队列为空时缺省。</param>
/// <param name="CurrentKey">当前尝试的原键，尚未发放或已结算时缺省。</param>
/// <param name="Last">最近已判定的结果，未决尝试不覆盖它。</param>
public sealed record HandoffView(long ActivityId, long Revision, string Next,
    string? CurrentStepId, long? CurrentKey, OutcomeView? Last);

/// <summary>已授权插件的调用便捷入口，始终沿用当前执行帧。</summary>
/// <remarks>必要调用缺权限时按 Framework 拒绝整根，正常业务拒绝见 <see cref="Receipt"/>。</remarks>
public static class ActivityCalls
{
    /// <summary>提交已授权的结构化段。</summary>
    /// <param name="ctx">控制者事务帧。</param>
    /// <param name="request">待校验的安排。</param>
    /// <returns>随根结算的接纳结果。</returns>
    public static Receipt SubmitActivity(this PluginTransactionContext ctx, SubmitRequest request) =>
        Read<Receipt>(ctx.Invoke(new("lc.activity.submit"), new { request }));

    /// <summary>提交以指定版本的可见事实为段末条件的安排，与普通提交共享请求序号。</summary>
    /// <param name="ctx">有提交权的事务帧。</param>
    /// <param name="request">必须以 WaitFact 收尾的有限段。</param>
    /// <param name="minimumVersion">正版本下限，包含该版本。允许建门前已经获知。</param>
    /// <returns>本根的接纳结果，版本或策略不合法时返回 InvalidStop。</returns>
    public static Receipt SubmitActivitySince(this PluginTransactionContext ctx, SubmitRequest request, long minimumVersion) =>
        Read<Receipt>(ctx.Invoke(new("lc.activity.submit_since"), new { request, minimumVersion }));

    /// <summary>独立读取活动的当前尝试及可归属的最近判定。</summary>
    /// <param name="ctx">所属控制者的查询帧。</param>
    /// <param name="activityId">活动编号。</param>
    /// <returns>受限交接结果或统一隐藏视图。</returns>
    /// <exception cref="InvalidOperationException">查询不可用或未返回有效值。</exception>
    public static HandoffView ActivityHandoff(this PluginQueryContext ctx, long activityId) =>
        Read<HandoffView>(ctx.Query(new("lc.activity.handoff"), new { activityId }));

    /// <summary>向所属活动发出控制请求。</summary>
    /// <param name="ctx">控制者事务帧。</param>
    /// <param name="request">含版本的控制命令。</param>
    /// <returns>随根结算的控制结果。</returns>
    public static Receipt ControlActivity(this PluginTransactionContext ctx, ControlRequest request) =>
        Read<Receipt>(ctx.Invoke(new("lc.activity.control"), new { request }));

    /// <summary>读取当前可见的活动进展。</summary>
    /// <param name="ctx">已获查询授权的帧。</param>
    /// <param name="activityId">待查编号。</param>
    /// <returns>受限进展或隐藏视图。</returns>
    /// <exception cref="InvalidOperationException">查询不可用或视图过期。</exception>
    public static Progress ActivityStatus(this PluginQueryContext ctx, long activityId) =>
        Read<Progress>(ctx.Query(new("lc.activity.status"), new { activityId }));

    /// <summary>必要调用由框架处理拒绝。只有具有结果的回执才允许解码为本地契约。</summary>
    private static T Read<T>(CallResult<System.Text.Json.JsonElement> call) => call.HasResult
        ? call.Result.ReadAs<T>() : throw new InvalidOperationException($"活动调用无结果，状态为 {call.Status}。");
}
