# AVLS Kernel · Layer 0 开发指导与验收任务书

- 文档版本：v0.1
- 执行对象：AGY（Antigravity 开发 Agent）
- 任务：D2-L0，新内核基础原语的首次实现与独立验收
- 架构依据：`AVLS_Kernel_Architecture_Baseline.md`、`AVLS_Kernel_Redesign_Handoff.md` 及本次 Layer 0 设计讨论
- 旧系统参考：`carbonbromine/AVLS`，已审查的历史基线 `4d5338943afdf84cb31803637bc5caf0347a69ed`。执行时以实际工作区与 HEAD 为准。
- 本文地位：本任务的执行契约。与旧 M1/M1 V2 设计文档冲突时，以本文及新架构基线为准。本文不是整个 Kernel 的最终 API 规格。

---

## 0. 给 AGY 的总指令

从当前工作区开始建设 **全新的 AVLS Kernel**，而不是在旧 M1 V2 上继续增量修补。先处理旧代码与旧文档，再完成独立、极薄、可组合的 Layer 0 实现和实际测试。

本次仅实现四个公开原语：`NamespaceId`、`SymbolName`、`LogicalInstant`、`Revision`，以及必要的内部名称校验逻辑。保留 C#/.NET 基础类型的自然使用方式；不建立统一实体模型、通用 ID 框架、全局权限系统、时钟服务或运行时服务。

你是实现 Agent，不负责自行改变总体架构。对于本文已明确的契约，严格执行；遇到确实无法满足的技术条件，记录具体证据与最小替代建议，不得静默更改语义或把任务扩大为新一轮架构重构。完成一整个任务包：工作区核查、旧系统清理、源码实现、独立测试、文档、最终审查与证据交付。不因完成若干文件或测试用例而提前结束。

**不得只提交设计文档、伪代码或完成报告。必须实际修改源码并运行验收；若环境阻止执行，必须区分已完成、未完成、未运行。**

## 1. 总体架构及不可变约束

```text
Application / Life Core / Content        （不属于 Kernel）
                  ↓
L3 Runtime Hosting                       装配与生命周期
                  ↓
L2 Runtime Services                      任务、资源、外部执行、通知
                  ↓
L1 Runtime Foundation                    状态、事务、通信、调度
                  ↓
L0 Primitives                            纯基础值对象
                  ↓
.NET Base Class Library
```

箭头表示依赖关系，而非调用顺序；上层可以直接依赖必要的下层。各层的契约与实现可以在各自职责域内部组织，不单独建设一个全局 Contracts 层。本次不开发 L1–L3，也不开发 Life Core。

### 1.1 彻底语义失明

删除全部人生模拟核心模块和业务模块后，Kernel 应是普通通用交互式运行时。对本次 L0 而言，更严格：它甚至不应知道运行时如何启动、运行或关闭。

L0 不允许含有任何关于人类、AI、身体、注意力、认知、行为、情绪、生活时间等概念、默认策略或专用例外。不得以抽象名称掩盖领域假设。例如不定义所谓 `CoreAgentId`、`ForegroundSlot`、默认生活时钟等。

### 1.2 独立与开放组合

- 只依赖 .NET 基础类库（BCL）；不引用其他 AVLS 层、业务程序集、外部 SDK、DI、数据库或日志框架。
- 所有公开原语均为不可变值对象，支持明确的值相等性；不持有可变全局状态，不访问系统时钟、随机数、文件、网络或线程调度。
- L0 不负责分配身份、授予权限、注册模块、生成版本、推进时间或解析业务数据。
- 上层自行定义 `StateKey`、`CommandAddress`、`OperationId`、`ResourceId` 等类型，不必修改 L0、注册类型或实现 L0 的统一接口。
- 可拓展性来自弱耦合与自由组合，而非预先创建大量接口、基类、服务、泛型框架。

## 2. Phase 0：工作区审查与旧系统清理（强制先执行）

