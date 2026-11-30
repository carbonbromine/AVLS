# AVLS 工程研发、代码注释与同步文档硬性规范（C# 13 / .NET 9）

> **适用范围**：AVLS 仓库（<https://github.com/carbonbromine/AVLS.git>）下全部微内核类库（`src/Avls.Kernel`）、宿主工程（`src/Avls.Host`）、标准业务插件（`src/Plugins/*`）与单元测试（`tests/*`）  
> **编译器基线**：`.NET 9.0 (net9.0)` | `LangVersion=latest (C# 13)` | `Nullable=enable` | `GenerateDocumentationFile=true` | 集成验收门禁 `dotnet build -warnaserror`  
> **核心理念**：在**主控（Lead Agent）+ 子代理（Subagents）高并发协同研发**模式下，用**编译期强类型契约锁死模块边界**，用**可验证的高密度架构注释消除上下文断层**，用**同步活体开发文档沉淀系统演进脉络**。

---

## 1. 主控（Lead Agent）+ 子代理（Subagents）协同研发流

多 Agent 并行工程化的最大隐患是**接口签名漂移、跨文件并发覆写冲突与隐式语义假设不一致**。为此，AVLS 强制实行**“契约先行 -> 物理文件排他切分 -> 子代理自检与文档同步 -> 主控零警告统一验收”**的四阶段闭环流水线。

```mermaid
flowchart LR
    subgraph P1["阶段 1：契约先行 (Lead Agent)"]
        A1["对齐架构规范与模块分层"] --> A2["先行落地/冻结 Contracts 接口、Record 与枚举"]
    end

    subgraph P2["阶段 2：物理文件排他并行研发 (Subagents)"]
        B1["子代理 A：Routing 盲盒与意图实现<br/>(独占 Events/Routing/*)"]
        B2["子代理 B：Spans 持续进程槽实现<br/>(独占 Events/Spans/*)"]
        B3["子代理 C：Gatekeeping 防抖邮箱实现<br/>(独占 Events/Gatekeeping/*)"]
        B4["子代理 D：架构与模块开发文档<br/>(独占 docs/*)"]
    end

    subgraph P3["阶段 3：主控统一集成门禁 (Lead Agent)"]
        C1["契约纯洁性审查<br/>(零越权改动 / 内核零业务词汇)"] --> C2["编译门禁<br/>dotnet build -warnaserror"]
        C2 --> C3["全量回归门禁<br/>dotnet test"]
        C3 --> C4["同步开发文档核验<br/>(docs/dev/* 1:1 对齐)"]
    end

    A2 --> B1 & B2 & B3 & B4
    B1 & B2 & B3 & B4 --> C1
```

### 1.1 四阶段协同职责铁律

1. **阶段一：契约先行（Contract-First Freeze）**
   - 在启动任何并行编码前，**主控 Agent（Lead Agent）**负责先行编写或审批底层值对象（如 `Common/NamespaceId.cs`、`ISimulationClock.cs`）与不可变契约接口（如 `Events/Contracts/*.cs`、`Ports/*.cs`）。
   - **契约冻结红线**：子代理在执行实现任务期间，**严禁擅自修改已冻结的跨模块 `public interface`、`public record` 或 `enum` 签名**。若发现确需扩展契约字段或错误码，必须先上报主控 Agent 统一调整契约后再行适配。
2. **阶段二：物理文件级排他所有权（Exclusive File Ownership）**
   - 主控派发任务时，必须为每个子代理明确划定**白名单独占写入目录/文件清单**（例如：子代理 A 仅允许新建/编辑 `src/Avls.Kernel/Events/Routing/`，子代理 B 仅允许编辑 `src/Avls.Kernel/Events/Spans/`）。
   - 任何子代理严禁触碰职责清单之外的源码文件、共享项目文件（`.csproj` / `Directory.Build.props`）或其他子代理负责的测试文件，从物理层面实现 **0 Merge Conflict**。
3. **阶段三：子代理交付三件套（Implementation + XML Comments + Sync Doc/Tests）**
   - 子代理完成编码后，必须自查确保：
     1. 所有 `public` / `protected` 类型、属性、方法、枚举项与 `record` 主构造参数 100% 具备完整中文 XML 文档注释；
     2. 严守微内核语义失明边界（`Avls.Kernel` 内绝不出现具体生活业务判断逻辑；注释举例仅允许以“例如 `economy` / `health`”作说明，代码中不得硬编码业务字符串）；
     3. 同步交付或更新对应的 `docs/dev/<module>_dev_doc.md` 开发手册与确定性单元测试用例。
