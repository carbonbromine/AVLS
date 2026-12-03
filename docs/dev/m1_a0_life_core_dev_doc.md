# Avls.Life.Core A0 领域契约开发手册

> 状态：A0 纯领域数据契约已实现并通过本地确定性测试；不是 A1/A2，也不代表注意力、分配、注册表或恢复调度已实现。
> 基线：`main @ 2c707c2cdbd5cd9588e87be96b94641a7389ecad`。
> 范围：[M1 V2 契约](m1_v2_contract.md) 的 D4、[Life Core 设计稿](../life_attention_design_proposal.md) 第 2–5 节与 6.2 节。
> 文件所有权：本包只新增 `src/Avls.Life.Core/**`、`tests/Avls.Life.Core.Tests/**` 与本文件；未修改 `Avls.sln`、`Directory.Build.props`、`src/Avls.Kernel/**` 或其他代理文件。

## 1. 模块定位与依赖图

A0 是 Life Core 的纯领域契约层：只冻结不可变数据形状与构造期校验，不依赖 Kernel、模型服务、宿主、数据库或时钟实现。项目文件 [Avls.Life.Core.csproj](../../src/Avls.Life.Core/Avls.Life.Core.csproj) 没有任何 `ProjectReference` 或 `PackageReference`；测试项目通过程序集反射在 [DomainBoundaryTests.cs](../../tests/Avls.Life.Core.Tests/DomainBoundaryTests.cs) 中证明该边界。

```mermaid
flowchart LR
    subgraph Common["Avls.Life.Core.Common"]
        IDs["ContextId / ActivityId / StimulusId / IntentionId / MotivationId"]
        Guard["DomainGuard（internal 校验）"]
    end

    subgraph Activities["Avls.Life.Core.Activities"]
        Context["ContextState"]
        Activity["ActivityState"]
        ActivityEnums["ActivityLifecycle / ExecutionMode"]
    end

    subgraph Perception["Avls.Life.Core.Perception"]
        Stimulus["StimulusRecord"]
        Descriptor["StimulusDescriptor"]
        StimulusEnums["StimulusKind / StimulusAvailability / AwarenessStatus"]
    end

    subgraph Motivation["Avls.Life.Core.Motivation"]
        MotivationSignal["MotivationSignal"]
    end

    subgraph Intentions["Avls.Life.Core.Intentions"]
        Behavior["BehaviorIntention"]
        Resume["ResumeIntention"]
        IntentionEnums["BehaviorIntentionStatus / ResumePolicy"]
    end

    subgraph Profiles["Avls.Life.Core.Profiles"]
        Demand["ResourceDemandProfile"]
        Level["ResourceDemandLevel"]
    end

    IDs --> Activities
    IDs --> Perception
    IDs --> Motivation
    IDs --> Intentions
    Guard --> Activities
    Guard --> Perception
    Guard --> Motivation
    Guard --> Intentions
    Guard --> Profiles
    Context -. "仅 ContextId 引用" .-> Activity
    Stimulus -. "仅 StimulusId 引用" .-> MotivationSignal
    Stimulus -. "仅 StimulusId 引用" .-> Behavior
    Activity -. "仅 ActivityId 引用" .-> Resume
    IntentionEnums --> Intentions
    ActivityEnums --> Activities
    StimulusEnums --> Perception
    Level --> Demand
```

依赖方向：所有模块只依赖 `Common` 内部校验与标识；没有反向依赖、没有 Kernel 引用、没有运行时服务。A1/A2 将来可以在同一程序集内增加协调者，但不得把注册表、评分、分配或恢复调度塞回 A0 数据类型。

## 2. 核心实体、枚举与字段不变式字典

### 2.1 稳定强类型标识（[DomainIds.cs](../../src/Avls.Life.Core/Common/DomainIds.cs)）

