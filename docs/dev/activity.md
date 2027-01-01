# lc.activity 接入手册 · 1.0

## 1. 依赖与所有者

`src/Avls.Life.Activity` 只直接引用 Framework 和编译期生成器。一个实例对应一个角色。宿主先收集动作定义，再安装一个 Activity、一个决定所有者、一个容量所有者和实际业务提供方。不要在同一角色同时安装原型 Attention。

```mermaid
flowchart LR
  DM -->|submit / submit_since / control / status / handoff| ActivityPlugin
  ActivityPlugin --> Engine
  Engine --> Store
  Engine --> Allocator
  Engine -->|RequireCommand / Invoke| Provider
  Engine -->|decisions / claim| Authority
  Health -->|rebalance| ActivityPlugin
  Provider -->|signal| ActivityPlugin
  Provider -->|Before.Get| GrantView
  Store -->|按提供者投影| GrantView
  Engine -->|选择性启用| FeedbackWindow
  Observer -->|GetBefore| FeedbackWindow
  ActivityPlugin --> Framework
```

## 2. 类型与不变量

|类型|写入权和约束|
|---|---|
|SubmitRequest、ControlRequest|控制者为 submit、submit_since 和 control 共用一组正数序号。身份由直接调用者绑定。创建用空编号和版本 0，修改带 status 读到的版本。所有空字段显式发送。|
|StepSpec、Binding、StopSpec|步骤键和目标为 1–48 位 ASCII 字母、数字、下划线或短横线。手写 JSON 对象限 2048 UTF-8 字节、八层。每步最多两个绑定，只能使用较早步骤的允许输出。|
|ActionBinding、ActionSpec|装配时复制数组。版本和目标能力固定，状态分类按精确字符串。选择字段为静态字符串，金额和尝试键是可信 long。输入与结果按线上结构绑定，双方可各自定义 DTO。|
|Decision[]、Choice|决定所有者提供 decisions 和 claim。引用不能改指新对象。撤销、过期、剩余次数、控制者、动作、对象、位置和金额均由可信数据约束。|
|Capacity|容量方提供 capacity。负数非法，认知、左右手、清醒、吞咽、屏幕和位置均从同一帧读取。|
|Evidence、Session、Fact|发布者维护 evidence。会话按提供者、编号、尝试键关联，完成为空表示仍未结束。只放角色允许获知的正事实。|
|Book、Plan、Attempt、Wake、Window|仅 Activity 读写。16 个独立槽，满时只回收最早终态。完整编号不复用，每控制者保存八个摘要及回执，高水位单独保留。|
|GrantView|持续提供方只获自己的 alloc_ 加插件名槽位，点替为下划线。用相同 SDK 类型 RequireState。缺会话即无投入。临时编号以 # 开头，正式编号不允许该字符。|
|HandoffView、OutcomeView|所属控制者查询当前队首及尝试、最近一次已判定结果和处理建议。引用只属于该结果。最近一次结果会被后续判定覆盖。|
|FeedbackAccess、FeedbackWindow、ActionFact|可选。Activity 独占写入，指定的受信插件只读一份动作白名单投影。读者自行持有消费游标和漏失记录。|

## 3. 执行、回滚与复杂度

[在办感知与中断](mind_interruption.md)使用 `Progress.Participation` 查询本控制者的当前分配、可中断性及可选投入读数。提供者可以在含 `Effect.Running` 的声明中用 `ActionSpec.InterruptCommand` 固定本地命令。`Control.Interrupt` 重新核对操作版本、控制者、原委托与模式，等待资源时要求全部模式允许中断。`Decision.MayInterrupt` 控制能否临时挤占其他活动，不代表拥有取消业务的能力。

业务结束回调只收到 `sessionId` 和 `operationKey`，返回布尔值。同一会话必须存在唯一的更高版本终态，`Eligible` 和 `Completed` 均为假，Activity 才能记录 `Interrupted / Voluntary` 并关闭。缺证或拒绝会撤销整根。允许本人改变主意的控制者应使用可消费拒绝的顶层事务。必要工作的拒绝仍按内核契约停止推进。参见 [InterruptionTests](../../tests/Avls.Life.Activity.Tests/InterruptionTests.cs)。

