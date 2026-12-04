# AVLS 文档地图与权威关系

本索引以远程 kernel-redesign/layer1-r2@4b3001db238c1b9d37d6102fbef7b2a3ce7927d0 为盘点基线。分类采用现有目录与阅读索引，不移动规范、手册或历史原文，以免破坏引用与 CI 历史排除规则。当前分支有 L0/L1 R2 实现，尚未通过主架构对 R2 的独立验收。

## 1. 架构研究与现行规格

| 文档 | 地位与用途 |
|---|---|
| [架构连续性交接 v3](architecture/architecture_continuity_handoff.md) | 最新研究入口：内核、LC、外围插件、LLM、扩展点、Brain；候选不覆盖执行契约 |
| [Kernel 总体基线](architecture/kernel_architecture_baseline.md) | v0.1 原始四层职责；L1 四模块部分已被下项增补取代 |
| [L1 R2 增补](architecture/kernel_architecture_addendum_l1_r2.md) | 现行五模块职责与依赖关系 |
| [L0 规格](architecture/layer0_spec.md) | 四原语现行契约 |
| [L1 R2 规格](architecture/layer1_spec.md) | 实现 Agent 所记录的实际公开契约，待主架构复核 |
| [L1 ADR](architecture/layer1_decisions.md) | 实现选型与 FIX-01..10，待复审，不能悄悄替代不变量 |

## 2. 工程规范与开发任务书

| 文档 | 地位与用途 |
|---|---|
| [中文注释与开发手册规范 v0.2](dev/coding_and_comment_standards.md) | 当前工程硬门禁；No Dev-Doc, No Merge |
| [L0 开发指导](dev/layer0_development_guide.md) | 已执行的 L0 任务契约，保留原文与基线 |
| [L1 R2 开发指导 v0.2](dev/layer1_development_guide.md) | R2 实施、反例与验收的执行契约 |

## 3. 模块接入及维护

| 文档 | 阅读目的 |
|---|---|
| [Primitives README](../src/Avls.Kernel/Primitives/README.md) | L0 类型用法及边界，规格优先 |
| [State](dev/state_dev_doc.md) | 身份、键、存储隔离、快照 |
| [Transactions](dev/transactions_dev_doc.md) | 草稿、候选、约束、工作索引、根 |
| [Messaging](dev/messaging_dev_doc.md) | 类型化路由、R06、值隔离 |
| [Scheduling](dev/scheduling_dev_doc.md) | 时间边界、预测、网格、选择性触发 |
| [Runtime](dev/runtime_dev_doc.md) | 装配、写者接力、推进、预算、历史 |

五份 L1 手册均由实现 Agent 按八要素结构编写；其 API 与源码一致性仍需独立核查。新研究不要把示例 API 当成稳定契约。

## 4. 执行证据

| 文档 | 地位 |
|---|---|
| [L0 执行报告](dev/layer0_execution_report.md) | 历史执行证据；当时缺失文档、分支与工程数量不是现状 |
| [L1 R2 执行报告](dev/layer1_execution_report.md) | 实现 Agent 自测与验收证据，报告时尚未推送；当前远程已存在 R2 |

报告不改写为当前事实。CI、报告、静态审阅、独立测试必须分别标注。

## 5. 历史资料（非现行契约）

[历史目录说明](history/README.md) · [原始交接与详细注意力场景](history/AVLS_Kernel_Redesign_Handoff.md) · [L1 v0.1 指导](history/AVLS_Layer1_Development_Guide_v0.1.md)。历史交接 §§9–15 保留领域模型、示例参数、S1–S9、K/A 验收；新交接补充 LLM 混合驱动与扩展契约，不删除历史依据。旧 M1 代码可从固定历史 SHA 恢复，不进入活跃构建。

## 6. 使用规则与审阅记录

- 新会话先读 v3，再读总体基线+增补、L1 规格、ADR 和本轮指导；实际实现或验收前固定 SHA、读源码及反例。
- 权威按用途区分：工程门禁和当轮指导是执行契约；规格及手册是实现说明；ADR 中未批准的偏离应复审；历史报告是证据；研究交接不冻结 API。发现矛盾应记录并由主架构处理。
- 基线树包含根 README、docs 下 18 份 Markdown 及 Primitives README；本轮读取全部文档内容，审阅其标题/章节、地位、关键架构语义及链接，未逐行核验所有模块手册的 API/源码。
- 发现原总体基线仍写 L1 四职责、L0 规格仍称基线缺失：保留原始基线并增加增补指引；修正 L0 规格中已过时的文档路径说明。历史报告不改写。
- 分类、链接、文档边界核查不等同于独立 R2 源码复审或构建验收。
