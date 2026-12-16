# R4.1 事务内批量排期、预约取消与可选查询

## 1. 模块与依赖

适用于需要一次安排多个后续动作、在另一笔事务撤销预约，或在可选提供方缺席时继续工作的插件。公开排期仍通过 Host 接纳。下图中的草稿操作只在内核同步回调内执行。

```mermaid
flowchart LR
    SDK[PluginTransactionContext] --> CTX[TransactionContext]
    SDK --> QR[PluginQueryContext.Query]
    QR --> K1[DispatchExtensions / QueryContext]
    K1 --> REG[TransactionRegistry]
    CTX --> S[TransactionSession]
    CTX --> Scope[RuntimeScopeToken]
    S --> V[ITransactionDispatcher.ValidateSchedule]
    REG -. 实现 .-> V
    S --> I[PendingWorkIndex]
    S --> R[CommitRoot / CommitRecord]
    History[CommitHistoryBuffer] --> R
```

单项与批量排期共用能力授权、内容验证、动态可用性、签号器与草稿索引。工作归属取当前帧所有者，跨域调用不借用原始来源的权限。调用者只能在原线程和当前活动帧操作。

## 2. 核心类型与不变量

| 类型或字段 | 语义及边界 |
|---|---|
| `ScheduleRequest(Handle, Args, DueAt, RejectionPolicyOverride)` | K0 单项请求。句柄绑定实例，字节不可变，时间绝对且不早于当前草稿。只有目标所有者可覆盖拒绝策略 |
| `ScheduleItem(Name, At, Args)` | SDK 输入。按名字解析能力，立即按契约编码。省略参数时使用空对象，不暴露覆盖策略 |
| `ScheduleBatchReceipt.WorkIds`、`BatchResult.Work` | 接受时按输入顺序返回只读列表。工作号仅在当前实例内定位，当前根仍可回滚 |
| `WorkIssuer.Principal`、`Origin`、`CauseWorkId` | 实际签发者、最初发起主体和因果工作号。边界内各演化、预测、协调入口分别继承来源。无父工作时因果号为空 |
| `WorkRef` 与 `Serial` | 引用保留真实实例。公开序号仅用于关联，不作为授权或取消参数 |
| `CommitRecord.CancelledWork` | 成功提交时按撤销顺序冻结的既有工作号。空列表不分配数组。独立取消仍看 `Source == Cancel` 及 `WorkId` |
| `CallResult<T>` | 只读查询返回视图版本、时间及受限状态。成功以 `HasResult` 判断，允许领域返回值本身为假 |

## 3. 批量预检、发布及撤销

1. 在活动帧检查项数。每批 1 至 4096 项，独立于工作表的运行限额。只接受有界的 `ReadOnlySpan`，进入任何验证回调之前复制列表，SDK 逐项生成不可变字节。调用方不得在编码过程中并发修改 DTO。
2. 按输入顺序检查每一项的时刻和策略，暂停原写帧，经同一个分派器依次校验目标、静态权限、参数与动态条件。首个动态不可用不会跳过剩余项的协议检查。检验排序计数能否完整容纳本批。
3. 正常失败先裁决动态不可用，再判断剩余槽位。容量只依据当前草稿，已取出的父工作和已撤销的任务都释放槽位。两个正常失败分支均不签发身份、不移动顺序号、无新增工作。父帧可保留已发生的成本、主动延后，或显式拒绝整根。
4. 在局部不可变索引中依次签发、插入。全部成功后才替换草稿索引和顺序号。同一时刻按输入顺序执行，不同时刻仍按到期时间排序。签号中途溢出使整根投毒，已签发号失效且永不复用。外层拒绝或最终约束失败仍会回滚整批。
5. 取消时先检查工作实例和当前索引，再核对实际签发者或目标所有者。同一草稿中新排后撤的工作从未对外生效，不发布取消证据。旧工作每项最多删除一次，明细长度不超过根起点的工作数。历史被覆盖或停用时不得单凭工作消失推断结算结果。

设请求数为 B、起点待处理数为 N、撤销的既有工作数为 C。除契约和回调成本外，预检为 O(B)，候选索引更新耗时与持久化结构累计分配均为 O(B log(N+B))，冻结输入和回执为 O(B)。撤销复用原索引，单次 O(log N)，冻结明细额外 O(C)。没有独立预约表、轮询器或永久结果缓存。受阻诊断调用 `PendingWorkIndex.CountDue(now)`，只扫描排序索引的到期前缀，首条未来工作即停止，不构建全量描述符。