[进度保留](mind_resumption.md)使用可选的 `Session.FinishBy`、确定的 `Effort` 和原会话版本。已暂停且没有分配时，`Control.Interrupt` 仍被拒绝。只有该会话明确承诺保留，原授权覆盖期限且所有模式允许中断，才能通过 `Control.ReleasePaused` 请求释放。需原提供者确认，交接为 `Interrupted / Relinquished`。参见[释放的正反例](../../tests/Avls.Life.Activity.Tests/ReleaseTests.cs)。

接纳根写入首个尝试键、预约、段和回执。每次 dispatch 只跑一步，依次校验代次、授权、能力、输入和资源，把执行令牌和临时分配放入草稿，调用决定方 claim 和一个业务命令。子帧返回后按键重读草稿。子业务 Reject 使整个执行草稿作废。原根在下一正时间边界通过起点仍到期的 Armed 识别遗失，独立查询原键。不能据工作消失推断成功。

**补排时间。** 首次排入已承诺的后继工作失败后，Activity 记录 NeedsSchedule。对于立即执行的工作，连续失败时在第 1、3、7 秒各试一次。较晚才到期的工作不得提前。预测器合并补排时间和在用委托失效时间，只报告 `Now < due <= horizon` 内的最早时刻。没有主动投入时也预测补排。Coordinate 统一处理同刻到期项，只有实际补排失败才推进退避。之后内核才派发同刻的排期工作。因此唯一队列位置若恰在第 7 秒才由回调释放，第三次仍会失败并进入 Blocked。已预约的 Armed 由内核派发，Blocked 停止补排。

**临时投入。** 写令牌前记下本次调用的分配副本。每次试占结束后都以此为原会话的模式和手部偏好，包括业务已开立主动会话的情况。新会话必须按最新授权、证据和容量重新获得正式投入。若启动饮水期间失去吞咽能力，原左右手仍可继续工作。若获准改用免手模式，饮水也可继续。同根失能、撤销、暂停、撤回和位置变化立即生效。分配版本与提供者投影始终比较最新草稿，不能用旧总账覆盖。只有已提交的投入确实中断时才触发非自动恢复模式的再次确认。

模式按最低点数及完整手部一次落账，再按原序补至理想值。不可中断的在用模式受保护，其余按抢占资格、优先级、在用、接纳序号裁决。任意手先左。降级还要决定方许可。持续业务仅依据 Before 的专属投入和会话积分。普通事务更新容量后同根 rebalance。预测切在硬条件或委托失效时刻，Coordinate 读取当前值，ValidateTransition 只检查。切勿在协调后静默改容量。贪心可能导致饥饿，不能保证全局最优。

设活动数 n、模式数 m。单次纯分配耗时 O(n log n + nm)，额外空间 O(n)。状态读取每次解码独立副本。试算多个等待者会重复扫描活动、授权、能力目录和会话，最多 n 次试算。所有运行数据经状态槽隔离，框架回调限原线程，禁止在回调内异步等待。

## 4. 接口与失败矩阵