4. **阶段四：主控统一 `-warnaserror` 编译与全量测试验收**
   - 所有并行子代理汇总后，主控统一执行严格编译与回归验证：
     ```powershell
     dotnet build Avls.sln -warnaserror
     dotnet test Avls.sln --no-build --logger "console;verbosity=normal"
     ```
   - 任何 `CS1591`（缺少公开成员 XML 注释）、`CS8600~CS8625`（可空引用潜在空指针）、未使用变量或异步 `async` 缺少 `await` 警告，在 `-warnaserror` 下均视为**致命编译失败**，必须修复至 **0 Error / 0 Warning** 方可合入提交。
5. **分层算力配额规范：主控旗舰模型 + 子代理轻量模型（`Model: "flash"`）**
   - **主控 Agent（Lead Agent）**使用高推理旗舰模型，集中承担高复杂度架构边界设计、跨模块契约先行冻结、并发死锁与锁序审查以及最终集成验收门禁。
   - **并行子 Agent（Subagents）**在跨模块契约已冻结、物理文件职责切片清晰的前提下，默认优先选用**轻量高效模型（`Model: "flash"`）**执行具体模块实现、确定性测试编写与文档同步任务，以兼顾高并发吞吐与长周期研发配额稳定性（仅在主控明确判断任务涉及极高并发复杂度时才按需升级模型）。

---

## 2. C# 13 / .NET 9 代码与注释硬性标准

AVLS 是长期演进的微内核架构，下一位阅读该文件的可能是人类架构师，也可能是全新上下文窗口的研发 Agent。**代码注释不是点缀，而是契约与不变式的第一载体。**

### 2.1 规则一：源文件头分层职责横幅（File Header Layer Banner）
每个 `.cs` 源文件（含契约、实现与测试）的最顶部第 1 行起，**必须**放置标准四行分层职责横幅，清晰声明所属架构层级、命名空间与核心职责边界：

```csharp
// ============================================================================
// 模块分层：Layer 1 - 事件系统不可变契约层 (Avls.Kernel.Events.Contracts)
// 文件职责：定义微内核盲盒事件总线中流转的唯一事实事件信封 (FactEvent) 及内核
//           内置标准事件主题常量 (KernelTopics)。严格分离“内核可读标准信封头”
//           与“内核绝对失明的只读冻结业务载荷 (Payload)”。
// ============================================================================
```

标准分层命名约定：
- `Layer 0`：微内核基础值对象与双时钟层（`Avls.Kernel.Common`）
- `Layer 1`：子系统不可变契约与枚举层（`Avls.Kernel.*.Contracts`）
- `Layer 2`：核心机制引擎与接口实现层（`Routing` / `Spans` / `Gatekeeping` / `Storage` / `Ports` / `Prompting` / `Cognition` / `Hosting`）
- `Layer 3`：子系统门面聚合与宿主装配层（`EventKernelSubsystem` / `Avls.Host`）
- `Plugin Layer`：标准对等心智与生活插件层（`Avls.Plugins.*`）

---

### 2.2 规则二：`GenerateDocumentationFile=true` 编译器强制 XML 文档注释
仓库根目录 `Directory.Build.props` 已全局开启 `<GenerateDocumentationFile>true</GenerateDocumentationFile>`：

1. **全覆盖要求**：所有 `public` 与 `protected` 级别的 `class`、`record`、`readonly record struct`、`interface`、`enum`（含**每一个枚举成员**）、属性、常量、构造函数与方法，必须编写规范的中文 `///` XML 文档注释。
2. **标签完整性**：
   - `<summary>`：开门见山说明该成员在架构中的定位与核心行为（必填）；
   - `<remarks>`：阐述架构红线约束、线程安全性、性能考量或与上下游组件的协作协议（核心类型与复杂接口必填）；
   - `<param name="...">`：说明每个参数的语义、合法取值区间及默认行为（注意：**C# 主构造函数 `record Foo(int Bar)` 的参数同样必须写 `<param>` 标签，否则触发 CS1591**）；
   - `<returns>`：说明返回值的含义，特别是返回 `null` 或空集合时的业务语义；
   - `<exception cref="...">`：显式列出前置校验失败抛出的异常类型（如 `ArgumentException`、`ArgumentOutOfRangeException`、`UnauthorizedAccessException`）；
   - 交叉引用统一使用 `<see cref="..."/>`、关键字使用 `<see langword="true"/>` / `<see langword="null"/>`、字面量常量使用 `<c>...</c>`。

