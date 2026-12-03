# K1：协调、事务、时间和提交后通知

基线：main @ 088e8a1（已提交 K0/A0）。上位契约：[M1 V2 D1/D2](m1_v2_contract.md#d1依赖与迁移)；Legacy 只用于回归。

## 阶段切分与冻结边界

| 切片 | 交付边界 | 可验证断言 |
|---|---|---|
| K1a | 原 RuntimeCoordinator 扩展有界串行命令队列、不可变状态与宿主绑定的模块调用入口 | K05 必需处理器、可选 veto；K06 写处理器重入；K10 revision 冲突；K12 JSON 与绑定身份；K04 的状态回滚。无定时器、无事实投递，不代表完整 K1。 |
| K1b | 在同一草稿加入逻辑区间、一次性定时器、事实 outbox 和独立投递 | K03 固定时序/定时器；K04 跨边界状态+时间+outbox 回滚；K06 订阅者重入及因果保护；K12 事实信封。任务/资源完整回滚在 K2 复验。 |

### K1a 公共契约

- 原空宿主构造及生命周期签名保持。宿主可一并提供可信处理器注册、队列容量与幂等窗口配置。只把 `RuntimeClient` 发给模块，不暴露宿主协调器。注册键是 (Owner, 本地命令名)；宿主 `Bind(owner)` 仅接受已注册、非保留命名空间，命令不接受 Owner/source 字段。K1a 客户端只路由到所属模块；需要跨模块写入时另行显式授权，不通过读取到的命名空间值授权。
- `RuntimeCommand` 包含非空 Guid、按 ordinal 比较的本地命令名、可选期望全局 revision、已克隆的可选 JSON、可选原始逻辑发生时间（迟到保留元数据，在当前时间处理）。必需处理器未注册拒绝；注册可附一个只读 veto，空则直通。处理器同步返回是否接受；拒绝或异常丢弃整个草稿。成功命令发布一次 revision（即使没有状态变更）。
- 查询拿已提交快照，只读 `TryReadState(owner, key, out entry)`；状态项保存最近写入 revision 和不透明 JSON。处理器的事务以注册 Owner 读写私有命名空间，能看到暂存写，不能保留到回调外或跨线程使用。其他模块状态仅可经已提交快照读取。不解释 JSON；引用在入界时克隆。
- 单写者按队列接纳顺序运行同步处理器。拒绝、冲突和故障返回结果；调用取消抛取消异常；同步写回调（含可选 veto）内的再写在入口直接拒绝，不等待任一运行时写队列；宿主不得将阻塞式外部 I/O 放在写回调中。调度饱和显式拒绝，不覆盖或丢弃已接纳工作。仍开放时已取消优先于校验；已接纳工作在关闭时排空，关闭不接新工作。最后取消检查赢得提交权后不撤销。
- 同一 Owner 的成功命令 ID 在有界 FIFO 窗口内重放相同请求返回原结果；同 ID 不同请求（命令名、期望版本、原始时刻或 JSON 文本不同）返回 Conflict。查重先于期望版本检查。拒绝/冲突/故障不记录成功日志；逐出后或重启不能保证幂等。重规划提交新 ID。K1b 仍沿用此边界。

### K1a 验收与接入

[命令与结果](../../src/Avls.Kernel/Hosting/RuntimeCommand.cs)、[宿主绑定](../../src/Avls.Kernel/Hosting/RuntimeCommandRegistration.cs)、[事务草稿](../../src/Avls.Kernel/Hosting/RuntimeTransaction.cs) 由 [协调器](../../src/Avls.Kernel/Hosting/RuntimeCoordinator.cs) 的单读队列运行。快照在锁内一次发布，handler 不持有发布锁。最小接入：

```csharp
using Avls.Kernel.Common;
using Avls.Kernel.Hosting;
using System.Text.Json;

var ns = NamespaceId.CreateForPlugin("device");
await using var runtime = new RuntimeCoordinator(DateTimeOffset.UnixEpoch,
    [new(ns, "mark", (tx, _) => { tx.SetState("value", JsonSerializer.SerializeToElement(1)); return true; })]);
var result = await runtime.Bind(ns).ExecuteAsync(new RuntimeCommand(Guid.NewGuid(), "mark"));
var view = runtime.GetSnapshot();
```

| 当前边界 | 证据 |
|---|---|
| 作用域及版本 | 丢弃源 JsonDocument 后仍能用命令载荷；两个模块同名命令/状态键独立，忽略载荷中的 owner；状态项版本不随纯时钟推进变化。 |
| 失败与重入 | 先删除旧项再写新项后拒绝或抛错，引用仍是原快照；处理中取消后用同一个 ID 可重试；递归提交立即拒绝，逸出草稿无法写。 |
| 序列与幂等 | 有界队列饱和拒绝；已取消待执行工作不进入处理器；重试复用成功回执，改载荷冲突，过期窗口明确失效。 |

实测：严格 build 零警告/错误；`dotnet test Avls.sln --no-build` 退出 0，共 94 项（Runtime 33 / Life Core 27 / Legacy 34）。K1b、任务与资源事务、内容插件仍未实现。

### K1b 冻结契约

- 宿主通过 RuntimeBoundaryOptions 注册可选区间处理器、事实监听器和预算。区间处理器按 Order、Owner 稳定排序（每个模块至多一个）；协调器不理解其中的领域规则。区间回调在同一草稿处理 [t0,t1)，以已提交的 t0 状态和分配作为该段基线；同一逻辑时刻推进仍无操作。
- 每次 AdvanceToAsync 切到最近的已知一次性定时器或目标时刻；重复定时由所属模块明确重新安排，禁止 DueAt ≤ 当前边界。每个切出的边界顺序：区间回调 → 已到期定时器（注册序），跳过被同边界明确取消的定时器 → 发布；外部命令按队列顺序应用于当前已提交时间。已知未来外部输入由宿主先步进到输入时刻再提交，或事先登记为定时器。发生时间字段不负责调度或回写历史；硬约束和认知结果间的领域优先顺序由上层协调者负责。
- 状态、逻辑时刻、计时器、排序序号及事实在一个边界内共同提交，回调拒绝、抛错、取消或 outbox 饱和时全部回滚。已成功的前面边界保持有效；单次请求有边界数预算，可从最近提交点继续。注册/取消只允许操作自己的稳定键，注册时必须绑定同模块已登记的命令处理器；安排后仅触发一次，计时器内部命令不占用外部幂等历史。
- RuntimeFact 是不可变深克隆 JSON 及通用头：Source、Topic、At、Revision、Sequence、SchemaVersion、可选 CausationId/CorrelationId；(Revision, Sequence) 是单运行时稳定 ID。只允许用绑定命名空间的主题前缀。投递按提交和事务内顺序，监听故障递增计数，不阻断后续监听；慢监听者不锁写队列。进程内 outbox 有界（含正在投递的批次），不是事件真源；无订阅者不保留历史。回调可以提交新命令，因果深度有上限；同一监听回调不得等待自身关闭或等待其派生事实的投递。Dispose 优雅排空，慢监听者可能延迟关闭。

### K1b 验收与未决

| 预期 | 源码与反例 |
|---|---|
| K03 时间边界 | [协调器](../../src/Avls.Kernel/Hosting/RuntimeCoordinator.cs) 从已提交状态切分 [t0,t1)。测试验证速率只作用于后一段，同一逻辑时间按注册序触发，取消并用同一键改约不能提前吞掉未来项。步数预算退出后可续跑。 |
| K04 原子性 | 先成功提交一段，再令下一段的定时处理失败或取消；状态、时间、计时器和事实一起回滚，只留下前一段。重试可触发原定时器一次，不泄漏失败事实。任务/资源事务等 K2 联测。 |
| K06/K12 提交后投递与载荷 | [事实 outbox](../../src/Avls.Kernel/Hosting/RuntimeFactOutbox.cs) 独立于写队列。测试验证慢监听不阻锁，饱和不写状态、越权主题不交付；坏监听被隔离，监听可等待新命令完成且深度有界；源 JSON 文档释放以后仍可读取嵌套载荷。 |
| K13 机制切片 | [确定性用例](../../tests/Avls.Runtime.Tests/RuntimeBoundaryTests.cs) 调换模块注册枚举顺序，重放相同输入仍得到相同逻辑时间、事实顺序、提交版本和定时器因果 ID。完整领域重放仍在集成包。 |

主控实际运行严格重建（-t:Rebuild -warnaserror）及全量 test --no-build，均退出 0，0 警告/错误；102 项通过（Runtime 41 / Life Core 27 / Legacy 34），无失败或跳过。当前仅进程内事实投递，因果链用深度预算，不保证外部恰好一次。边界回调前置检查读取已提交快照；需要看到同边界早先写入时，处理器使用本模块草稿读取并重验。K2 将加入任务、进度和资源状态，不能在协调器之外另建可写账本。