|入口或结果|调用约束与行为|
|---|---|
|submit(request) → Receipt|仅控制者 Invoke。先验身份、请求摘要、版本和授权，再排期。Accepted 只证明外层提交后安排已保存。|
|submit_since(request, minimumVersion) → Receipt|同一组控制者 Invoke。仅用于 WaitFact，版本下限为正 long，包含该版本。非法下限或停止策略返回 InvalidStop，不撤销原安排。|
|handoff(activityId) → HandoffView|仅所属控制者 Query。越权和未知编号统一返回 ActivityId、Revision 为零，Next 为 Hidden，其余为空。|
|control(request) → Receipt|同一控制者 Invoke。Pause 保存恢复点，Resume 复核，Withdraw 取消未来主动动作，业务订单留在原提供者。Interrupt 需要主动会话的业务终止确认。ReleasePaused 同样要求证实原暂停会话已结束。|
|status(activityId) → Progress|控制者 Query，其他人的记录和未知编号都返回 Hidden。进展版本与分配版本分开。Resources 等待可读 ResourceBlock，分别为 Hands、Cognition、HardCondition、Location、Session、NotAvailable 或 DecisionDenied，不暴露竞争者。|
|signal(fact, subject, version)|仅登记发布者 Invoke。提示后核对同版本证据，旧信号和重复通知不启动新动作。|
|rebalance()|容量和决定所有者 Invoke，不接收容量参数，不启动业务。|
|dispatch(activityId, generation, purpose)|私有 Schedule，可消费拒绝。旧代次为空操作。|
|boundary()|私有 Predict，仅切分逻辑时间。协调阶段补排并重算，不在预测器中调用业务。|
|Conflict、Expired、Stale|同号异参、低于窗口或版本过时。完全相同的已接纳请求返回原回执。|
|Busy、Capacity、NeedsSchedule、Blocked|初次排期失败无半条记录。队列或状态超限拒收。已承诺工作按 1、2、4 秒最短退避在后续正边界补排，三次失败后阻塞。|
|InvalidInput、InvalidBinding、DecisionDenied、NotAvailable|拒绝非法输入、路径、授权或不可用命令。执行中必要前提失效时交还选择，操作失败不回退到其他命令。|
|Done、Running、Accepted、Choose|分别为瞬时完成、主动会话建立、被动受理、须新决定。实际参与另查正式投入。未知码走 PendingCheck，无法证明则 Unconfirmed。协议故障由底层阻止整根发布。|

### 如何读取交接结果

用 `ctx.ActivityHandoff(id)` 读取同一视图。当前队首是 `CurrentStepId`，尝试键尚未发放或已清理时 `CurrentKey` 为空。`Last` 记录判定当时的 StepId、ActionKey、OperationKey、Stage、Code、ReceiptRef 和 AtTicks。无判定时为空。Stage 区分 Done、Running、Accepted、Completed、Choice、Authority、Technical 和 SessionFailed。异步终结保留同一会话的原键。事后核账的 AtTicks 只表示确认时刻。

例如挂号步骤 book 返回 Full 时，Last 的 ActionKey 为 register、Stage 为 Choice、ReceiptRef 为空。旧 status 仍可保留行程单 T1。只从 Last 取得挂号回执，核账时再与医院的原键记录核对。下一步排队时，Last 仍可能属于前一步。单靠 Revision 无法检测所有资源变化。

|Next|处理方与动作|
|---|---|
|Wait|正在运行或等待资源、业务回执、可见事实，继续推进客观时间。|
|PlanNext|正常 NeedDM，编排者判断能否追加。|
|ReviewChoice|业务要求选择或显式 NeedDecision，先收集合法可见材料。|
|ReviewAuthority|权限不足、撤销、过期或恢复需确认，核对原委托。|
|RepairOrRecheck|技术输入、入口可用性、等待对象或会话失败，先由程序复核。|
|Reconcile|PendingCheck 或 Unconfirmed，保留当前原键，禁止换键重发。|
|OperatorReview|补排耗尽，报告仍未履行的义务。|
|Closed|已完成或撤回，停止新尝试。|

处理建议不授予操作权限。NeedDecision 仍要求新决定和 ReplacePending。原安排的撤回不会产生业务已撤单的判定。

## 5. 层级自检

`Sdk/Actions.cs` 封装结构声明，`Runtime/Arguments.cs` 在消费授权前用 ReadAs 核对已解析输入。`Runtime/Execution.cs` 通过固定版本的 CapabilityRef 和 JsonArguments 进行可选调用，仅在 HasResult 时解析受限结果。`Attention/Allocator.cs` 为纯函数，`State/Records.cs` 只管理本插件状态。提供方必须自行 Export 和 Grant。Require 不授予权限。代理只能调用授权入口，模型不得得到完整目录、原始业务返回或插件执行权。测试协作者和宿主均在 `tests/Avls.Life.Activity.Tests`。