当前工作区可能仍存在旧系统的大量代码、测试、历史文档和解决方案引用。新系统不要求兼容旧 API，也不应让旧设计约束新内核。**必须将旧系统从新系统活跃工程与活跃规格中删除或隔离，不能只新增一个 Primitives 文件夹便宣称完成。**

### 2.1 建立安全基线

先执行并记录：

```bash
git status --short --branch
git rev-parse HEAD
git branch --show-current
git ls-files
git diff --stat
git diff --cached --stat
dotnet --info
```

按实际仓库识别 solution/project、目录、构建配置、CI、README、架构与开发文档、未跟踪文件及用户修改。特别关注旧 `src/Avls.Kernel/`、`src/Avls.Life.Core/`、`src/Avls.Legacy.M1/`、旧 Host/示例（若存在）、`tests/` 下旧测试、`docs/` 下旧 M1/M1 V2 规格，以及项目/CI 对这些内容的引用。以上是检查范围，不是假定所有路径一定存在。

- 优先在当前已指定的新架构分支工作；若当前在旧主分支且无明确重写分支指令，创建独立重构分支（建议 `kernel-redesign/layer0`，如已存在则使用不冲突的名称），保留旧提交作为可恢复基线。
- 不执行 `git reset --hard`、`git clean -fdx`、强制推送、重写历史、覆盖未提交用户更改或删除不明来源文件。工作区存在与任务冲突的未提交修改时，优先使用独立 worktree/分支，或保留原文件并记录隔离理由；不得把用户改动当作旧垃圾清掉。
- 不创建空的“归档”目录就宣称备份；记录可实际恢复的旧 commit/ref。对于不在 Git 中的旧资料，默认非破坏性隔离并记录位置，不做不可恢复删除。

### 2.2 清理策略

优先方案：在新架构分支中删除明确属于旧系统且已由 Git 基线保存的跟踪文件，使活跃工作区真正简洁。需要保留的历史材料可以放入明确标记的归档区域（或独立旧 worktree），但不得进入新工程的编译、测试、自动发现或活跃规格。

| 对象 | 处理要求 |
|---|---|
| 旧 Kernel 实现（Common、Hosting、Operations、Execution 等） | 从活跃工程移除；可阅读参考，不直接保留旧实现作为新依赖 |
| 旧 Life Core、Legacy M1、旧 Host 与旧应用 | 删除或隔离，不编译、不引用、不迁移到新项目 |
| 旧 M1/M1 V2 测试 | 删除或隔离，不作为新 L0 验收；旧测试数不继承 |
| 旧设计、开发阶段文档、旧验收矩阵 | 删除或归档，明确标记历史非权威；不得与新规格混用 |
| README、solution、project、CI | 清除指向旧实现或旧测试的活跃引用，保留/调整仍必要的基础配置 |
| 本任务书、新架构基线、交接文档 | 保留；交接文档标明历史参考，不作为冻结的现行 API |
| LICENSE、`.gitignore`、必要构建配置、用户资料 | 不因属于旧仓库而盲目删除；只有明确需要时调整 |

如在仓库内归档 `.cs`/`.csproj`，必须确认 SDK 默认递归 glob、solution/project references、测试发现、CI 路径及自动化不会纳入旧文件。优先把归档放在 `src/`、`tests/` 之外。不要仅用文件夹命名来保证隔离。

更新活跃 README，明确当前是新内核 Layer 0 阶段，尚无可启动 Runtime、Life Core 或业务功能。保留必要的贡献、许可证和构建说明。不要写成全系统已经可用。

### 2.3 清理交付证据

在 `docs/dev/layer0_execution_report.md` 记录：旧基线/当前分支、删除或迁移的路径及理由、保留的文档及其权威等级、是否存在用户修改、实际恢复方式、当前 solution/project graph。归档内容不得是后续 Agent 默认遵循的规格。

完成清理后检查所有活跃 `.csproj`、solution 与 CI 路径，确认没有旧程序集或旧测试项目参与。清理与新实现建议分开提交，便于主架构 Agent 审查；不得擅自推送或合并主分支。