| 类型 | 用途 | 合法值 | 非法输入 |
| :--- | :--- | :--- | :--- |
| `ContextId` | 客观持续情境 | 非空、非纯空白、无首尾空白、无控制字符的稳定文本；原样保留 | 空白、首尾空白、控制字符 → `ArgumentException` |
| `ActivityId` | 个体活动 | 同上 | 同上 |
| `StimulusId` | 可能被注意的刺激 | 同上 | 同上 |
| `IntentionId` | 行为意图 | 同上 | 同上 |
| `MotivationId` | 候选动机信号 | 同上；A0 新增的第五个强类型 ID，不是 OperationId | 同上 |

共同不变式：

1. 五者都是不同的 `readonly record struct`，没有公开 `op_Implicit` / `op_Explicit`，不能互相隐式转换；测试用反射锁定。
2. `default(TId).IsValid == false`；所有领域记录在构造期拒绝未初始化 ID。
3. `Value` 不做静默 Trim：`" id"` 与 `"id"` 被视为不同身份，因此直接拒绝首尾空白，避免身份漂移。
4. `CompareTo` 使用序数字符串比较，供后续确定性排序使用。

### 2.2 活动枚举（[ActivityEnums.cs](../../src/Avls.Life.Core/Activities/ActivityEnums.cs)）

| 枚举 | 值 | 机制角色/不变式 |
| :--- | :--- | :--- |
| `ActivityLifecycle` | `Created=0`、`Ongoing=1`、`Completed=2`、`Abandoned=3`、`Failed=4` | 领域阶段；“活动存在/终结”不等于“当前执行模式”。A0 不实现转换。 |
| `ExecutionMode` | `Foreground=0`、`Background=1`、`Degraded=2`、`Paused=3` | Life Core 领域模式；不是内核 Operation 状态。进行中可用任一已定义模式；未开始和终态无当前模式。 |

### 2.3 Context 与 Activity

| 记录 | 字段 | 类型 | 不变式 |
| :--- | :--- | :--- | :--- |
| `ContextState` | `Id` | `ContextId` | 必须 `IsValid` |
| | `Kind` | `string` | 非空白；Trim 后保存 |
| | `StartedAt` | `DateTimeOffset` | 规范化为 UTC 偏移零 |
| | `ExpectedEndAt` | `DateTimeOffset?` | 可空；存在时严格晚于 `StartedAt` |
| | `EndedAt` | `DateTimeOffset?` | 可空；存在时严格晚于 `StartedAt`；情境结束不自动取消活动 |
| | `PlaceReference` | `string?` | 空白归一为 `null`，非空 Trim |
| `ActivityState` | `Id` | `ActivityId` | 必须 `IsValid` |
| | `ActivityType` | `string` | 内容方稳定类型键；非空白 |
| | `Context` | `ContextId?` | 只保存引用；非空时必须 `IsValid` |
| | `Lifecycle` | `ActivityLifecycle` | 必须已定义；独立于模式 |
| | `Mode` | `ExecutionMode?` | 仅 Ongoing 必填且必须已定义；其他阶段必须为空；不表示资源已分配 |
| | `StartedAt` | `DateTimeOffset?` | 可空；存在时规范化为 UTC |
| | `ProgressReference` | `string?` | 不透明引用；不保存进度数值 |

`ContextState` 没有生命周期、执行模式、资源分配或 Operation 字段；`ActivityState` 没有 OperationId、Kernel 生命周期副本或分配表。

A0 不把 `ResumeIntention` 嵌入 `ActivityState`：恢复资料独立存在并以 `ActivityId` 关联，避免同一恢复信息出现两个可写真相源；这与设计稿中“保留恢复资料”的意图一致，但不提前实现 A1 的恢复选择。

### 2.4 刺激（[StimulusEnums.cs](../../src/Avls.Life.Core/Perception/StimulusEnums.cs)、[StimulusDescriptor.cs](../../src/Avls.Life.Core/Perception/StimulusDescriptor.cs)、[StimulusRecord.cs](../../src/Avls.Life.Core/Perception/StimulusRecord.cs)）

