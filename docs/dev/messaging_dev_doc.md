# `Avls.Kernel.Messaging` 模块活体开发手册

- **模块分层**：Layer 1 — Messaging（`Avls.Kernel.Messaging`）
- **源码目录**：`src/Avls.Kernel/Messaging/`（共 5 个手写 `.cs` 文件）
- **对应验收测试**：`tests/Avls.Kernel.Tests/Messaging/MessagingAndStateChangeTests.cs`（辅以 `Runtime`、`Scenarios` 交叉验证）
- **基线版本**：`2026-12-05` · 分支 `kernel-redesign/layer1-r2` · 起点基线 `ec68cdc`（`Avls.Kernel`，`.NET 9` / `C# 13`）
- **规范依据**：`docs/dev/coding_and_comment_standards.md` §6（G12 门禁）、`docs/architecture/layer1_decisions.md`（ADR-02、ADR-04、ADR-06 FIX-01、ADR-08、遗留项 #1–#2）

> 本文档为随源码同步演进的 8 要素活体开发手册，所有类型名、成员签名、字段不变式、复杂度与测试方法均严格核对当前源码。

---

## 1. 模块定位与真实子组件依赖图

### 1.1 模块定位与职责边界

`Avls.Kernel.Messaging` 是 Layer 1 的强类型消息路由与静态状态变化派生层，在严格无环命名空间 DAG 中仅依赖 `Primitives`、`State` 与 `Transactions`，**与 `Scheduling` 彼此零依赖，对 `Runtime` 零依赖**（ADR-02）。其核心职责包括：

1. **五类强类型消息语义与绑定句柄**：
   - 只读查询 `QueryKey<TRequest, TResult>` + `QueryHandler<TRequest, TResult>`（支持外部无锁快照查询及事务内 `QueryBefore` / `QueryCurrent`）；
   - 顶层命令 `CommandKey<TPayload>` + `CommandHandler<TPayload>`（支持外部接纳、事务内延迟安排 `Defer` 与 R06 规则派生目标）；
   - 同步参与者操作 `ParticipantOperation<TRequest, TResult>` + `ParticipantHandler<TRequest, TResult>`（对应 **R04**：同事务共享草稿、双向值隔离请求与暂存返回值、结构化正常拒绝）；
   - 延迟命令 `TransactionMessagingExtensions.Defer`（同刻下一微步 `Microstep + 1` 或未来时刻 `Microstep = 0`，返回防 ABA `WorkId`）；
   - 提交内事实 `FactKey<TPayload>` + `TransactionMessagingExtensions.RecordFact`（唯一签发者授权，随顶层提交原子分配 `FactCoordinate`）。
2. **解耦 `Transactions` 的扩展方法与窄回调实现（ADR-02）**：
   - `MessageRouter` 实现 `Transactions` 定义的窄内部接口 `ITransactionDispatcher`，统一封装冻结注册表、稠密索引校验、令牌交叉防护（`MatchesToken`）、显式最小权限白名单与值隔离冻结/物化；
   - `TransactionMessagingExtensions` 以扩展方法形式在 `TransactionContext` 上暴露强类型 `Invoke`、`TryInvokeCandidate`、`Defer`、`RecordFact`、`QueryBefore`、`QueryCurrent`，使 `Transactions` 保持对 `Messaging` 的零编译依赖。
3. **静态选择性状态变化路由（R06 / G05）**：
   - `StateChangeRuleId`、`StateChangeRuleEntry` 与 `StateChangePayloadFactory<TPayload>` 允许在装配期挂载新观察者规则而无需修改发起方处理器；
   - 仅在顶层事务通过全部全局最终约束后（FIX-01），按 `(Order, Index)` 确定性顺序对显式已写状态槽位求值；单条规则在同一次提交内即使命中多个订阅键也**合并为单次求值**，最多派生 1 条同刻 `Microstep + 1` 后续命令，与原事务共享同一原子提交/回滚边界。

**非职责声明**：本模块**不是**全局广播事件总线，不包含动态运行期订阅/退订、通配符主题匹配、后台分发线程、外部投递队列、Outbox 持久化或 `OwnsTopic` 命名空间归属权。

### 1.2 源文件清单

| 文件路径 | 核心类型 | 访问级别 | 职责摘要 |
|---|---|---|---|
| [MessageDelegates.cs](../../src/Avls.Kernel/Messaging/MessageDelegates.cs) | `QueryHandler<in TRequest, out TResult>`, `CommandHandler<in TPayload>`, `ParticipantHandler<in TRequest, TResult>`, `StateChangePayloadFactory<TPayload>` | `public` | 四类强类型同步回调委托契约 |
| [MessageKeys.cs](../../src/Avls.Kernel/Messaging/MessageKeys.cs) | `QueryKey<TRequest, TResult>`, `CommandKey<TPayload>`, `ParticipantOperation<TRequest, TResult>`, `FactKey<TPayload>` | `public` | 绑定运行实例作用域的强类型消息句柄（封装值隔离器引用，刻意不标 `[KernelProvenImmutable]`） |
| [StateChangeRule.cs](../../src/Avls.Kernel/Messaging/StateChangeRule.cs) | `StateChangeRuleId`, `StateChangeRuleEntry` | `public` / `internal` | R06 规则确定性排序标识 `(Order, Index)` 与零临时分配的槽位交集匹配 |
| [MessageRouter.cs](../../src/Avls.Kernel/Messaging/MessageRouter.cs) | `QueryRegistration`, `CommandRegistration`, `ParticipantOperationRegistration`, `FactRegistration`, `MessageRouter` | `internal` | 运行期冻结消息注册表，实现 `ITransactionDispatcher` 并供 `Runtime` 外部查询/命令解析 |
| [TransactionMessagingExtensions.cs](../../src/Avls.Kernel/Messaging/TransactionMessagingExtensions.cs) | `TransactionMessagingExtensions` | `public static` | `TransactionContext` 六个强类型消息协作扩展方法 |

### 1.3 真实子组件依赖图（Mermaid）

> 注：为避免 Mermaid 将尖括号解析为 HTML 标签，图中泛型参数以圆括号标注，如 `CommandKey (TPayload)` 对应 `CommandKey<TPayload>`，`ParticipantOperation (TReq, TRes)` 对应 `ParticipantOperation<TRequest, TResult>`。

