# M1 K0 运行时开发文档：最小空宿主、Kernel 依赖边界与 Legacy 隔离

> 状态：K0 实装与验收记录（2026-12-04）。
> 适用：`Avls.Kernel` 的 K0 冻结门面、`Avls.Legacy.M1` 历史回归隔离工程、`tests/Avls.Runtime.Tests` 运行时测试工程。
> 契约来源：[M1 V2 契约 D1](./m1_v2_contract.md)、[Kernel V2 提案 §10 K0](../kernel_runtime_v2_proposal.md)、[Life Core 提案 A-20](../life_attention_design_proposal.md)、[工程规范](./coding_and_comment_standards.md)。
> 本文件不更新共享状态文档；K0 的验收状态与待决项由主控汇总。

## 1. 模块定位与依赖图

K0 只做三件事，不实现 K1：

1. 在 `Avls.Kernel` 中冻结最小运行时门面 `Avls.Kernel.Hosting.RuntimeCoordinator` 与不可变快照 `RuntimeSnapshot`（D1 精确签名）。
2. 将旧 `Events` 全目录与带上海默认值的旧 `ISimulationClock.cs` **原样**移入 `Avls.Legacy.M1`，保留旧命名空间与旧回归证据。
3. 用只引用 Kernel 的 V2 运行时测试验证空宿主、时间语义、取消/关闭、可线性化以及程序集/工程双重依赖边界（K-01/K-02/A-20 的空宿主部分）。

```mermaid
flowchart TD
    RT["tests/Avls.Runtime.Tests<br/>仅引用 Kernel"] --> K["Avls.Kernel<br/>NamespaceId + RuntimeCoordinator/Snapshot"]
    OT["tests/Avls.Kernel.Tests<br/>旧 34 用例源码不变"] --> L["Avls.Legacy.M1<br/>旧 Events + 旧 ISimulationClock"]
    L --> K
    A0["Avls.Life.Core（已登记；A0 不引用 Kernel）"]
    LLM["LLM / 模型 SDK / 网络（不在任何 K0 依赖中）"]
```

依赖方向（本包实测）：

| 工程 | ProjectReference | 说明 |
|---|---|---|
| `src/Avls.Kernel/Avls.Kernel.csproj` | 无 | K0 不引用 Legacy、Life Core 或任何包 |
| `src/Avls.Legacy.M1/Avls.Legacy.M1.csproj` | `Avls.Kernel` | 旧 `NamespaceId` 保留在 Kernel，旧组件单向依赖 Kernel |
| `tests/Avls.Kernel.Tests/Avls.Kernel.Tests.csproj` | `Avls.Legacy.M1` | 旧 34 用例源码零修改，仅改工程引用 |
| `tests/Avls.Runtime.Tests/Avls.Runtime.Tests.csproj` | `Avls.Kernel` | V2 运行时测试闭包中无 Legacy、无 Life Core、无模型 SDK |

目录与文件分层：

```text
src/Avls.Kernel/
  Avls.Kernel.csproj
  Common/NamespaceId.cs             # 保留的纯标识值对象（不是能力令牌）
  Hosting/RuntimeSnapshot.cs        # Layer 1：不可变快照
  Hosting/RuntimeCoordinator.cs     # Layer 2：单写者逻辑时钟门面
src/Avls.Legacy.M1/
  Avls.Legacy.M1.csproj
  Common/ISimulationClock.cs        # 原样移动：接口 + System/Manual 实现 + 上海默认时区
  Events/                           # 原样移动：Contracts/Routing/Spans/Gatekeeping/Ticking/Subsystem
tests/Avls.Kernel.Tests/            # 旧回归：源码未改，csproj 改为引用 Legacy
tests/Avls.Runtime.Tests/           # 新运行时测试：仅引用 Kernel
```

## 2. 核心实体、字段不变式字典

