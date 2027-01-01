# Kernel R4.1 与 Framework V1.1 文档索引

## 当前版本

**[从 Mind 理解整个 Life Core](dev/mind_guide.md)** · 角色的认知范围、注意与记忆、提示词、行动核对、多人关系、接入示例和排障。

[第二十阶段 · 自主交流与社会关系](architecture/mind_society.md) · [配置和开发](dev/mind_society.md) · [DeepSeek 实测](dev/mind_society_report.md) · [独立核账](../tools/verify_society.py)

共同环境配置 `Society` 后使用协议 18。可以查看[三人重逢](evidence/mind/society/fair.json)、[合作后改变印象](evidence/mind/society/yard.json)、[私人买卖与摄入](evidence/mind/society/ferry.json)以及[交谈未成交](evidence/mind/society/stalls.json)。

### 匿名共同世界

[第十九阶段 · 多人共同生活与资源竞争](architecture/mind_community.md) · [配置和开发](dev/mind_community.md) · [DeepSeek 实测](dev/mind_community_report.md) · [独立核账](../tools/verify_community.py)

`--community` 未装配社会插件时使用协议十七，兼容协议十六。对比[两地争岗](evidence/mind/commons/river.json)、[三人同岗](evidence/mind/commons/jobs.json)、[共用补给](evidence/mind/commons/refill.json)与[双人早市](evidence/mind/commons/market.json)，可以从同一时刻的个人选择追到公共预留、真实交付和后续感知。

### 单人到岗与通勤

[第十八阶段 · 到岗与通勤](architecture/mind_roster.md) · [配置和开发](dev/mind_roster.md) · [实测报告](dev/mind_roster_report.md) · [独立核验](../tools/verify_roster.py)

新建 `--life` 使用第十五版。对照同一片码头的[原公告](evidence/mind/roster/wharf.json)、[公开抵达和开工时间](evidence/mind/roster/posted.json)与[延长收班](evidence/mind/roster/day.json)，检查等待、实际登乘、到岗、有效投入和工资如何关联。

### 收入、物品和服务

[第十七阶段 · 收入、物品和服务](architecture/mind_economy.md) · [装配与扩展](dev/mind_economy.md) · [DeepSeek 实测报告](dev/mind_economy_report.md) · [独立核账与重演](../tools/verify_economy.py)

使用 `--life --market` 重现第十四版。保留第十三版试运行的[零元起步](evidence/mind/economy/cash.json)、[主动查账](evidence/mind/economy/wallet.json)、[海湾快艇](evidence/mind/economy/harbor.json)和[低预算出行](evidence/mind/economy/frugal.json)，可与第十四版的[创意园](evidence/mind/economy/studio-plain.json)一起复核。完整实测清单及各版差异见报告。

### 生活环境与身体

[第十六阶段 · World 与身体](architecture/mind_habitat.md) · [环境表和宿主接入](dev/mind_habitat.md) · [DeepSeek 对照与复现](dev/mind_habitat_report.md) · [离线核验](../tools/verify_habitat.py)

`--life --habitat` 可显式选择第十二版。世界和身体负责实际变化，角色在主观视野中选择。可比较 [连续 21 轮](evidence/mind/habitat/town-normal.json)、[相同前缀离开四小时](evidence/mind/habitat/town-away.json)、[山地生活](evidence/mind/habitat/highland.json)和[跨夜睡眠](evidence/mind/habitat/night.json)。

### 主观判断与角色边界

[Mind、模拟 AI 和 DM 的职责边界](architecture/mind_subjective.md) · [接入与迁移](dev/mind_subjective.md) · [DeepSeek 实测](dev/mind_subjective_report.md) · [离线验证器](../tools/verify_subjective.py)

`--subjective` 可显式选择第十一版。模拟 AI 在主观环境中自行判断，DM 与 Activity 核对意愿和实际效果。可以直接比较[连续运行](evidence/mind/subjective/live-life.json)、[同一问题搁置六小时](evidence/mind/subjective/live-after-gap.json)与[另一个人设跨日恢复](evidence/mind/subjective/live-journal.json)。

### 历史决策实验

以下第七至十四阶段的确定性规则位于 [MindLab 历史实现](../samples/Avls.MindLab/Archive)。旧档可按原条件重演。

[第十四阶段 · 价值观自主形成、冲突与整合](architecture/mind_values.md) · [接入手册](dev/mind_values.md) · [DeepSeek 实测与对照](dev/mind_values_report.md)

[第十三阶段 · 自我概念、人格连续性与长期价值观](architecture/mind_identity.md) · [接入手册](dev/mind_identity.md) · [DeepSeek 对照实测](dev/mind_identity_report.md)

[第十二阶段 · 自我反思、认知偏差与元认知](architecture/mind_reflection.md) · [接入手册](dev/mind_reflection.md) · [DeepSeek 对照实测](dev/mind_reflection_report.md)