```mermaid
flowchart TD
    subgraph Lower["下层依赖 (严格无环; 与 Scheduling 零依赖)"]
        Prim["Avls.Kernel.Primitives"]
        State["Avls.Kernel.State (RuntimeScopeToken / ParticipantId / ValueSlotIsolation / IValueCodec / IReadOnlyStateView)"]
        Tx["Avls.Kernel.Transactions (TransactionContext / ITransactionDispatcher / OperationToken / DerivedWorkSpec / TransactionValidationView)"]
    end

    subgraph L1Msg["Layer 1: Avls.Kernel.Messaging"]
        Del["MessageDelegates (QueryHandler / CommandHandler / ParticipantHandler / StateChangePayloadFactory)"]
        Keys["MessageKeys (QueryKey / CommandKey / ParticipantOperation / FactKey)"]
        RuleId["StateChangeRuleId"]
        RuleEntry["StateChangeRuleEntry (internal)"]
        Regs["Frozen Registrations (Query / Command / ParticipantOperation / Fact) (internal)"]
        Router["MessageRouter (internal, 实现 ITransactionDispatcher)"]
        Ext["TransactionMessagingExtensions (Invoke / TryInvokeCandidate / Defer / RecordFact / QueryBefore / QueryCurrent)"]
    end

    subgraph Upper["上层调用方 (仅向下依赖 Messaging)"]
        Rt["Avls.Kernel.Runtime (RuntimeBuilder 装配冻结 / KernelRuntime & RuntimeStepExecutor 调用)"]
    end

    Del --> State
    Del --> Tx
    Keys --> Prim
    Keys --> State
    Keys --> Tx
    RuleId --> Prim
    RuleId --> State
    RuleEntry --> RuleId
    RuleEntry --> Keys
    RuleEntry --> Del
    RuleEntry --> Tx
    Regs --> Del
    Regs --> Prim
    Regs --> State
    Regs --> Tx
    Router -.->|"显式实现 ITransactionDispatcher"| Tx
    Router --> Regs
    Router --> RuleEntry
    Router --> Keys
    Ext --> Keys
    Ext -->|"调用 *Internal / TryCandidate"| Tx

    Rt -->|"Build() 构造并冻结"| Router
    Rt -->|"Register* 签发句柄"| Keys
    Rt -->|"RegisterStateChangeRule"| RuleId
    Rt -->|"ResolveCommand / ResolveExternalCommand / ExecuteExternalQuery"| Router
```

---

## 2. 核心类型、枚举、字段不变式字典

### 2.1 强类型消息句柄（`MessageKeys.cs`）

> **重要隔离不变式**：四类强类型句柄内部均持有 `ValueSlotIsolation<T>`（`ParticipantOperation` 还持有可选 `IValueCodec<TResult>`），可能间接引用外部自定义编解码器对象，因此**刻意不标注 `[KernelProvenImmutable]`**，禁止直接存入 `Direct` 状态槽位。如需在权威状态中持久引用命令或参与者操作身份，请改存深度不可变的 `CommandKey<T>.Token` 或 `ParticipantOperation<TReq, TRes>.Token`（类型为 `OperationToken`）。

| 类型 | C# 声明 | 关键字段 / 属性 | 读写边界 | 合法值 / 默认值 / 等价性 |
|---|---|---|---|---|
| `QueryKey<TRequest, TResult>` | `public readonly record struct` | `internal Scope`, `internal RegistrationIndex`, `internal RequestIsolation`, `internal ResultIsolation`; `public RuntimeId`, `Namespace`, `Name`, `RequestStorageMode`, `ResultStorageMode`, `IsValid` | 仅 `internal` 构造（`RuntimeBuilder.RegisterQuery` 签发） | 有效：`Scope != null && RegistrationIndex >= 0 && RequestIsolation != null && ResultIsolation != null`；`default`：`IsValid == false`。`Equals` 校验 `ReferenceEquals(Scope, ...)`、`RegistrationIndex` 与 `IsValid` |
| `CommandKey<TPayload>` | `public readonly record struct` | `internal Scope`, `internal PayloadIsolation`; `public RuntimeId`, `Token`, `Namespace`, `Name`, `TargetParticipant`, `PayloadStorageMode`, `AllowExternalSubmission`, `DefaultRejectionDisposition`, `AllowManualExecutionWhenBlocked`, `IsValid` | 仅 `internal` 构造（`RuntimeBuilder.RegisterCommand` 签发） | 有效：`Scope != null && Token.BelongsTo(Scope) && PayloadIsolation != null`；`Equals` 按 `(Scope ref, Token, IsValid)`；持有句柄**不绕过**外部提交开关或延迟白名单 |
| `ParticipantOperation<TRequest, TResult>` | `public readonly record struct` | `internal Scope`, `internal RequestIsolation`, `internal ResultIsolation`, `internal ResultCodec`; `public RuntimeId`, `Token`, `Namespace`, `Name`, `TargetParticipant`, `RequestStorageMode`, `ResultStorageMode`, `IsValid` | 仅 `internal` 构造（`RuntimeBuilder.RegisterParticipantOperation` 签发） | 构造强制：`resultIsolation.Mode == ValueStorageMode.Codec` 时 `resultCodec` 必须非 `null`（供 `TryInvokeCandidate` 自动透传）；`Equals` 按 `(Scope ref, Token, IsValid)` |
| `FactKey<TPayload>` | `public readonly record struct` | `internal Scope`, `internal RegistrationIndex`, `internal PayloadIsolation`; `public RuntimeId`, `Namespace`, `Name`, `Issuer`, `PayloadStorageMode`, `IsValid` | 仅 `internal` 构造（`RuntimeBuilder.RegisterFact` 签发） | 有效：`Scope != null && RegistrationIndex >= 0 && Issuer.BelongsTo(Scope) && PayloadIsolation != null`；唯一 `Issuer` 授权 |

### 2.2 R06 状态变化规则类型（`StateChangeRule.cs`）

| 类型 | C# 声明 | 关键字段 / 属性 | 读写边界 | 合法值 / 默认值 / 排序语义 |
|---|---|---|---|---|
| `StateChangeRuleId` | `public readonly record struct : IComparable<StateChangeRuleId>`（`[KernelProvenImmutable]`） | `public int Index`, `public SymbolName Name`, `public int Order`, `public bool IsValid` | 公开构造器，全只读 | `Index >= 0`（否则 `ArgumentOutOfRangeException`），`Name.IsValid == true`（否则 `ArgumentException`），`Order` 允许任意 `int`（含负数/零/正数）。`default`：`Name.IsValid == false` → `IsValid == false`，排序位于所有有效值之前。`CompareTo` 严格按 `(Order, Index)` 升序 |
| `StateChangeRuleEntry` | `internal sealed class` | `Id`, `WatchedStateSlots`（`ImmutableSortedSet<int>`）, `TargetCommand`（`OperationToken`）, `DefaultRejectionDisposition`, `AllowManualExecutionWhenBlocked`, `Evaluator` | 构造期只读 | `Id.IsValid`、`WatchedStateSlots` 非空、`TargetCommand.IsValid`、`Evaluator` 非空；`Create<TPayload>` 自动绑定目标命令的 `PayloadIsolation.Freeze` |