---

### 2.3 规则三：字段业务内涵与取值不变式说明（Domain Semantics & Invariants）
**严禁编写“复读变量名”的无效翻译注释！** 对每一个状态属性、契约字段或配置项，注释必须回答以下至少两个核心问题：
1. **机制角色**：内核对该字段是“只读比大小”、“前缀路由校验”还是“100% 盲盒不透明原样透传”？
2. **取值边界与不变式（Invariants）**：合法区间是多少（如 `[0.0, 1.0]`）？越界是自动 `Math.Clamp` 还是抛异常？是否防范 `NaN` / `Infinity` / `default(Struct)`？集合是否已在构造期固化为 `FrozenDictionary` / `FrozenSet`？
3. **生命周期变化规律**：例如 `SpanSnapshot.ElapsedMinutes` 在 `SuspendedSoft` 挂起冻结期间**不累加**，必须写明这一关键不变量。

---

### 2.4 规则四：复杂状态转换与关键分支行内推演注释（Inline Walkthrough）
在状态机流转、并发锁临界区、多阶段协议短路、时间脉冲切分等高复杂度方法内部，必须采用**分步序号 + 因果原因（Why, not just What）**编写行内推演注释。重点覆盖：
- **Span 四分支中断与互斥自动顶替**：说明为何在 `StartSpanAsync` 挂载新进程前必须先释放锁外广播旧进程的 `InterruptMode.MutexSuperseded`（保证下游插件事件观测因果顺序绝对严密：先结清旧账，再开启新程，且绝不持锁执行外部委托以防重入死锁）；
- **施密特触发器回差（Hysteresis）与冷却判定**：写明跨档上升沿、同档冷却超时与跌破 `Threshold - 0.05` 退档复位的三分支数学条件；
- **两阶段匿名意图校验（Validate -> Commit）**：标明第一阶段纯只读全票检查与第二阶段按 `Order` 升序提交的原子分界线；
- **单飞认知租约收尾恢复（Auto-Resume on Turn Completion）**：解释为何 `CompleteTurnAsync` 必须自动扫描并恢复仍处于 `SuspendedSoft` 的进程槽。

---

### 2.5 正反例对照警示（Good vs. Bad Examples）

#### ❌ 反例（严厉禁止通过审查的低质量代码与注释）
```csharp
// 错误1：缺少文件头分层横幅
// 错误2：废话复读式注释，未说明取值范围、盲盒约束与异常不变式
// 错误3：直接暴露可变 Dictionary，订阅插件可随意篡改污染全局状态
// 错误4：直接使用 DateTime.Now，在 UTC Linux 服务器上导致严重昼夜颠倒
public record BadEvent
{
    /// <summary>获取紧迫度。</summary>
    public double Urgency { get; set; }

    /// <summary>获取载荷。</summary>
    public Dictionary<string, object> Payload { get; set; } = new();

    public DateTime Time { get; set; } = DateTime.Now;
}
```

#### ✅ 正例（符合 AVLS 内核工程标准的标杆示范）
```csharp
// ============================================================================
// 模块分层：Layer 1 - 事件系统不可变契约层 (Avls.Kernel.Events.Contracts)
// 文件职责：定义微内核盲盒事件总线中流转的不可变事实事件信封 (FactEvent)。
// ============================================================================

/// <summary>
/// 获取无量纲事件紧迫度分值，构造期严格钳制收敛在区间 <c>[0.0, 1.0]</c> 内（拒绝 <c>NaN</c> 与无穷大），
/// 仅供内核唤醒仲裁器与持续态屏障做纯数值比对。
/// </summary>
public double Urgency { get; }

/// <summary>
/// 获取只读冻结的业务黑盒载荷字典。
/// 内核绝对不解析其内部任何业务键名，并在构造期强制拷贝固化为 <see cref="FrozenDictionary{TKey,TValue}"/>，
/// 从根源上杜绝任一订阅插件在内存中篡改载荷污染后续订阅者。
/// </summary>
public IReadOnlyDictionary<string, object?> Payload { get; }
```

