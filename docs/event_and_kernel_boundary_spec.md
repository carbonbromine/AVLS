# AVLS 极简微内核：事件系统与三方边界详细设计规范（v2.1 C# .NET 9 工程定稿版）

> **文档版本**：v2.1（C# 13 / .NET 9 强类型工程定稿版，与 `src/Avls.Kernel` 源码契约 1:1 严格对齐）  
> **远端仓库**：<https://github.com/carbonbromine/AVLS.git>  
> **设计基线**：基于架构问答拍板的 6 项核心决策定稿（配套总体设计见 [`docs/kernel_design_spec.md`](./kernel_design_spec.md)，研发规范见 [`docs/dev/coding_and_comment_standards.md`](./dev/coding_and_comment_standards.md)）  
> **技术栈基线**：C# 13 / .NET 9 (`net9.0`) + `Task` / `ValueTask` / `Channel<T>` / `SemaphoreSlim` + `FrozenDictionary` / `FrozenSet` + `Microsoft.Data.Sqlite (WAL)`  
> **内核定位**：**极简纯枢纽微内核（Pure Hub Microkernel）** —— 100% 业务语义失明（Semantic Blindness），零生活业务概念，连「记忆、日程闹钟、人生目标」均剥离为标准对等插件；内核仅负责**双时钟脉冲、盲盒事件路由、持续进程槽（Span）控制、双轨唤醒仲裁、受配额管控的 Prompt 骨架装配、工具分发与命名空间写隔离存储**。

---

## 0. 已锁定的六大架构决策总表

| 决策域 | 拍板方案 | C# (.NET 9) 内核工程落点（`src/Avls.Kernel`） |
| :--- | :--- | :--- |
| **1. 持续性事件建模** | **内核托管持续进程槽（Span）** | `ISpanManager`（`Avls.Kernel.Events.Spans`）维护不可变 `SpanSnapshot` 状态快照，随 `ISimulationClock` 派发 `kernel.span.started -> pulse -> completed / interrupted` 生命周期事件；收益与早退代价由所属插件监听事件自行结算。 |
| **2. 跨插件打断权限** | **软硬双轨制中断** | 常规高优事件（如高烧、急事）标记 `WakeupLevel.SoftWakeup` 走**软中断**：仅调用 `SuspendForDecisionAsync` 将进程冻结为 `SpanStatus.SuspendedSoft` 并唤醒 LLM 自主裁决；极端丧失行动能力事件（如昏迷休克）标记 `WakeupLevel.HardPreempt` 走**硬中断**：内核调用 `PreemptHardAsync` 先直接强制中止原进程再旁路防抖通知 LLM。 |
| **3. LLM 中断操作方式** | **内核保底原语 + 插件语义工具 + 互斥自动顶替** | 内核常驻 `kernel__interrupt_span`（对应 `InterruptAbruptlyAsync`）与 `kernel__resume_span`（对应 `ResumeSpanAsync`），且启动同互斥组新进程时 `StartSpanAsync` 自动向旧进程派发 `InterruptMode.MutexSuperseded` 防卡死；同时支持插件暴露“请病假早退”等专属工具调用 `TerminateGracefullyAsync`（`InterruptMode.PluginGraceful`）获得更优业务结算。 |
| **4. 事件系统传输边界** | **业务盲盒广播 + 匿名意图校验钩子** | 内核仅读 `FactEvent` 标准信封头，`Payload` 在构造期强制固化为 `FrozenDictionary<string, object?>` 只读盲盒且强制执行 `NamespaceId.OwnsTopic` 归属校验；提供一对多**单向事实广播（`IFactEventBus`）**与两阶段**匿名意图校验钩子（`IIntentHookBus`）**。 |
| **5. 内核自身厚薄边界** | **极简纯枢纽微内核** | 记忆（`memory`）、日程闹钟（`schedule`）、人生目标（`goals`）全部剥离为 `src/Plugins/` 下的标准对等插件程序集；`src/Avls.Kernel/` 严格收敛至 7 个纯基础设施子目录与 4 张纯抽象 SQLite 表。 |
| **6. 插件作用于 LLM 边界** | **受配额管控的四端口注入** | 开放 ① 感知+紧迫度端口（`PerceptionSample`） ② 按需场景上下文槽（`ContextFragment`） ③ 状态认知修饰槽（`CognitiveModifier`） ④ 动态工具端口（`IToolDescriptor`）；总骨架顺序与单插件 Token 上限由内核基于 `Microsoft.ML.Tokenizers` 硬性锁定。 |

---

## 1. 持续进程槽（Span）与双轨中断控制详细设计

### 1.1 抽象持续进程（Span）C# 13 强类型契约模型
在微内核眼中，“上班 4 小时”、“睡觉 7.5 小时”、“坐高铁 2 小时”、“刷短视频 20 分钟”没有任何业务区别，它们统统只是一个占用了特定互斥组（默认 `SpanDefaults.PrimaryMutexGroup = "primary"`）的抽象持续进程实例。

以下契约与 `src/Avls.Kernel/Common/NamespaceId.cs`、`src/Avls.Kernel/Events/Contracts/EventEnums.cs`、`src/Avls.Kernel/Events/Contracts/SpanModels.cs` 及 `src/Avls.Kernel/Events/Spans/ISpanManager.cs` 源码严格对齐：

