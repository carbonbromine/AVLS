# AVLS 工程研发、中文代码注释与同步开发文档硬性规范

- 版本 v0.5，适用 Kernel R4 与 Framework V1。与 [当前规格](../architecture/kernel_r4_architecture.md) 和 [决策记录](../architecture/adr_r4_decisions.md) 配套。
- 继承 v0.4 的中文注释、独立宿主、单驱动、确定性测试、零警告和八要素手册要求。当前边界和 API 以本版为准。
- 适用范围：全部新增或实质修改的 Kernel（K0 / K1）、Host（`Avls.Hosting`）、Framework、增量生成器、诊断工具、领域/业务原型、测试、参考应用及手写 `AssemblyInfo` 等 C# 源码。自动生成代码不要求手工注释，但必须明确来源，不得用生成标识逃避手写代码规范。
- 技术基线：.NET 9（由根 `global.json` 锁定 `9.0.100` / `latestFeature`） / C# 13 能力范围、`Nullable=enable`、`GenerateDocumentationFile=true`、`TreatWarningsAsErrors=true`，构建 `-warnaserror`。若仓库已有批准的 SDK 配置，以其为准，不自行升级。

**中文注释是契约、不变量与维护知识的组成部分，不是可选装饰。无完整中文源码注释和同步开发手册，不予验收合入；CI 通过不构成豁免。**

## 1. 主控与子 Agent 协同研发

采用「契约先行 → 文件排他所有权 → 实现、注释、文档及测试同步 → 主控统一审查」流程。主控在每个纵向阶段明确职责边界、共享提交协议、失败语义、公开接口、依赖方向、文件写入清单。子 Agent 不得未经主控统一批准改变跨模块契约、他人负责的源码/测试、共享工程配置。发现真实反例，应给出最小复现、影响及建议，由主控统一调整后再适配。可依据实际工具能力组织子 Agent；不规定具体模型品牌、型号或额度。单 Agent 执行时同样遵守全部职责和门禁。

每个阶段交付实现 + 中文注释 + 测试 + 对应模块开发手册。主控审核实际源码、项目引用、完整 diff、测试反例和文档，执行零警告全量构建与测试。不得通过仅更改文档、批量机器翻译或压低测试要求完成任务。

## 2. 源文件头：分层职责横幅

每个本轮新增/实质修改的手写 `.cs` 文件自第一行开始，使用以下格式（内容必须根据实际职责编写，不机械复制）。

```csharp
// ============================================================================
// 模块分层：K0 - Foundation.Transactions（Avls.Kernel.Foundation.Transactions）
// 文件职责：维护单次顶层事务的私有草稿与调用帧切换，保证写权边界与整根回滚语义。
//           本文件不拥有时间边界选择算法、回调注册表或领域业务决策权。
// ============================================================================
```

| 层级 | 真实职责与横幅标识 |
|---|---|
| K0 (`Foundation`) | `Primitives` / `State` / `Transactions`：唯一模拟时间、基础值、权威身份与外部主体、权威状态隔离、统一原子事务根管理；不依赖 K1 |
| K1 (`Runtime`) | `Dispatch` / `Scheduling` / `Execution`：统一能力导出/静态授权/动态可用性/只读查询与统一句柄派发、逻辑时间边界与预测/演化调度、单驱动步进、受限 `RuntimeClient` 与排他 `KernelDriverLease` |
| Host / Adapter (`Avls.Hosting`) | 独立生产程序集 `Avls.Hosting`：内核外并发有界宿主（`BoundedKernelHost` / `BoundedKernelHostOptions`）、安全点切片与双总预算驱动，仅通过 `KernelDriverLease` 窄契约访问 `Avls.Kernel` |
| Domain / Plugin Layer | Life Core、业务插件及领域原型；内核外，不可被 `Avls.Kernel` 或 `Avls.Hosting` 反向引用 |
| Framework / Generator | 标明装配、状态、目录、契约、运行、时间适配或编译期诊断职责。生成文件标注来源。 |
| Test / Sample | 写明测试/样例目标所处层级及实际命名空间，说明检验的契约、反例编号（F01–F24 / R31-* / L01–L07）或参考应用角色 |

不沿用旧版四层（Layer 0/1/2/3）及已废除的 `Messaging`、`Runtime Coordination`、`Participant` 命名。文件头必须说明真实内容和责任边界；禁止只有 `// K0` 一行或全英文简写。

