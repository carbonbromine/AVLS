# AVLS Kernel R3.1 文档总索引

本目录收录 **AVLS Kernel R3.1**（核心程序集 `Avls.Kernel` + 独立内核外有界宿主程序集 `Avls.Hosting`）的总体架构规格、架构决策记录（D01–D10 与 R31-D01–D11）、工程规范、执行验收报告及全部七份八要素模块活体开发手册（Living Dev-Docs）。旧版 R2 与 L0–L3 文档已从活跃工作区移除（保留于 Git 历史以便回溯）。

---

## 1. 工程规范、架构基线与执行报告

| 文档 | 用途 | 当前状态 |
|---|---|---|
| [`coding_and_comment_standards.md`](./dev/coding_and_comment_standards.md) | 强制中文文件头、全覆盖中文 XML 文档、分步因果注释、七份八要素模块手册（No Dev-Doc, No Merge）及零警告构建门禁 | 已对齐 R3.1（v0.4） |
| [`kernel_r3_architecture.md`](./architecture/kernel_r3_architecture.md) | Kernel R3.1 双生产程序集总体架构、无环依赖 DAG、统一能力导出/鉴权/可用性/只读查询、排他窄驱动租约、6 阶段 `Step` 与 R3 → R3.1 迁移说明 | 已同步 R3.1 实现 |
| [`adr_r3_decisions.md`](./architecture/adr_r3_decisions.md) | R3 基线决策（D01–D10）、R3.1 核心硬化决策（R31-D01–R31-D11）及 R2 淘汰机制删除记录 | 已同步 R3.1 实现 |
| [`r3_1_execution_report.md`](./dev/r3_1_execution_report.md) | Kernel R3.1 研发、回归与验收执行报告（双程序集零依赖门禁、统一能力与宿主硬化测试实测与证据） | R3.1 终验报告入口 |
| [`r3_execution_report.md`](./dev/r3_execution_report.md) | Kernel R3 基线验收执行报告（F01–F24 / L01–L07 初始基线证据留档） | R3 基线留档 |

---

## 2. 七模块活体开发手册（No Dev-Doc, No Merge）

按照 [`coding_and_comment_standards.md`](./dev/coding_and_comment_standards.md) §6 规定，核心六职责模块与独立宿主程序集 `Avls.Hosting` 均已配备完整的八要素活体开发手册：

| 程序集 / 层级 | 源码目录 | 模块开发手册 | 交付状态 |
|---|---|---|---|
| `Avls.Kernel` · K0 (`Foundation`) | `src/Avls.Kernel/Foundation/Primitives/` | [`primitives_dev_doc.md`](./dev/primitives_dev_doc.md) | 已同步 R3.1（13 文件，含外部主体与导出/查询原语） |
| `Avls.Kernel` · K0 (`Foundation`) | `src/Avls.Kernel/Foundation/State/` | [`state_dev_doc.md`](./dev/state_dev_doc.md) | 已完成并随 R3 / R3.1 验证（6 文件） |
| `Avls.Kernel` · K0 (`Foundation`) | `src/Avls.Kernel/Foundation/Transactions/` | [`transactions_dev_doc.md`](./dev/transactions_dev_doc.md) | 已同步 R3.1（8 文件，含 `Origin`/`Caller`/`Owner` 与 `ICallbackScopeTracker`） |
| `Avls.Kernel` · K1 (`Runtime`) | `src/Avls.Kernel/Runtime/Dispatch/` | [`dispatch_dev_doc.md`](./dev/dispatch_dev_doc.md) | 已同步 R3.1（8 文件，含 `CapabilityCatalog`、结构化契约与一等公民查询） |
| `Avls.Kernel` · K1 (`Runtime`) | `src/Avls.Kernel/Runtime/Scheduling/` | [`scheduling_dev_doc.md`](./dev/scheduling_dev_doc.md) | 已同步 R3.1（3 文件，含预测器所有者鉴权与跨所有者安全跳过） |
| `Avls.Kernel` · K1 (`Runtime`) | `src/Avls.Kernel/Runtime/Execution/` | [`execution_dev_doc.md`](./dev/execution_dev_doc.md) | 已同步 R3.1（8 文件，含 `KernelDriverLease`、`RuntimeClient` 与 R31-F04） |
| `Avls.Hosting` · Host (`Adapter`) | `src/Avls.Hosting/` | [`hosting_dev_doc.md`](./dev/hosting_dev_doc.md) | R3.1 全新交付（2 文件：`BoundedKernelHost` + `BoundedKernelHostOptions`） |