## 3. Phase 1：最小工程组织

建议保留现有 .NET 9 / C# 工程技术栈（若实际工作区已明确采用不同兼容版本，记录实际情况，不因本任务擅自升级 SDK）。开启 nullable、警告即错误、公开 API XML 文档；沿用合理的仓库代码风格。

```text
src/
  Avls.Kernel/
    Avls.Kernel.csproj
    Primitives/
      NamespaceId.cs
      SymbolName.cs
      SymbolRules.cs         # internal，无公开扩展点
      LogicalInstant.cs
      Revision.cs

tests/
  Avls.Kernel.Tests/
    Avls.Kernel.Tests.csproj
    Primitives/
      NamespaceIdTests.cs
      SymbolNameTests.cs
      LogicalInstantTests.cs
      RevisionTests.cs
      CompositionTests.cs

docs/
  architecture/              # 新架构基线与 Layer 0 规格
  dev/layer0_execution_report.md
Avls.sln                     # 或保留实际使用的 solution 格式
README.md
```

目录仅允许为实际需要做最小调整，四个公开原语统一位于 `Avls.Kernel.Primitives` 命名空间。暂不创建独立 Primitives 程序集、L1/L2/L3 空接口或占位服务。测试框架可沿用仓库已有测试框架；生产程序集不引入测试框架或额外 NuGet 包。

## 4. Phase 2：冻结本次原语契约

以下为本次实现默认冻结的最小契约，而非不可变的长期架构。命名文法、长度和默认值访问行为是本任务为消除实现歧义作出的工程选择；若后续确有反例，由主架构 Agent 决定是否演进。

### 4.1 通用实现约束

四个类型采用 `public readonly record struct`（或等价的不可变 struct；如需偏离必须记录理由），不公开可修改的字段或 init 属性，不允许 `with` 产生非法值。不得通过构造器、解析、反序列化便利入口等公开路径绕过校验。所有公开成员提供 XML 文档。

- 各类型具备类型内的值相等性、`GetHashCode()` 一致性与 `IComparable<T>` 的明确顺序；不要求跨进程哈希值相同。
- 不提供跨类型隐式转换，不实现统一 ID 接口，不引入通用基类。
- 比较与格式化不依赖当前文化环境。若为名称类型，以 Ordinal 比较；数值以整数比较，不通过相减实现 CompareTo。
- 不保证默认 struct 全部有效；按各类型明确的 default 语义处理。
- 不引入持久化协议、JSON Converter、类型注册、外部序列化依赖。本阶段稳定 `ToString()` 仅用于诊断，不定义持久化 wire format。
- 除下述时间运算与名称解析外，不增加无明确用途的公共 API。

### 4.2 NamespaceId

**含义**：稳定的符号命名空间，只组织名称，不表达调用身份、授权、模块实例、状态归属或资源所有权。允许分段命名，例如 `life.attention` 或 `device.power`（示例不进入生产代码）。

最小公开成员（示意，不是复制后即可编译的代码）：

```csharp
public readonly record struct NamespaceId : IComparable<NamespaceId>
{
    public NamespaceId(string value);
    public string Value { get; }
    public bool IsValid { get; }
    public static bool TryParse(string? value, out NamespaceId result);
    public int CompareTo(NamespaceId other);
    public override string ToString();
}
```

命名契约（NamespaceId 与 SymbolName 共用）：

```text
name    := segment ('.' segment)*
segment := [a-z] [a-z0-9_-]*
总长度：1–128 个 ASCII 字符（含分隔点）
```

- 每段必须以 ASCII 小写字母开始；后续允许 ASCII 小写字母、数字、`_`、`-`。允许单字符段、内部连字符和下划线；不附加未声明的规则。
- 禁止空段、前后分隔点、连续分隔点、Unicode、控制字符、空白、大写及不在文法内的标点。禁止静默 Trim、大小写转换或 Unicode 归一化。
- 不限制分段数量（总长度限制即可），不规定 `avls` 或 `kernel` 等前缀。`kernel`、`system` 均是语法合法名称；是否保留由未来 Hosting 决定。
- 旧版 `NamespaceId.Kernel`、`IsKernel`、`CreateForPlugin()`、`OwnsTopic()` 全部不迁移。不增加 `IsParentOf` 权限判断或主题匹配方法。