[第十一阶段 · 多项未完事务的竞争、遗忘与调度](architecture/mind_portfolio.md) · [接入手册](dev/mind_portfolio.md) · [DeepSeek 对照实测](dev/mind_portfolio_report.md)

[第十阶段 · 行动搁置、记起与接续](architecture/mind_resumption.md) · [接入手册](dev/mind_resumption.md) · [DeepSeek 对照实测](dev/mind_resumption_report.md)

[第九阶段 · 行动中持续感知、中断与重规划](architecture/mind_interruption.md) · [接入手册](dev/mind_interruption.md) · [DeepSeek 对照实测](dev/mind_interruption_report.md)

[第八阶段 · 行动价值、收益学习与达标判断](architecture/mind_value.md) · [计量接入手册](dev/mind_value.md) · [DeepSeek 实测与验收](dev/mind_value_report.md)

[第七阶段 · 自主目标、规划、学习与习惯](architecture/mind_purpose.md) · [接入手册](dev/mind_purpose.md) · [DeepSeek 跨天与续跑验收](dev/mind_purpose_report.md)

### 基础感知和运行机制

[第六阶段 · 动机、情绪与注意转移](architecture/mind_motivation.md) · [个人倾向接入手册](dev/mind_motivation.md) · [对照实验和 DeepSeek 验收](dev/mind_motivation_report.md)

[第五阶段 · LC 自主运行](architecture/mind_life_loop.md) · [分段驱动手册](dev/mind_life_loop.md) · [运行证据与验收](dev/mind_life_report.md)

[Mind 架构与需求分解](architecture/mind_first.md) · [独立语义与长期认知](architecture/mind_semantics.md) · [LLM Agent、工具和任务](architecture/mind_agent.md) · [Mind 注入模板与原文窗口](architecture/mind_prompts.md)

[第一阶段实测](dev/mind_report.md) · [第二阶段实测与验收](dev/mind_semantics_report.md) · [第三阶段实测与缓存对照](dev/mind_agent_report.md) · [第四阶段原文历史与同输入对照](dev/mind_history_report.md) · [单轮提示预览](evidence/mind/agent/turn-11.txt)

|开发入口|手册|
|---|---|
|当前角色自主判断|[当前装配](dev/mind_subjective.md) · [证据与边界](dev/mind_subjective_report.md)|
|历史多项事务与个人项目|[并行保留](evidence/mind/portfolio/live-pair.json) · [遗忘](evidence/mind/portfolio/live-forgotten.json) · [需要唤回](evidence/mind/portfolio/live-recalled.json) · [组合时限](evidence/mind/portfolio/competition.json) · [离线验证器](../tools/verify_portfolio.py)|
|认知与长期经历|[Mind 详细说明](dev/mind_guide.md) · [Mind 接口](dev/mind.md) · [Memory](dev/mind_memory.md)|
|行动价值与达标|[双次结算](evidence/mind/value/deepseek.json) · [调换报酬 A](evidence/mind/value/deepseek-offer-a.json) · [调换报酬 B](evidence/mind/value/deepseek-offer-b.json) · [估计落空后的选择](evidence/mind/value/deepseek-forecast.json) · [双目标](evidence/mind/value/deepseek-dual.json) · [复盘后再试](evidence/mind/value/deepseek-review.json) · [离线验证器](../tools/verify_value.py)|
|目标、计划与经验|[策略和接口](dev/mind_purpose.md) · [连续运行](evidence/mind/purpose/deepseek.json) · [跨天恢复](evidence/mind/purpose/deepseek-return.json) · [24 轮续跑](evidence/mind/purpose/deepseek-continued.json) · [离线离开 30 天](evidence/mind/purpose/offline-month.json)|
|个人倾向与焦点|[参数和接口](dev/mind_motivation.md) · [联系需求对照](evidence/mind/motivation/connection.json) · [较窄视野](evidence/mind/motivation/narrow.json) · [默认实测](evidence/mind/motivation/deepseek.json)|
|自然语言与动作编排|[Agent 和会话](dev/mind_agent.md) · [DM](dev/mind_dm.md) · [持续会话](dev/mind_participation.md)|
|自主运行与恢复|[唤醒、交接与运行预算](dev/mind_life_loop.md) · [离线样例](evidence/mind/life/offline.json) · [历史回答重演](evidence/mind/life/archive.json)|
|业务提供者|[生活环境与身体](dev/mind_habitat.md) · [基础环境与交通](dev/mind_environment.md) · [职业、技能、经济](dev/mind_commerce.md) · [IM](dev/mind_im.md)|

[Activity 插件接入手册](dev/activity.md) · [Activity 开发与验收报告](dev/activity_report.md)

[基础设施修正与验收](dev/r41_infrastructure_report.md) · [K0 Primitives 入门](../src/Avls.Kernel/Foundation/Primitives/README.md)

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