## 6. 最小接入示例

在 .NET 9 控制台项目引用 Activity、Framework 和仅作 Analyzer 的生成器，开启隐式 using 和可空检查。下面是独立 Program.cs。为缩短示例，可信 desk 同时提供单次决定、固定容量和编排入口。真实分权装配见测试的 Decisions、Health、Dm。stamp 持有自己的业务流水，只导出既有事务。启动命令和业务命令属于两个提交根。

```csharp
using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Activity;

var stamp = ActionBinding.For<ActivityStampInput, ActivityStampResult>(
    new("stamp", "stamp.mark", [new("desk", 5, 5, Hands.Either, Awake: true)],
        [new("Marked", Effect.Done)], IdPath: "ticket"));
await using var demo = AvlsApplication.CreateBuilder().UseManualClock()
    .AddPlugin(new ActivityDesk()).AddPlugin(new ActivityStamp())
    .AddPlugin(new ActivityPlugin(["desk"], "desk", "desk", [stamp]))
    .AddPrincipal("operator").Build();
await demo.StartAsync();
var operatorClient = demo.Client("operator");
var accepted = await operatorClient.ExecuteAsync(new("desk.plan"));
if (!accepted.HasResult || accepted.Result.ReadAs<Receipt>() is not { Accepted: true } saved)
    throw new InvalidOperationException("安排未接纳");
var drained = await demo.AdvanceToAsync(demo.Now);
var progress = operatorClient.Query(new("desk.read"), new { activityId = saved.ActivityId });
var result = operatorClient.Query(new("desk.result"), new { activityId = saved.ActivityId });
if (drained.Status != CallStatus.Succeeded || !progress.HasResult ||
    progress.Result.ReadAs<Progress>() is not { Phase: Phase.Closed, ReceiptRef: "S1" } ||
    !result.HasResult || result.Result.ReadAs<HandoffView>() is not
        { Next: "Closed", CurrentKey: null, Last: { StepId: "s1", Stage: "Done", Code: "Marked", ReceiptRef: "S1" } })
    throw new InvalidOperationException("未取得业务回执");
Console.WriteLine("stamp completed S1");

/// <summary>消费方同构输入，属性名对应目标方法的业务参数。</summary>
internal sealed record ActivityStampInput(long OperationKey);

/// <summary>业务方声明的真实结果类型。</summary>
internal sealed record ActivityStampResult(string Status, string Ticket);

/// <summary>只负责盖章的业务提供者，保留防重键。</summary>
[Plugin("stamp")]
internal sealed partial class ActivityStamp : IAvlsPlugin
{
    private readonly StateRef<long> _last = StateRef.Define("last", 0L);

    /// <summary>只向活动插件开放盖章。</summary>
    /// <param name="b">提供者的声明作用域。</param>
    public void Configure(PluginBuilder b) => b.Grant("mark", "lc.activity", Access.Invoke);

    [Transaction("mark", Description = "盖章并返回编号"), Export]
    private ActivityStampResult Mark(PluginTransactionContext ctx, [Description("业务尝试键")] long operationKey)
    {
        if (ctx.States.Get(_last) != operationKey) ctx.States.Set(_last, operationKey);
        return new("Marked", $"S{operationKey}");
    }
}

/// <summary>示例单次授权与受限编排入口。</summary>
[Plugin("desk")]
internal sealed partial class ActivityDesk : IAvlsPlugin
{
    private readonly StateRef<Decision[]> _decisions = StateRef.Define<Decision[]>("decisions",
        [new("C1", "desk", [new("stamp")], long.MaxValue, 1)]);
    private readonly StateRef<Capacity> _capacity = StateRef.Define<Capacity>("capacity",
        new(100, true, true, true, true, true, "office"));
    private readonly StateRef<long> _used = StateRef.Define("used", 0L);

    /// <summary>只授予单个受限客户端操作权限，决定占用限 Activity。</summary>
    /// <param name="b">示例编排者的声明作用域。</param>
    public void Configure(PluginBuilder b)
    {
        b.GrantRead(_decisions, "lc.activity");
        b.GrantRead(_capacity, "lc.activity");
        b.Grant("claim", "lc.activity", Access.Invoke);
        b.Grant("plan", "operator", Access.Execute);
        b.Grant("read", "operator", Access.Query);
        b.Grant("result", "operator", Access.Query);
    }

    [Transaction("claim", Description = "原键幂等占用一次"), Export]
    private bool Claim(PluginTransactionContext ctx, [Description("决定编号")] string decisionRef,
        [Description("尝试键")] long operationKey)
    {
        var d = ctx.States.Get(_decisions)[0];
        if (d.Id != decisionRef || d.Revoked || d.ExpiresAtTicks <= ctx.Now.Ticks) return false;
        if (ctx.States.Get(_used) == operationKey) return true;
        if (d.Remaining == 0) return false;
        ctx.States.Set(_used, operationKey);
        ctx.States.Set(_decisions, [d with { Remaining = 0 }]);
        return true;
    }

    [Transaction("plan", Modes = Access.Execute, Description = "提交已授权安排"), Export]
    private Receipt Plan(PluginTransactionContext ctx) => ctx.SubmitActivity(
        new(1, null, 0, Change.Create, "C1", [new("s1", "stamp", "1.0", "{}", [])], new(StopKind.Complete)));

    [Query("read", Description = "读取单条活动"), Export]
    private Progress Read(PluginQueryContext ctx, [Description("活动编号")] long activityId) =>
        ctx.ActivityStatus(activityId);

    [Query("result", Description = "核对步骤和实际回执"), Export]
    private HandoffView Result(PluginQueryContext ctx, [Description("活动编号")] long activityId) =>
        ctx.ActivityHandoff(activityId);
}
```