| 类型 / 成员 | 分类 | 合法取值与不变式 | 机制角色 |
|---|---|---|---|
| `RuntimeCoordinator` | sealed class | 单实例内唯一逻辑时间写入权威；只通过私有 `_sync` 锁写 `_snapshot` 与 `_disposed` | 单写者门面；K1 在同一门面上扩展，不另建平行时钟 |
| `RuntimeCoordinator._snapshot` | 私有字段 | 构造后始终是完整快照；只在成功推进时整体替换引用，绝不原地修改 | 原子发布单元 |
| `RuntimeCoordinator._disposed` | 私有字段 | 初始 `false`；`DisposeAsync` 后恒为 `true`；重复关闭不改变结果 | 幂等生命周期开关 |
| `RuntimeSnapshot.Revision` | `long`，公开只读 | `>= 0`；初始 `0`；每次成功推进恰好 `+1`；同 instant 无操作不递增；倒退请求不递增 | 版本比较与线性化校验，无领域含义 |
| `RuntimeSnapshot.Now` | `DateTimeOffset`，公开只读 | 构造期 `ToUniversalTime()` 后 `Offset == TimeSpan.Zero`；成功推进后按 instant 单调不减 | UTC 逻辑瞬时，不含时区/流速/默认分钟 |
| `RuntimeSnapshot` 构造 | `internal` | 仅同程序集协调器可发布；外部不能伪造版本 | 封闭发布入口，保证不变式 |
| `NamespaceId` | readonly record struct | 正则 `^[a-z][a-z0-9_]{1,31}$`；`default` 时 `IsValid == false` | K0 暂留的纯标识值对象；不是授权令牌（状态文档既有结论） |
| 旧 `ISimulationClock` / `SystemSimulationClock` / `ManualSimulationClock` | Legacy | 保持原文件、原命名空间、上海默认时区与行为不变 | 仅历史回归证据；不在 V2 闭包 |

K0 不新增任何枚举、领域事件、命令、定时器、资源或人物默认值。

## 3. 状态机、算法与并发策略

### 3.1 状态机

```mermaid
stateDiagram-v2
    [*] --> Active0: 构造：Revision=0，Now=UTC
    Active0 --> ActiveN: 更晚 instant：Revision+1，原子替换快照
    ActiveN --> ActiveN: 更晚 instant：Revision+1
    Active0 --> Active0: 同 instant：无操作，不发布
    ActiveN --> ActiveN: 同 instant：无操作，不发布
    Active0 --> Active0: 倒退：ArgumentOutOfRangeException
    ActiveN --> ActiveN: 倒退：ArgumentOutOfRangeException
    Active0 --> Disposed: DisposeAsync：幂等
    ActiveN --> Disposed: DisposeAsync：幂等
    Disposed --> Disposed: DisposeAsync：幂等
    Disposed --> Disposed: GetSnapshot / AdvanceToAsync：ObjectDisposedException
```

### 3.2 `AdvanceToAsync` 锁内步骤（Why，不只是 What）

1. 获取私有锁 `_sync`，使“读当前快照 → 校验 → 替换快照”成为不可分割的临界区；关闭也使用同一把锁，因此关闭与推进有明确的先后顺序。
2. 先检查关闭状态：关闭后的推进一律 `ObjectDisposedException`，不进入取消/时间比较分支。
3. 检查取消令牌：已取消的调用不提交版本；随后在真正发布前再检查一次，缩小“检查后取消”的竞态窗口。
4. 将目标 `DateTimeOffset` 规范化为 UTC，再按 instant 与当前快照比较；非 UTC 偏移不会改变比较结果。
5. 目标 instant 小于当前值则抛 `ArgumentOutOfRangeException`，旧快照保持不变；倒退不是无操作。
6. 目标 instant 等于当前值则直接返回已完成 `ValueTask`，不替换快照引用、不递增版本。
7. 目标 instant 大于当前值则用 `Revision + 1` 构造新快照并一次性替换引用；锁内不调用外部代码、不等待 I/O、不发布事件。

### 3.3 可线性化论证

所有写操作（推进、关闭）和快照读取都在同一把锁内完成，因此可以按锁的实际获取顺序排列成一个全序历史：

- 每个历史点的 `GetSnapshot` 都返回该点之前最后一次成功提交的完整 `(Revision, Now)` 对，不会看到“版本已增但时间未变”或相反的半发布状态。
- 并发推进到同一 instant 的 N 个调用中，第一个提交者使版本从 `R` 变为 `R+1`，其余调用看到相等 instant 而走无操作；因此最终版本只增加 1。
- 并发推进到递增 instant 的调用若被重排，较晚目标可能先提交，较早目标随后会因倒退被拒绝；这是线性化历史的合法结果，测试据此只断言“已提交版本与时间成对一致”和“同目标恰好一次提交”。

### 3.4 复杂度与线程安全

- 时间复杂度：每步 O(1)；无集合遍历、无分配（无操作路径零分配，成功推进分配一个快照对象）。
- 锁内不做任何外部委托或 `await`；`ValueTask` 同步完成，无异步状态机。
- 快照不可变且可跨线程长期持有；关闭不会使已取出的快照失效。