```csharp
using System.Collections.Frozen;
using Avls.Kernel.Common;

namespace Avls.Kernel.Events.Contracts;

/// <summary>
/// 表示内核托管的抽象持续进程槽（Span）所处的生命周期运行状态。
/// </summary>
public enum SpanStatus
{
    Active = 0,         // 正在随模拟时钟正常推进，按固定脉冲间隔接收 kernel.span.pulse 事件
    SuspendedSoft = 1,  // 已被越过屏障的软中断事件临时冻结进度，等待当前单飞认知回合中的 LLM 做出裁决
    Completed = 2,      // 累计有效执行时长达到计划时长（ElapsedMinutes >= PlannedMinutes），自然圆满结束
    Interrupted = 3     // 未达计划时长中途终结（具体终结成因由 InterruptMode 细分为 4 类）
}

/// <summary>
/// 细分持续进程槽（Span）在未完成原计划时长而提前终结（SpanStatus.Interrupted）时的四种标准成因。
/// </summary>
public enum InterruptMode
{
    PluginGraceful = 0,   // 优雅语义结束：LLM 调用了所属插件提供的专属结束工具（如“向主管请病假提前下班”）
    LlmAbrupt = 1,        // 通用强退中断：LLM 直接调用了内核常驻保底原语 kernel__interrupt_span 强行中止
    MutexSuperseded = 2,  // 互斥槽自动顶替：LLM 直接启动了同互斥组新进程，由内核自动先行终结旧进程防死锁
    HardPreempt = 3       // 不可抗力硬抢占：收到 WakeupLevel.HardPreempt 级事件（如昏迷），由内核唤醒前直接强断
}

/// <summary>
/// 持续进程槽（Span）相关的内核级默认常量与标准载荷键名。
/// </summary>
public static class SpanDefaults
{
    public const string PrimaryMutexGroup = "primary";
    public const double DefaultPulseIntervalMinutes = 1.0;
    public const double DefaultCompletionUrgency = 0.72;
    public const string LifecycleDetailPayloadKey = "span_detail";
}

/// <summary>
/// 业务插件请求微内核开启并托管一段跨时间持续进程（Span）的参数描述包。
/// </summary>
public sealed record SpanStartRequest
{
    public required NamespaceId Owner { get; init; }          // 发起插件命名空间，如 NamespaceId.CreateForPlugin("economy")
    public required string SpanType { get; init; }            // 插件内进程类别标识，如 "office_work"
    public required string DisplayTitle { get; init; }        // 供 Prompt 骨架直接展示的标题，如 "在公司工位写代码上班"
    public required double PlannedMinutes { get; init; }      // 原计划持续总时长（模拟分钟，必须 > 0，如 240.0）
    public double WakeupBarrier { get; init; } = 0.55;        // 软中断唤醒屏障 [0.0, 1.0]：低于此阈值的软唤醒转入待阅积压
    public double CompletionWakeupUrgency { get; init; } = SpanDefaults.DefaultCompletionUrgency;
    public double PulseIntervalMinutes { get; init; } = SpanDefaults.DefaultPulseIntervalMinutes;
    public string MutexGroup { get; init; } = SpanDefaults.PrimaryMutexGroup;
    public IReadOnlyCollection<string>? SemanticTags { get; init; }
    public IReadOnlyDictionary<string, object?>? OpaqueContext { get; init; } // 插件私有上下文盲盒（内核冻结原样保管）
}

/// <summary>
/// 持续进程槽（Span）在某一时刻的不可变运行态快照（供外部观测、条件门控与事件回传安全读取）。
/// </summary>
public sealed record SpanSnapshot
{
    public required string SpanId { get; init; }
    public required NamespaceId Owner { get; init; }
    public required string SpanType { get; init; }
    public required string DisplayTitle { get; init; }
    public required string MutexGroup { get; init; }
    public required DateTimeOffset StartedSimAt { get; init; }
    public required DateTimeOffset PlannedEndSimAt { get; init; }
    public required double PlannedMinutes { get; init; }
    public required double ElapsedMinutes { get; init; }
    public double RemainingMinutes => Math.Max(0.0, PlannedMinutes - ElapsedMinutes);
    public double ProgressRatio => PlannedMinutes <= 0 ? 1.0 : Math.Clamp(ElapsedMinutes / PlannedMinutes, 0.0, 1.0);
    public required double PulseIntervalMinutes { get; init; }
    public required double WakeupBarrier { get; init; }
    public required double CompletionWakeupUrgency { get; init; }
    public required SpanStatus Status { get; init; }
    public required FrozenSet<string> SemanticTags { get; init; }
    public required IReadOnlyDictionary<string, object?> OpaqueContext { get; init; }
}

/// <summary>
/// 封装在 kernel.span.* 系列生命周期事件 Payload["span_detail"] 中的标准强类型结算详情记录。
/// </summary>
public sealed record SpanLifecycleEventData(
    SpanSnapshot Span,
    double DeltaMinutes = 0.0,
    InterruptMode? InterruptMode = null,
    string ExitTag = "",
    string Reason = "",
    string? SupersededBy = null);
```

托管上述不可变快照的内核控制器接口 `ISpanManager`（定义于 `src/Avls.Kernel/Events/Spans/ISpanManager.cs`）如下：

```csharp
namespace Avls.Kernel.Events.Spans;

public interface ISpanManager
{
    SpanSnapshot? GetActiveSpan(string mutexGroup = SpanDefaults.PrimaryMutexGroup);
    IReadOnlyList<SpanSnapshot> GetAllActiveSpans();

    Task<SpanSnapshot> StartSpanAsync(
        SpanStartRequest request,
        string? causationEventId = null,
        CancellationToken cancellationToken = default);

    Task AdvanceTimeAsync(double deltaMinutes, CancellationToken cancellationToken = default);

    Task<SpanSnapshot?> SuspendForDecisionAsync(
        string mutexGroup,
        FactEvent triggeringEvent,
        CancellationToken cancellationToken = default);

    Task<SpanSnapshot?> ResumeSpanAsync(
        string mutexGroup = SpanDefaults.PrimaryMutexGroup,
        string? note = null,
        CancellationToken cancellationToken = default);

    /// <summary>校验 callerNamespace == span.Owner 通过后以 InterruptMode.PluginGraceful 优雅终结（越权抛 UnauthorizedAccessException）。</summary>
    Task<SpanSnapshot?> TerminateGracefullyAsync(
        NamespaceId callerNamespace,
        string spanId,
        string exitTag,
        string reason,
        CancellationToken cancellationToken = default);

    Task<SpanSnapshot?> InterruptAbruptlyAsync(
        string mutexGroup = SpanDefaults.PrimaryMutexGroup,
        string reason = "",
        string? causationEventId = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SpanSnapshot>> PreemptHardAsync(
        FactEvent hardPreemptEvent,
        string? targetMutexGroup = null,
        CancellationToken cancellationToken = default);
}
```

### 1.2 Span 完整生命周期状态机

```mermaid
stateDiagram-v2
    [*] --> Active: 插件调用 StartSpanAsync() -> 广播 kernel.span.started
    Active --> Active: 每累计满 PulseIntervalMinutes -> 广播 kernel.span.pulse(ElapsedMinutes, DeltaMinutes)
    Active --> Completed: ElapsedMinutes >= PlannedMinutes -> 广播 kernel.span.completed(SoftWakeup 唤醒LLM)

    Active --> Interrupted: 收到 HardPreempt 事件 -> PreemptHardAsync() 立即广播 kernel.span.interrupted(HardPreempt) -> 旁路防抖唤醒LLM
    Active --> SuspendedSoft: 收到 Urgency >= WakeupBarrier 的 SoftWakeup 事件 -> SuspendForDecisionAsync() 冻结进度并唤醒LLM

    SuspendedSoft --> Active: LLM 显式调用 kernel__resume_span 或仅执行瞬时工具后 ICognitiveTurnLease.CompleteTurnAsync 自动兜底恢复
    SuspendedSoft --> Interrupted: 路径A - LLM 调用插件专属结束工具 -> TerminateGracefullyAsync(PluginGraceful)
    SuspendedSoft --> Interrupted: 路径B - LLM 调用 kernel__interrupt_span -> InterruptAbruptlyAsync(LlmAbrupt)
    SuspendedSoft --> Interrupted: 路径C - LLM 直接启动同互斥槽新 Span -> StartSpanAsync 先自动发 MutexSuperseded 再启新 Span

    Completed --> [*]
    Interrupted --> [*]
```

> **关键防呆设计（单飞租约收尾自动恢复语义）**：当 `Span` 处于 `SpanStatus.SuspendedSoft`（例如上班第 95 分钟收到一条重要消息唤醒了 LLM），如果 LLM 只是顺手调用了瞬时工具 `im__reply_message` 回复消息，而**没有**调用中断工具也**没有**启动新的持续进程，当本轮认知租约调用 `ICognitiveTurnLease.CompleteTurnAsync(report, ct)` 收尾时，内核**自动检测所有停留在 `SuspendedSoft` 的槽位并调用 `ResumeSpanAsync` 恢复为 `SpanStatus.Active`**（同时广播 `kernel.span.resumed`）继续上班计时！这既支持“上班/坐车途中顺手回微信不断工时”，又彻底杜绝了 LLM 漏调 `resume` 导致进程永久冻结的死锁隐患。

### 1.3 全链路实战推演：“上班途中被健康插件重病打断”的四条分支对比