### 持续动作与动态段

1. 业务命令返回包含状态码和会话编号的结果。用 Running 规则登记主动会话，Accepted 登记被动受理。先在提供者的 evidence 写入 Session，并 GrantRead 给 lc.activity。持续参与者声明 `RequireState<GrantView>("lc.activity.alloc_work", "1.0")`。在 EvolveFromBefore 中按会话和模式计算实际产出，查不到向量就停止主动产出。
2. 提供方保证收尾可排后再承诺启动。新申请、资源等待中的启动试算和执行前检查启动命令的 AvailableWhen，Framework 在调用时复核。有令牌的同根重算继续检查授权和硬条件。会话建立后可以关闭重复启动入口。持续投入要求控制者和委托有效、位置符合、同一提供方的 SessionId 和 OperationKey 匹配、Version 为正、Eligible 为真、Completed 为空且容量足够。撤销资格或结束时先更新证据并递增版本，再同根 Invoke `lc.activity.signal`，参数为 fact = "session"、subject = 会话编号和 version = 最新版本。普通容量变更先写 capacity，再同根 Invoke `lc.activity.rebalance`。
3. 对主动步骤，允许的结果标量由 Outputs 声明，后继 Inputs 只指定允许注入的目标字段。绑定用 `new Binding("price", "quoteId", "quoteId")`。仅使用属性路径，不支持脚本、数组索引或隐式数值转换。完成后按步骤保存至多两个短标量。输出文本上限 128 字符，二次编码最多 192 字节。引用大对象应传业务编号。
4. NeedDM 允许 Append。WaitFact 期间可以预接一段，旧门槛和提醒保留。等待对象可用 `$send.sessionId`。建门时和首次提醒到点时重读证据。提醒本身不能满足条件。NeedDecision 要用新的决定引用 ReplacePending。替换保留进行中的会话，撤回也不代替业务方撤单。
5. 每个活动累计至多 24 个已完成和已排步骤，每个新段至多八步。队列与停止条件的转义结果合计最多 24 KiB。同一逻辑时刻每活动最多处理八次私有回调，再有工作顺延一个 tick。重试耗尽后查询 Scheduling。原键核对使用同提供方 CheckQuery，参数为 long operationKey，返回原命令结果类型。无查询或无凭据时禁止自动重发。

