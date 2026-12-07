# AVLS Kernel R3 文档总索引

本目录收录 **AVLS Kernel R3** 的架构设计、决策记录、工程规范与全部六个职责模块的同步活体开发手册（Living Dev-Docs）。旧版 R2 与 L0–L3 文档已从活跃工作区移除（保留在 Git 历史中，不参与 R3 研发与验收）。

---

## 1. 工程规范与架构基线

| 文档 | 用途 | 当前状态 |
|---|---|---|
| [`coding_and_comment_standards.md`](./dev/coding_and_comment_standards.md) | 强制中文文件头、全覆盖中文 XML 文档、分步因果注释、八要素模块手册（No Dev-Doc, No Merge）及零警告构建门禁 | 已对齐 R3（v0.3） |
| [`kernel_r3_architecture.md`](./architecture/kernel_r3_architecture.md) | Kernel R3 两层六职责总体架构、严格无环依赖 DAG、唯一逻辑时间、6 阶段 `Step` 算法、双向隔离与故障模型 | 已同步现行实现 |
| [`adr_r3_decisions.md`](./architecture/adr_r3_decisions.md) | R3 核心工程决策（D01–D10）及对 R2 机制（`Messaging`/R06、`ParticipantId`、`NestedCandidates`、`Microstep`、`FixedSamplingGrid`）的移除依据 | 已同步现行实现 |
| [`r3_execution_report.md`](./dev/r3_execution_report.md) | Kernel R3 完整研发与验收执行报告（基线核验、F01–F24 / L01–L07 矩阵、L07 实测与工程门禁证据） | 已同步最终实测 |

---

## 2. 六职责模块活体开发手册（No Dev-Doc, No Merge）

按照 [`coding_and_comment_standards.md`](./dev/coding_and_comment_standards.md) §6 规定，全部六个职责模块均已配备完整的八要素活体开发手册：

| 层级 | 源码目录 | 模块开发手册 | 交付状态 |
|---|---|---|---|
| K0 (`Foundation`) | `src/Avls.Kernel/Foundation/Primitives/` | [`primitives_dev_doc.md`](./dev/primitives_dev_doc.md) | 已完成并随 M1–M4 验证 |
| K0 (`Foundation`) | `src/Avls.Kernel/Foundation/State/` | [`state_dev_doc.md`](./dev/state_dev_doc.md) | 已完成并随 M1–M4 验证 |
| K0 (`Foundation`) | `src/Avls.Kernel/Foundation/Transactions/` | [`transactions_dev_doc.md`](./dev/transactions_dev_doc.md) | 已完成并随 M1–M4 验证 |
| K1 (`Runtime`) | `src/Avls.Kernel/Runtime/Dispatch/` | [`dispatch_dev_doc.md`](./dev/dispatch_dev_doc.md) | 已完成并随 M1–M4 验证 |
| K1 (`Runtime`) | `src/Avls.Kernel/Runtime/Scheduling/` | [`scheduling_dev_doc.md`](./dev/scheduling_dev_doc.md) | 已完成并随 M2–M4 验证 |
| K1 (`Runtime`) | `src/Avls.Kernel/Runtime/Execution/` | [`execution_dev_doc.md`](./dev/execution_dev_doc.md) | 已完成（含 `BoundedKernelHost`） |