| 枚举 | 值 | 语义 |
| :--- | :--- | :--- |
| `StimulusKind` | `Transient=0`、`Persistent=1`、`Notification=2`、`Obligation=3`、`Internal=4` | 只声明种类，不执行注册/过期逻辑 |
| `StimulusAvailability` | `Active=0`、`Expired=1`、`Withdrawn=2` | 回答“是否仍有效”，与意识正交 |
| `AwarenessStatus` | `Unnoticed=0`、`Noticed=1`、`Acknowledged=2` | 回答“是否已注意/确认”，不自动标记业务已读 |

`StimulusDescriptor` 只有 `Modality`（非空白）与可选 `ContentReference`（空白转 `null`）；不包含紧迫度、权重、显著性或最终唤醒分数。

`StimulusRecord` 字段与不变式：

| 字段 | 类型 | 不变式 |
| :--- | :--- | :--- |
| `Id` | `StimulusId` | 必须有效 |
| `Source` | `string` | 权威来源键；非空白 |
| `Kind` | `StimulusKind` | 必须已定义 |
| `SourceReference` | `string` | 来源领域对象引用；非空白 |
| `SourceRevision` | `long` | 必须 `>= 0`；A0 不比较新旧版本 |
| `CreatedAt` / `UpdatedAt` | `DateTimeOffset` | UTC 规范化；`UpdatedAt >= CreatedAt` |
| `ExpiresAt` | `DateTimeOffset?` | 可空；存在时严格晚于 `CreatedAt` |
| `Descriptor` | `StimulusDescriptor` | 不能为 `null` |
| `Availability` | `StimulusAvailability` | 默认 `Active`；必须已定义 |
| `Awareness` | `AwarenessStatus` | 默认 `Unnoticed`；必须已定义 |

**正交性**：`Availability` 与 `Awareness` 的全部 3×3 组合都合法；A0 不根据 `ExpiresAt` 自动改 `Expired`，也不根据 `Noticed` 自动改 `Acknowledged`。去重、撤销、旧版复活防护、当前活跃集合和感知选择属于 A2。

### 2.5 动机与意图

| 记录 | 字段 | 不变式 |
| :--- | :--- | :--- |
| `MotivationSignal` | `Id: MotivationId`、`Source: string`、`Kind: string`、`SourceStimulus: StimulusId?`、`CreatedAt`、`ExpiresAt?` | 候选信号；无 `Status`、无 `TargetActivity`、无 Operation；有效期严格晚于创建 |
| `BehaviorIntention` | `Id: IntentionId`、`ActionKind: string`、`Status: BehaviorIntentionStatus`、`CreatedAt`、`ExpiresAt?`、`SourceStimulus: StimulusId?`、`TargetActivity: ActivityId?` | 独立于任务；三种状态；无 Pending Operation 副作用 |
| `ResumeIntention` | `Activity: ActivityId`、`Policy: ResumePolicy`、`TriggeringIntention: IntentionId?`、`SuspendedAt`、`ValidUntil?`、`Context: ContextId?`、`ProgressReference: string?` | 只保存恢复资料；不执行恢复；`ValidUntil` 严格晚于 `SuspendedAt` |

`BehaviorIntentionStatus`：`Candidate=0`、`Committed=1`、`Resolved=2`。`ResumePolicy`：`AutoResume=0`、`PreferResume=1`、`Reconsider=2`、`NeverResume=3`。

A0 的选择：`ResumeIntention` 的“触发关联”用可选的 `IntentionId` 表示已批准行为意图；`null` 表示挂起不是由已批准意图触发（例如硬约束），A1 不得据此自动恢复。该字段不引入任务或 Operation。

### 2.6 有限需求 profile（[ResourceDemandProfile.cs](../../src/Avls.Life.Core/Profiles/ResourceDemandProfile.cs)）

| 类型 | 内容 | 不变式 |
| :--- | :--- | :--- |
| `ResourceDemandLevel` | `None=0`、`Light=10`、`Moderate=30`、`Heavy=60`、`Full=100` | 固定整数映射；无浮点魔法值 |
| `ResourceDemandProfile` | `Executive`、`Visual`、`Auditory`、`Verbal`、`Motor` 五个 `int` + `RequiresForeground: bool` | 每维 `[0,100]`；越界抛异常，不静默钳制；只有需求，无容量/分配/刷新 |