## 4. 公开接口签名与异常行为矩阵

D1 冻结签名（`Avls.Kernel.Hosting`）：

```csharp
public sealed class RuntimeCoordinator : IAsyncDisposable
{
    public RuntimeCoordinator(DateTimeOffset initialTime);
    public RuntimeSnapshot GetSnapshot();
    public ValueTask AdvanceToAsync(DateTimeOffset target, CancellationToken cancellationToken = default);
    public ValueTask DisposeAsync();
}

public sealed record RuntimeSnapshot
{
    public long Revision { get; }
    public DateTimeOffset Now { get; }
}
```

| 操作 | 正常结果 | 版本/时间变化 | 异常 |
|---|---|---|---|
| `new RuntimeCoordinator(initialTime)` | 初始快照 | `Revision=0`，`Now=initialTime.ToUniversalTime()` | 无（任意合法 `DateTimeOffset`） |
| `GetSnapshot()` | 当前不可变快照 | 无 | 已关闭：`ObjectDisposedException` |
| `AdvanceToAsync(target)`，`target > Now` | 完成 | `Revision+1`，`Now=target.ToUniversalTime()` | 已关闭：`ObjectDisposedException`；提交前取消：`OperationCanceledException` |
| `AdvanceToAsync(target)`，`target == Now`（任意偏移） | 完成（无操作） | 不变，且不替换快照引用 | 同上；已取消仍在无操作前抛 `OperationCanceledException` |
| `AdvanceToAsync(target)`，`target < Now` | — | 不变 | `ArgumentOutOfRangeException`（`ParamName="target"`） |
| `DisposeAsync()` | 完成 | `_disposed=true` | 无；重复调用幂等 |
| 关闭后 `GetSnapshot()/AdvanceToAsync()` | — | 不变 | `ObjectDisposedException` |
| 关闭前取出的旧快照 | 仍可读 | 永不回写 | 无 |

异常优先级按主控验收后冻结的 D1：关闭优先于取消，取消优先于倒退；成功推进时完整构造新快照，锁内最后一次取消检查是接受提交的边界，检查通过后立即发布。

## 5. 纯枢纽语义失明自检清单

| 检查项 | 结论 | 证据 |
|---|---|---|
| 是否出现人物/饥饿/注意力/身体/生活规则字段或默认值 | 否 | Kernel 公开类型仅 `NamespaceId`、`RuntimeCoordinator`、`RuntimeSnapshot` |
| 是否内置默认时区（含 `Asia/Shanghai`） | 否 | 快照始终 UTC；上海默认值只存在于 Legacy 旧时钟 |
| 是否内置默认分钟/流速/日历 | 否 | 门面只接受显式 `DateTimeOffset`，无 tick 间隔常量 |
| 是否产生事实事件/命令/定时器 | 否 | 门面无事件、命令、定时器成员；K0 不实现 K1 |
| 是否隐式依赖 LLM/网络/模型 SDK | 否 | Kernel 无 PackageReference，程序集引用无 Avls/模型 SDK |
| `NamespaceId` 是否被当作能力令牌 | 否 | K0 保留旧值对象原样；授权由后续 scoped context 负责 |
| 旧组件是否进入 Kernel/V2 测试闭包 | 否 | Kernel 不引用 Legacy；V2 测试输出无 `Avls.Legacy.M1.dll` |
| 是否新增平行时钟或默认领域机制 | 否 | 仅一个 `RuntimeCoordinator`；A0 的工程登记不改变运行依赖 |

## 6. 最小可编译接入示例

以下示例不启动模型、不注册插件、不配置时区；可用于空宿主启动、推进和关闭：

```csharp
using Avls.Kernel.Hosting;

var initial = new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);
await using var coordinator = new RuntimeCoordinator(initial);

var start = coordinator.GetSnapshot();          // Revision=0, Now=2026-12-04T00:00:00Z
await coordinator.AdvanceToAsync(initial.AddMinutes(90));
var advanced = coordinator.GetSnapshot();       // Revision=1, Now=2026-12-04T01:30:00Z
```

不要在产品代码中使用 `DateTimeOffset.Now`/`DateTime.Now` 取初始值；宿主应显式提供逻辑时间。

## 7. 单元测试覆盖场景矩阵

### 7.1 新运行时测试（`tests/Avls.Runtime.Tests`，23 项）