## 3. 中文 XML 文档注释（全覆盖）

所有手写的 `public`、`protected`、`protected internal` 类型、成员、构造函数、方法、属性、字段、常量、事件、委托、枚举成员与 record/主构造参数都必须有完整中文 XML 文档注释。显式实现的公共契约也必须说明实际行为；若采用 `<inheritdoc/>`，只能在上游中文契约确实完整且行为完全一致时使用，并补充实现特有的限制。编译器合成成员及生成代码不要求手工重复，但审查报告应明确排除范围。

| XML 标签 | 强制语义 |
|---|---|
| `<summary>` | 必填；准确说明架构角色、行为和用途，中文为主体 |
| `<remarks>` | 核心类型/复杂接口必填；说明权限、生命周期、线程安全、原子性、时间语义或性能约束 |
| `<param name="...">` | 每个实际参数与主构造参数；说明意义、作用域、合法范围、默认行为及前置条件 |
| `<typeparam name="...">` | 每个泛型参数；说明类型约束及隔离责任 |
| `<returns>` / `<value>` | 适用时说明结果、空值、拒绝/故障、暂存与最终提交的区别 |
| `<exception cref="...">` | 记录可预期的契约异常及触发条件，不虚构异常，不穷举任意运行环境错误 |
| `<see cref="..."/>`、`<see langword="..."/>`、`<c>...</c>` | 正确链接类型、成员、关键字、字面值和契约 |

`CS1591` 等 XML 警告应严格处理，但编译器并不能验证每个标签是否完整、内容是否中文或描述是否准确。不得用空标签、复读变量名、占位 TODO、纯英文注释、无关中文词堆砌过关。技术术语及标识符可以保留英文。

### 3.1 状态字段与关键内部成员

每个关键字段、状态属性、配置项、内部数据结构和私有方法应至少说明下列两类实质信息，并覆盖适用的不变量：机制角色、合法值/默认值/溢出/异常、作用域和权限、状态变化生命周期、并发读取/写入与线程归属、分配/复制和性能成本。尤其要说明 `CommitRoot`、`WorkId` 与 `OrderSequence`、`TransactionDraft`、`Origin`/`Caller`/`Owner` 执行帧、`ICallbackScopeTracker` 线程重入防线、`CapabilityCatalog` 静态授权与动态可用性评估、`EncodedValue` 的长度上限与框架 JSON 限制、状态冻结表示、`PendingWorkIndex`、排他 `KernelDriverLease`、宿主安全点单步检测（R31-F02）、双总预算（R31-F03）、物理槽位 O(1) 取消回收及无 AB-BA 死锁关闭路径。

### 3.2 反例与正例

不合格：

```csharp
/// <summary>获取 ID。</summary>
public WorkId Id { get; }
```

合格示例（仅注释形式，实际签名应与本轮实现一致）：

```csharp
/// <summary>
/// 获取工作项在所属运行实例内永不复用的身份。该值仅用于定位工作，
/// 不授予取消或修改权限，也不参与同刻执行顺序的比较。
/// </summary>
/// <remarks>
/// 事务回滚、合法取消或被消费后，其已发行身份均不再对应任何有效工作；不得使用排序序号恢复身份。
/// 访问时仍须检查所属 RuntimeScope、当前待处理记录及发行者/Owner 授权。
/// </remarks>
public WorkId Id { get; }
```

## 4. 复杂路径：分步编号的中文因果推演

在事务状态转换、调用帧切换、统一鉴权与动态可用性复核、并发临界区、时间边界选择、有界接纳/取消、可消费拒绝结算及故障恢复等复杂方法内部，必须使用分步序号与中文因果说明。解释 Why：为什么此步必须先做、失败时不变量如何保持、什么状态对外可见、谁有权改变状态。不要逐行翻译语法，也不要对一眼可知的赋值写无用注释。

K0 / K1 / `Avls.Hosting` 最低覆盖：状态与参数/返回值双向隔离路径、`OwnerId` 读写与只读视图授权（默认私有及显式 GrantRead）、`Origin`/`Caller`/`Owner` 帧切换与跨线程/上下文逃逸投毒防御、线程级回调重入投毒 vs 无关线程竞争隔离（R31-F04）、同步 `Invoke` 与结果编码异常整根回滚（R31-E02）、统一静态 Grant 与防 TOCTOU 动态可用性复核、`WorkId` 防 ABA 与物理删除、预测器所有者鉴权与跨所有者公开预测演化后安全跳过（R31-D08）、六阶段 `Step` 因果与根原子发布、排他 `KernelDriverLease` 独占守卫、`BoundedKernelHost` 物理槽位 O(1) 取消回收、单步后安全点优先接纳（R31-F02）、双总预算（R31-F03）与无 AB-BA 死锁 `CloseAsync`、`CommitHistoryBuffer` 连续性与缺口检测。