`FromLevels(...)` 只接受已定义档位并逐维映射；`RequiresForeground` 是“需要前景”的领域标记，不是已获得前景，也不是内核资源分配。

## 3. 不可变数据契约、并发与确定性策略

1. **无状态机**：A0 没有任何生命周期转换、模式切换、暂停/恢复、完成/取消方法；`ActivityLifecycle` 与 `ExecutionMode` 只是数据值。A1 才实现活动切换与恢复策略。
2. **无运行时引用**：程序集不引用 Kernel、模型 SDK、宿主、存储或时钟；所有校验是构造期纯函数，不读系统时间、不产生随机数、不注册计时器。
3. **无共享可变集合**：所有公开属性是 `string`、`bool`、`int`、`long`、强类型 ID、枚举或 `DateTimeOffset`；没有数组、`Dictionary`、`List`、`FrozenSet` 或可写 setter。记录可作为快照跨线程安全共享。
4. **时间治理**：所有 `DateTimeOffset` 在构造期调用 `ToUniversalTime()`，因此同一瞬时用任意偏移传入都得到相同 UTC 值，可直接用 `<, >, ==` 比较；不调用 `DateTimeOffset.Now` / `UtcNow`。
5. **确定性**：无随机、无环境依赖；相同构造参数产生值相等且哈希一致的记录；标识按序数排序，不依赖注册/遍历偶然顺序。
6. **正交性**：Ongoing 可以是任一模式（包括 Paused），未开始及终态无当前模式；刺激有效性 × 意识状态 3×3 全部允许。不用模式推导领域生命周期。

## 4. 公开接口签名与异常行为矩阵

### 4.1 主要构造签名

```csharp
public ContextState(ContextId id, string kind, DateTimeOffset startedAt,
    DateTimeOffset? expectedEndAt = null, DateTimeOffset? endedAt = null, string? placeReference = null);

public ActivityState(ActivityId id, string activityType,
    ActivityLifecycle lifecycle, ExecutionMode mode, ContextId? context = null,
    DateTimeOffset? startedAt = null, string? progressReference = null);

public StimulusDescriptor(string modality, string? contentReference = null);

public StimulusRecord(StimulusId id, string source, StimulusKind kind, string sourceReference,
    long sourceRevision, DateTimeOffset createdAt, DateTimeOffset updatedAt,
    StimulusDescriptor descriptor, DateTimeOffset? expiresAt = null,
    StimulusAvailability availability = StimulusAvailability.Active,
    AwarenessStatus awareness = AwarenessStatus.Unnoticed);

public MotivationSignal(MotivationId id, string source, string kind, DateTimeOffset createdAt,
    StimulusId? sourceStimulus = null, DateTimeOffset? expiresAt = null);

public BehaviorIntention(IntentionId id, string actionKind, BehaviorIntentionStatus status,
    DateTimeOffset createdAt, StimulusId? sourceStimulus = null,
    ActivityId? targetActivity = null, DateTimeOffset? expiresAt = null);

public ResumeIntention(ActivityId activity, ResumePolicy policy, DateTimeOffset suspendedAt,
    IntentionId? triggeringIntention = null, DateTimeOffset? validUntil = null,
    ContextId? context = null, string? progressReference = null);

public ResourceDemandProfile(int executive, int visual, int auditory, int verbal, int motor,
    bool requiresForeground);

public static ResourceDemandProfile FromLevels(ResourceDemandLevel executive, ResourceDemandLevel visual,
    ResourceDemandLevel auditory, ResourceDemandLevel verbal, ResourceDemandLevel motor,
    bool requiresForeground);
```

### 4.2 异常行为矩阵