| 测试 | 覆盖点 | 关键断言 |
|---|---|---|
| `Constructor_ExposesRevisionZeroUtcSnapshot` | 初始 / UTC | `Revision=0`；`Now=initialTime.ToUniversalTime()`；`Offset=0` |
| `AdvanceTo_LaterInstant_IncrementsRevisionOnce` | 推进 | `Revision=1`；`Now=target UTC` |
| `AdvanceTo_SequentialInstants_IncrementRevisionPerCommit` | 连续推进 | 每次恰 `+1`，不跳号 |
| `AdvanceTo_SameInstant_DoesNotPublishNewRevision` | no-op | 不同偏移表达同一 instant：版本不变、快照引用不替换 |
| `AdvanceTo_NonUtcTarget_NormalizesSnapshotToUtc` | UTC 规范化 | 非 UTC 目标按 instant 比较，快照 offset 为 0 |
| `AdvanceTo_BackwardInstant_ThrowsAndKeepsSnapshot` | 倒退 | `ArgumentOutOfRangeException`；版本/时间不变 |
| `AdvanceTo_CanceledBeforeCommit_ThrowsAndDoesNotAdvance` | 提交前取消 | `OperationCanceledException`；版本不变；随后未取消推进成功 |
| `DisposeAsync_IsIdempotent_AndClosesQueriesAndAdvance` | 关闭幂等 | 两次关闭不抛；查询/推进 `ObjectDisposedException` |
| `SnapshotTakenBeforeAdvanceAndDispose_RemainsValid` | 旧快照存活 | 推进并关闭后旧快照内容不变 |
| `ConcurrentAdvanceToSameInstant_PublishesExactlyOneRevision` | 并发线性化 | 64 并发同目标，最终 `Revision=1` |
| `ConcurrentReaders_ObserveOnlyConsistentPublishedSnapshotPairs` | 并发读写 | 4 个读者均检查暂停在第 32 步的阶段快照，再验证第 64 步及旧快照不变 |
| `AdvanceTo_ClosedCanceledAndBackwardInputs_HaveFrozenPrecedence` | 异常优先级 | 关闭优先于取消，取消优先于倒退或同 instant 无操作 |
| `EmptyKernelHost_CanStartAdvanceAndClose_WithoutDomainOrModel` | K-01/A-20 | 零插件/零模型/零时区配置可启动、推进、关闭 |
| `RuntimeCoordinator_PublicSurface_MatchesFrozenD1Contract` | D1 冻结 | 构造函数/方法/返回类型/参数/默认值精确匹配 |
| `RuntimeSnapshot_IsSealedRecordWithOnlyReadOnlyRevisionAndNow` | 快照不可改 | sealed、仅两个公开只读属性、外部无公开构造 |
| `KernelAssembly_ExposesOnlyFrozenK0PublicTypes` | 无默认领域机制 | 仅 3 个公开类型 |
| `KernelAssembly_ReferencesNoAvlsModuleLifeCoreOrModelSdk` | K-02 程序集 | 无 `Avls.*`/Life Core/模型 SDK 引用 |
| `KernelProject_DeclaresNoProjectOrPackageReferences` | K-02 工程 | Kernel 无 ProjectReference / PackageReference |
| `RuntimeTestsProject_ReferencesOnlyKernel` | 测试闭包 | 唯一 ProjectReference 为 Kernel |
| `LegacyProject_ReferencesKernelButKernelDoesNotReferenceLegacy` | 依赖方向 | Legacy → Kernel 单向；Kernel 无反向引用 |
| `LegacyRegressionProject_ReferencesLegacyInsteadOfKernel` | 旧回归迁移 | 旧测试工程唯一引用为 Legacy |
| `RuntimeTestOutput_DoesNotContainLegacyOrLifeCoreAssemblies` | 闭包隔离 | 输出目录无 Legacy/Life Core DLL |
| `KernelAssembly_DoesNotContainLegacyClockOrEventSubsystemTypes` | 旧类型隔离 | Kernel 程序集无旧时钟/旧子系统类型 |

### 7.2 旧回归（`tests/Avls.Kernel.Tests`，34 项，源码未改）

旧 34 项继续由 `Avls.Kernel.Tests` 执行，覆盖旧事件总线、Span、门控、世界时钟与子系统；它们验证的是 Legacy 历史行为，不代表 V2 验收。旧工程只把 `ProjectReference` 从 `Avls.Kernel` 改为 `Avls.Legacy.M1`，其余文件未改。

### 7.3 验收命令与实测结果（2026-12-04）