### 2.3 冻结注册项与 `MessageRouter`（`MessageRouter.cs`）

| 类型 | 关键字段 / 属性 | 权限与构造不变式 |
|---|---|---|
| `QueryRegistration` | `Index`, `Namespace`, `Name`, `RequestType`, `ResultType`, `RequestIsolation`, `ResultIsolation`, `ExecuteFrozen` | `RequestIsolation.ValueType == RequestType`、`ResultIsolation.ValueType == ResultType`；`ExecuteFrozen` 固定执行 `Materialize(req) -> handler(view, req) -> Freeze(res)` |
| `CommandRegistration` | `Token`, `PayloadType`, `PayloadIsolation`, `AllowExternalSubmission`, `AllowedDeferredCallers`, `AllowAllParticipantsToDefer`, `DefaultRejectionDisposition`, `AllowManualExecutionWhenBlocked`, `ExecuteFrozen` | `CanDeferFrom(caller) = AllowAllParticipantsToDefer \|\| AllowedDeferredCallers.Contains(caller)`；**不隐式放行任何未列入白名单的参与者（包括 `TargetParticipant` 自身）**；每次执行（含阻塞恢复重试）均重新 `Materialize(frozenPayload)` |
| `ParticipantOperationRegistration` | `Token`, `RequestType`, `ResultType`, `AllowedCallers`, `AllowAllParticipants`, `ExecuteFrozen` | `CanInvokeFrom(caller) = AllowAllParticipants \|\| AllowedCallers.Contains(caller)`；拒绝时若 `result.Rejection == null`（如 `default`）自动补齐 `participant.rejected` 兜底原因，不冻结 `Value` |
| `FactRegistration` | `Index`, `Namespace`, `Name`, `Issuer`, `Isolation` | 仅允许 `registration.Issuer.Equals(issuer)` 签发 |
| `MessageRouter` | `Scope`, `_queries`, `_commands`, `_participantOperations`, `_facts`, `_stateChangeRules`（均为 `ImmutableArray`） | 构造期归一化 `IsDefault` 为 `.Empty`；逐表验证 `Index == i` / `Token.RegistrationIndex == i` 及 `Scope` 归属；验证每条规则 `TargetCommand` 存在且 `MatchesToken` 匹配；按 `StateChangeRuleId.CompareTo` 即 `(Order, Index)` 预排序 `_stateChangeRules` |

> **装配期唯一性约束（由 `RuntimeBuilder` 强制）**：`Query`、`Command`、`ParticipantOperation`、`Fact` 在**各自类别内**按 `(Namespace.Value, Name.Value)` 唯一；不同消息类别允许复用相同 `(Namespace, Name)`；`StateChangeRule` 在运行实例内按 `Name.Value`（`StringComparer.Ordinal`）唯一。`RuntimeBuilder` 为全部消息载荷/请求/结果创建的隔离器默认 `allowNull: false`。

---

## 3. 核心算法、值隔离边界、线程安全、生命周期与复杂度

### 3.1 同步参与者调用与双向值隔离（R04）

```mermaid
flowchart LR
    Caller["调用方参与者帧 (A)"] -->|"1. BelongsTo 检查"| Ext["TransactionMessagingExtensions.Invoke"]
    Ext -->|"2. RequestIsolation.Freeze(req)"| Hook["context.InvokeInternal(token, frozenReq)"]
    Hook -->|"3. GuardMutate + CallDepth 校验"| Sess["TransactionSession.InvokeParticipant"]
    Sess -->|"4. Token & 白名单校验"| Router["MessageRouter.InvokeParticipant"]
    Router -->|"5. 暂停父帧 A, 压入子帧 B (共享 Draft)"| Child["ParticipantOperationRegistration.ExecuteFrozen"]
    Child -->|"6. RequestIsolation.Materialize(frozenReq)"| Handler["handler(bCtx, isolatedReq)"]
    Handler -->|"7a. Accept: ResultIsolation.Freeze(res)"| Back["恢复父帧 A -> ResultIsolation.Materialize"]
    Handler -->|"7b. Reject: 补齐 RejectionReason"| Mark["Draft.MarkRejected(reason) (直接调用)"]
```

- **`TryInvokeCandidate` 隔离包装**：先检查 `operation.BelongsTo(context.Scope)`（避免未初始化 Codec 操作在 `TryCandidate` 中误报 `Direct` 不可变证明失败；若失败仍经 `InvokeInternal` 触发帧守卫与事务毒化），再调用 `context.TryCandidate(mode, child => child.Invoke(operation, request), operation.ResultCodec, localValidator)`，实现请求/结果双隔离 + 候选回滚 + R03 `Local`/`Full` 校验模式。
- **跨实例/默认句柄防碰撞路由**：
  - `Invoke` / `TryInvokeCandidate` / `Defer` 传入 `operation.Token` / `command.Token`（内部携带原始 `Scope`，在 `MessageRouter` 中 `BelongsTo(Scope)` 必失败并由 `TransactionSession` 毒化）；
  - `RecordFact` / `QueryBefore` / `QueryCurrent` 因窄钩子按 `int index` 传参，遇到 `!BelongsTo(context.Scope)` 时**统一映射为 `-1`**（绝不透传跨实例句柄的原始 `RegistrationIndex`），避免撞上本实例同索引槽位，同时确保 `TransactionSession` 先执行帧守卫并毒化事务。
- **令牌交叉误用防护**：`MessageRouter.MatchesToken` 校验 `expected.Equals(actual)` 且 `Namespace`、`Name`、`TargetParticipant` 全部相等，防止索引同为 `0` 的 `ParticipantOperation` 令牌被误当作 `Command` 令牌解析。
- **`Freeze` 异常被回调 `catch` 的精确边界**（对应 `layer1_decisions.md` 遗留项 #2）：对有效同实例句柄，`TransactionMessagingExtensions` 在进入 `*Internal` 之前调用 `Freeze(...)`；若未捕获，外层 `ExecuteTopLevel` / `TryCandidate` 会捕获并毒化会话；若用户回调主动 `catch` `ArgumentNullException` 或 Codec `InvalidOperationException` 并继续返回 `Accept()`，草稿本身未被修改，但因尚未进入 `*Internal`，不会触发会话毒化。