假设当前 `economy` 插件调用 `StartSpanAsync` 启动了 `SpanStartRequest { Owner = NamespaceId.CreateForPlugin("economy"), SpanType = "office_work", PlannedMinutes = 240.0, WakeupBarrier = 0.55 }`，已随脉冲推进至 `ElapsedMinutes = 95.0`。此时 `health` 插件检测到疾病恶化：

#### 场景一：软中断 —— 高烧 39.2°C（LLM 自主裁决 + 插件专属工具优雅早退）
1. **抛出盲盒事件**：`health` 广播不可变事实事件 `new FactEvent(source: healthNs, topic: "health.symptom_onset", simTime: clock.Now, wakeupLevel: WakeupLevel.SoftWakeup, urgency: 0.86, isVisibleToAi: true, aiSummary: "你突然感到一阵剧烈恶寒，额头滚烫，体温飙升到了39.2°C")`；同时 `health` 通过**状态认知修饰槽**注册 `CognitiveModifier`：*“高烧令你头重脚轻、注意力难以集中”*。
2. **内核唤醒仲裁**：内核事件门控器（完全不懂什么是发烧和上班）仅做纯数值与枚举比对：`0.86 >= 0.55 (WakeupBarrier)` 且 `WakeupLevel == WakeupLevel.SoftWakeup`。于是内核调用 `SuspendForDecisionAsync("primary", evt, ct)` 将 `office_work` 冻结为 `SpanStatus.SuspendedSoft`，投入 `ICognitiveInbox` 等待防抖合并窗封帧后唤醒 LLM。
3. **工具层协同挂载**：
   - 内核自动常驻保底原语：`kernel__resume_span()`、`kernel__interrupt_span(reason)`；
   - `economy` 插件从 `TurnQueryContext` 检测到自身 `office_work` 处于活跃/挂起态，动态门控暴露专属工具：`economy__request_sick_leave(reason)`（描述：*向主管申请病假提前下班，按已工作时长结算薪资且不扣信用分*）；
   - `health` 插件暴露：`health__go_to_hospital()`（持续进程工具，将请求占用 `MutexGroup = "primary"`）。
4. **LLM 决策与原子交接**：
   - LLM 结合人设与体感生成内心独白：*“烧得实在盯不住代码了，硬撑肯定写出一堆 Bug，赶紧跟组长请个病假去医院挂号。”*
   - **第 1 步（同回合瞬时）**：调用 `economy__request_sick_leave(reason: "突发高烧39.2度需就医")`。该工具内部调用 `await spanManager.TerminateGracefullyAsync(callerNamespace: economyNs, spanId: span.SpanId, exitTag: "sick_leave_approved", reason: ...)` -> 内核严格校验 `callerNamespace == span.Owner` 通过后，立刻广播 `KernelTopics.SpanInterrupted`（载荷 `SpanLifecycleEventData` 中 `InterruptMode = InterruptMode.PluginGraceful`, `ExitTag = "sick_leave_approved"`, `Span.ElapsedMinutes = 95.0`, `Span.PlannedMinutes = 240.0`）-> `economy` 监听器按 `95 / 240` 比例发放基础工时费且免扣全勤信用分！
   - **第 2 步（同回合收尾）**：调用持续工具 `health__go_to_hospital()` -> 内核调用 `StartSpanAsync` 启动新的 `health.hospital_treatment` 进程并结束本轮认知循环。

#### 场景二：软中断 —— LLM 跳过请假直接去医院（互斥槽自动顶替防卡死）
- 若 LLM 心急如焚，被唤醒后**没有**先调请假工具，也没有调 `kernel__interrupt_span`，而是直接调用了 `health__go_to_hospital()`：
- 内核 `ISpanManager.StartSpanAsync` 发现 `MutexGroup == "primary"` 仍被挂起的 `economy.office_work` 占用 -> **自动在激活新 Span 之前，先行终结旧 Span 并同步广播 `KernelTopics.SpanInterrupted`（`InterruptMode = InterruptMode.MutexSuperseded`, `SupersededBy = "health.hospital_treatment"`, `Span.ElapsedMinutes = 95.0`）**！
- `economy` 插件收到 `InterruptMode.MutexSuperseded`（或 `InterruptMode.LlmAbrupt`），识别为“未提前请假直接离岗”，按早退规则扣减部分考勤奖但照常安全释放状态，系统**绝不抛异常或死锁卡死**。

#### 场景三：软中断 —— LLM 选择硬撑继续上班（自主权保留）
- 若当前人设是“月底房租差 300 块全勤奖的拼命三郎”，且体温仅 37.8°C（`Urgency = 0.68`），LLM 决定先吃片退烧药（瞬时工具 `health__take_medicine`），随后显式调用 `kernel__resume_span()`（或直接结束回合由 `ICognitiveTurnLease.CompleteTurnAsync` 自动兜底恢复），则 `office_work` 无缝恢复为 `SpanStatus.Active` 从第 95 分钟继续推进计时！

#### 场景四：硬中断 —— 急性昏迷休克（内核强制抢占 `WakeupLevel.HardPreempt`）
1. `health` 抛出极端不可抗力事件：`new FactEvent(source: healthNs, topic: "health.acute_syncope", simTime: clock.Now, wakeupLevel: WakeupLevel.HardPreempt, urgency: 1.0, isVisibleToAi: true, aiSummary: "你眼前骤然一黑，失去意识倒在了工位旁")`。
2. 内核识别到 `WakeupLevel.HardPreempt` 标志：**无需征求 LLM 意见**，立即调用 `PreemptHardAsync(evt, targetMutexGroup: null, ct)` 当场将 `economy.office_work` 强制终结，同步派发 `KernelTopics.SpanInterrupted`（`InterruptMode = InterruptMode.HardPreempt`）让 `economy` 立即完成被动工伤/病休中断结算。
3. 随后内核调用 `inbox.EnqueueApprovedWakeup(evt, bypassDebounce: true)` 旁路防抖窗口立即封帧唤醒 LLM（此时 `WakeupBatch.ContainsHardPreempt == true`，`ActiveOrSuspendedSpan == null`），Prompt 中呈现的是**“你的上班进程已被迫中断，你正在急救苏醒状态”**的既成事实。

---

## 2. 内核事件系统的职责边界设计（业务盲盒 + 双通信原语）

### 2.1 事件系统的严格边界红线与 `NamespaceId` / `FactEvent` 信封契约
内核事件系统遵守 **100% 业务语义失明原则（Semantic Blindness）**，所有命名空间身份、唤醒枚举与事实信封均在构造期执行强不变式校验（真实对应 `src/Avls.Kernel/Common/NamespaceId.cs`、`src/Avls.Kernel/Events/Contracts/EventEnums.cs` 与 `FactEvent.cs`）：