```powershell
dotnet build Avls.sln -warnaserror
# 退出码 0；0 警告 / 0 错误

dotnet test Avls.sln --no-build
# 退出码 0
# Avls.Kernel.Tests：34 通过 / 0 失败 / 0 跳过
# Avls.Runtime.Tests：23 通过 / 0 失败 / 0 跳过
# Avls.Life.Core.Tests：27 通过 / 0 失败 / 0 跳过
# 合计 84 通过
```

依赖证据（工程引用测试读取仓库内项目文件，需在源码树内运行；单独复制测试 DLL 不支持这些检查）：

```text
dotnet list src/Avls.Kernel/Avls.Kernel.csproj reference
  -> 没有项目到项目引用
dotnet list tests/Avls.Runtime.Tests/Avls.Runtime.Tests.csproj reference
  -> ..\..\src\Avls.Kernel\Avls.Kernel.csproj
dotnet list src/Avls.Legacy.M1/Avls.Legacy.M1.csproj reference
  -> ..\Avls.Kernel\Avls.Kernel.csproj
tests/Avls.Runtime.Tests/bin/Debug/net9.0 中的 Avls* 文件
  -> 仅 Avls.Kernel.dll/pdb/xml 与测试程序集自身
git diff --cached -M --numstat
  -> 25 条 rename 记录全部为 0/0，旧文件内容未改
```

Kernel 的 `deps.json` 只包含 `Avls.Kernel/1.0.0`，无任何第三方库或 Avls 模块。

## 8. 版本演进记录

| 日期 | 版本 | 变更 | 影响面 |
|---|---|---|---|
| 2026-12-04 | K0 | 新建 `Avls.Kernel.Hosting` 冻结门面；原样移出旧 Events 与 `ISimulationClock.cs` 至 `Avls.Legacy.M1`；旧测试工程改引用 Legacy；新增仅引用 Kernel 的 `Avls.Runtime.Tests`；登记两个新工程到 solution | Kernel 公开面收缩为 3 个类型；旧回归可继续运行；K1 必须在同一门面上扩展 |

## 9. Legacy 隔离与迁移记录

- 移动范围：旧 `src/Avls.Kernel/Events/` 全目录（24 个 tracked 文件，含 Contracts/Routing/Spans/Gatekeeping/Ticking/Subsystem/README/svg）与 `src/Avls.Kernel/Common/ISimulationClock.cs`（1 文件）。
- 内容与命名空间：25 个文件全部原样移动，`git diff --cached -M --numstat` 均为 `0 0`；旧 `Avls.Kernel.Events.*` 与 `Avls.Kernel.Common` 命名空间不改。
- 程序集归属：旧 `Avls.Kernel.Common.ISimulationClock` 现在位于 `Avls.Legacy.M1` 程序集；`Avls.Kernel.Common.NamespaceId` 仍在 `Avls.Kernel`。这是过渡期的有意拆分，K4 再决定归档/移除。
- `docs/dev/event_system_dev_doc.md` 仍按旧路径描述 Events；该共享文档不在 K0 独占清单内，本包未改，待主控决定归档或更新。
- solution 中 `Avls.Legacy.M1` 归入 `src` 解决方案文件夹，`Avls.Runtime.Tests` 归入新建的 `tests` 文件夹；旧 `Avls.Kernel.Tests` 的既有 solution 位置未动。

## 10. 待决项

1. **K1 取消边界**：K0 优先级已冻结；K1 再验证队列中等待、事务执行与提交点之后的取消。
2. **`RuntimeSnapshot` 的构造可见性**：D1 只冻结公开读属性，未要求公开构造函数。当前使用 `internal` 构造以封闭伪造版本；若后续需要外部构造快照（例如测试/序列化），需显式扩展契约。
3. **K1 公共面扩展**：`KernelAssembly_ExposesOnlyFrozenK0PublicTypes` 与门面成员精确集合测试是 K0 冻结测试；K1 增加命令/事务/定时器时必须同步更新契约与测试，不能静默扩展。
4. **Legacy 归档节点**：K4 决定何时移除 `Avls.Legacy.M1`、旧 solution 节点及旧共享开发文档中的路径引用。
5. **A-20 完整验收**：本包只覆盖“空 Kernel/非人生设备”的空宿主部分；Attention/Body 属于 A0/A1+ 范围，未在本包实现，也未做真实模型调用。
6. **Host 可执行工程**：按任务要求未新增 `Avls.Host` CLI/插件加载器；空宿主验证以测试内最小装配完成。
