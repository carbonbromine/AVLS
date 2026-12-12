# Kernel R4.1 与 Framework V1.1 文档索引

## test2 · 街区日记

|从哪里开始|入口|
|---|---|
|第一次运行，换场景，接入模型|[使用说明](../samples/Avls.Daybook/README.md)|
|理解角色观察、行为与世界事实|[上层设计与因果链](architecture/daybook.md)|
|新增物品或活动，跑反例|[街区模块开发手册](dev/daybook.md)|
|复核 DeepSeek 实测和多种子对照|[实验记录](evidence/daybook/README.md)|

## 当前版本

从 [v1.1 修正指导书](architecture/r41_guide.md) 开始，查看 [本轮开发报告](dev/r41_report.md)、[验收索引](dev/r41_acceptance.csv)、[批量排期与预约](dev/batch_r41.md)、[装配与授权](dev/policy_r41.md)、[连续生活](dev/life_r41.md)。

|用途|文档|
|---|---|
|修改架构与工程规范|[架构](architecture/kernel_r4_architecture.md) · [ADR](architecture/adr_r4_decisions.md) · [中文注释与工程规范 v0.5](dev/coding_and_comment_standards.md)|
|接入与验收|[升级和测试映射](dev/r4_migration.md) · [执行报告](dev/r4_framework_v1_execution_report.md) · [性能](dev/benchmark.md) · [生命原型](dev/life_examples.md)|
|K0 身份、存储与提交|[Primitives](dev/primitives_dev_doc.md) · [State](dev/state_dev_doc.md) · [Transactions](dev/transactions_dev_doc.md)|
|K1 执行|[Dispatch](dev/dispatch_dev_doc.md) · [Scheduling](dev/scheduling_dev_doc.md) · [Execution](dev/execution_dev_doc.md)|
|并发与插件|[Hosting](dev/hosting_dev_doc.md) · [Framework](dev/framework_dev_doc.md) · [Generators](dev/framework_generators_dev_doc.md)|

## 历史基线

仅用于追溯的资料包括 [R3 架构](architecture/kernel_r3_architecture.md)、[R3 决策](architecture/adr_r3_decisions.md)、[R3.1 报告](dev/r3_1_execution_report.md) 与 [R3 报告](dev/r3_execution_report.md)。这些版本的泛型句柄、默认读权、结构化入口、构建清单与示例均已被替代。