```csharp
using System.Collections.Frozen;
using Avls.Kernel.Common;

namespace Avls.Kernel.Common
{
    /// <summary>
    /// 微内核或业务插件的全局唯一命名空间值对象（正则强约束 ^[a-z][a-z0-9_]{1,31}$）。
    /// </summary>
    public readonly partial record struct NamespaceId : IComparable<NamespaceId>
    {
        public static readonly NamespaceId Kernel = new("kernel", skipValidation: true);
        public string Value { get; }
        public bool IsValid => !string.IsNullOrEmpty(Value);
        public bool IsKernel => string.Equals(Value, "kernel", StringComparison.Ordinal);

        public NamespaceId(string value);
        public static NamespaceId CreateForPlugin(string pluginNamespace); // 禁止插件冒用 "kernel" 保留字
        public bool OwnsTopic(string topic);                               // 强制校验 topic 以 "{Value}." 开头
        public int CompareTo(NamespaceId other);
    }
}

namespace Avls.Kernel.Events.Contracts
{
    public enum WakeupLevel
    {
        None = 0,         // 仅在内核与各插件间内部广播流转，绝不触发 LLM 认知唤醒
        SoftWakeup = 1,   // 软唤醒候选：与活跃 Span 的 WakeupBarrier 比大小，越过则挂起进程唤醒 LLM
        HardPreempt = 2   // 硬抢占强制唤醒：内核先强断当前活跃进程完成被动结算，再旁路防抖立即唤醒 LLM
    }

    public enum UrgencyTier
    {
        Critical = 0,     // 系统极端危机级（有效紧迫度硬上限 1.00）
        Survival = 1,     // 生理安全与生存刚需级（有效紧迫度硬上限 0.95）
        Obligation = 2,   // 社会契约与刚性职责级（有效紧迫度硬上限 0.85）
        Affective = 3,    // 日常情感与人际社交级（有效紧迫度硬上限 0.65）
        Leisure = 4       // 休闲娱乐与自发探索级（有效紧迫度硬上限 0.45）
    }

    /// <summary>
    /// 微内核自身派发的纯基础设施生命周期标准事件主题常量（均归属于 kernel.* 保留命名空间）。
    /// </summary>
    public static class KernelTopics
    {
        public const string WorldTick       = "kernel.world.tick";
        public const string SpanStarted     = "kernel.span.started";
        public const string SpanPulse       = "kernel.span.pulse";
        public const string SpanSuspended   = "kernel.span.suspended";
        public const string SpanResumed     = "kernel.span.resumed";
        public const string SpanCompleted   = "kernel.span.completed";
        public const string SpanInterrupted = "kernel.span.interrupted";
        public const string IntentCommitted = "kernel.intent.committed";
        public const string UrgencyCrossed  = "kernel.urgency.crossed";
        public const string TurnCompleted   = "kernel.turn.completed";
    }

    /// <summary>
    /// 在内核事件总线上广播的不可变事实事件信封（Blind-Box Fact Event Envelope）。
    /// </summary>
    public sealed record FactEvent
    {
        public string EventId { get; }                              // 默认 32 位无连字符 GUID
        public string? CausationId { get; }                         // 上游因果事件 ID 或 SpanId
        public DateTimeOffset SimTime { get; }                      // 来自 ISimulationClock.Now 的带时区模拟时间
        public NamespaceId Source { get; }                          // 强类型源命名空间（必须 IsValid）
        public string Topic { get; }                                // 构造期强制校验 Source.OwnsTopic(Topic)
        public WakeupLevel WakeupLevel { get; }                     // None | SoftWakeup | HardPreempt
        public double Urgency { get; }                              // 构造期自动 Math.Clamp(0.0, 1.0)，拒绝 NaN/Infinity
        public bool IsVisibleToAi { get; }                          // 是否对 AI 主观意识帧与记忆插件可见
        public string AiSummary { get; }                            // 面向 AI 第一人称视角的纯文本事件简述
        public FrozenSet<string> SemanticTags { get; }              // 构造期固化为 FrozenSet<string> 跨插件语义标签
        public IReadOnlyDictionary<string, object?> Payload { get; }// 构造期固化为 FrozenDictionary，防订阅方篡改

        public FactEvent(
            NamespaceId source,
            string topic,
            DateTimeOffset simTime,
            WakeupLevel wakeupLevel = WakeupLevel.None,
            double urgency = 0.0,
            bool isVisibleToAi = false,
            string aiSummary = "",
            IReadOnlyDictionary<string, object?>? payload = null,
            IEnumerable<string>? semanticTags = null,
            string? causationId = null,
            string? eventId = null);
    }
}
```

- **内核只读的标准信封头（Envelope Header）**：
  1. `EventId` / `CausationId`：事件全局唯一标识与跨插件因果溯源父 ID；
  2. `SimTime`：来自 `ISimulationClock.Now` 的显式东八区 `DateTimeOffset`；
  3. `Source` & `Topic`：构造函数内强制执行 `source.OwnsTopic(topic)`，在类型入口处彻底断绝 `health` 插件伪造 `economy.*` 或 `kernel.*` 事件的可能；路由支持精确匹配、前缀通配（如 `"kernel.span.*"`）及全局通配 `"*"`；
  4. `WakeupLevel` & `Urgency`：无量纲 `double` `[0.0, 1.0]`，内核门控层仅用于纯数值阈值比对与排序；
  5. `IsVisibleToAi` & `AiSummary`：若本事件触发或合并进了 `WakeupBatch`，内核原样将 `AiSummary` 贴入唤醒尾帧，绝不剖析词义。
- **内核严禁触碰的黑盒（Opaque Payload）**：`Payload` 在 `FactEvent` 构造时即拷贝固化为 `FrozenDictionary<string, object?>` 只读冻结字典原样投递给订阅插件，内核一行代码都不读取业务键名（内核自身派发的 `kernel.span.*` 事件仅使用标准常量键 `SpanDefaults.LifecycleDetailPayloadKey`）。

### 2.2 原语一：一对多单向事实广播（`IFactEventBus`）
用于宣告**“某件不可逆的事实已经发生”**（如时钟走了一分钟、Span 脉冲了、熬夜了、收到微信了、认知回合结束了），真实对应 `src/Avls.Kernel/Events/Routing/IFactEventBus.cs`：

```csharp
namespace Avls.Kernel.Events.Routing;

public sealed record SubscriberFaultRecord(
    NamespaceId SubscriberNamespace,
    FactEvent Event,
    Exception Exception);

public interface IFactEventBus
{
    long PublishedCount { get; }
    long IsolatedFaultCount { get; }

    IDisposable SubscribeTopic(
        NamespaceId subscriberNamespace,
        string topicPattern,
        Func<FactEvent, CancellationToken, ValueTask> handler);

    IDisposable SubscribeTag(
        NamespaceId subscriberNamespace,
        string semanticTag,
        Func<FactEvent, CancellationToken, ValueTask> handler);

    Task PublishAsync(FactEvent factEvent, CancellationToken cancellationToken = default);
}
```

- **零耦合订阅与热卸载**：发送插件调用 `await factBus.PublishAsync(factEvent, ct)` 后无需关心下游有几个订阅者；订阅插件通过 `SubscribeTopic` 或 `SubscribeTag` 注册 `ValueTask` 异步回调，并可随时通过返回的 `IDisposable` 安全注销；
- **异常故障隔离沙箱**：每个订阅回调均在独立的 `try / catch` 沙箱中执行——任一第三方插件抛错均被捕获封装为 `SubscriberFaultRecord` 记入审计并累加 `IsolatedFaultCount`，**绝不阻断同批次其他订阅插件或炸毁微内核主进程**；
- **自动衔接认知门控**：若 `factEvent.WakeupLevel != WakeupLevel.None`，总线完成内部广播后自动将其移交唤醒仲裁器与 `ICognitiveInbox`。

### 2.3 原语二：匿名跨插件“意图校验与放行钩子”（`IIntentHookBus` —— 两阶段原子协议）
用于解决**“A 插件想做某动作前，需经未知数量的关联插件做前置条件校验与原子资源扣减”**（如买高铁票扣钱、报名兼职校验体力/身份），同时保持插件程序集之间**零编译期项目引用、零点名耦合**。

