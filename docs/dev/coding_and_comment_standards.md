# AVLS 工程研发、中文代码注释与同步开发文档硬性规范

- 版本：v0.3（Kernel R3 两层六职责架构；与《AVLS Kernel R3 内核架构设计与开发指导》v1.0 配套）
- 来源：继承自 [`docs/dev/coding_and_comment_standards.md`](https://github.com/carbonbromine/AVLS/blob/4d5338943afdf84cb31803637bc5caf0347a69ed/docs/dev/coding_and_comment_standards.md)（原文及后续 R2 演进均可通过 Git 历史追溯）。本规范完整继承其工程与中文注释制度，对齐 R3 的 K0/K1 两层六职责与唯一 `OwnerId` 模型，不降低任何硬性门禁。
- 适用范围：全部新增或实质修改的 Kernel（K0 / K1）、Host、领域/业务原型、测试、参考应用及手写 `AssemblyInfo` 等 C# 源码。自动生成代码不要求手工注释，但必须明确来源，不得用生成标识逃避手写代码规范。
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
| K0 (`Foundation`) | `Primitives` / `State` / `Transactions`：唯一模拟时间、基础值、权威状态隔离、统一原子事务根管理；不依赖 K1 |
| K1 (`Runtime`) | `Dispatch` / `Scheduling` / `Execution`：受控回调分派、逻辑时间边界与预测/演化调度、单驱动者步进与有界宿主接纳 |
| Domain / Plugin Layer | Life Core、业务插件及领域原型；内核外，不可被 `Avls.Kernel` 反向引用 |
| Host / Adapter | 应用宿主、`BoundedKernelHost` 外部协同与真实 I/O 适配；内核或上层外围，不承担事务内长等待 |
| Test / Sample | 写明测试/样例目标所处层级及实际命名空间，说明检验的契约、反例编号（F01–F24 / L01–L07）或参考应用角色 |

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

每个关键字段、状态属性、配置项、内部数据结构和私有方法应至少说明下列两类实质信息，并覆盖适用的不变量：机制角色、合法值/默认值/溢出/异常、作用域和权限、状态变化生命周期、并发读取/写入与线程归属、分配/复制和性能成本。尤其要说明 `CommitRoot`、工作身份（`WorkId`）和排序计数（`OrderSequence`）、事务草稿（`TransactionDraft`）、调用帧（Frame）、状态冻结表示、待执行工作索引（`PendingWorkIndex`）、步进/同刻预算、投毒故障与拒绝对立优先级、逻辑时间与有界接纳队列槽位生命周期。内部简单机械辅助成员无需堆砌无意义注释；复杂内部机制绝不能只依赖外部文档。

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

在事务状态转换、调用帧切换、并发临界区、时间边界选择、有界接纳/取消、可消费拒绝结算及故障恢复等复杂方法内部，必须使用分步序号与中文因果说明。解释 Why：为什么此步必须先做、失败时不变量如何保持、什么状态对外可见、谁有权改变状态。不要逐行翻译语法，也不要对一眼可知的赋值写无用注释。

示意（不是强制 API 或实现）：

```csharp
// 1. 先在草稿内验证句柄作用域与调用权限；越权或孤立异常必须在发布前投毒当前顶层事务，
//    防止调用方捕获异常后把半截写入与调度变更带入根提交。
// 2. 在共享 Current 草稿中切换至被调用 Owner 的执行帧并隔离入参；返回前同步隔离返回值并恢复原帧。
// 3. 在完整草稿上运行纯最终约束并构造新提交根；任何失败均整根丢弃，Before 根保持不变。
// 4. 原子替换已提交根后才允许外部快照读取，旧快照仍保持不可变完整视图。
```

K0/K1 最低覆盖：状态与参数/返回值双向隔离路径、`OwnerId` 读写与只读视图授权（`AllowedReaders`）、活动帧与跨线程/上下文逃逸投毒防御、同步 `Invoke` 调用深度与单根回滚边界、`WorkId` 防 ABA 与物理删除、预测候选全量校验与最近边界选择、正区间演化基于 `Before` 积分、`PendingWorkIndex` 同刻 FIFO 序与一致性、六阶段 `Step` 因果与根原子发布、有界 Host 队列物理槽位回收与双向公平让渡、可消费拒绝结算与 `MustSucceed` 故障停机/恢复、`CommitHistoryBuffer` 连续性与缺口检测。每一复杂路径必须对应真实的代码段及反例测试。

## 5. 新架构工程红线（R3 强制规则）

| 项目 | 现行强制规范 |
|---|---|
| 时间真值源 | 权威运行逻辑使用 `LogicalInstant` / `LogicalInterval` / `TimeSpan` 与明确的区间，禁止隐式依赖 `DateTime.Now`、`DateTimeOffset.Now`、`TimeProvider`、现实日历、默认时区或外部墙钟；测试显式推进逻辑时间。真实耗时只用于隔离的诊断/基准测量，禁止影响可重放决策。 |
| 状态不可变性 | 深度不可变白名单值或显式 `IValueCodec<T>` 隔离；只读接口、`readonly`、`FrozenDictionary` 不能自动证明内部元素不含可变引用。所有快照、草稿、事务入参（`TArgs`）及返回值（`TResult`）共享同样隔离要求。 |
| 锁与异步 | 唯一逻辑驱动者执行可信、受限、短时同步事务处理者、演化、预测与纯约束；必须防并发驱动、重入、失效帧及跨线程逃逸。不得持有驱动权等待网络/LLM/I/O/异步任务，不得 `.Result`/`.Wait()` 等待同一运行时；外部观察与并发接入由内核外薄有界 Host 在安全点接纳。 |
| 状态权限 | 由 `KernelRuntimeBuilder` 签发的实例绑定 `OwnerId`、`StateKey<T>`、`TransactionHandle<TArgs, TResult>` 与 `WorkId` 承载权限与身份；`NamespaceId` / `SymbolName` 仅作符号名称，校验合法性但不能据此授权。禁止恢复旧 `ParticipantId`、`OwnsTopic` 或 `StateChangeRule`（R06）。 |
| 逻辑顺序 | 使用显式稳定排序 `(DueAt, OrderSequence)` 与 `checked` 计数；不引入独立 `Microstep` 优先级或固定采样网格；不能使用随机 ID、哈希遍历或线程竞态决定领域结果。`WorkId` 与 `OrderSequence` 生命周期严格分离。 |
| 可空与参数 | `Nullable=enable`；合理守卫、明确 `null`/`default`/foreign/expired 行为；禁止无理由使用 `null!` 掩盖问题。 |
| 层级与依赖 | 单一生产程序集 `Avls.Kernel`（零 `ProjectReference`、零 `PackageReference`）；K0 不依赖 K1，六模块严格遵循无环依赖 DAG（`Primitives -> State -> Transactions -> Dispatch -> Scheduling -> Execution`）；彻底语义失明，禁止包含具体人生模块名、预置业务规则、通用 `EventBus`、全局 Tick/脉冲、内核 `Activity`/`Resources`/`Attention` 或 LLM 调用。 |
| 测试 | 用确定性 `Barrier`/`TaskCompletionSource`、显式逻辑时间等构造时序；不得靠随意 `Sleep`/`Task.Delay` 假装证明竞态；性能诊断单独测量。 |
| 构建 | 0 error / 0 warning；禁止 `NoWarn`、`#pragma warning disable`、关闭 XML、删除公开 API 或降级断言以绕过门禁。 |

## 6. 同步活体开发手册（No Dev-Doc, No Merge）

源码实质变化时，同提交更新相应模块手册。R3 两层六职责路径映射如下；不要仅写一份总执行报告取代手册。

| 源码路径 | 同步手册 |
|---|---|
| `src/Avls.Kernel/Foundation/Primitives/` | `docs/dev/primitives_dev_doc.md` |
| `src/Avls.Kernel/Foundation/State/` | `docs/dev/state_dev_doc.md` |
| `src/Avls.Kernel/Foundation/Transactions/` | `docs/dev/transactions_dev_doc.md` |
| `src/Avls.Kernel/Runtime/Dispatch/` | `docs/dev/dispatch_dev_doc.md` |
| `src/Avls.Kernel/Runtime/Scheduling/` | `docs/dev/scheduling_dev_doc.md` |
| `src/Avls.Kernel/Runtime/Execution/` | `docs/dev/execution_dev_doc.md` |

每份手册必须具备 8 个要素：

1. 模块定位与真实子组件依赖图（Mermaid，可核对实际类名、调用方向和依赖方向）。
2. 核心类型、枚举、字段不变式字典（实际 C# 类型、可读/写边界、合法值）。
3. 核心状态机或算法、并发线程安全、生命周期、回滚和时间/空间复杂度。
4. 公开接口签名及返回/异常/拒绝/故障矩阵，区分幂等空操作、前置条件失败与运行故障。
5. 语义失明与层级依赖自检，附实际源码路径及关键证据。
6. 最小可编译接入示例（以实际测试/sample 代码验证，不能凭空写不存在的 API）。
7. 单元/集成/反例测试覆盖矩阵，映射实际类、方法和证据。
8. 版本演进记录：日期或提交、变化原因、影响范围、迁移或兼容说明。

正文以中文为主、标识符保留英文；不复制任务书冒充实际实现手册。总架构规格（`docs/architecture/kernel_r3_architecture.md`）和 ADR（`docs/architecture/adr_r3_decisions.md`）另外保留，用于表达跨模块语义和选型依据。

## 7. 实际验收门禁

- 主控核查本轮新增/实质修改的全部手写 `.cs` 文件头、公共/受保护成员及关键内部代码；生成 XML 文件逐项核对参数、泛型参数、枚举、返回、异常及核心备注。
- 可用 Roslyn 或简单静态扫描辅助发现缺失文件头、纯英文或空注释、缺少标签；不因检查工具增加不必要生产依赖。不得把“至少包含一个汉字”当作质量证明，不得以编译器合成成员凑覆盖率。报告统计口径、排除项与原因，并进行实际人工/主控语义审查。
- 检查复杂路径分步说明是否与代码实际顺序、故障/回滚语义一致；检查六份模块手册及示例可编译性。
- `dotnet restore Avls.sln`、`dotnet build Avls.sln -c Release --no-restore -warnaserror`、`dotnet test Avls.sln -c Release --no-build --no-restore`，记录真实 HEAD、退出码、测试日志和生成 XML。最终修改后必须针对实际提交重新验证。
- 发现文件头/中文 XML/关键因果注释或同步手册缺失时，验收门禁 = FAIL，禁止阶段验收。功能测试全绿也不能豁免；若因环境无法执行，标记 NOT RUN 而非 PASS。

## 8. 规范演进说明

本规范继承历史版本的中文分层横幅、完整中文 XML、字段不变式、Why 注释、契约先行、文件排他、零警告门禁和八要素活体手册。与旧版 v0.2（R2）的差异在于：将四层五模块映射更新为 R3 两层六职责（K0：`Primitives`/`State`/`Transactions`；K1：`Dispatch`/`Scheduling`/`Execution`），以单一 `OwnerId` 取代 `ParticipantId`，移除已淘汰的 `Messaging`/R06、嵌套候选及固定采样网格相关术语，并将五份模块手册扩展为六份模块手册。全部注释质量、确定性测试与零警告要求保持零松动。