## 5. 新架构工程红线（R4 强制规则）

| 项目 | 现行强制规范 |
|---|---|
| 时间真值源 | 权威运行逻辑使用 `LogicalInstant` / `LogicalInterval` / `TimeSpan` 与明确区间，禁止隐式依赖 `DateTime.Now`、`DateTimeOffset.Now`、`TimeProvider`、现实日历、默认时区或外部墙钟；测试显式推进逻辑时间。Framework 时钟仅从单调时间源产生目标，其他真实耗时只用于隔离的诊断/基准测量，禁止影响可重放决策。 |
| 单一载荷 | 状态、请求、预测、工作与返回值只存不可变 `EncodedValue`，默认最大 65536 字节。无业务白名单、泛型存储或双派发。全部入口由内核触发纯验证。验证失败、异常与无结果须显式区分。 |
| 锁与异步 | `Avls.Kernel` 保持唯一逻辑驱动者短时同步执行，经 `ICallbackScopeTracker` 区分同线程回调重入投毒与无关线程竞争拒绝；外部并发输入由独立程序集 `Avls.Hosting` 通过排他 `KernelDriverLease` 在安全点接纳，绝不在锁内调用内核或 `Dispose` 取消注册。 |
| 身份与最小权限 | `StateHandle`、`TransactionHandle`、`QueryHandle` 和 `WorkId` 仅作实例内定位。状态默认仅所有者可读写，GrantRead 只增加读者。事务显式声明触发权限，默认不导出。跨主体调用须公开并获对应权限，同一所有者的公开动作也复核动态门控。仅授予外部主体受限客户端。 |
| 逻辑顺序 | 使用显式稳定排序 `(DueAt, OrderSequence)` 与 `checked` 计数；不引入独立 `Microstep` 优先级或固定采样网格；不能使用随机 ID、哈希遍历或线程竞态决定领域结果。 |
| 可空与参数 | `Nullable=enable`；合理守卫、明确 `null`/`default`/foreign/expired 行为；`src/` 与 `samples/` 禁止使用 `null!` 掩盖问题。 |
| 核心程序集边界与零第三方依赖 | ① `Avls.Kernel`（零 `ProjectReference`、零 `PackageReference`，严格遵循六模块无环 DAG，零 `InternalsVisibleTo("Avls.Hosting")`）；② `Avls.Hosting`（仅引用 `Avls.Kernel` 与 BCL，零 `PackageReference`）。二者均保持彻底语义失明，禁止包含人生/设备/LLM 厂商领域概念、通用 `EventBus`、全局 Tick 或 R06 状态变化路由。 |
| SDK 与生成器 | Framework 仅引用 Kernel 与 Hosting，允许用可信装配期具体 DTO 建立契约树和严格 JSON 序列化，禁止从载荷选择 CLR 类型或 converter。生成器只引用 SDK Roslyn，不引用运行时项目。二者零包。独立插件只使用 SDK，生成器作为 Analyzer 引用，禁止直接使用 Kernel 或 Host。 |
| 测试 | 用确定性 `Barrier`/`TaskCompletionSource`/`ManualResetEventSlim` 与显式逻辑时间构造时序；严禁 `Thread.Sleep` / `Task.Delay`。 |
| 构建 | 0 error / 0 warning；禁止 `NoWarn`、`#pragma warning disable`、关闭 XML、删除公开 API 或降级断言以绕过门禁。 |

## 6. 同步活体开发手册（No Dev-Doc, No Merge）

源码实质变化时，同提交更新相应模块手册。R4 九模块路径映射如下；不要仅写一份总执行报告取代手册。