```mermaid
sequenceDiagram
    participant Trvl as 发起插件 (如 travel)
    participant Bus as 内核匿名意图总线 (IIntentHookBus)
    participant H1 as 拦截器1 (如 economy 查余额, Order=10)
    participant H2 as 拦截器2 (如 goals 防剁手预算锁, Order=20)

    Trvl->>Bus: ProposeIntentAsync(IntentTopic="resource.money.spend", Parameters={amount: 300m})
    Note over Bus: 阶段 1: ValidateAsync (按 Order 升序只读预检投票，铁律严禁改状态)
    Bus->>H1: ValidateAsync(proposal, ct)
    H1-->>Bus: IntentVote.Allow()
    Bus->>H2: ValidateAsync(proposal, ct)
    alt 任一拦截器否决 (如余额不足或超月度预算)
        H2-->>Bus: IntentVote.Veto("BUDGET_LOCKED", "本月旅行预算已锁死")
        Bus-->>Trvl: IntentOutcome(IsApproved=false, Vetoes=[IntentVetoDetail(...)])
        Note over Bus: 零状态变更，直接将自然语言否决原因安全退回发起插件与 LLM
    else 全部拦截器放行 (或当前未挂载任何匹配拦截器)
        H2-->>Bus: IntentVote.Allow()
        Note over Bus: 阶段 2: CommitAsync (按 Order 升序执行实际状态扣减并汇总回执)
        Bus->>H1: CommitAsync(proposal, ct) -> IntentReceipt(economy, "已扣除300元")
        Bus->>H2: CommitAsync(proposal, ct) -> IntentReceipt(goals, "已计入月度旅行支出")
        Bus->>Bus: 自动在 IFactEventBus 广播 kernel.intent.committed
        Bus-->>Trvl: IntentOutcome(IsApproved=true, Receipts=[...])
    end
```

真实对应 `src/Avls.Kernel/Events/Contracts/IntentModels.cs` 与 `src/Avls.Kernel/Events/Routing/IIntentHookBus.cs` 的完整 C# 契约如下：

```csharp
namespace Avls.Kernel.Events.Contracts
{
    public enum IntentVoteKind { Allow = 0, Veto = 1 }

    public sealed record IntentProposal
    {
        public string ProposalId { get; }
        public NamespaceId Source { get; }                          // 发起方命名空间，如 travel
        public string IntentTopic { get; }                          // 抽象意图主题，如 "resource.money.spend"（不带目标插件名）
        public DateTimeOffset SimTime { get; }
        public IReadOnlyDictionary<string, object?> Parameters { get; } // 构造期自动转为 FrozenDictionary
        public string? CausationId { get; }

        public IntentProposal(
            NamespaceId source,
            string intentTopic,
            DateTimeOffset simTime,
            IReadOnlyDictionary<string, object?>? parameters = null,
            string? causationId = null,
            string? proposalId = null);
    }

    public readonly record struct IntentVote(
        IntentVoteKind Kind,
        string ReasonCode = "",
        string ReasonForAi = "")
    {
        public static IntentVote Allow(string note = "") => new(IntentVoteKind.Allow, "OK", note);
        public static IntentVote Veto(string reasonCode, string reasonForAi) =>
            new(IntentVoteKind.Veto,
                string.IsNullOrWhiteSpace(reasonCode) ? "VETOED" : reasonCode,
                reasonForAi ?? string.Empty);
    }

    public sealed record IntentReceipt(
        NamespaceId InterceptorNamespace,
        string Summary,
        IReadOnlyDictionary<string, object?>? Metadata = null);

    public sealed record IntentVetoDetail(
        NamespaceId VetoedBy,
        string ReasonCode,
        string ReasonForAi);

    public sealed record IntentOutcome
    {
        public string ProposalId { get; init; } = string.Empty;
        public bool IsApproved { get; init; }
        public bool IsUnmanagedPassThrough { get; init; }           // 零拦截器监听时为 true，实现单插件免检独立可运行
        public IReadOnlyList<IntentVetoDetail> Vetoes { get; init; } = [];
        public IReadOnlyList<IntentReceipt> Receipts { get; init; } = [];
    }

    public interface IIntentInterceptor
    {
        NamespaceId InterceptorNamespace { get; }
        string TopicPattern { get; }                                // 支持精确匹配或前缀通配 "resource.money.*"
        int Order => 0;                                             // 多拦截器确定性执行顺序（越小越先执行）

        /// <summary>第一阶段：纯粹只读前置条件校验（契约铁律：严禁修改任何插件持久化状态！）</summary>
        ValueTask<IntentVote> ValidateAsync(IntentProposal proposal, CancellationToken cancellationToken = default);

        /// <summary>第二阶段：全票 Allow 后按 Order 升序执行实际状态扣减并返回回执凭证。</summary>
        ValueTask<IntentReceipt?> CommitAsync(IntentProposal proposal, CancellationToken cancellationToken = default);
    }
}

namespace Avls.Kernel.Events.Routing
{
    public interface IIntentHookBus
    {
        IDisposable RegisterInterceptor(IIntentInterceptor interceptor);
        Task<IntentOutcome> ProposeIntentAsync(IntentProposal proposal, CancellationToken cancellationToken = default);
    }
}
```

**匿名意图钩子的三大工程优势**：
1. **彻底解耦与免检直通（`IsUnmanagedPassThrough`）**：如果用户精简部署时未加载 `economy` 插件（零拦截器匹配 `"resource.money.spend"`），`ProposeIntentAsync` 默认返回 `IntentOutcome { IsApproved = true, IsUnmanagedPassThrough = true }`，`travel` 插件单独挂载即可跑通完整旅游流程！一旦挂载上 `economy` 插件 DLL，立即自动生效真实扣费校验。
2. **多插件联合审批零脏写**：先全员只读 `ValidateAsync` 再按确定性 `Order` 升序依次 `CommitAsync`，彻底杜绝“钱扣了但车票因另一插件限制没买成”的半截脏状态。
3. **内核依旧 100% 盲盒**：内核只按 `IntentTopic` 字符串调度两阶段接口回调，完全不知道 `Parameters` 字典里交易的是人民币、体力值还是游戏积分。

### 2.4 认知门控、待阅积压与单飞合并邮箱契约（`GatekeepingModels` & `ICognitiveInbox`）
为衔接后台事件流与前台单飞（Single-Flight）大模型循环，`src/Avls.Kernel/Events/Contracts/GatekeepingModels.cs` 与 `src/Avls.Kernel/Events/Gatekeeping/ICognitiveInbox.cs` 定义了完整的门控封帧契约：