### 跨事务预约

业务持有稳定预约 ID、单调代次和对应的私有定位凭据。先核对请求主体、目标和代次，再调用 `CancelReservation`。即使一条取消消息延迟到新一轮预约后，旧凭据也只能定位旧工作。切勿将插件拥有的取消权直接转发给模型。

`RuntimeScopeToken` 首次绑定时生成本运行独有的认证密钥。80 个大写十六进制字符编码 8 字节工作序号及 32 字节 HMAC-SHA256 认证码。固定长度解析后先认证，再用当前作用域还原工作身份，最后按原规则核权。认证不提供保密性，凭据不得进入外部观察或模型参数。同一工作重复绑定保持一致。新实例即使同名、同序号也不会接受旧凭据。

凭据只在本次运行内有效。业务重放时重新绑定，按业务预约、代次和效果比较，不得依赖凭据文本相等或用它参与排序。含凭据的私有状态字节在两个实例中可不同。此机制不提供跨进程存档恢复。

## 4. 调用与失败矩阵

| 调用者和入口 | 正常返回 | 失败、拒绝或故障 |
|---|---|---|
| 内核事务 `TryScheduleBatch(params ReadOnlySpan<ScheduleRequest>)` | `ScheduleBatchStatus.Accepted` | `NotAvailable`、`CapacityExceeded` 由业务选择分支。越权、跨实例、非法输入、项数或排序越界抛异常并投毒 |
| 插件事务 `TryScheduleBatch(params ReadOnlySpan<ScheduleItem>)` | `BatchStatus.Accepted` | 对应同名失败状态。未知目标、编码失败或协议违规仍阻断根提交 |
| 插件事务 `ScheduleWork(string, TimeSpan, object?)`、旧 `Schedule` | 分别返回实例引用、仅供关联的序号 | 严格模式保持动态不可用导致根拒绝，工作表满或协议错误使根故障 |
| 插件事务 `Cancel(WorkRef)` | 移除返回真，已完成、撤销或回滚返回假 | 跨实例引用或无权操作使根投毒 |
| 插件事务 `BindReservation(WorkRef)` | 对有权取消的待处理工作签发凭据 | 无效引用、已离表或无权操作均为错误 |
| 插件事务 `CancelReservation(string)` | 实际移除返回真 | 损坏、跨实例、已完成或重复凭据返回假。有效凭据未获权限仍投毒 |
| 插件查询、事务 `Query(target, failure: FailureMode.Optional)` | `Succeeded` 带结果。显式可选插件缺失或动态关闭返回 `NotAvailable` | 未知名称、无权访问统一 `Unauthorized`。参数与契约不匹配可得 `InvalidInput`。编码、处理器或视图协议失败仍向外传播 |
| `Query`、`Invoke` | 必需查询成功才返回值。子处理器可正常返回领域失败并提交已发生的成本 | 必需查询不可用仍抛错。进入子处理器后的 `Reject` 拒绝整根，不能作为调用前不可用来降级 |

容量对照使用默认 4096 槽位和两项批次。已有 4094 项时，父工作结算后观测 4096 项，两个子工作执行后恢复到 4094。已有 4095 项时父工作正常处理容量失败，结算后仍为 4095。已有 4096 项时外部父工作无法接纳，不会进入批量接口，也无工作号。

## 5. 依赖自检

- `src/Avls.Kernel/Foundation/Transactions/{ScheduleBatch,TransactionSession,TransactionContext,Outcomes}.cs` 只依赖 K0 和 BCL，通过已有的 `ITransactionDispatcher` 调用分派规则。
- `src/Avls.Kernel/Foundation/Primitives/RuntimeIdentity.cs` 在原实例令牌内校验凭据，认证材料仅属于当前实例，不读取墙钟，不接触领域对象。
- `src/Avls.Framework/State/{Contexts,BatchScheduling}.cs` 复用只读视图、契约编码和 `Capabilities/WorkRef.cs`。不持有驱动租约或待处理索引。
- 可用 `python tools/verify_boundaries.py TestResults/R41/msbuild` 核对依赖方向。业务插件只引用 Framework 与生成器。