| 源码路径 | 所属程序集 / 层级 | 同步手册 |
|---|---|---|
| `src/Avls.Kernel/Foundation/Primitives/` | `Avls.Kernel` · K0 | `docs/dev/primitives_dev_doc.md` |
| `src/Avls.Kernel/Foundation/State/` | `Avls.Kernel` · K0 | `docs/dev/state_dev_doc.md` |
| `src/Avls.Kernel/Foundation/Transactions/` | `Avls.Kernel` · K0 | `docs/dev/transactions_dev_doc.md` |
| `src/Avls.Kernel/Runtime/Dispatch/` | `Avls.Kernel` · K1 | `docs/dev/dispatch_dev_doc.md` |
| `src/Avls.Kernel/Runtime/Scheduling/` | `Avls.Kernel` · K1 | `docs/dev/scheduling_dev_doc.md` |
| `src/Avls.Kernel/Runtime/Execution/` | `Avls.Kernel` · K1 | `docs/dev/execution_dev_doc.md` |
| `src/Avls.Hosting/` | `Avls.Hosting` · Host | `docs/dev/hosting_dev_doc.md` |
| `src/Avls.Framework/` | Framework | `docs/dev/framework_dev_doc.md` |
| `src/Avls.Framework.Generators/` | Generator | `docs/dev/framework_generators_dev_doc.md` |

每份手册必须具备 8 个要素（`## 1.` .. `## 8.` 且至少包含一个 ` ```mermaid ` 图）：

1. 模块定位与真实子组件依赖图（Mermaid，可核对实际类名、调用方向和依赖方向）。
2. 核心类型、枚举、字段不变式字典（实际 C# 类型、可读/写边界、合法值）。
3. 核心状态机或算法、并发线程安全、生命周期、回滚和时间/空间复杂度。
4. 公开接口签名及返回/异常/拒绝/故障矩阵，区分幂等空操作、前置条件失败与运行故障。
5. 语义失明与层级依赖自检，附实际源码路径及关键证据。
6. 最小可编译接入示例（以真实 R4 和 Framework V1 API 与测试/样例验证，不能凭空写不存在的 API）。
7. 单元/集成/反例测试覆盖矩阵，映射实际类、方法和证据。
8. 版本演进记录：日期或提交、变化原因、影响范围、迁移或兼容说明。

正文以中文为主、标识符保留英文；不复制任务书冒充实际实现手册。总架构规格（`docs/architecture/kernel_r3_architecture.md`）和 ADR（`docs/architecture/adr_r3_decisions.md`）另外保留，用于表达跨模块语义和选型依据。

## 7. 实际验收门禁

- 主控核查全部手写 `.cs` 文件头、公共/受保护成员及关键内部代码；编译产出的 `Avls.Kernel.xml`、`Avls.Hosting.xml`、`Avls.DeviceSimulation.xml`、`Avls.LifeCorePrototype.xml`、Framework、Generator 和四个插件的 XML 逐项核对中文 `<summary>`、参数、泛型参数、枚举、返回、异常及核心备注，零 `TODO` 占位符。
- 检查复杂路径分步说明是否与代码实际顺序、故障/回滚语义一致；检查九份八要素模块手册及示例可编译性。
- `dotnet restore Avls.sln`、`dotnet build Avls.sln -c Release --no-restore -warnaserror`、`dotnet test Avls.sln -c Release --no-build --no-restore`，运行两大参考样例并验证 `Avls.Kernel` 零依赖与 `Avls.Hosting` 仅引用 `Avls.Kernel`。
- 发现文件头/中文 XML/关键因果注释或同步手册缺失时，验收门禁 = FAIL，禁止阶段验收。功能测试全绿也不能豁免；若因环境无法执行，标记 NOT RUN 而非 PASS。

## 8. 规范演进说明

- **v0.3（R3）**：将旧 R2 四层五模块映射升级为 R3 两层六职责（K0 + K1），合并 `OwnerId` 并建立六份八要素活体手册。
- **v0.4（R3.1）**：对齐 R3.1 双生产程序集架构（`Avls.Kernel` 零依赖核心 + 独立内核外宿主 `Avls.Hosting`），将六份活体手册扩展为七份（新增 `docs/dev/hosting_dev_doc.md`），补充 `Avls.Hosting.xml` 文档审查范围以及外部主体、统一能力导出/只读查询、排他窄租约与线程级重入防线的注释与工程红线要求。全部中文注释质量、确定性测试与零警告门禁保持零松动。
- **v0.5** 更新为统一编码和句柄，增加插件的符号隔离、单一 JSON 契约、生成器诊断、单调时钟注释要求。CI 运行 `python tools/verify_boundaries.py` 和 `python tools/verify_examples.py`，复核依赖、源码和手册示例。