| 触发条件 | 异常类型 | 覆盖位置 |
| :--- | :--- | :--- |
| 稳定 ID 为 `null`、空、纯空白、含首尾空白或控制字符 | `ArgumentException` | 五类 ID 构造函数 |
| 领域记录的必填 ID 为 `default(TId)` | `ArgumentException` | 所有含 ID 的记录构造 |
| 必填文本（`Kind`、`Source`、`SourceReference`、`ActionKind`、`Modality` 等）为空白 | `ArgumentException` | 相应记录/描述构造 |
| 可选关联 ID 显式传入无效值（非 `null` 但 `IsValid == false`） | `ArgumentException` | Activity / Motivation / Behavior / Resume |
| `StimulusDescriptor` 为 `null` | `ArgumentNullException` | `StimulusRecord` |
| `SourceRevision < 0` | `ArgumentOutOfRangeException` | `StimulusRecord` |
| `UpdatedAt < CreatedAt` | `ArgumentOutOfRangeException` | `StimulusRecord` |
| `ExpiresAt <= CreatedAt` | `ArgumentOutOfRangeException` | `StimulusRecord` / `MotivationSignal` / `BehaviorIntention` |
| `ExpectedEndAt <= StartedAt` 或 `EndedAt <= StartedAt` | `ArgumentOutOfRangeException` | `ContextState` |
| `ValidUntil <= SuspendedAt` | `ArgumentOutOfRangeException` | `ResumeIntention` |
| 五维需求 `< 0` 或 `> 100` | `ArgumentOutOfRangeException` | `ResourceDemandProfile` |
| 枚举值由外部强转且未定义 | `ArgumentOutOfRangeException` | 所有携带状态/模式/种类/策略的记录 |
| 合法输入 | 正常返回 | 无异常；无副作用、无 I/O |

## 5. 语义失明与边界自检

- **Kernel 失明**：`Avls.Life.Core` 不引用 `Avls.Kernel`，不出现 `OperationId`、Kernel 生命周期、资源账本分配或事务对象。反射测试锁定程序集引用与公开成员。
- **模型失明**：没有任何 LLM/API SDK、Prompt、执行器或网络调用；A0 不使用真实模型服务。
- **领域职责**：Life Core 拥有 Context/Activity/Stimulus/Motivation/Intention/需求 profile 的语义；Kernel 未被要求理解这些词。
- **Context ≠ Task**：`ContextState` 没有 Lifecycle/Mode/Operation/Resource 字段，也不自动取消活动。
- **Activity ≠ Operation**：`ActivityState` 只保存领域身份、类型、情境引用、阶段、模式、启动时间与进度引用；不保存 Kernel 任务、分配或完成条件。
- **Motivation ≠ Commitment**：`MotivationSignal` 没有状态、目标活动或执行副作用；候选信号不创建 Pending Operation。
- **Stimulus 有效性 ≠ 意识**：3×3 组合全部合法；A0 不实现注册、撤销、过期、去重或 Observation。
- **Profile = 需求**：`ResourceDemandProfile` 只有五维整数需求与前景需求；没有容量、分配、求分、抢占或刷新。
- **A0 明确不做**：注册表、求分（Q/B/K）、资源分配、活动/行为状态机、恢复调度、刺激感知选择、认知请求、存储、分派接口、跨层 API。

## 6. 最小可编译接入示例

以下示例只使用当前 `src/Avls.Life.Core` 的真实命名空间与签名；不调用任何注册、分配、评分或恢复方法。

```csharp
using Avls.Life.Core.Activities;
using Avls.Life.Core.Common;
using Avls.Life.Core.Intentions;
using Avls.Life.Core.Motivation;
using Avls.Life.Core.Perception;
using Avls.Life.Core.Profiles;

var start = new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.FromHours(8));

var context = new ContextState(
    new ContextId("context:work_shift:2026_12_04"),
    "work_shift",
    start,
    expectedEndAt: start.AddHours(8));

var activity = new ActivityState(
    new ActivityId("activity:coding:1"),
    "coding",
    ActivityLifecycle.Ongoing,
    ExecutionMode.Foreground,
    context.Id,
    start);

var stimulus = new StimulusRecord(
    new StimulusId("stimulus:message:42"),
    "content.message",
    StimulusKind.Notification,
    "message:42",
    3,
    start,
    start,
    new StimulusDescriptor("visual", "message:42"),
    expiresAt: start.AddMinutes(10));

var motivation = new MotivationSignal(
    new MotivationId("motivation:rest:1"),
    "body",
    "fatigue",
    start);

var intention = new BehaviorIntention(
    new IntentionId("intention:reply:7"),
    "reply_message",
    BehaviorIntentionStatus.Candidate,
    start,
    sourceStimulus: stimulus.Id);

var resume = new ResumeIntention(
    activity.Id,
    ResumePolicy.PreferResume,
    start,
    triggeringIntention: intention.Id,
    context: context.Id,
    progressReference: "progress:coding:1");

var demand = ResourceDemandProfile.FromLevels(
    ResourceDemandLevel.Heavy,
    ResourceDemandLevel.Moderate,
    ResourceDemandLevel.Light,
    ResourceDemandLevel.Heavy,
    ResourceDemandLevel.Light,
    requiresForeground: true);
```