默认与失败语义：

| 操作 | 规定 |
|---|---|
| `new NamespaceId(null!)` | `ArgumentNullException` |
| 构造非法非 null 名称 | `ArgumentException` |
| `TryParse` 非法或 null | 返回 false，out 为 default，不抛参数校验异常 |
| `default(NamespaceId).IsValid` | false |
| 默认值的 `Value` | 抛 `InvalidOperationException`，不伪装成合法名称 |
| 默认值的 `ToString()` | 固定 `"<uninitialized>"` |
| 有效值的 `ToString()` | 原始合法字符串 |
| 相等/哈希/排序 | 不因 default 抛出；default 等于 default，且排序在所有合法值之前；有效值按 Ordinal 比较 |

建议使用私有 `string?` backing field 表示未初始化值。公开 `Value` 保持 non-nullable；`IsValid` 与 `ToString()` 不调用会抛异常的 `Value` getter。

### 4.3 SymbolName

**含义**：稳定的机器可读符号名。它不等价于 NamespaceId，也不适用于所有字符串标识、用户文本或外部数据库键。

采用与 NamespaceId 相同的成员结构、命名文法、失败语义、默认值语义、Ordinal 顺序与诊断格式。两个类型保持独立，不允许隐式转换，不因为底层字符串相同就具有跨类型身份等价。

例如 `update-baseline`、`coding.foreground`、`executive`、`complete` 都合法。数字开头的外部 ID 或自由文本不符合本原语文法，但上层完全可以使用其他类型表达它们；不能要求所有键都用 SymbolName。

### 4.4 SymbolRules（internal）

集中实现两个名称类型共享的纯校验规则。可采用简单字符扫描；无需正则框架、缓存或配置接口。若用正则，必须严格验证整个字符串，特别注意尾部换行不能绕过 `$` 锚点校验。

仅负责文法与长度，不知道保留名称、权限、模块归属、命令路径或消息主题。不可引用 Messaging 或任何其他 L1/L2 类型。不要为了未来可能的不同文法构建 `INamingPolicy`、可插拔验证器或通用规则引擎。

### 4.5 LogicalInstant

**含义**：某个逻辑时间轴上的坐标，不是 UTC 时间戳，也不是时钟。单位固定为 100ns（与 `TimeSpan.Ticks` 相同），不规定运行时更新精度、采样步长或日历映射。

```csharp
public readonly record struct LogicalInstant : IComparable<LogicalInstant>
{
    public LogicalInstant(long ticks);
    public long Ticks { get; }
    public static LogicalInstant Zero { get; }
    public int CompareTo(LogicalInstant other);
    public static LogicalInstant operator +(LogicalInstant instant, TimeSpan duration);
    public static LogicalInstant operator -(LogicalInstant instant, TimeSpan duration);
    public static TimeSpan operator -(LogicalInstant left, LogicalInstant right);
    // <, <=, >, >=；值相等性由类型提供
    public override string ToString();
}
```

精确契约：

- 允许 `long.MinValue` 至 `long.MaxValue` 的全部有符号刻度，包括负值；`default` 与 `Zero` 等价。负坐标仅表示相对于原点的位置，不意味着运行时允许时间倒流。
- 加减运算必须在类型内部显式 `checked`，包括两个时刻的差值，不能依赖调用方的 checked context 或项目默认设置。
- 超出 long 可表示范围时抛 `OverflowException`，不截断、不饱和、不回绕。
- `instant - duration` 直接 checked 减法，不能通过先对 duration 取负实现（`TimeSpan.MinValue` 无法取负，但某些直接减法合法）。
- 差值返回 `TimeSpan.FromTicks(checked(left.Ticks - right.Ticks))` 或等价实现；允许负差值。
- `ToString()` 使用 invariant culture 的十进制整数刻度（不添加日期、时区或单位后缀）。
- 同一逻辑时间轴内比较、差值才有实际意义；L0 不负责检查时间轴身份。不要加 TimelineId、ClockId 或多时间轴管理器。上层可组合运行时/时间轴标识。
- 不提供 `Now`、`Advance`、`FromUtc`、默认现实日期、倍率、计时器或随机时间。真实超时未来由具体服务使用 .NET `TimeProvider` 等机制，非本次范围。

