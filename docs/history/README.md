# 历史参考文档目录（非现行权威规格）

> [!NOTE]
> 本目录仅用于保存可追溯的历史参考资料，**不构成**当前分支（`kernel-redesign/layer1-r2`）的现行执行契约或冻结 API 规格。与现行文档存在冲突时，一律以 `docs/architecture/` 与 `docs/dev/` 中的现行文档为准。

## 文件清单与来源

| 文件 / 来源 | 角色与说明 |
|---|---|
| [`AVLS_Kernel_Redesign_Handoff.md`](./AVLS_Kernel_Redesign_Handoff.md) | 新内核重构早期交接文档原文，仅作背景参考。 |
| [`AVLS_Layer1_Development_Guide_v0.1.md`](./AVLS_Layer1_Development_Guide_v0.1.md) | Layer 1 第一轮开发指导原文（亦见历史提交 `17724e12c588556b271a0ca4519e4b3401b31eba:docs/dev/layer1_development_guide.md`），已被现行 v0.2 [`docs/dev/layer1_development_guide.md`](../dev/layer1_development_guide.md) 替代。 |
| 旧版代码规范（Git 历史对象） | 原文位于 `main@4d5338943afdf84cb31803637bc5caf0347a69ed:docs/dev/coding_and_comment_standards.md`，可通过 `git show 4d5338943afdf84cb31803637bc5caf0347a69ed:docs/dev/coding_and_comment_standards.md` 查阅。现行规范已按新四层架构更新为 [`docs/dev/coding_and_comment_standards.md`](../dev/coding_and_comment_standards.md)（v0.2）：保留中文分层横幅、全覆盖中文 XML、字段不变式、分步因果 Why 注释、零警告门禁与八要素活体手册，移除旧层级命名、旧 UTC+8 默认时钟、`OwnsTopic` 归属权、锁内禁止可信同步事务回调及特定模型配额要求。 |
| Layer 1 第一轮实现（Git 历史对象） | 位于 `17724e12c588556b271a0ca4519e4b3401b31eba`，仅用于审阅 R01–R12 风险与反例前提，**未**作为本轮生产代码起点。 |