## 7. 单元测试覆盖矩阵

全部测试位于 [tests/Avls.Life.Core.Tests](../../tests/Avls.Life.Core.Tests)，使用手动构造的 `DateTimeOffset` 与纯内存值对象，不依赖真实模型、网络、文件或系统时钟。

| 测试类 | 测试方法 | 关键断言 |
| :--- | :--- | :--- |
| `DomainIdTests` | `DomainIds_ShouldExposeStableValueAndRejectIllegalText` | 五个 ID 原样保存；空白/首尾空白/控制字符被拒；默认值无效 |
| | `DomainIds_ShouldBeDistinctTypesWithoutConversions` | 五个 ID 类型互异；无公开隐式/显式转换 |
| | `DomainIds_ShouldSortOrdinalAndCompareByValue` | 序数排序与值相等 |
| `ContextAndActivityTests` | `Context_ShouldNormalizeUtcAndValidateTimeBounds` | UTC 规范化；结束时间严格晚于开始；非法 ID/类别被拒 |
| | `Context_ShouldNotCarryTaskOrAllocationFields` | 无 Lifecycle/Mode/Operation/Resource 属性 |
| | `Activity_ShouldKeepLifecycleAndModeOrthogonal` | Ongoing 接受四种模式；暂停保留 ID、阶段与进度引用 |
| | `Activity_ShouldOnlyCarryCurrentModeWhenOngoing` | Created 与终态不能持有当前模式，Ongoing 不允许缺省模式 |
| | `Activity_ShouldValidateIdentifiersEnumsAndOptionalReferences` | 非法 ID、未定义枚举、非法关联被拒 |
| | `Activity_ShouldNotExposeOperationOrAllocationState` | 无 Operation/Allocation/Resource 属性 |
| `StimulusTests` | `Stimulus_ShouldTreatAvailabilityAndAwarenessAsOrthogonal` | 3×3=9 组合全部独立成立 |
| | `Stimulus_ShouldAcceptAllKindsAndNormalizeTime` | 五类刺激；零版本；UTC；正有效期 |
| | `Stimulus_ShouldRejectInvalidRevisionTimesDescriptorAndEnums` | 负版本、倒流时间、非正有效期、空描述、未定义枚举被拒 |
| `IntentionAndMotivationTests` | `Motivation_ShouldBeCandidateSignalWithoutCommitment` | 无 Status/TargetActivity/Operation；可选刺激引用；非法边界被拒 |
| | `BehaviorIntention_ShouldSupportDeclaredStatusesAndValidateBounds` | Candidate/Committed/Resolved；非法状态/关联/有效期被拒 |
| | `ResumeIntention_ShouldCarryRestoreContextWithoutExecutingResume` | 完整保存恢复资料；四种策略；无 Resume/Execute/Schedule 方法 |
| | `IntentionAndMotivation_ShouldBeDeterministicValueObjects` | 相同输入值相等、哈希一致 |
| `ResourceDemandProfileTests` | `ResourceDemandLevels_ShouldMapToFixedIntegerScale` | 0/10/30/60/100 固定映射 |
| | `Profile_ShouldMapFromFiniteLevels` | 逐维档位映射与前景布尔 |
| | `Profile_ShouldAcceptBoundariesAndRejectOutOfRangeDemands` | 0/100 接受；五维 -1/101 均拒绝 |
| | `Profile_ShouldRejectUndefinedFiniteLevels` | 未定义档位被拒 |
| | `Profile_ShouldOnlyExposeImmutableDemands` | 仅六个只读需求属性；无容量/分配 |
| | `Profile_ShouldBeDeterministicValueObject` | 值相等/哈希一致 |
| `DomainBoundaryTests` | `LifeCore_ShouldNotReferenceLegacyOrModelAssemblies` | 无 Legacy 或模型引用；后续允许单向依赖 Kernel |
| | `LifeCore_ShouldNotExposeOperationTypesOrMembers` | 无 Operation 类型或成员 |
| | `LifeCore_ShouldNotDeclareDispatchStorageOrRegistryTypes` | 无接口、注册表、分派、存储、评分类型；无 Upsert/Withdraw/Observe/Allocate/Score/Schedule/Tick 方法 |
| | `LifeCore_ShouldExposeOnlyImmutablePublicProperties` | 无公开 setter、数组或可变集合 |
| | `LifeCore_ShouldNotExposeKernelLifecycleOrAllocationState` | 无 KernelOperation/OperationId/AllocationPlan/ResourceAllocation/Pending 属性 |