### 3.2 R06 静态状态变化路由求值算法（G05 / FIX-01）

1. **触发时机**：**仅**在顶层 `TransactionSession.FinalizeRoot` 第 4 步全部全局最终约束通过之后触发；初始化（`Revision 0`）、外部接纳、纯读/查询、无关状态写入、被拒候选、正常拒绝命令、最终约束拒绝与异常故障事务**均不触发**。
2. **快速路径**：`_stateChangeRules.IsEmpty || writtenSlots.IsEmpty` 时直接返回 `ImmutableArray<DerivedWorkSpec>.Empty`，零分配。
3. **确定性顺序与单提交合并**：按构造期已排序的 `_stateChangeRules`（`(Order, Index)` 升序）依次遍历；每条规则调用 `rule.MatchesAny(writtenSlots)`：
   - 比较 `WatchedStateSlots.Count` 与 `writtenSlots.Count`，**遍历较小集合并在较大 `ImmutableSortedSet<int>` 中执行 `Contains`**，零临时交集分配；
   - 只要命中至少 1 个显式写入槽位（**含同值显式写入**），即返回 `true` 且仅调用 `rule.Evaluator(view)` **一次**（自动合并多键变更与重复写入）；
   - 纯只读谓词 `StateChangePayloadFactory<TPayload>` 可读取 `view.Before` 与 `view.Current` 精确过滤无实质变化的同值写入；返回 `false` 则跳过。
4. **原子暂存与回滚**：若返回 `true`，`StateChangeRuleEntry` 立即调用目标命令的 `PayloadIsolation.Freeze(payload)`；回到 `FinalizeRoot` 第 5 步后逐条校验 `MaxDerivedWorkPerTransaction` 与 `MaxPendingWork`（`TotalCount`），以 `EffectiveAt = _rootDraft.Now`、`Microstep = checked(BaseMicrostep + 1)`、`Issuer = WorkIssuer.FromStateChangeRule(rule.Id.Index)`、`CauseWorkId = _causeWorkId` 暂存入 `_rootDraft.PendingWork`。若工厂抛异常或任一预算/容量超限，**整个原事务原子回滚**，绝不静默丢弃派生工作。

### 3.3 并发线程安全与生命周期

- **装配期**：在 `RuntimeBuilder` 上单线程注册，返回句柄；`Build()` 构造并冻结 `MessageRouter`。
- **运行期**：`MessageRouter`、四类 `*Registration`、`StateChangeRuleEntry` 与全部句柄均彻底不可变、无任何可变字段；外部多线程并发调用 `KernelRuntime.ExecuteQuery`（内部调 `MessageRouter.ExecuteExternalQuery`）与 `SubmitCommandAsync`（内部调 `ResolveExternalCommand` 与 `isolation.Freeze`）完全无锁线程安全。
- **事务内查询帧挂起**：`QueryBefore` / `QueryCurrent` 通过 `TransactionSession.ExecuteQuery` 将 `_activeFrame` 暂置为 `null` 并向 `QueryHandler` 颁发受限 `ScopedReadOnlyStateView`（继承当前参与者的 `AllowedReaders` 读权限），防止查询处理器通过捕获的 `TransactionContext` 旁路写入草稿；返回后视图立即失效。

### 3.4 时间与空间复杂度

设 $R$ 为已注册 R06 规则总数，$W = |\text{writtenSlots}|$，$S_i = |\text{WatchedStateSlots}_i|$，$D$ 为实际产出派生工作数：

| 操作 | 时间复杂度 | 空间 / 分配特征 |
|---|---|---|
| `ResolveCommand` / `ResolveExternalCommand` / `ExecuteExternalQuery` 索引解析 | $O(1)$ | `ImmutableArray` 索引访问，零查找分配 |
| `CanInvokeFrom` / `CanDeferFrom` 白名单校验 | $O(\log |\text{Allowed}|)$ | `ImmutableHashSet` 查找（`AllowAll* == true` 时 $O(1)$） |
| `Invoke` / `QueryBefore` / `QueryCurrent`（Direct） | $O(1)$ 路由 + 处理器耗时 | 零字节编解码分配（值类型装箱/拆箱） |
| `Invoke` / `QueryBefore` / `QueryCurrent`（Codec） | $O(1)$ 路由 + 2×(`Encode`+拷贝+`Decode`)（请求与结果各跨越一次冻结/物化边界） | 请求与结果均为全新独立对象图 |
| `Defer` | $O(|P| + \log N)$（$|P|$ 为前提数，$N$ 为待处理工作数）+ 载荷冻结 | `preconditions` 已为 `ImmutableArray` 时零复制，否则复制为 `ImmutableArray` |
| `RecordFact` | $O(1)$ 授权 + $O(\log F)$（`ImmutableList.Add`）+ 载荷冻结 | $F$ 为当前草稿事实数 |
| `StateChangeRuleEntry.MatchesAny` | $O(\min(W, S_i) \cdot \log(\max(W, S_i)))$ | **零临时集合分配** |
| `MessageRouter.EvaluateStateChangeRules` | $O(\sum_{i=1}^{R} \min(W, S_i)\log(\max(W, S_i)) + \sum_{\text{matched}} T_{\text{eval}})$ | 无匹配或无写入时零分配；仅当 $D > 0$ 时创建 `Builder` |
| `MessageRouter` 构造期规则排序 | $O(R \log R)$（仅 `Build()` 执行一次） | 按 `(Order, Index)` 冻结排序 |

---

## 4. 公开接口签名及返回 / 异常 / 拒绝 / 故障矩阵

### 4.1 公开委托签名（`MessageDelegates.cs`）

```csharp
public delegate TResult QueryHandler<in TRequest, out TResult>(IReadOnlyStateView view, TRequest request);
public delegate CommandResult CommandHandler<in TPayload>(TransactionContext context, TPayload payload);
public delegate ParticipantResult<TResult> ParticipantHandler<in TRequest, TResult>(TransactionContext context, TRequest request);
public delegate bool StateChangePayloadFactory<TPayload>(TransactionValidationView view, out TPayload payload);
```

### 4.2 `TransactionMessagingExtensions` 公开扩展方法矩阵