## 6. 最小接入示例

以下程序在可消费父事务中尝试安排两项任务。未接纳时明确拒绝整笔操作，接纳时撤销第二项。跨事务私有状态与代次校验另见测试夹具 `BatchProbe`。

```csharp
using Avls.Framework;

await using var bookings = AvlsApplication.CreateBuilder().UseManualClock()
    .AddPrincipal("operator").AddPlugin(new BatchHandbook()).Build();
await bookings.StartAsync();
var booked = await bookings.Client("operator").ExecuteAsync(new("bookings.start"));
if (booked.Status != CallStatus.Committed || bookings.PendingWorkCount != 1)
    throw new InvalidOperationException("预期只保留第一项工作。");

/// <summary>演示受限批量排期与同一草稿内的撤销。</summary>
[Plugin("bookings")]
internal sealed partial class BatchHandbook : IAvlsPlugin
{
    /// <summary>只开放业务入口。</summary>
    /// <param name="b">当前声明器。</param>
    public void Configure(PluginBuilder b) => b.Grant("start", "operator", Access.Execute);

    [Transaction("start", Description = "开始预约", Modes = Access.Execute, Consumable = true), Export]
    private void Start(PluginTransactionContext ctx)
    {
        var at = ctx.Now + TimeSpan.FromMinutes(1);
        var jobs = ctx.TryScheduleBatch(new("finish", at), new("finish", at));
        if (jobs.Status != BatchStatus.Accepted) ctx.Reject("busy", "预约未能完整排入。");
        if (!ctx.Cancel(jobs.Work[1])) ctx.Reject("changed", "工作已变化。");
    }

    [Transaction("finish", Modes = Access.Schedule)]
    private void Finish(PluginTransactionContext ctx) { }
}
```

## 7. 测试覆盖

| 位置 | 方法及反例 |
|---|---|
| `tests/Avls.Kernel.Tests/Foundation/Transactions/ScheduleBatchR41Tests.cs` | `C01_ParentAdmissionAndDraftCapacityAreDistinct` 验证三种容量与 FIFO，`C01_ProtocolErrorsTakePrecedenceOverNormalFailures` 覆盖正常失败与故障竞争 |
| 同上 | `C01_C02_BatchIsFrozenBeforeCallbacksAndRejectedIdsAreNeverReused`、`C01_OrderAndIdentityOverflowLeaveNoPartialDraft` 检查冻结、可回滚排序和不可复用身份 |
| 同上 | `C02_CancelEvidenceUsesOnlyCommittedBeforeRootWork`、`C03_CancellationDoesNotInheritOriginAuthority`、`C01_OriginIsPreservedPerBoundaryEntry` 验证取消证据、签发者和目标权限与多入口来源 |
| `tests/Avls.Framework.Tests/BatchSchedulingTests.cs` | `C01_SdkReportsCapacityWithoutPartialAdmission`、`C02_ReservationIsResolvedAgainstCurrentDraftAndGeneration`、`C03_EqualSerialInTwoApplicationsCannotAuthorizeCancellation` 验证生成插件、真实宿主、代次、双实例与过期凭据 |
| 同上 | `E02_OptionalQueriesDoNotWeakenNestedRejection`、`E02_CaughtQueryProtocolViolationIsStillFaulted` 覆盖可选缺失、授权过滤、拒绝、退化分支、正常失败与编解码投毒 |

## 8. 版本记录与迁移

2026-12-13 的 R4.1 / Framework V1.1 增加有界批量入口、实例内凭据、取消证据与可选查询。保留 R4 严格单项排期、枚举数值、工作号关联和 `CommitRecord` 原有八项位置构造与解构。取消明细是非位置只读属性，空明细使用共享空数组。记录浅拷贝共享不可变列表，独立创建的非空列表按引用参与记录相等性，跨记录比较明细时使用 `SequenceEqual`。直接枚举公开属性的外部序列化器会看到新增明细，公开投影须显式选择字段，不能把内部工作身份作为可恢复凭据。

原会话在无全局来源的时间边界中曾把跨域嵌套签发者当成最初调用者。本版在每个边界入口固定真实来源并沿子帧继承，授权仍只按直接主体判断。