---

### 2.6 C# 13 / .NET 9 核心编码安全红线清单

| 检查项 | 强制工程要求 |
| :--- | :--- |
| **时间真值源** | 全仓业务与内核逻辑**严禁调用 `DateTime.Now` / `DateTimeOffset.Now`**；一律注入 `ISimulationClock` 读取对齐东八区的 `clock.Now`；单元测试一律使用 `ManualSimulationClock`（严禁写 `await Task.Delay(3000)` 拖慢测试）。 |
| **集合不可变性** | 跨模块传递的事件信封、快照与配置中的集合属性一律对外暴露 `FrozenSet<T>`、`IReadOnlyDictionary<K,V>`（底层 `ToFrozenDictionary`）或 `IReadOnlyList<T>`。 |
| **锁与异步安全** | **严禁在 `lock (_sync)` 块内部调用外部插件委托或异步回调**！必须先在锁内拷贝不可变快照列表并完成状态跃迁，退出 `lock` 后再 `await` 广播事件，彻底杜绝重入死锁。严禁使用 `.Result` / `.Wait()` 同步阻塞异步任务。 |
| **可空引用安全** | 全局 `Nullable=enable`，禁止无理由使用容错运算符 `null!` 掩盖潜在空引用；公开方法入口必须执行完备的参数守卫校验。 |
| **命名空间隔离** | 任何状态变更接口必须绑定强类型 `NamespaceId`（禁止裸传未经校验的 `string` 命名空间），并在入口校验 `IsValid` 与归属权（如 `NamespaceId.OwnsTopic`）。 |

---

## 3. 同步活体开发文档制度（Synchronized Living Dev-Docs）

为防止架构设计文档与真实源码随迭代脱节，AVLS 执行 **“无同步开发文档，不予验收合入（No Dev-Doc, No Merge）”** 制度。

### 3.1 触发条件与目录映射
每当新建或实质性修改以下任意模块时，负责该任务的研发子代理必须同步在 `docs/dev/` 目录下创建或更新对应的模块开发手册：

| 源码工程模块路径 | 必须同步维护的开发手册路径 |
| :--- | :--- |
| `src/Avls.Kernel/Common` & `Events/*` | [`docs/dev/event_system_dev_doc.md`](./event_system_dev_doc.md)（已建立） |
| `src/Avls.Kernel/Storage/*` | `docs/dev/storage_and_recovery_dev_doc.md` |
| `src/Avls.Kernel/Ports/*` & `Prompting/*` | `docs/dev/ports_and_prompt_compiler_dev_doc.md` |
| `src/Avls.Kernel/Cognition/*` & `Hosting/*` | `docs/dev/cognition_and_hosting_dev_doc.md` |
| `src/Plugins/Avls.Plugins.<Name>/*` | `docs/dev/plugin_<name>_dev_doc.md` |

### 3.2 模块开发手册强制章节结构（8 大标准要素）
每篇 `*_dev_doc.md` 必须包含以下结构化内容，确保任何新接入的子代理仅凭阅读该文档即可在 3 分钟内精准对接该模块：
1. **模块定位与内部四层/子组件依赖图**（使用 Mermaid `flowchart` 绘出真实类名与依赖方向）；
2. **核心实体、枚举与字段不变式字典**（以表格列出真实 C# 类型、可读性边界与合法值约束）；
3. **核心状态机 / 算法与并发线程安全策略**（说明锁粒度、快照缓存机制、异常沙箱边界与时间复杂度）；
4. **公开接口签名与异常行为矩阵**（明确列出正常返回、幂等空返回与越权异常触发条件）；
5. **纯枢纽语义失明自检清单**（证明本模块未泄露任何具体生活业务规则）；
6. **最小可编译接入代码示例**（与当前 `src/` 真实命名空间与方法签名 100% 一致）；
7. **单元测试覆盖场景矩阵**（对应 `tests/` 下的测试类与关键边界用例说明）；
8. **版本演进记录**（记录每次契约或行为变更的日期、原因与影响面）。