### 等待指定版本的可见事实

普通 `ctx.SubmitActivity(request)` 保持最低版本 1。若角色已读 R17 第 1 版，要等下一版可用 `ctx.SubmitActivitySince(request, 2L)`。request.Stop 使用 `new StopSpec(StopKind.WaitFact, "reader", "ReplySeen", "R17")`。建门前已知第 2 或更高版本即可满足。信号必须来自登记的直接发布方，且快照含相同事实名、对象和通知版本。只通知第 2 版而快照仅有第 3 版时，该信号不能开门。

预接 B 第 4 版期间，已建立的 A 第 2 版仍按 2 检查。ReplacePending 会作废旧等待及提醒。已接纳的同号请求须沿原入口以相同下限重放，更改入口或下限返回 Conflict。签名与校验见 `FactVersionTests`。批准、拒绝和已读由来源定义。示例的 ReplySeen 在读完任一回复后成立，ApprovalSeen 只在已读批准时成立。

### 行动反馈的装配与补读

使用 `new ActivityPlugin(controllers, authority, health, actions, sources, new FeedbackAccess("observer", ["code"]))` 显式启用。读者声明 `builder.RequireState<FeedbackWindow>("lc.activity.feedback")`，不能兼任控制者。未配置时不安装反馈槽、参与表或对应的演化回调。动作白名单在装配时复制。标识会传给受信观察者，步骤名禁止编码敏感正文。该窗口不对模型开放。

1. 每项只含 Seq、活动编号、步骤、尝试键、动作键、Kind、OccurredAtTicks 和 RecordedAtTicks。窗口不含费用、业务回执、决定、私有结果或未来队列。白名单外的动作不占序号。Done、Accepted、Completed 及原键查证后的 Confirmed 类别随根提交。Reminder 关联建门步骤。撤回、技术错误、未知回执和业务拒绝不发布成功经历。
2. 首次正式投入、持续中断和恢复分别记 Started、Interrupted、Resumed。仅在正时长区间结算时用起点的正式分配确认，合法零点模式同样有效。09:01 失去投入，下一次推进到 09:03 时，发生时间为 09:01，记录时间为 09:03。同刻恢复不产生中断。身体限制须由容量所有者当场通知，不能等待回顾记录。
3. 在读者自己的事务中取 `var window = ctx.States.GetBefore<FeedbackWindow>("lc.activity.feedback")`，再取 `var page = window.ReadAfter(after, 16)`。首次 after 为 0，页长为 1 至 64。按 Seq 处理并把 page.Next 和处理效果同根保存到读者状态。消费根回滚可重读原页。查询不确认消费。
4. 空窗 FirstRetained 为 1，HighWater 为 0。仅保留最近 64 条。after 在高水位之外或为负时返回 InvalidCursor。若返回 Gap，先登记缺少的闭区间 `[after + 1, FirstRetained - 1]`，再从 FirstRetained 减一续读。两种错误都不自动推进游标。窗口不提供永久历史。

### 业务接入样例

运行 `dotnet test tests/Avls.Life.Activity.Tests -c Release --filter "FullyQualifiedName~ParticipationJourneyTests"`。用例组合真实 Framework、Activity 和测试提供者。报价展示和正文交付分别需要有效的屏幕操作和连续五秒阅读。只同意指定报价时，将不可变编号设为 TargetField 保护的静态目标，禁止 Inputs 覆盖它。上限委托按目的地、车型、规则、金额和时限另行核验。每次付费前由业务所有者复核，未知结果按原键查证。

接驾和等到站各有一条被动会话。支付步骤仍在接驾时，通过 ReplacePending 保留队首，以另一份授权安排主动上车、等待到站、主动下车和挂号。车单用 `new Binding("pick", "rideId", "rideId")` 传递，每步由业务方核对同一真实订单。司机到场不会赋予上车能力，车辆到站也不会替角色下车。