| 方法签名 | 正常返回 | 正常拒绝 | 前置条件失败 / 参数错误 | 运行故障与毒化语义 |
|---|---|---|---|---|
| `ParticipantResult<TResult> Invoke<TRequest, TResult>(this TransactionContext context, ParticipantOperation<TRequest, TResult> operation, TRequest request)` | `IsAccepted == true` + 隔离 `Value` | 被调方返回 `Reject` → 立即 `callerDraft.MarkRejected(reason)` 并返回 `IsRejected == true`（**不毒化**，但不可再写或提交） | `context == null` 或 `request == null`（未允许空值）→ `ArgumentNullException` | `default`/跨实例 `operation`、帧失效/跨线程、草稿已拒绝、会话已毒化、结果返回 `null` 或解码失败 → `InvalidOperationException`（经 `InvokeInternal` **毒化**）；未在 `allowedCallers` → `UnauthorizedAccessException`（**毒化**）；超 `MaxParticipantCallDepth` → `TransactionBudgetExceededException`（**毒化**） |
| `CandidateResult<TResult> TryInvokeCandidate<TRequest, TResult>(this TransactionContext context, ParticipantOperation<TRequest, TResult> operation, TRequest request, CandidateValidationMode mode = CandidateValidationMode.Local, LocalCandidateValidator? localValidator = null)` | 合并至直接父草稿，返回 `IsAccepted == true` + 隔离 `Value`（自动透传 `operation.ResultCodec`） | 被调方拒绝或 `Local`/`Full` 校验未通过 → 丢弃子草稿，返回 `IsRejected == true` + `Rejection`（**不毒化**） | `context == null` → `ArgumentNullException` | `default`/跨实例 `operation` → 经 `InvokeInternal` 抛 `InvalidOperationException`（**毒化**）；未授权 → `UnauthorizedAccessException`（**毒化**）；超 `MaxCandidateDepth`/`MaxCandidateAttemptsPerTransaction`/`MaxParticipantCallDepth` → `TransactionBudgetExceededException`（**毒化**）；返回 `null` 或子回调异常 → **毒化**（`TryCandidate` 内部要求结果非 `null`） |
| `WorkId Defer<TPayload>(this TransactionContext context, CommandKey<TPayload> command, TPayload payload, LogicalInstant? effectiveAt = null, IReadOnlyList<StatePrecondition>? preconditions = null)` | 暂存后续命令，返回永不复用 `WorkId`（`effectiveAt == null` 取 `CurrentInstant` 且落入 `Microstep + 1`；未来时刻 `Microstep = 0`） | — | `context == null` 或 `payload == null` → `ArgumentNullException` | `default`/跨实例 `command`、`effectiveAt < CurrentInstant`、前提含无效/跨实例 `StateKeyId`、帧失效/草稿已拒绝 → `InvalidOperationException`（**毒化**）；未在 `allowedDeferredCallers` → `UnauthorizedAccessException`（**毒化**）；超 `MaxDerivedWorkPerTransaction` / `MaxPendingWork` → `TransactionBudgetExceededException`（**毒化**）；序号/微步溢出 → `OverflowException`（**毒化**） |
| `void RecordFact<TPayload>(this TransactionContext context, FactKey<TPayload> fact, TPayload payload)` | 将已冻结事实追加至当前草稿 `StagedFacts`（提交后分配 `FactCoordinate`） | — | `context == null` 或 `payload == null` → `ArgumentNullException` | `default`/跨实例 `fact`（映射 index `-1`）、帧失效/草稿已拒绝 → `InvalidOperationException`（**毒化**）；非唯一 `Issuer` → `UnauthorizedAccessException`（**毒化**）；超 `MaxFactsPerTransaction` → `TransactionBudgetExceededException`（**毒化**） |
| `TResult QueryBefore<TRequest, TResult>(this TransactionContext context, QueryKey<TRequest, TResult> query, TRequest request)` | 在挂起活动帧的 `Before` 视图执行并返回隔离结果（零状态写入） | — | `context == null` 或 `request == null` → `ArgumentNullException` | `default`/跨实例 `query`（映射 index `-1`）、帧失效/跨线程、查询内偷用捕获的 `TransactionContext`、返回 `null`/编解码失败 → `InvalidOperationException`（**毒化**）；查询读取当前参与者无权读的状态槽位 → `UnauthorizedAccessException`（**毒化**） |
| `TResult QueryCurrent<TRequest, TResult>(this TransactionContext context, QueryKey<TRequest, TResult> query, TRequest request)` | 在挂起活动帧的 `Current` 草稿视图执行并返回隔离结果 | — | 同 `QueryBefore` | 同 `QueryBefore` |

### 4.3 `RuntimeBuilder` / `KernelRuntime` 相关公开入口速查

| 入口 | 失败 / 拒绝语义 |
|---|---|
| `RuntimeBuilder.RegisterQuery` / `RegisterCommand` / `RegisterParticipantOperation` / `RegisterFact` | 已 `Build()`、同类别 `(ns, name)` 重复、跨实例/未初始化 `ParticipantId`、未提供 codec 且类型未通过 `DirectValueSafety` → `InvalidOperationException`；无效 `NamespaceId`/`SymbolName` → `ArgumentException`；委托为 `null` → `ArgumentNullException` |
| `RuntimeBuilder.RegisterStateChangeRule` | 空 `watchedStates` → `ArgumentException`；重复规则名、已 `Build()`、跨实例/`default` 状态键或目标命令 → `InvalidOperationException`；`watchedStates`/`payloadFactory` 为 `null` → `ArgumentNullException` |
| `KernelRuntime.SubmitCommand` / `SubmitCommandAsync` | `allowExternalSubmission == false` → `UnauthorizedAccessException`；`default`/跨实例 `CommandKey` 或载荷类型失配 → `InvalidOperationException`；`payload == null` → `ArgumentNullException`（均在进入队列锁前快速失败，不递增 `Revision`） |
| `KernelRuntime.ExecuteQuery` | `default`/跨实例 `QueryKey` 或签名失配 → `InvalidOperationException`；`request == null` → `ArgumentNullException`；纯读不递增 `Revision`（幂等空副作用） |

---

## 5. 语义失明与层级依赖自检