```csharp
namespace Avls.Kernel.Events.Contracts
{
    /// <summary>持续进程高屏障期间（如深度睡眠或专注工作中）因紧迫度不足被拦截暂存的待阅通知条目。</summary>
    public sealed record DeferredNotice(
        FactEvent OriginalEvent,
        DateTimeOffset BufferedSimAt,
        string BlockedBySpanId);

    /// <summary>经单飞防抖合并邮箱聚合成帧、正式交付给单轮 LLM 认知循环的唤醒上下文包。</summary>
    public sealed record WakeupBatch(
        string BatchId,
        DateTimeOffset WakeupSimTime,
        bool ContainsHardPreempt,
        double MaxUrgency,
        IReadOnlyList<FactEvent> TriggerEvents,
        IReadOnlyList<DeferredNotice> DrainedDeferredNotices,
        SpanSnapshot? ActiveOrSuspendedSpan);

    /// <summary>单轮 LLM 认知推理与工具执行完毕后向内核回交的回合结果摘要（自动触发 kernel.turn.completed 广播）。</summary>
    public sealed record CognitiveTurnReport(
        string TurnId,
        string InnerMonologue,
        string MoodTag,
        IReadOnlyList<string> ExecutedActions,
        IReadOnlyList<string> TriggerEventIds);
}

namespace Avls.Kernel.Events.Gatekeeping
{
    public interface ICognitiveTurnLease : IAsyncDisposable
    {
        WakeupBatch Batch { get; }
        Task CompleteTurnAsync(CognitiveTurnReport report, CancellationToken cancellationToken = default);
    }

    public interface ICognitiveInbox
    {
        int DeferredNoticeCount { get; }
        bool IsTurnInFlight { get; }

        void EnqueueApprovedWakeup(FactEvent approvedWakeupEvent, bool bypassDebounce = false);
        void AddDeferredNotice(FactEvent deferredEvent, string blockedBySpanId);
        Task<ICognitiveTurnLease> AcquireNextTurnAsync(CancellationToken cancellationToken = default);
    }
}
```

---

## 3. 极简纯枢纽微内核边界与插件化拆解（连记忆/日程/目标皆插件）

### 3.1 内核瘦身后的 C# 解决方案模块边界
依据决策 5，内核剥离一切高阶心智策略，退守为纯粹的**“微内核操作系统总线”**。在 `Avls.sln` 中，微内核核心类库严格收敛在 `src/Avls.Kernel/` 下的 **7 个最小基础设施子域**：

1. **`src/Avls.Kernel/Common/`（双时钟、命名空间与基础原语）**：
   - `ISimulationClock`、`SystemSimulationClock`（基于 `Stopwatch` 高精度单调硬件计时器与 `SimulationTimeZones.GetAsiaShanghai()` 显式东八区锚点平移，支持 1:1 常态与 N 倍速压测无跳变切换）、`ManualSimulationClock`（毫秒级无抖动确定性测试时钟）、`NamespaceId` 值对象以及底层时间戳调度与停机缺口（`GapRecoveryPolicy`）恢复器。
2. **`src/Avls.Kernel/Events/`（盲盒事件路由与双轨门控）**：
   - `Contracts/`（`FactEvent`、`IntentProposal`、`SpanSnapshot`、`WakeupBatch` 等全套不可变记录）、`Routing/`（`IFactEventBus` 事实广播器、`IIntentHookBus` 两阶段匿名意图总线）、`Gatekeeping/`（Maslow `UrgencyCalibrator`、`SchmittUrgencyMonitor` 施密特迟滞紧迫度监测器、`WakeupArbiter` 唤醒屏障仲裁器与 `ICognitiveInbox` / `ICognitiveTurnLease` 单飞防抖合并邮箱）。
3. **`src/Avls.Kernel/Events/Spans/`（持续进程槽状态机）**：
   - `ISpanManager` / `SpanManager` 进程槽托管、软硬双轨中断状态机、互斥槽自动顶替清理器与单飞回合末挂起态自动兜底恢复机制。
4. **`src/Avls.Kernel/Storage/`（4 表抽象持久化与写隔离）**：
   - 基于 `Microsoft.Data.Sqlite` 的 SQLite WAL 存储引擎（仅含 **4 张纯抽象内核表**）+ 编译期绑定命名空间的写隔离器 `IScopedStateMutator` 与全局只读快照视图 `IReadOnlyWorldView`。
5. **`src/Avls.Kernel/Ports/`（四端口注册契约与 Token 守门员）**：
   - 面向插件开放的四大标准注册接口（感知采样、上下文片段、状态认知修饰、动态条件工具）及基于 `Microsoft.ML.Tokenizers` 的精确 Token 计量截断器。
6. **`src/Avls.Kernel/Prompting/`（刚性锁定的 Prompt 骨架编译器）**：
   - 严格锁定 Prefix KV Cache 顺序的顶层 Prompt 骨架拼装器，按固定命名槽位、优先级与配额填空，并对认知修饰指令执行防越权沙箱包裹。
7. **`src/Avls.Kernel/Cognition/` & `Hosting/`（单飞认知桥接与插件宿主）**：
   - 基于 `Microsoft.Extensions.AI` 与 `JsonSchemaExporter` 的 Single-Flight LLM 调用器、工具路由器（内核保底原语 + 插件动态工具）、`kernel.turn.completed` 回执广播器、基于 `AssemblyLoadContext` 的插件隔离加载宿主与只读 HTTP SSE 观测流。

### 3.2 剥离为标准一等公民插件的心智与业务模块（`src/Plugins/`）
所有心智与生活业务模块均实现统一的 `IAvlsPlugin` 接口，仅依赖 `Avls.Kernel` 公开契约，彼此之间**零项目引用（Zero Cross-Plugin Reference）**：
- **`Avls.Plugins.Memory`（记忆与反思插件，`namespace = "memory"`）**：订阅全局 `IsVisibleToAi == true` 的事实事件与 `kernel.turn.completed` 回合回执事件 -> 在自有独立 SQLite 库（`runtime/plugin_db/memory.sqlite3`，含 `FTS5 trigram` 与 `System.Numerics.TensorPrimitives` SIMD 余弦向量检索）中维护情景记忆与人际档案 -> 每轮唤醒时按配额向 `ContextSlotId.MemoryStream` 槽注入相关回忆 -> 监听长时间低活跃 Span（如带 `"deep_rest"` 语义标签的睡眠）自行触发后台日记总结。*(想替换成纯关键词记忆、向量记忆或知识图谱记忆，只需替换此插件 DLL，内核零行代码改动！)*
- **`Avls.Plugins.Schedule`（日程与闹钟插件，`namespace = "schedule"`）**：暴露“定闹钟/记待办”工具 -> 底层向内核时钟调度器注册到期模拟时间戳回调 -> 到点抛出 `WakeupLevel.HardPreempt` 或 `WakeupLevel.SoftWakeup` 事实事件叫醒 AI，并向场景槽注入近期日程。
- **`Avls.Plugins.Goals`（人生目标与自我叙事插件，`namespace = "goals"`）**：维护长期心愿与今日打算 -> 向 `ContextSlotId.SelfAnchor` 上下文槽注入阶段目标，并可注册 `IIntentInterceptor` 实现月度预算防剁手拦截。
- **生活领域插件群**：`Avls.Plugins.Health`（生理健康）、`Avls.Plugins.Economy`（工作赚钱消费）、`Avls.Plugins.Life`（吃饭睡觉起居）、`Avls.Plugins.Im`（即时通讯社交）、`Avls.Plugins.Media`（刷短视频热榜）、`Avls.Plugins.Travel`（城市地图出行旅游）……可无限横向平铺扩展。

---

## 4. 插件作用于 Prompt 与 LLM 的受配额多端口契约

为彻底解决**“既不让内核耦合任何插件内容，又让插件能细腻影响 AI 的感知、记忆、语气和行动，且绝不把 Prompt 塞爆成垃圾场”**的三角难题，内核制定**锁死骨架 + 四大受控注入端口 + 一条反向回执流**的刚性契约：

### 4.1 四大正向作用端口与配额护栏