### 4.6 Revision

**含义**：非负整数提交版本值。本次将其作为可供基础运行机制共享的版本表示，不是所有源对象版本、schema 版本、执行代次的万能类型。

```csharp
public readonly record struct Revision : IComparable<Revision>
{
    public Revision(long value);
    public long Value { get; }
    public static Revision Zero { get; }
    public int CompareTo(Revision other);
    // <, <=, >, >=；值相等性由类型提供
    public override string ToString();
}
```

- 有效范围为 0 至 `long.MaxValue`（含两端）；负值构造抛 `ArgumentOutOfRangeException`。
- `default` 与 `Zero` 等价；类型没有未初始化的特殊负值。
- 稳定数值比较；`ToString()` 使用 invariant culture 十进制。
- 不提供 `++`、`Next()` 或其他算术 API。本次不确定版本分配及递增策略，未来 L1 按自身语义使用 `checked` 运算并构造 Revision。
- 不存在全局版本计数器。不同 Runtime、不同提交序列中的相同 Revision 数值不等价于同一个提交。L1 将负责版本所属范围及比较上下文。

## 5. 明确禁止的过度设计及暂缓事项

| 事项 | 本次决策 |
|---|---|
| QualifiedName | 暂不引入；上层可自行组合 NamespaceId 与 SymbolName |
| EntityId、Id<T>、IIdentifiable、BaseId | 不引入；各模块自主选择强类型标识 |
| ModuleId、OwnerId、ScopeId、权限凭据 | 留待 L1/L3 的实际所有权与身份机制论证 |
| LogicalDuration、LogicalInterval、IClock | 暂不引入；直接使用 TimeSpan，区间与时钟属于 Scheduling |
| CorrelationId、CommandId、ExecutionId、SequenceId | 各自使用机制定义；Guid 等可直接复用 |
| Quantity、Unit、Priority、Result<T>、全局错误码 | 不进入 L0，等待具体机制需求 |
| 全局 ID/Revision 生成器 | 不引入 |
| Serializer、SchemaRegistry、持久化设施 | 不引入 |
| Life Core、旧 API 兼容层、L1–L3 实现 | 不开发、不迁移、不设空壳 |

未来出现新需求时，应首先考虑上层组合；只有在多个机制实际共享稳定语义且有具体反例证明现有表达不足时，才由主架构 Agent 决定扩展 L0。

## 6. Phase 3：测试与验收矩阵

必须实际运行测试。不要只写一条 happy-path 测试，也不要追求测试数量本身。使用参数化测试覆盖输入与边界；不得修改契约来使测试通过。