| 检查项 | 预期契约 | 实际源码路径与核验证据 |
|---|---|---|
| **层级依赖 DAG** | 仅允许引用 `Primitives`、`State`、`Transactions`；**零引用 `Scheduling` 与 `Runtime`** | 全目录 5 个 `.cs` 文件实际 `using` 仅含：`System.Collections.Immutable`、`System.Globalization`、`System.Runtime.CompilerServices`、`Avls.Kernel.Primitives`、`Avls.Kernel.State`、`Avls.Kernel.Transactions` |
| **反向依赖检查** | `Transactions` 零引用 `Messaging` | `MessageRouter` 显式实现 `Avls.Kernel.Transactions.ITransactionDispatcher`；扩展方法置于 `Messaging` 命名空间 |
| **零可变静态状态** | 不得存在可变静态字段、全局路由注册表或全局事件总线 | 全目录 5 个 `.cs` 文件**零静态字段**（连 `static readonly` 字段亦无） |
| **禁止广播总线与 `OwnsTopic`** | R06 仅支持静态装配期注册、按显式 `StateKeyId` 槽位集合匹配的受控派生，无主题字符串路由与 `OwnsTopic` | `StateChangeRuleEntry` 仅持有 `ImmutableSortedSet<int> WatchedStateSlots` 与强绑定 `OperationToken TargetCommand` |
| **时间与纯度红线** | 零 `DateTime.Now`、`DateTimeOffset.Now`、`System.Random`、`System.IO`、`System.Net`、`#pragma warning disable` | 由 `ArchitectureBoundaryTests.ProductionKernelSources_ContainZeroForbiddenSemanticOrImpureTokens` 与 `KernelAssembly_HasZeroMutableStaticFields` 双重守护 |

---

## 6. 最小可编译接入示例

以下示例严格使用 `RuntimeBuilder`、`KernelRuntime` 与 `Avls.Kernel.Messaging` 当前公开 API，完整覆盖五类消息语义（`Query`、`Command`、`ParticipantOperation`、`Defer`、`RecordFact`）、可变 `Codec` 双向隔离（R04）及不改发起方挂载 R06 状态变化观察者规则（合并多键写入至单条 `Microstep == 1` 派生工作）：

```csharp
using Avls.Kernel.Messaging;
using Avls.Kernel.Primitives;
using Avls.Kernel.Runtime;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

namespace Avls.Examples;

/// <summary>
/// 演示 <c>Avls.Kernel.Messaging</c> 五类消息语义、R04 双向隔离协作与 R06 状态变化路由的最小示例。
/// </summary>
public static class MessagingMinimalExample
{
    private sealed class MutableQuoteReq
    {
        public int Amount { get; set; }
        public List<string> Notes { get; set; } = [];
    }

    private sealed class MutableQuoteRes
    {
        public int AcceptedAmount { get; set; }
        public List<string> Trail { get; set; } = [];
    }

    /// <summary>
    /// 装配并运行包含查询、命令、Codec 参与者操作、延迟命令、事实记录与 R06 观察者规则的最小示例。
    /// </summary>
    public static void Run()
    {
        var ns = new NamespaceId("demo.msg");
        var obsNs = new NamespaceId("mod.obs");
        var reqCodec = new JsonValueCodec<MutableQuoteReq>();
        var resCodec = new JsonValueCodec<MutableQuoteRes>();

        var builder = new RuntimeBuilder();
        var actorA = builder.RegisterParticipant(ns, new SymbolName("actor_a"));
        var actorB = builder.RegisterParticipant(ns, new SymbolName("actor_b"));
        var ownA = builder.RegisterOwner(ns, new SymbolName("own_a"), actorA);
        var ownB = builder.RegisterOwner(ns, new SymbolName("own_b"), actorB);

        var balanceA = builder.RegisterDirectState(ownA, new SymbolName("balance"), 100);
        var balanceB = builder.RegisterDirectState(ownB, new SymbolName("balance"), 50);

        // 1. 只读查询（外部与事务内 QueryBefore/QueryCurrent 共用）。
        var totalQuery = builder.RegisterQuery<Unit, int>(
            ns,
            new SymbolName("total_balance"),
            (view, _) => view.Read(balanceA) + view.Read(balanceB));

        // 2. 事实键（仅 actorA 有权签发）。
        var settledFact = builder.RegisterFact<string>(ns, new SymbolName("settled"), actorA);

        // 3. 内部延迟命令（禁止外部提交，仅显式授权 actorA 延迟安排）。
        var followUpCmd = builder.RegisterCommand<string>(
            ns,
            new SymbolName("follow_up"),
            actorA,
            (_, _) => CommandResult.Accept(),
            allowExternalSubmission: false,
            allowedDeferredCallers: [actorA]);

        // 4. 强类型同步参与者操作（R04：请求与结果均由 JsonValueCodec 双向隔离）。
        var creditBOp = builder.RegisterParticipantOperation<MutableQuoteReq, MutableQuoteRes>(
            ns,
            new SymbolName("credit_b"),
            actorB,
            (ctx, req) =>
            {
                if (req.Amount <= 0)
                {
                    return ParticipantResult<MutableQuoteRes>.Reject("amount.invalid", "Amount must be positive.");
                }

                // 原地修改 req 副本不会影响调用方原对象。
                req.Notes.Add("callee-mutated");
                ctx.Write(balanceB, ctx.ReadCurrent(balanceB) + req.Amount);
                return ParticipantResult<MutableQuoteRes>.Accept(new MutableQuoteRes
                {
                    AcceptedAmount = req.Amount,
                    Trail = [$"credited:{req.Amount}"],
                });
            },
            allowedCallers: [actorA],
            requestCodec: reqCodec,
            resultCodec: resCodec);

        // 5. 发起方命令：对后续挂载的观察者模块零依赖。
        var transferCmd = builder.RegisterCommand<int>(
            ns,
            new SymbolName("transfer"),
            actorA,
            (ctx, amount) =>
            {
                // 通过 TryInvokeCandidate 试探非法负值（自动回滚且透传 resCodec）。
                var badTry = ctx.TryInvokeCandidate(creditBOp, new MutableQuoteReq { Amount = -1 });
                if (!badTry.IsRejected)
                {
                    return CommandResult.RejectAndSettle("demo.unexpected", "Expected negative quote rejection.");
                }

                var beforeTotal = ctx.QueryBefore(totalQuery, Unit.Value);
                ctx.Write(balanceA, ctx.ReadCurrent(balanceA) - amount);

                var req = new MutableQuoteReq { Amount = amount, Notes = ["orig"] };
                var creditRes = ctx.Invoke(creditBOp, req);
                if (!creditRes.IsAccepted)
                {
                    return CommandResult.RejectAndSettle(creditRes.Rejection!.Value);
                }

                var afterTotal = ctx.QueryCurrent(totalQuery, Unit.Value);
                if (beforeTotal != afterTotal || req.Notes.Count != 1)
                {
                    return CommandResult.RejectAndSettle("demo.invariant", "Conservation or request isolation broken.");
                }

                _ = ctx.Defer(followUpCmd, "future-check", effectiveAt: new LogicalInstant(10));
                ctx.RecordFact(settledFact, $"transferred:{creditRes.Value.AcceptedAmount}");
                return CommandResult.Accept();
            });

        // 6. R06 静态状态变化路由：不修改 transferCmd，事后独立挂载观察者模块。
        var observer = builder.RegisterParticipant(obsNs, new SymbolName("observer"));
        var ownObs = builder.RegisterOwner(obsNs, new SymbolName("own_obs"), observer);
        var observedCount = builder.RegisterDirectState(ownObs, new SymbolName("audit_hits"), 0);
        var lastMoved = builder.RegisterDirectState(ownObs, new SymbolName("last_moved"), 0);

        var notifyAuditCmd = builder.RegisterCommand<int>(
            obsNs,
            new SymbolName("notify_audit"),
            observer,
            (ctx, moved) =>
            {
                ctx.Write(observedCount, ctx.ReadCurrent(observedCount) + 1);
                ctx.Write(lastMoved, moved);
                return CommandResult.Accept();
            },
            allowExternalSubmission: false);

        // 同时监听 balanceA 与 balanceB；同一次提交两者都写，规则仍合并为仅求值 1 次。
        _ = builder.RegisterStateChangeRule(
            new SymbolName("watch_balances"),
            [balanceA.Id, balanceB.Id],
            notifyAuditCmd,
            (TransactionValidationView view, out int moved) =>
            {
                moved = view.Current.Read(balanceB) - view.Before.Read(balanceB);
                return moved != 0;
            },
            order: 0);

        using var runtime = builder.Build();
        var initTotal = runtime.ExecuteQuery(totalQuery, Unit.Value);

        _ = runtime.SubmitCommand(transferCmd, 25);
        var adv0 = runtime.AdvanceTo(LogicalInstant.Zero); // 执行 transfer (m=0) + 派生 notify_audit (m=1)
        var snap = runtime.GetSnapshot();

        if (initTotal != 150
            || adv0.Status != AdvanceStatus.Completed
            || adv0.Commits.Length != 2
            || snap.Read(balanceA) != 75
            || snap.Read(balanceB) != 75
            || snap.Read(observedCount) != 1
            || snap.Read(lastMoved) != 25)
        {
            throw new InvalidOperationException("Messaging example assertion failed.");
        }
    }
}
```