## 8. 验收命令、退出码与版本演进

### 8.1 本地实际执行（2026-12-04）

```powershell
dotnet build src/Avls.Life.Core/Avls.Life.Core.csproj -warnaserror
# exit 0；0 警告；0 错误

dotnet build tests/Avls.Life.Core.Tests/Avls.Life.Core.Tests.csproj -warnaserror
# exit 0；0 警告；0 错误

dotnet test tests/Avls.Life.Core.Tests/Avls.Life.Core.Tests.csproj --no-build --logger "console;verbosity=normal"
# exit 0；测试总数 26；通过 26；失败 0；跳过 0
```

上述命令是子 Agent 的包内验证。主控结束 K0 后登记 A0，收紧活动模式边界并加反例，随后以 `dotnet build Avls.sln -warnaserror`、`dotnet test Avls.sln --no-build` 实测 0 警告/错误，A0 27 项、空内核 23 项、Legacy 34 项全通过。

### 8.2 版本演进记录

| 日期 | 变更 | 原因/影响面 |
| :--- | :--- | :--- |
| 2026-12-04 | A0 首次冻结 Context、Activity、Stimulus、Motivation、BehaviorIntention、ResumeIntention、五维需求 profile | 落实 D4 与 Life Core 设计第 2–5、6.2 节；纯领域、零 Kernel 引用；A1/A2 可在此基础上扩展协调者 |
| 2026-12-04 | 增加 `MotivationId` 作为第五个稳定强类型 ID | 候选动机需要稳定身份供 A2 去重/跟踪；不是 OperationId，且不影响 D4 已冻结的四类 ID |
| 2026-12-04 | `ResumeIntention` 的触发关联采用可选 `IntentionId` | 关联已批准行为意图；`null` 留给硬约束等非意图挂起，A1 不得据此自动恢复 |

### 8.3 待决项 / 后续包

1. **solution 登记**：主控已在 K0 结束后登记两个 A0 工程。
2. **ActivityDefinition / 进度契约**：A0 只冻结活动实例与需求 profile；活动类型定义、进度量化单位、模式表由 A1 开工前补充，避免现在过早抽服务。
3. **ResumeIntention 触发关联细化**：若 A1 需要区分“行为意图触发”与“外部刺激/硬约束触发”，需主控确认是否扩展为更丰富的类型；A0 当前用可空 `IntentionId` 并保留 `null` 语义。
4. **刺激去重/撤销/评分**：A2 负责 source revision 拒绝旧版、活跃集合、Observation 与 Q/B/K；A0 只提供字段，不提前实现。
5. **profile 校准**：本包不内置编码/看剧等业务 profile；测试用具体数值只作为测试输入。正式 profile 与校准场景由 A1/A4 提供。
6. **MotivationId 是否纳入正式冻结 ID 列表**：本包已作为纯领域扩展实现；若主控决定 D4 只允许四类 ID，可在 A0 契约评审时移除，不影响其他字段。
