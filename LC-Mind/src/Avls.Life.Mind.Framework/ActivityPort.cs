// ============================================================================
// 模块分层：Domain / Plugin Layer - Mind（Avls.Life.Mind.Framework）
// 文件职责：声明与 Activity 1.0 同构的线上数据，限定跨插件查询和提交的形状。
//           保留当前框架执行帧，不向认知能力公开活动命令或授权。
// ============================================================================

using System.Text.Json;
using Avls.Framework;

namespace Avls.Life.Mind.Framework;

/// <summary>接纳结果只供原调用帧核对。最外层事务提交之前，活动编号和版本仍属草稿。</summary>
/// <param name="Accepted">活动方接纳或本插件重放已接纳回执时为真，不代表业务动作已执行。</param>
/// <param name="Code">稳定的接纳或拒绝原因，供决定方辨别重放、冲突与前置条件失败。</param>
/// <param name="ActivityId">已接纳的活动标识。拒绝时为零。</param>
/// <param name="Revision">接纳时的活动版本。重放保留原值。</param>
/// <param name="RequestNo">本控制者的请求序号。本地拒绝、未发起请求时为零。</param>
internal sealed record ActivityReceipt(bool Accepted, string Code, long ActivityId, long Revision, long RequestNo);

/// <summary>集中维护当前版本的活动能力协议。只传输值，不依赖提供者的实现类型。</summary>
/// <remarks>框架按线上字段、枚举值和可空性核对契约，因此完整声明未用到的字段与枚举值。
/// 传输类型只对当前程序集可见。创建路径只能选择单步、无参数、正常完结的一种组合。</remarks>
internal static class ActivityPort
{
    // 声明和提交复用同一命令名，外部输入不能替换动作提交入口。
    private const string SubmitKey = "lc.activity.submit";
    // 状态查询独立声明，只能由当前控制者按活动号读取。
    private const string StatusKey = "lc.activity.status";

    /// <summary>契约按名称编码安排变更。桥接层只允许使用创建，其余值保留用于结构核验。</summary>
    private enum Change
    {
        /// <summary>以新编号创建一项活动。</summary>
        Create,
        /// <summary>为原活动追加后续步骤。</summary>
        Append,
        /// <summary>更换尚未开始的安排。</summary>
        ReplacePending
    }

    /// <summary>末步结束后的处理方式。单步映射固定使用正常完结。</summary>
    private enum StopKind
    {
        /// <summary>将该活动标记为结束。</summary>
        Complete,
        /// <summary>保留活动，等待事实到达。</summary>
        WaitFact,
        /// <summary>等待编排方补交安排。</summary>
        NeedDM,
        /// <summary>等待新的决定和授权。</summary>
        NeedDecision
    }

    /// <summary>已提交活动的可见阶段。缺失值表示当前主体看不到活动，不能允许重复创建。</summary>
    internal enum Phase
    {
        /// <summary>已接纳，等待后续调度。</summary>
        Ready,
        /// <summary>正在投入资源执行。</summary>
        Running,
        /// <summary>暂时缺少继续执行的条件。</summary>
        Waiting,
        /// <summary>已显式暂停，需恢复后继续。</summary>
        Paused,
        /// <summary>已经终结，允许为新意图创建下一项活动。</summary>
        Closed
    }

    /// <summary>前序结果到本步参数的映射。单步动作始终使用空数组。</summary>
    /// <param name="StepId">已完成步骤的局部标识。</param>
    /// <param name="Path">可读取的结果路径。</param>
    /// <param name="Field">接收结果的参数字段。</param>
    private sealed record Binding(string StepId, string Path, string Field);

    /// <summary>活动提供者读取的唯一步骤。提供方及版本由预先装配的映射和协议约束。</summary>
    /// <param name="StepId">固定为 <c>first</c> 的步骤标识。</param>
    /// <param name="ActionKey">已获准提交的动作键。</param>
    /// <param name="Version">本次提交要求的动作版本，固定为 1.0。</param>
    /// <param name="ArgsJson">空对象文本，避免透传推理器的输入。</param>
    /// <param name="Bindings">显式空数组，不读取其他步骤的输出。</param>
    private sealed record StepSpec(string StepId, string ActionKey, string Version, string ArgsJson, Binding[] Bindings);

    /// <summary>末步策略。所有可空字段显式传空以保持协议结构。</summary>
    /// <param name="Kind">单步映射固定为正常完结。</param>
    /// <param name="Source">等待事实时的来源，当前不用。</param>
    /// <param name="Fact">要等待的事实名，当前不用。</param>
    /// <param name="Subject">该事实涉及的对象，当前不用。</param>
    /// <param name="RemindAtTicks">提醒的绝对逻辑刻度，当前不用。</param>
    private sealed record StopSpec(StopKind Kind, string? Source, string? Fact, string? Subject, long? RemindAtTicks);