| 编号 | 验收要求 | 最低实际测试 |
|---|---|---|
| P01 | 零上层/领域依赖 | 检查生产 csproj、实际编译文件、引用及公开类型；新 solution 仅含本阶段项目，无旧程序集 |
| P02 | 不可变值语义 | 四类型的字段/属性不可公开修改；检查无 public init、隐式转换、可写字段 |
| P03 | 名称合法性 | 对两类名称独立覆盖：`a`、`a.b`、`device.power-1`、`x_y`、`kernel`、总长度 128 合法；空、空格、大写、Unicode、数字开头、`a..b`、`.a`、`a.`、`a.1b`、尾部换行、嵌入 NUL、129 字符非法 |
| P04 | 默认与构造失败 | 两个名称类型的 null 构造异常、非法构造异常、TryParse 失败 out default；default.Value 抛异常，default.ToString 固定；时间与版本 default 为零 |
| P05 | 相等、哈希、排序 | 对每类测试相等/不等、哈希契约、字典/集合查找、CompareTo 一致性、极值排序；名称 default 比较稳定 |
| P06 | 文化环境独立 | 至少在 `en-US`、`tr-TR` 等文化下重复名称比较/解析和数值格式化，结果一致；finally 恢复文化，避免污染其他测试 |
| P07 | 时间数学与极值 | 正负刻度、零、正负 Duration、差值、四个关系运算符、100ns 单位、溢出边界、TimeSpan.MinValue 特殊减法 |
| P08 | Revision 边界 | 0、1、long.MaxValue 合法，负值拒绝，比较不溢出，default 与 Zero 相同 |
| P09 | 上层组合开放性 | 测试项目定义独立的私有 StateAddress、JobId、DeviceId 等值类型，分别组合 L0 类型与 Guid/string；L0 不增加任何类型注册、父类或特殊方法 |
| P10 | 身份/版本作用域独立 | 相同局部符号配不同命名空间可区分；相同命名空间可由上层结合不同实例 ID；两个快照组合相同 Instant、不同 Revision；不同 RuntimeId 可组合相同 Revision |
| P11 | 无全局可变状态 | 审查生产源码不存在共享可变计数器、时间服务、随机数、I/O、注册表；仅允许不可变常量/纯实现辅助 |
| P12 | 彻底语义失明 | 公共 API、默认行为、生产项目无 Life Core/旧系统引用；名称 `kernel` 合法不等于权限；原语不实现归属、路由或保留策略 |

### 6.1 必须执行的时间极值反例

以下是强制用例，不能仅通过普通加减来代替：

```text
new LogicalInstant(long.MaxValue) + TimeSpan.FromTicks(1) → OverflowException
new LogicalInstant(long.MinValue) - TimeSpan.FromTicks(1) → OverflowException
new LogicalInstant(long.MaxValue) - new LogicalInstant(long.MinValue) → OverflowException
new LogicalInstant(long.MinValue) - new LogicalInstant(long.MaxValue) → OverflowException
new LogicalInstant(long.MinValue) - TimeSpan.MinValue → LogicalInstant.Zero
LogicalInstant.Zero + TimeSpan.MinValue → long.MinValue 刻度
LogicalInstant.Zero - TimeSpan.MinValue → OverflowException
new LogicalInstant(5) - new LogicalInstant(10) → TimeSpan.FromTicks(-5)
```

至少在调用方显式 `unchecked` 语境中验证一个加法和一个减法溢出仍会抛出，保证类型自身的不变量。

### 6.2 上层组合测试不是上层实现

允许在测试项目中使用私有小型记录类型说明组合能力，例如：

```csharp
private readonly record struct DeviceAddress(NamespaceId Namespace, SymbolName Name);
private readonly record struct JobId(Guid Value);
private readonly record struct RuntimeRevision(Guid RuntimeId, Revision Revision);
```

这些只是测试夹具，不得出现在生产 Kernel 中。此次不需要真实设备调度器、状态存储或注意力模型；L0 的独立测试不能替代未来整个 Kernel 的非人生场景验收。

## 7. Phase 4：构建、独立复核与文档更新

实际执行（按实际 solution 文件名调整）：

```bash
dotnet restore Avls.sln
dotnet build Avls.sln -c Release --no-restore -warnaserror
dotnet test Avls.sln -c Release --no-build --no-restore
git diff --check
git status --short --branch
git diff --stat
```

检查 solution 包含的项目（如 `dotnet sln Avls.sln list`），检查旧项目引用、构建配置、README 活跃链接。核对 git diff 或实际新提交的完整差异，而不是仅阅读自生成报告。若已经提交，用起始 commit 与 HEAD 比较，不因工作区 clean 而忽略改动；不要遗漏新建文件。必要时用 MSBuild 的 Compile / ProjectReference 项检查是否意外编入归档源码。