---

## 7. 单元 / 集成 / 反例测试覆盖矩阵

> **执行状态说明**：以下列出仓库中实际通过主控统一构建与测试的测试类与测试方法名（`Avls.sln` Release `-warnaserror` 0 警告 0 错误，全量 `364/364` 通过，§6 最小示例零警告编译通过；最终 HEAD SHA 与完整日志见 [`layer1_execution_report.md`](./layer1_execution_report.md)）。

### 7.1 `MessagingAndStateChangeTests`（`tests/Avls.Kernel.Tests/Messaging/MessagingAndStateChangeTests.cs`，共 19 个测试：17 Fact + 2 Theory）

| 测试方法名 | 源码行 | 类型 | 关联编号 | 检验内容与证据要点 |
|---|---|---|---|---|
| `FiveMessageSemantics_EndToEnd_QueryCommandInvokeDeferAndRecordFact` | L58 | Fact | F05 / F06 / R10 | 端到端串联外部/事务内 Codec 查询（`Before`/`Current` 区分）、命令、`Invoke`、同刻与未来 `Defer`、可变 `RecordFact` 冻结隔离 |
| `ParticipantInvocation_ThreeStepChain_ReturnsStructuredProposal` | L213 | Fact | R04 / G04 | 三步调用链 `A -> B -> C` 返回多字段 `ProposalStep`，验证零临时权威状态传值与 `CallDepth` 递增 `1, 2, 3` |
| `ParticipantInvocation_MutableCodecRequestAndResult_MutatedAfterBoundary_RemainsIsolated` | L307 | Fact | R04 / G04 / F02 | 被调方原地篡改请求、返回后篡改捕获结果、调用方/外部读者篡改返回值均不污染权威状态与快照 |
| `ParticipantInvocation_DirectRejection_MarksDraftRejectedEvenIfCallerIgnoresIt` | L426 | Fact | R04 / G04 | 被调方拒绝前写入回滚；直接调用拒绝置 `Draft.IsRejected`，调用方忽略返回 `Accept` 仍按 `WorkRejectionSettlement` 回滚 |
| `ParticipantInvocation_TryInvokeCandidate_IsolatesRejectionWithCodecResult` | L488 | Fact | R02 / R03 / R04 / G04 | `TryInvokeCandidate` 隔离规则拒绝与 `Full` 模式最终约束拒绝，自动透传 `ResultCodec`，`WorkId` 严格递增 |
| `DuplicateRegistrations_ThrowInvalidOperationException` | L603 | Fact | F01 | 状态、查询、命令、参与者操作、事实、R06 规则、最终约束、网格、预测重复注册抛异常；跨类别允许同名 |
| `UnauthorizedParticipant_MessageOperation_ThrowsAndPoisonsEvenIfCaught` | L665 | Theory | F01 / F05 | 4 组用例（`invoke`/`try_invoke`/`defer`/`record_fact`）：越权抛 `UnauthorizedAccessException` 并毒化，捕获返回 `Accept` 仍转阻塞（`security.unauthorized`） |
| `ExternalSubmission_WhenDisallowed_ThrowsUnauthorizedAccessException` | L746 | Fact | F01 | `allowExternalSubmission: false` 的命令在 `SubmitCommand` 与 `SubmitCommandAsync` 均抛 `UnauthorizedAccessException` 且不改根 |
| `ForeignAndDefaultMessageKeys_InsideTransaction_ThrowAndPoisonEvenIfCaught` | L784 | Theory | F01 / FIX-09 | 12 组用例（`default`/`foreign` × 6 扩展方法，同 `RuntimeId` 与同索引碰撞构造）及外部入口均抛 `InvalidOperationException` 并毒化事务 |
| `QueryInsideTransaction_SuspendsActiveFrame_BlockingCapturedContextWrite` | L898 | Fact | F05 | `QueryCurrent` 期间挂起活动帧，查询处理器试图通过捕获的 `TransactionContext` 旁路写入抛异常并毒化 |
| `StateChangeRule_NewObserverAddedWithoutTouchingInitiator_ReceivesDerivedWork` | L950 | Fact | R06 / G05 / F14 | 不修改发起方处理器挂载新观察者，验证派生工作 `Microstep == 1`、`WorkIssuerKind.StateChangeRule`、`RuleIndex` 与 `CauseWorkId` |
| `StateChangeRule_MultipleWatchedKeysWrittenInSameCommit_CoalescesIntoSingleEvaluation` | L1018 | Fact | R06 / G05 | 单提交多次写入 `s1/s2/s3`（含重复订阅 `s1`），规则合并为求值 1 次、派生 1 条工作 |
| `StateChangeRule_ExplicitSameValueWrite_TriggersRuleAndPredicateFiltersNoOp` | L1079 | Fact | R06 / G05 | 显式同值写（`10 -> 10`）触发规则求值，纯只读谓词可通过比较 `Before`/`Current` 精确过滤 |
| `StateChangeRule_NeverTriggeredByUnrelatedReadAdmissionRejectedCandidateOrFault` | L1170 | Fact | R06 / G05 / FIX-01 | 读/查询、外部接纳、无关写、被拒候选写、正常拒绝、最终约束拒绝与异常故障均零触发 |
| `StateChangeRule_EvaluatesAndExecutesDerivedWorkInDeterministicOrderThenIndex` | L1285 | Fact | R06 / G05 | 5 条规则含负/零/正 `Order` 与同序平局，严格按 `(Order, Index)` 求值并按同序执行派生命令 |
| `StateChangeRule_ExceedingMaxDerivedWorkPerTransaction_RollsBackEntireTransaction` | L1352 | Fact | R06 / G05 / F06 | 规则派生超 `MaxDerivedWorkPerTransaction` 返回 `BudgetExhausted`（`budget.MaxDerivedWorkPerTransaction`）并整体回滚 |
| `StateChangeRule_ExceedingMaxPendingWork_RollsBackEntireTransaction` | L1413 | Fact | R06 / G05 / FIX-02 | 满容量下第 2 条规则触发 `MaxPendingWork` 整体回滚原状态与第 1 条规则派生，绝不静默丢弃 |
| `StateChangeRule_ThrowingPredicate_PoisonsAndRollsBackEntireTransaction` | L1481 | Fact | R06 / G05 | 规则载荷工厂抛异常毒化并回滚状态、显式 `Defer` 与 `RecordFact`，原工作转入阻塞 |
| `StateChangeRule_RegistrationValidation_RejectsInvalidArguments` | L1537 | Fact | R06 / G05 | 拒绝空监听集合、跨实例/`default` `StateKeyId` 与跨实例/`default` `CommandKey` |