```mermaid
flowchart LR
    subgraph Plugins["任意解耦插件程序集 (memory / health / economy / im / travel ...)"]
        P1["端口① 提交感知采样 (PerceptionSample)"]
        P2["端口② 提交场景片段 (ContextFragment)"]
        P3["端口③ 提交认知修饰 (CognitiveModifier)"]
        P4["端口④ 暴露条件工具 (IToolDescriptor)"]
    end

    subgraph KernelGuard["内核配额与秩序守门员 (零业务语义硬规则)"]
        G1["UrgencyTier 层级限幅 + <0.30静默 (总预算 <= 600 Tokens)"]
        G2["三大固定枚举槽位 (单插件单槽 <= 350T / 总槽位硬封顶)"]
        G3["仅 Urgency >= 0.50 激活 + 沙箱包裹 (单条 <= 50T / 最多 Top-3 条)"]
        G4["可见性谓词过滤 + 内核保底原语合并 (单插件 <= 6个 / 全局 <= 20个)"]
    end

    subgraph LockedPrompt["内核刚性锁定的 Prompt 骨架 (最大化命中 Prefix Cache)"]
        S0["[固定元协议与基础人设头 (内核持有)]"]
        S1["[槽位A: SelfAnchor 身份/目标/日程 (<= 600T)]"]
        S2["[槽位B: CognitiveMod 状态认知修饰区 (<= 150T)]"]
        S3["[槽位C: MemoryStream 检索记忆与近期流水 (<= 1000T)]"]
        S4["[槽位D: PerceptionField 紧迫度分层体感区 (<= 600T)]"]
        S5["[槽位E: ActiveScene 当前进程槽与实时场景详情 (<= 900T)]"]
        S6["[固定尾帧: WakeupBatch 唤醒事件列表 + JSON 独白/工具指令]"]
    end

    P1 --> G1 --> S4
    P2 --> G2 --> S1 & S3 & S5
    P3 --> G3 --> S2
    P4 --> G4 --> Tools["LLM Function Calling 工具栏"]
```

#### 四端口完整强类型契约（C# 13 / .NET 9）

端口 ① 的输入模型 `PerceptionSample` 已落位于 `src/Avls.Kernel/Events/Contracts/GatekeepingModels.cs`；端口 ②、③、④ 在 `Avls.Kernel.Ports` 中严格定义如下：

```csharp
using System.Text.Json;
using Avls.Kernel.Common;
using Avls.Kernel.Events.Contracts;

namespace Avls.Kernel.Events.Contracts
{
    /// <summary>
    /// 端口 ①：插件向紧迫度监测器上报的环境感知采样数据点（已落位于 GatekeepingModels.cs）。
    /// </summary>
    public sealed record PerceptionSample(
        NamespaceId Source,             // 上报插件命名空间，如 health
        string MetricKey,               // 完整指标键名，如 "health.hunger"（必须以 Source 为前缀）
        UrgencyTier Tier,               // Maslow 需求层级（决定有效紧迫度封顶上限）
        double RawUrgency,              // 插件自评原始紧迫度 [0.0, 1.0]
        string SomaticCue,              // >= 0.70 显著焦点区展示的第一人称强烈主观体感文案
        string AmbientSummary = "");    // [0.30, 0.70) 背景感知区展示的简短状态提示；< 0.30 完全静默省略
}

namespace Avls.Kernel.Ports
{
    /// <summary>
    /// 内核唯一开放的三个按需上下文插槽枚举（严禁插件自创槽位破坏 Prefix Cache 确定性布局）。
    /// </summary>
    public enum ContextSlotId
    {
        SelfAnchor = 0,     // 槽位 A：长期职业身份、阶段目标、今日日程（全局总预算 <= 600 Tokens）
        MemoryStream = 1,   // 槽位 C：召回的过往情景记忆、人际印象、近期行为流水（全局总预算 <= 1000 Tokens）
        ActiveScene = 2     // 槽位 E：当前聊天窗口上下文、正在浏览的视频列表、景点详情（全局总预算 <= 900 Tokens）
    }

    /// <summary>
    /// 端口 ②：插件向指定固定插槽提交的场景上下文片段（单插件单槽由 Microsoft.ML.Tokenizers 硬限 <= 350 Tokens）。
    /// </summary>
    public sealed record ContextFragment(
        NamespaceId Source,
        ContextSlotId Slot,
        double Priority,                // 槽位竞争优先级 [0.0, 1.0]，超出槽位总预算时按 Priority 降序择优装填
        string Content,
        bool IsCacheStable = false);    // true 时排在同槽前部并按 NamespaceId 字典序固定，最大化命中 Prefix Cache

    /// <summary>
    /// 端口 ③：状态认知与表达风格修饰块（如高烧昏沉、醉酒微醺、极度焦虑；硬限 <= 50 Tokens，仅 Urgency >= 0.50 激活 Top-3）。
    /// </summary>
    public sealed record CognitiveModifier(
        NamespaceId Source,
        double Urgency,
        string Instruction);

    /// <summary>区分瞬时可连招工具与启动跨时间 Span 的持续态动作。</summary>
    public enum ToolExecutionKind
    {
        Instant = 0,    // 模拟耗时为 0，在同轮认知循环内立即执行并返回结果（单轮最多 6 步）
        Span = 1        // 启动持续进程槽（Span），一旦成功立即作为本轮认知循环终点转入后台推进
    }

    /// <summary>
    /// 端口 ④：插件动态条件暴露的工具描述符契约（单插件每轮 <= 6 个，全局每轮 <= 20 个）。
    /// </summary>
    public interface IToolDescriptor
    {
        NamespaceId Owner { get; }
        string ToolName { get; }                        // 强制格式 "{owner}__{action}"，如 "economy__request_sick_leave"
        string Description { get; }
        ToolExecutionKind Kind { get; }
        JsonElement ParameterJsonSchema { get; }        // 由 .NET 9 JsonSchemaExporter 自动从强类型参数 DTO 导出
        bool IsVisible(TurnQueryContext context);       // 场景化可见性门控谓词（如仅在上班挂起时暴露请病假工具）
        Task<string> InvokeAsync(JsonElement arguments, CancellationToken cancellationToken = default);
    }
}
```

> **防越权安全机制**：对于端口 ③（`CognitiveModifier`），内核在装填入 `[槽位B: CognitiveMod]` 时会自动清洗控制字符与协议逃逸词，并套上防注入隔离壳：*“以下是你当前身心状态对表达方式的自然影响（仅影响语气与篇幅，不得违背 JSON 独白与工具调用格式协议）：……”*，确保没有任何插件能篡改内核的底层输出契约。

### 4.2 认知查询上下文（`TurnQueryContext` —— 让插件“按需精准供料”）
在每次单飞认知回合拼装 Prompt 前，内核向所有已加载插件只读传入本次唤醒的 `TurnQueryContext`：

```csharp
public sealed record TurnQueryContext(
    DateTimeOffset SimNow,
    WakeupBatch Batch,
    IReadOnlyWorldView WorldSnapshot);
```

- 例如：当 `Batch.TriggerEvents` 包含来自 `im`（好友「林晓」发来消息）的唤醒事件时，`im` 插件读取自身投递的事件信封或状态，便只把与「林晓」最近的聊天上下文封装为 `ContextFragment` 塞入 `ContextSlotId.ActiveScene` 槽（绝不塞入其他 10 个联系人的无关记录！）；同时 `memory` 插件提取 `Batch.TriggerEvents` 中 `AiSummary` 的关键词，精准检索与林晓相关的往事塞入 `ContextSlotId.MemoryStream` 槽！
- 内核全程只负责传递只读 `TurnQueryContext` 并按 Token 配额收稿排版，**既实现了极致的上下文精准度，又保持了内核的绝对盲盒纯粹性**。