    /// <summary>限定在当前控制者序号空间内的一次提交，始终携带独立许可。</summary>
    /// <param name="RequestNo">上一成功请求号加一。失败时不消耗请求号。</param>
    /// <param name="ActivityId">新建时显式为空。</param>
    /// <param name="ExpectedRevision">新建时固定为零。</param>
    /// <param name="Change">固定为创建。</param>
    /// <param name="DecisionRef">来源于独立决定方的许可编号。</param>
    /// <param name="Steps">恰好包含一个已配置步骤。</param>
    /// <param name="Stop">该步骤完成后的终结策略。</param>
    private sealed record SubmitRequest(long RequestNo, long? ActivityId, long ExpectedRevision, Change Change,
        string DecisionRef, StepSpec[] Steps, StopSpec Stop);

    /// <summary>与活动提交命令的单参数入口保持同构。</summary>
    /// <param name="Request">已绑定动作、授权及请求序号的提交内容。</param>
    private sealed record Envelope(SubmitRequest Request);

    /// <summary>只按当前角色上次成功接纳的编号查询活动。</summary>
    /// <param name="ActivityId">本角色已保存的正活动编号。</param>
    private sealed record StatusArgs(long ActivityId);

    /// <summary>活动查询契约的完整视图。桥接层仅读取阶段，其余字段不转发给推理器。</summary>
    /// <param name="ActivityId">当前主体可见的活动号，隐藏时为零。</param>
    /// <param name="Revision">当前活动进度版本。</param>
    /// <param name="Phase">活动阶段，隐藏时为空。</param>
    /// <param name="Reason">当前阻塞或结束的原因。</param>
    /// <param name="Cursor">已完成步骤的数量。</param>
    /// <param name="StepId">当前或最后处理的局部步骤号。</param>
    /// <param name="OperationKey">最近一次业务尝试的编号。</param>
    /// <param name="ReceiptRef">允许当前控制者查看的业务结果引用。</param>
    /// <param name="Scheduling">排期状态，不包含取消凭据。</param>
    /// <param name="Reminded">当前等待是否已发出提醒。</param>
    /// <param name="ResultCode">提供者允许公开的业务结果码。</param>
    /// <param name="ResourceBlock">投入不足的可见原因。</param>
    private sealed record Progress(long ActivityId, long Revision, Phase? Phase, string Reason, int Cursor,
        string? StepId, long OperationKey, string? ReceiptRef, string Scheduling, bool Reminded,
        string? ResultCode, string? ResourceBlock);

    /// <summary>有动作映射时才声明活动依赖。构建时检查结构和授权，运行时仍由提供者复核可用性。</summary>
    internal static void Require(PluginBuilder builder)
    {
        builder.RequireCommand<Envelope, ActivityReceipt>(SubmitKey);
        builder.RequireQuery<StatusArgs, Progress>(StatusKey);
    }

    /// <summary>从当前受限查询帧核对可见阶段。空值意味着不可见，不能视为已关闭。</summary>
    internal static Phase? Current(PluginQueryContext ctx, long activityId) =>
        Read<Progress>(ctx.Query(new(StatusKey), new StatusArgs(activityId))).Phase;

    /// <summary>在当前根内仅提交一次预先绑定的动作。保留空值和空数组，避免缺省字段改变线上契约。</summary>
    internal static ActivityReceipt Submit(PluginTransactionContext ctx, long requestNo, string decisionRef,
        string actionKey)
    {
        // 1. 新建活动不继承已有活动号或版本。动作键来自冻结的映射，调用方只提供独立许可。
        var request = new SubmitRequest(requestNo, null, 0, Change.Create, decisionRef,
            [new("first", actionKey, "1.0", "{}", [])], new(StopKind.Complete, null, null, null, null));
        // 2. 保留直接调用者身份。业务拒绝是可读结果，缺失结果则不能伪造为已接纳或普通拒绝。
        return Read<ActivityReceipt>(ctx.Invoke(new(SubmitKey), new Envelope(request)));
    }

    /// <summary>只解码当前帧的实际返回值，转换失败直接传播给外层。禁止将技术故障降级成业务拒绝。</summary>
    /// <typeparam name="T">与已声明的活动查询或命令结果同构的本地记录类型。</typeparam>
    /// <param name="call">当前帧内执行查询或提交得到的调用状态与结果。</param>
    /// <returns>通过契约核验的本地记录，保留提供方实际返回的阶段或接纳状态。</returns>
    /// <exception cref="InvalidOperationException">当前调用未产生结果，无法判定业务状态。</exception>
    /// <exception cref="JsonException">实际返回值不符合本地声明的结果契约。</exception>
    private static T Read<T>(CallResult<JsonElement> call) => call.HasResult
        ? call.Result.ReadAs<T>() : throw new InvalidOperationException($"活动调用无结果，状态为 {call.Status}。");
}