### 7.2 跨模块集成与场景验证交叉引用

| 测试类 | 测试方法名 | 源码行 | 关联编号 | 验证侧重点 |
|---|---|---|---|---|
| `ArchitectureBoundaryTests` | `SourceFiles_FollowStrictAcyclicNamespaceDependencyDag` / `CompiledAssemblyTypes_FollowStrictAcyclicNamespaceDependencyDag` | L77 / L125 | F15 | `Messaging` 与 `Scheduling` 零互依赖、零依赖 `Runtime` |
| `NestedCollaborationAndOutboxTests` | `NestedCollaboration_LocalOuterCandidateWithReconcilerAndAuditRule_CommitsCleanly` | L655 | G01–G05 | `TryInvokeCandidate` + 隔离 `AllocationProposal` + `AuditObserver` R06 合并端到端验证 |
| `RuntimeLifecycleAndConcurrencyTests` | `SynchronousRecursion_HitsMaxParticipantCallDepth_RollsBackAndBlocksWork` | L182 | F07 | `A -> B -> A` 同步 `Invoke` 递归触及 `MaxParticipantCallDepth` |
| `RuntimeLifecycleAndConcurrencyTests` | `CrossTransactionSameInstantLoop_HitsMaxWorkItemsPerInstant_RequiresExplicitAdditionalBudget` / `CrossTransactionSameInstantLoop_HitsMaxMicrostepPerInstant_RequiresExplicitAdditionalBudget` | L248 / L334 | F07 / FIX-08 | 跨事务同刻 `Defer` / R06 派生环路预算保护 |

---

## 8. 版本演进记录

| 日期 | 分支 / 提交基线 | 变化原因 | 影响范围 | 相对 L1 R1 的迁移与兼容说明 |
|---|---|---|---|---|
| `2026-12-05` | 分支 `kernel-redesign/layer1-r2` · 起点基线 `ec68cdc`（含前置 L0 收口 `a354b37`） | 执行 Layer 1 第二轮独立重开发（`D2-L1-R2`），落地 ADR-02 零循环解耦、R04 强类型双向隔离参与者调用与 R06 静态选择性状态变化路由 | `src/Avls.Kernel/Messaging/` 全部 5 个文件与 `MessagingAndStateChangeTests.cs` | 1. **R04 升级**：取代 L1 R1 返回 `void` 的 `Invoke<T>` 与仅返回 `bool` 的处理器；`ParticipantOperation<TRequest, TResult>` 支持强类型隔离请求、强类型隔离暂存返回值与结构化 `RejectionReason`，新增 `TryInvokeCandidate` 自动透传 `ResultCodec`。<br>2. **R06 新增**：新增静态选择性 `RegisterStateChangeRule`，取代发起方硬编码 `Invoke`/`Defer` 通知观察者的耦合；明确禁止全局广播总线与动态主题订阅；固定在全局最终约束通过后求值（FIX-01）。<br>3. **ADR-02 扩展方法迁移**：`Invoke`、`TryInvokeCandidate`、`Defer`、`RecordFact`、`QueryBefore`、`QueryCurrent` 以 `TransactionMessagingExtensions` 暴露，调用方须引入 `using Avls.Kernel.Messaging;`。<br>4. **最小权限收紧**：`allowedDeferredCallers` 与 `allowedCallers` 均采用严格显式白名单，默认不隐式放行任何未列出的参与者（含 `TargetParticipant` 自身）；移除旧版 `OwnsTopic`。<br>5. **句柄不可变性边界**：四类强类型消息句柄刻意不标注 `[KernelProvenImmutable]`；如需将命令/操作身份存入 `Direct` 状态，请改存 `.Token`（`OperationToken`）。 |
