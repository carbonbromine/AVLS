# M1 V2 开发上下文（2026-12-04）

## P0：本地基线（通过；不是 V2 已实现）

- 初检工作树干净，当前分支 `main` 与本地 `origin/main` 同指向 `2c707c2cdbd5cd9588e87be96b94641a7389ecad`。该 HEAD 是 PR #2 合并提交，`2661fc4` 已是其祖先；相对交接基线 `6e151d2` 仅新增 [内核设计](../kernel_runtime_v2_proposal.md)（294 行）和 [注意力设计](../life_attention_design_proposal.md)（469 行）。这是本地 Git 证据，未刷新远端引用。未 checkout/reset/merge/push。
- Windows x64，SDK 9.0.311，目标 net9.0、Nullable/XML 文档/警告即错误；只有 [Kernel](../../src/Avls.Kernel/Avls.Kernel.csproj) 和 [旧回归测试](../../tests/Avls.Kernel.Tests/Avls.Kernel.Tests.csproj)，没有 Life Core 项目、模型依赖或可执行宿主。
- 实际运行 `dotnet build Avls.sln -warnaserror`：退出 0，0 警告、0 错误；`dotnet test Avls.sln --no-build`：退出 0，34/34，失败及跳过均 0。原用例刻意验证多项将废止的行为，不构成 V2 验收。