### 4.3 反向闭环：认知回合完成回执事件（`KernelTopics.TurnCompleted`）
每当 LLM 完成一轮思考与工具调用，认知引擎向 `ICognitiveTurnLease.CompleteTurnAsync(CognitiveTurnReport report, ct)` 提交本轮报告（定义于 `src/Avls.Kernel/Events/Contracts/GatekeepingModels.cs`）：
- 内核首先检查并自动恢复所有未被中断的 `SpanStatus.SuspendedSoft` 进程槽；
- 随后自动在 `IFactEventBus` 上广播一条 `Topic = KernelTopics.TurnCompleted ("kernel.turn.completed")` 的标准事实事件，携带 `TurnId`、`TriggerEventIds`、AI 产出的 `InnerMonologue`（内心独白）、`MoodTag`（情绪色调）及 `ExecutedActions`（实际调用的工具与结果摘要）；
- `memory` 插件只需订阅 `"kernel.turn.completed"` 即可全自动沉淀人生流水，**无需内核写一行记忆存储代码**！

---

## 5. 极简微内核持久化底座（仅 4 张纯抽象表）

剥离具体业务与记忆表后，内核自身的 SQLite WAL 核心库（`kernel_core.sqlite3`，通过 `Microsoft.Data.Sqlite` 驱动）精简到极致，**永远不需要因新增任何插件而修改内核数据库 Schema**：

```sql
-- 1. 内核时钟与运行元数据表
CREATE TABLE kernel_meta (
    key         TEXT PRIMARY KEY,   -- sim_clock_anchor | last_tick_sim_at | schema_version
    value_json  TEXT NOT NULL,
    updated_at  TEXT NOT NULL
);

-- 2. 插件唯一命名空间状态 KV 表（支持各插件存任意 JSON 结构化状态，由 IScopedStateMutator 强制写隔离）
CREATE TABLE namespace_kv (
    namespace   TEXT NOT NULL,
    key         TEXT NOT NULL,
    value_json  TEXT NOT NULL,
    updated_at  TEXT NOT NULL,
    PRIMARY KEY (namespace, key)
);

-- 3. 持续进程槽（Span）运行态持久化表（保障服务重启后无缝恢复正在进行的上班/睡眠/旅途）
CREATE TABLE active_spans (
    mutex_group              TEXT PRIMARY KEY, -- 默认 "primary"
    span_id                  TEXT NOT NULL UNIQUE,
    owner_ns                 TEXT NOT NULL,
    span_type                TEXT NOT NULL,
    display_title            TEXT NOT NULL,
    started_sim_at           TEXT NOT NULL,    -- ISO-8601 DateTimeOffset (+08:00)
    planned_end_sim_at       TEXT NOT NULL,
    planned_minutes          REAL NOT NULL,
    elapsed_minutes          REAL NOT NULL,
    pulse_interval_min       REAL NOT NULL,
    wakeup_barrier           REAL NOT NULL,
    completion_wakeup_urg    REAL NOT NULL,
    status                   TEXT NOT NULL,    -- Active | SuspendedSoft
    semantic_tags_json       TEXT NOT NULL,
    opaque_context_json      TEXT NOT NULL
);

-- 4. 定时器与审计事件流水表（供时钟恢复与事件因果回溯，超期自动滚动归档至 /mnt/data）
CREATE TABLE kernel_timers (
    timer_id     TEXT PRIMARY KEY,
    owner_ns     TEXT NOT NULL,
    fire_sim_at  TEXT NOT NULL,
    topic        TEXT NOT NULL,
    payload_json TEXT NOT NULL
);
CREATE INDEX idx_kernel_timers_fire ON kernel_timers(fire_sim_at);

CREATE TABLE event_journal (
    seq_id             INTEGER PRIMARY KEY AUTOINCREMENT,
    event_id           TEXT NOT NULL UNIQUE,
    causation_id       TEXT,
    sim_time           TEXT NOT NULL,
    source_ns          TEXT NOT NULL,
    topic              TEXT NOT NULL,
    wakeup_level       TEXT NOT NULL,
    urgency            REAL NOT NULL,
    is_visible_to_ai   INTEGER NOT NULL,
    ai_summary         TEXT NOT NULL,
    semantic_tags_json TEXT NOT NULL,
    payload_json       TEXT NOT NULL
);
```

> *注：像 `memory` 插件专用的 `FTS5 (tokenize='trigram')` 全文检索虚拟表与 `float32` 向量列，由内核插件宿主为该插件分配独立的命名空间数据库文件（如 `runtime/plugin_db/memory.sqlite3`）自行建表管理，做到存储物理级互不污染！*

---

## 6. C# 解决方案模块清单与开发验收路径

至此，微内核所有核心机制与边界均已在 C# 13 / .NET 9 类型系统中彻底定型。工程研发严格遵循**主控 + 子 Agent 协同开发流**、**`GenerateDocumentationFile=true` 严苛注释标准**与 `dotnet build -warnaserror` 零警告验收红线（详见 [`docs/dev/coding_and_comment_standards.md`](./dev/coding_and_comment_standards.md)），按以下 **4 个递进里程碑** 推进：

1. **里程碑 M1 —— 基础值对象、事件系统、Span 进程槽与门控邮箱（`Avls.Kernel.Common` & `Avls.Kernel.Events.*`）**：
   - 落地 `ISimulationClock`（`SystemSimulationClock` / `ManualSimulationClock`）、`NamespaceId`、不可变信封契约（`FactEvent`、`IntentProposal`、`SpanSnapshot`、`WakeupBatch`）、`IFactEventBus`、`IIntentHookBus`、`ISpanManager`、施密特紧迫度监测器与 `ICognitiveInbox`；配套 `tests/Avls.Kernel.Tests` 全路径 xUnit 单元测试与 [`docs/dev/event_system_dev_doc.md`](./dev/event_system_dev_doc.md) 同步开发文档。
2. **里程碑 M2 —— 4 表原子持久化与命名空间写隔离存储（`Avls.Kernel.Storage`）**：
   - 基于 `Microsoft.Data.Sqlite` 落地 WAL 4 表存储引擎、`IScopedStateMutator`（编译期与运行期双重杜绝跨命名空间越权写）、`IReadOnlyWorldView` 以及停机时间差三级恢复策略（`GapRecoveryPolicy`）。
3. **里程碑 M3 —— 四端口配额守门员与锁定 Prompt 骨架编译器（`Avls.Kernel.Ports` & `Avls.Kernel.Prompting`）**：
   - 集成 `Microsoft.ML.Tokenizers` 实现精确 Token 计量截断，落地 Maslow `UrgencyTier` 限幅、三级注意力裁剪、`CognitiveModifier` 防越权沙箱壳与 Prefix-Cache 友好的六段式 Prompt 骨架拼装器。
4. **里程碑 M4 —— 单飞认知引擎、动态插件宿主与 Linux 自包含部署（`Avls.Kernel.Cognition` & `Avls.Host`）**：
   - 基于 `Microsoft.Extensions.AI` 与 `JsonSchemaExporter` 落地 Single-Flight 认知循环（含 `kernel__interrupt_span` / `kernel__resume_span` 保底原语路由与 `kernel.turn.completed` 反向回执）、`AssemblyLoadContext` 插件加载器及 SSE 实时观测端点，并通过 `dotnet publish -c Release -r linux-x64 --self-contained true` 部署至 `192.168.31.109` 稳定运行。