## 7. 自动化验证

|测试文件|编号与方法|
|---|---|
|BindingTests、ContractTests|T01 StructuralInputAndPrivateResult、ResultWidthMismatchFailsAssembly、WireSchemaAndAssembly。T02 IdentityAndPrivateState。T03 ReplayConflictStaleAndExpiry。T04 FullIsACommittedChoice。T05 RejectInvalidInputBeforeEffects|
|ParticipationTests、RecoveryTests|T06 SipAndRestore、FailedTemporaryGrantKeepsWork。T07 DegradeAndRevoke。T08 ExactFourMinutes。T09 SameRootDisability、ExpiryAndManualResume。T10 StableHandsAndIsolation、EitherHandCannotStealOnRebalance|
|JourneyTests|T11 BindingAndQuoteOnly、PriceAndExpiry。T12 FactOrderReminderAndAppend。T13 LeaveRideAndHospital。T14 OfflineAndBoarding。T15 WithdrawAndLateReceipt|
|RecoveryTests|T16 RootRejectAndLostWake、PauseCannotReplayConsumedAttempt。T17 FirstBusyIsAtomic、BoundedReschedule。T18 UnknownUsesOriginalKey。T19 IndependentNestedProvider|
|LimitTests|T02 ForeignProjectionFailsBuild。T03 CapacityAndSlotReuse。T05 BoundsAndSingleUse。T15 ReplaceKeepsCurrentSession。T17 JustDueIsNotLost。T20 AssemblyIsolation|
|RecoveryTests|R01 RetryIsIndependentOfHostSteps、ExpiryAndRetriesShareBoundaries。R02 TemporaryGrantPreservesBothHands|
|JourneyTests、ParticipationTests|R02 PassiveOrderReleasesTemporaryHand、DenialCannotRestoreDisabledHands。R03 StartAvailabilityOnlyGatesNewWork|
|ParticipationTests、OutcomeTests、FactVersionTests|A01 试占收尾，A02 当前与上次尝试归属、权限与技术错误，A03 最低版本、预接、重放和迟到信号。|
|FeedbackTests、PhoneTests|A04 参与变化、嵌套提交、缺口、权限和恢复，A05 屏幕、实际阅读、消息版本与隐私。|
|ConsentTests、ParticipationJourneyTests|A05 接驾和实际上下车，A06 精确与限额授权，A07 请假、乘车、阅读、挂号与离线推进。|
|合入门禁|T20 运行 verify_boundaries.py、verify_examples.py、verify_activity.py、全量构建测试、两样例、生成器回归和 Release 基准。命令和结果见 [报告](activity_report.md)。|

## 8. 演进与兼容

2026-12-18 首版交付基线为 `851389b`。该版 Framework 将命令和查询统一为版本化 JSON 契约。用 `ActionBinding.For<TArgs,TResult>` 声明同构参数和结果，字段顺序可不同，数值宽度、可空性和约束须一致。状态读取仍校验精确 CLR 类型。旧版泛型调用方应迁移到 CapabilityRef 和 ReadAs，编排方也可直接使用当前帧的 SubmitActivity、ControlActivity 和 ActivityStatus。生产 Activity 不引用业务程序集。

首版编号为 long，活动查询限本人，授权次数在尝试时占用。完成或拒绝清理未来步骤，原订单由业务方保存。事实版号从 1 起，以已知正事实作为门槛，提醒通过控制者查询可见。若没有后续正时间推进，遗失检测和补排不会自动发生。预约凭据仅限当前运行实例。跨进程恢复、多角色、任意流程图、真实模型和危险交接不在本版范围。

2026-12-24 基于 `c0e7c8d` 增加独立入口 handoff、submit_since 和可选反馈装配。旧构造器和 1.0 的 Progress、SubmitRequest、StopSpec、Choice、Evidence 线上结构保持不变。私有 Plan 新增最近判定与版本下限，不能据此推断支持跨版本恢复。累计步数达到上限仍返回 Capacity，不能丢弃旧输出后继续引用。