| 核查点 | 基线证据 | 裁决 |
|---|---|---|
| Span/资源 | [SpanModels](../../src/Avls.Legacy.M1/Events/Contracts/SpanModels.cs#L19)、[SpanManager](../../src/Avls.Legacy.M1/Events/Spans/SpanManager.cs#L216) 将时长、屏障与自由互斥槽绑定，默认顶替旧进程；暂停有时长冻结但无共享容量账本 | K2 用显式生命周期及注册资源；模式、恢复、情境属于 Life Core |
| 客观事实/知觉 | [FactEvent](../../src/Avls.Legacy.M1/Events/Contracts/FactEvent.cs#L102) 含固定认知字段，[盲路由](../../src/Avls.Legacy.M1/Events/Routing/BlindFactEventBus.cs#L262) 还自动送往唤醒；FrozenDictionary 保留嵌套引用 | K1 事实只在提交后交付，深不可变；A2 以当前有效刺激为真源 |
| 门控/认知 | [WakeupArbiter](../../src/Avls.Legacy.M1/Events/Gatekeeping/WakeupArbiter.cs#L114) 软唤醒只看主槽、硬抢占传 null 范围；[CognitiveInbox](../../src/Avls.Legacy.M1/Events/Gatekeeping/CognitiveInbox.cs#L560) 排空历史待阅，自动恢复所有仍软挂起的槽；[校准器](../../src/Avls.Legacy.M1/Events/Gatekeeping/UrgencyCalibrator.cs#L170) 固定档位，[Schmitt](../../src/Avls.Legacy.M1/Events/Gatekeeping/SchmittUrgencyMonitor.cs#L112) 默认 .65 | K3 只复用执行协调思想；竞争、条件恢复、可信硬约束由 Life Core 决定，不保留内核别名 |
| 时间 | [驱动器](../../src/Avls.Legacy.M1/Events/Ticking/WorldTickDriver.cs#L128) 先拨钟再持门控等待广播，再推进 Span；[旧时钟](../../src/Avls.Legacy.M1/Common/ISimulationClock.cs#L109) 默认上海时区 | K1 用已提交的 t0 分配推进，原子提交每个边界；内核无时区、流速政策 |
| 权威/并发 | [意图总线](../../src/Avls.Legacy.M1/Events/Routing/TwoPhaseIntentBus.cs#L191) 无拦截器直通，第二阶段逐个回调真实提交；[命名空间](../../src/Avls.Kernel/Common/NamespaceId.cs#L54) 是值对象而非授权凭据 | 可选 veto 零监听放行，必需执行器缺失拒绝；身份由宿主绑定；不把旧总线包装成事务 |

### 独立探针：实际复现

基线版本上用一个临时 net9.0 console 项目引用 Kernel，运行 `dotnet run --project Probe.csproj`，退出 0（断言旧缺陷被观察到）。可在基线重做：

1. `var items = new List<int> { 1 };` 创建 `new FactEvent(ns, "probe.fact", DateTimeOffset.UnixEpoch, payload: new Dictionary<string, object?> { ["nested"] = items })`；追加 `items.Add(2)`；读取 `((List<int>)fact.Payload["nested"]!).Count` 得 2，而不是原快照的 1。
2. `TwoPhaseIntentBus` 注册两个同 topic、Order=1/2 的拦截器，Validate 均 Allow，第一个 Commit 执行 counter++，第二个抛 InvalidOperationException；发起该 topic，观察调用抛异常、counter=1、PublishedCount=0。旧 veto 测试没有覆盖第二阶段失败。
3. 另用仅引用基线已编译 DLL 的 Boundary.csproj：UTC 手动时钟从 UnixEpoch 启动旧 EventKernelSubsystem，在 KernelTopics.WorldTick 回调内取消传给 TickWorldAsync(1, token) 的同一个令牌并抛取消异常。外层抛取消，但时钟已经前进 1 分钟，CompletedTickCount 仍为 0。断言通过，探针退出 0。
4. 代码可见旧的校验/提交回调在意图信号量内，旧 Tick 广播在推进信号量内。等待自身队列的重入风险留作独立复核；不能把“所有重入都会死锁”当成已复现（旧总线在提交事实广播前释放门控）。

## 开发入口

[本轮契约与依赖计划](m1_v2_contract.md) 补齐两份提案之后的状态转换、事务与恢复决策。与其冲突的 [旧内核规范](../kernel_design_spec.md)、[旧事件边界](../event_and_kernel_boundary_spec.md)、[旧模块手册](event_system_dev_doc.md) 和 [Step 2](kernel_step_2_suggestions.md) 用于理解基线，不指导 V2 实现；旧 [M2 方案](storage_and_recovery_plan.md) 待稳定 M1 后重审。中文 XML 注释、文件分层说明、真实测试、文档门禁仍执行。

| 包 | 状态 | 下一验收 |
|---|---|---|
| P0 | 完成 | 本文、契约与运行证据 |
| K0 | 主控复验通过 | [空运行时手册](m1_k0_runtime_dev_doc.md)：归档 25 个原样搬迁的文件；空宿主 23 项，旧回归 34 项源码原样保留。 |
| A0 | 主控复验通过 | [领域契约手册](m1_a0_life_core_dev_doc.md)：纯领域且零 Kernel 依赖；27 项，已登记 solution。 |
| K1a | 验收通过 | [协调器、事务与作用域](m1_k1_runtime_dev_doc.md)；94 项通过（Runtime 33 / Life Core 27 / Legacy 34）。 |
| K1b / K1 | 验收通过 | [逻辑边界与提交后事实](m1_k1_runtime_dev_doc.md#k1b-验收与未决)：102 项（Runtime 41 / Life Core 27 / Legacy 34）。K04 的任务/资源部分待 K2 联测。 |
| K2 | 验收通过 | [通用任务及资源账本](m1_k2_operations_dev_doc.md)：113 项通过（Runtime 52 / Life Core 27 / Legacy 34），包括 K04 的任务/资源联合回滚。 |
| K3 | 验收通过 | [执行组与租约](m1_k3_execution_dev_doc.md)：123 项通过；慢执行期间可推进，迟到结果在最新状态重验。 |
| A1a | 验收通过 | [活动与情境基础](m1_a1_activities_dev_doc.md#a1a-验收)：127 项通过；活动、任务与独立情境联测。 |
| A1b / A1 | 验收通过 | [切换、降容、硬约束与恢复](m1_a1_activities_dev_doc.md#a1b-验收)：137 项通过，Life Core 仅单向引用 Kernel。 |
| A2a | 验收通过 | [活跃刺激、水位与真实观察](m1_a2_perception_dev_doc.md#a2a-验收)：143 项通过，Kernel 零改动。 |
| A2b / A2 | 验收通过 | [动态 Q/B/K、单源疲劳、修饰器与动机反馈](m1_a2_perception_dev_doc.md#a2b-验收)：152 项通过，Kernel 零改动。 |
| A3 | 验收通过 | [脚本化认知协调、K3 租约与原子转交](m1_a3_cognition_dev_doc.md#a3-验收)：162 项通过，Kernel 零改动。 |
| K4 / A4 | 验收通过 | [全量验收矩阵（K01–K14 / A01–A20 / T01–T14）](m1_k4_a4_acceptance_doc.md)：168 项通过，双端重放 3× 复跑一致，7 天快进有界守恒；K15 归 M2。 |

主控复核：K0 快照并发测试要求全部读者验证第 32 步的中间快照和第 64 步的最终快照；失败也解除等待。A0 拒绝未开始或终态仍带前景模式的快照，暂停保留 Ongoing、活动 ID 和进度引用。最终集成运行 `dotnet build Avls.sln -warnaserror` 与 `dotnet test Avls.sln --no-build` 均退出 0，0 警告/错误，84 项通过，0 失败或跳过。

模型路由当前仅提供 DeepSeek，没有可调用的 Gemini；K0/A0 曾由与开发实例分离的 DeepSeek 作只读复核。K1 按用户最新要求由主控自行实现与复核，未用 DeepSeek 替代 Gemini。它在仓库外的源码副本复验通过，且实测只复制测试输出会使 5 项需要仓库项目文件的依赖检查失败；已记录源码树内运行要求。主控据此增加确定性中段观测与异常优先级测试，并将冻结数据检查限制在 A0 类型；不因新增 A1/A2 另拆程序集。

已结清（M1 V2 全部达成）：A2 有界单调水位与真实观察、A3 认知租约与原子转交、K4/A4 全量矩阵均已验收并本地提交。遗留工程 `Avls.Legacy.M1` 保持隔离归档待 M2 清理；M2 后续为 K15 检查点恢复/幂等 outbox、真实模型适配器接入与参数校准。