- 若环境缺少 SDK 或恢复 NuGet 失败，记录原始错误、版本、命令和阻碍；在可行范围内继续做静态审查，不伪造 build/test 通过。不为绕过失败而降低警告等级、删测试或修改无关配置。
- README 及新 L0 规格仅描述已实现契约、实际构建方式和已知限制。旧架构文档不再作为活跃开发入口。
- 建议独立复核以下问题：是否仍存在旧系统参与构建？是否新增了未来 L1 类型？是否把 Namespace 当授权？是否存在 struct default 绕过入口？是否有隐式 checked 漏洞？是否依赖特定文化或进程哈希？

## 8. 交付物与报告格式（强制）

1. 完整生产源码、测试源码、更新后的活跃 solution/project/README。
2. `docs/architecture/layer0_spec.md`：实际公开契约、值语义、异常、边界、明确非目标；引用新架构基线。
3. `docs/dev/layer0_execution_report.md`：以下模板所需内容。记录真实测试输出摘要、命令、退出码及失败/跳过项；详细日志可作为附录或保存在明确位置。
4. 工作区 diff / 本地 commit SHA（若已提交）；区分旧系统清理与新实现。不要擅自提交用户无关改动，不执行远程推送或合并。

报告最少包含：

```markdown
# Layer 0 Execution Report
## Baseline and workspace
- Initial HEAD / branch / dirty state:
- Final HEAD / branch:
- SDK / OS / solution:
## Legacy cleanup
| Original path | Action | Reason | Recovery/reference |
## New implementation
| File | Responsibility | Public API |
## Verification
| Command | Exit code | Result / evidence |
## Acceptance matrix
| Pxx | PASS / FAIL / NOT RUN | Test name / evidence |
## Review
- Actual diff scope:
- Dependency / legacy isolation evidence:
- Contract deviations (if any):
- Remaining issues / blockers:
## Handoff
- Files and commits for architecture review:
- Explicitly not implemented:
```

“PASS” 需要真实证据，不能仅依据代码看起来合理。P01/P02/P11/P12 可使用实际编译图、反射检查与源码审查组合验证，但要标注证据方式。自动测试未执行的项目不得写为测试 PASS。不得将历史 M1 V2 的 168 项通过记录作为本轮验收成绩。

## 9. Definition of Done

完成以下全部条件，才可向主架构 Agent 请求验收：

- 旧系统已安全删除或隔离，活跃工作区没有混杂旧规格及参与构建的旧源码/旧测试，且旧基线可恢复。
- 四个原语及必要内部逻辑已经实现；无未经批准的扩展类型和服务；原语层独立、不可变、语义失明。
- P01–P12 具备相应证据，必要测试真实执行通过；编译无错误与警告；无不必要第三方生产依赖。
- 文档反映实际实现，不冒充整个运行时已完成；交付 diff、测试结果、未决事项和变更理由。

任务到此结束。不要继续实现 Layer 1 的 State、Transactions、Messaging 或 Scheduling。不要提前实现任务资源账本或注意力插件。

主架构 Agent 将根据真实源码与独立反例审查是否接受本次 L0。只有完成审查后，才进入下一阶段设计。未来若 L1 真实原型表明某项原语不足，可提出有证据的变更，不为了保持此次接口表面稳定而强迫上层绕路。

---

## 10. 设计决策与当前证据边界（供主架构 Agent 审阅）

本任务书在之前 L0 概念方案基础上补足了可执行细节：共享分段 ASCII 命名文法、128 字符上限、拒绝静默规范化、未初始化名称的 Value 访问行为、有符号逻辑刻度、checked 时间数学、Revision 不提供递增 API。它们是当前实现选择，不是已被实际运行证明的最终设计。

旧代码/文档的处理选择为“保留可恢复 Git 基线，清理活跃树优先，必要时归档”，不是无条件销毁全部旧资料。旧系统存在的精确路径、当前工作区未提交变化、当前 SDK 及实际 build/test 结果需由 AGY 现场核查。本文件生成时未修改仓库或执行新内核测试；主架构 Agent 最终验收以实际源码为准。
