# AVLS · AI Virtual Life System

Kernel R4.1 负责逻辑时间、状态、权限与事务提交。Framework V1.1 负责插件装配、受控 JSON 契约、预测模型和目标时钟。独立的 Hosting 协调并发外部请求。项目使用 .NET 9，SDK 选择规则见 [global.json](global.json)。

**[Mind 详细说明](docs/dev/mind_guide.md)** 从角色的感知与记忆讲到 DM、LLM Agent 和 Activity 如何交接，附可运行示例及一次真实的多人合作记录。

## 运行

```bash
dotnet restore Avls.sln
dotnet build Avls.sln -c Release --no-restore -warnaserror
dotnet test Avls.sln -c Release --no-build --no-restore
dotnet run --project samples/Avls.DeviceSimulation -c Release --no-build --no-restore
dotnet run --project samples/Avls.LifeCorePrototype -c Release --no-build --no-restore
```

[设备样例](samples/Avls.DeviceSimulation) 直接使用二进制内核接口。[生命原型](samples/Avls.LifeCorePrototype) 安装健康、注意力、工作和感知插件。两个应用都可离线运行，无需模型密钥。

## 自主交流、私人印象与双边履约

[第二十阶段架构](docs/architecture/mind_society.md) · [装配手册](docs/dev/mind_society.md) · [DeepSeek 实测与限制](docs/dev/mind_society_report.md) · [独立核账](tools/verify_society.py)

在 `--community` 环境配置 `Society` 后，每个人从外观开始辨认其他居民，自己选择是否开口、如何理解对方、是否愿意接受条件。共同履约需要两次真实投入，私人交易同时交割钱与物。互相认识的两个人可以持有不同的私人印象。

在[纸坊院](docs/evidence/mind/society/yard.json)查看一次从搭话到共同交付的经历，在[渡口](docs/evidence/mind/society/ferry.json)跟踪一份食品从报价到实际摄入。以下命令在 Release 构建后离线运行。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --community --replay docs/evidence/mind/society/yard.json
python -B -X utf8 tools/verify_society.py
```

## 多位居民共同生活

[第十九阶段架构](docs/architecture/mind_community.md) · [装配手册](docs/dev/mind_community.md) · [DeepSeek 实测与边界](docs/dev/mind_community_report.md) · [独立核账](tools/verify_community.py)

用 `--community` 在同一世界运行 2 至 8 位居民。每个人分别感知、思考和行动。工作名额、工资预算、店铺库存与公共物件由共同的所有者核算。看见一份工作后得亲自申请，实际做完才领到钱。其他人可以看到名额改变，无法查看申请者的私人计划。

从[三人竞争同一岗位](docs/evidence/mind/commons/jobs.json)和[最后一杯凉茶](docs/evidence/mind/commons/refill.json)开始。以下命令在 Release 构建后离线运行。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --community --replay docs/evidence/mind/commons/jobs.json
python -B tools/verify_community.py
```

## 到岗工作和通勤

[架构与权限](docs/architecture/mind_roster.md) · [装配手册](docs/dev/mind_roster.md) · [DeepSeek 实测](docs/dev/mind_roster_report.md) · [班次和线路核对](tools/verify_roster.py)

`--life` 默认使用第十五版。角色能看到钟表、本地车次和岗位条件，自己决定练习、赶路、留在当地或做别的事。候车不收费，登乘需要另作决定。只有本人实际到场并按时做满有效工时，雇主才会支付现场工作的工资。

试着比较[短班](docs/evidence/mind/roster/wharf.json)、[公布时刻的短班](docs/evidence/mind/roster/posted.json)和[延长收班时间](docs/evidence/mind/roster/day.json)。同一趟船 07:36 才能到岸。在三条自由运行中，分别出现了付费后误工、留在本地和到岸后领薪。以下命令不需要联网。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --minutes 240 --rounds 12
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay docs/evidence/mind/roster/day.json
python -B -X utf8 tools/verify_roster.py
```

## 从赚到第一笔工资开始

[经济与物品的边界](docs/architecture/mind_economy.md) · [接入手册](docs/dev/mind_economy.md) · [DeepSeek 实测与反例](docs/dev/mind_economy_report.md) · [旧街](samples/Avls.MindLab/Environments/market.json) · [海湾](samples/Avls.MindLab/Environments/harbor.json) · [创意园](samples/Avls.MindLab/Environments/workshop.json)

`--life --market` 使用第十四版。角色可以从零余额出发，查看钱包、练习、接单、外带物资、选择现场服务和交通。工具要真正带在身上才能用于工作。商家和雇主分别记账，背包、身体与工作进度都按实际结果变化。

以下命令可在构建后离线运行。第一份实测的第 8、10、13、15 轮分别记录拒付、发薪、购买和喝下。创意园用另一份环境和外部职位表装配同一套插件。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --market --minutes 300 --rounds 12
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --environment samples/Avls.MindLab/Environments/workshop.json --jobs samples/Avls.MindLab/Environments/workshop-jobs.json --rounds 12
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay docs/evidence/mind/economy/cash.json
python -B -X utf8 tools/verify_economy.py
```

## 让角色在环境中生活

[World 与身体的边界](docs/architecture/mind_habitat.md) · [配置、开发和回放](docs/dev/mind_habitat.md) · [DeepSeek 实测](docs/dev/mind_habitat_report.md) · [山地示例](samples/Avls.MindLab/Environments/highland.json)

`--life --habitat` 重现第十二版。地点有昼夜和冷热变化，物品有归属、重量、保质期或补给周期。角色可以自行查看、携带、存放、摄入、清理、短休和入睡。身体按已获配的活动和所处环境演化。

下列命令可在构建后离线运行。山地记录第 16–20 轮展示了到达、尚未注意到可用物品、重新感知和实际完成进食的区别。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --habitat --minutes 180 --rounds 12
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --environment samples/Avls.MindLab/Environments/highland.json --minutes 1440 --rounds 12
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay docs/evidence/mind/habitat/highland.json
python -B -X utf8 tools/verify_habitat.py
```

## 从 Mind 开始

[当前架构与边界](docs/architecture/mind_subjective.md) · [开发与迁移手册](docs/dev/mind_subjective.md) · [DeepSeek 实测与反例](docs/dev/mind_subjective_report.md)

`--life --subjective` 可重现第十一版的基础环境。后续版本沿用同一自主判断边界。Mind 把当下可感知的事实、感受和记忆交给角色。模拟 AI 自己形成目标、权衡、调整计划和修订对自己的看法。DM 使用独立的语义解释通道，实际行动仍经过 Activity 和领域校验。没有真实完成回执，计划不能前进。

以下命令先运行离线探针，再从空应用重演真实决定。对照两份档案的第 8–11 轮，观察同一次含糊表态在立即重述和六小时后重新决定时的区别。最后一条命令还会核对另一角色离开 27 小时后的记忆和权限边界。全部无需密钥。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --subjective --minutes 115 --rounds 12
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay docs/evidence/mind/subjective/live-life.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay docs/evidence/mind/subjective/live-after-gap.json
python -B -X utf8 tools/verify_subjective.py
```

### 历史实验和演进记录

第七至十四阶段的评分、计划生成和人格规则保留在 [MindLab 历史实现](samples/Avls.MindLab/Archive)。生产 Mind 不依赖样例。下列历史记录使用各自的原协议。

[第十四阶段 · 价值观自主形成、冲突与整合](docs/architecture/mind_values.md) · [接入手册](docs/dev/mind_values.md) · [DeepSeek 实测与对照](docs/dev/mind_values_report.md)

`--life --recorded` 显式选择第十版。角色在真正有得选时，记下先顾了什么、放下了什么、是否回来照顾了另一边。看第一份记录的第 15–17 轮如何形成并命名一条原来没有的原则，第二份的第 34–43 轮如何处理与旧偏好的冲突，第三份的第 33 轮在近期记忆消退后还留下什么。以下命令都可离线运行。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay docs/evidence/mind/values/live-emergence.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay docs/evidence/mind/values/live-conflict.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay docs/evidence/mind/values/live-integration.json
python -B tools/verify_values.py
```

[第十三阶段 · 自我概念、人格连续性与长期价值观](docs/architecture/mind_identity.md) · [接入手册](docs/dev/mind_identity.md) · [DeepSeek 对照实测](docs/dev/mind_identity_report.md)

`--life --identity` 保留第九版。Mind 从实际取舍和后果中认识自己，分别保留初始偏好、近期印象和跨期形成的长期倾向。前两条命令离线重演两份真实对话，第三条对照相同经历重算价值偏移。重点看第 18 轮和第 28 轮，比较经历淡出前后各自想做的事。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay docs/evidence/mind/identity/live-evolving.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay docs/evidence/mind/identity/live-observe.json
python -B tools/verify_identity.py
```

[第十二阶段 · 自我反思、认知偏差与元认知](docs/architecture/mind_reflection.md) · [接入手册](docs/dev/mind_reflection.md) · [DeepSeek 对照实测](docs/dev/mind_reflection_report.md)

`--life --reflection` 保留第八版。Mind 在行动前保存判断，在真实结果出现后比较原估计与调整后的误差。下面两份记录可以对照同一收益落差下的不同预算。第三条命令从空实例复核反思、计划和业务结果，全部离线。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay docs/evidence/mind/reflection/live-adjust.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay docs/evidence/mind/reflection/live-control.json
python -B tools/verify_reflection.py
```

[第十一阶段 · 多项未完事务的竞争、遗忘与调度](docs/architecture/mind_portfolio.md) · [接入手册](docs/dev/mind_portfolio.md) · [DeepSeek 对照实测](docs/dev/mind_portfolio_report.md)

`--life --portfolio` 使用第七版自主协议。角色同时只能投入一件事，默认能保留三份未完进度，每次最多想起两份。比较以下两份真实对话，观察同样的两次搁置如何因为记忆保持时间不同而产生不同的后续选择。重演和整组验收均离线。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay docs/evidence/mind/portfolio/live-pair.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay docs/evidence/mind/portfolio/live-forgotten.json
python -B tools/verify_portfolio.py
```

[第十阶段 · 行动搁置、记起与接续](docs/architecture/mind_resumption.md) · [接入手册](docs/dev/mind_resumption.md) · [DeepSeek 对照实测](docs/dev/mind_resumption_report.md)

`--life --resumable` 保留第六版自主协议。角色可以把一项未完成的工作暂时搁下，去做别的事，随后决定能否回来。最晚恢复时间、实际投入和收入都沿用原会话。以下命令分别运行离线样例、复现一次真实取舍和核对整组记录。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --resumable --start 89 0 1800 --jobs docs/evidence/mind/interruption/long.json --minutes 60 --rounds 8
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay docs/evidence/mind/resumption/deepseek-brief.json
python -B tools/verify_resumption.py
```

[第九阶段 · 行动中持续感知、中断与重规划](docs/architecture/mind_interruption.md) · [接入手册](docs/dev/mind_interruption.md) · [DeepSeek 对照实测](docs/dev/mind_interruption_report.md)

`--life --adaptive` 保留第九阶段的两种途中选择。角色会比较当前行动还需投入多少，推迟另一件事会损失什么。终止必须取得原业务会话的确认。试跑前两条命令时，留意 09:01 同一不适对两种剩余时长的影响。以下命令均离线。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --adaptive --start 89 0 1800 --jobs docs/evidence/mind/interruption/long.json --minutes 60 --rounds 8
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --adaptive --start 89 0 1800 --jobs docs/evidence/mind/interruption/quick.json --minutes 60 --rounds 8
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay docs/evidence/mind/interruption/deepseek-strain.json
python -B tools/verify_interruption.py
```

[第八阶段 · 行动价值、收益学习与达标判断](docs/architecture/mind_value.md) · [计量接入](docs/dev/mind_value.md) · [DeepSeek 实测和验收](docs/dev/mind_value_report.md)

`--life --valuation` 保留第八阶段的计量规划。角色会比较当前缺口、做成的把握、实际投入和过去的兑现偏差。收到一次工作结果可以更新经验，确认目标还需看见有效的个人现值。下列命令离线运行，依次展示默认样例、估计与实收有差异的职位、真实对话重演以及独立核验。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build --no-restore -- --life --valuation
dotnet run --project samples/Avls.MindLab -c Release --no-build --no-restore -- --life --valuation --jobs docs/evidence/mind/value/forecast.json --minutes 60 --rounds 8
dotnet run --project samples/Avls.MindLab -c Release --no-build --no-restore -- --life --replay docs/evidence/mind/value/deepseek-forecast.json
python -B tools/verify_value.py
```

[第七阶段 · 自主目标、长期计划、学习与习惯](docs/architecture/mind_purpose.md) · [策略接入与复盘](docs/dev/mind_purpose.md) · [DeepSeek 实测和验收](docs/dev/mind_purpose_report.md)

`--life --planning` 保留第七阶段的长期规划。角色在需要积累、出现真实机会或复盘到期时重新考虑目标。本人可以改变计划。经验在收到真实结果后才更新。下面可分别运行离线角色、模拟中途离开一天、从空实例重建 24 轮真实对话和验证整个阶段，均无需密钥。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build --no-restore -- --life --planning
dotnet run --project samples/Avls.MindLab -c Release --no-build --no-restore -- --life --planning --away 4 24 --minutes 60 --rounds 12
dotnet run --project samples/Avls.MindLab -c Release --no-build --no-restore -- --life --replay docs/evidence/mind/purpose/deepseek-continued.json
python -B tools/verify_purpose.py
```

### 基础感知和运行机制

[第六阶段 · 动机、情绪与注意转移](docs/architecture/mind_motivation.md) · [个人倾向接入](docs/dev/mind_motivation.md) · [DeepSeek 实测与单变量对照](docs/dev/mind_motivation_report.md)

`--life --motivation` 保留第六阶段的个人倾向。内在需要可以独立唤醒角色，已注意的感受与本人实际结果会影响后续的心境和注意范围。需要与具体机会的关联由装配方提供。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build --no-restore -- --life --motivation
dotnet run --project samples/Avls.MindLab -c Release --no-build --no-restore -- --life --motivation --profile docs/evidence/mind/motivation/connection.json
dotnet run --project samples/Avls.MindLab -c Release --no-build --no-restore -- --life --replay docs/evidence/mind/motivation/deepseek.json
python -B tools/verify_motivation.py
```

[第五阶段 · LC 自主运行](docs/architecture/mind_life_loop.md) · [接入、停止与恢复](docs/dev/mind_life_loop.md) · [测试与回放](docs/dev/mind_life_report.md)

`MindSession.RunUntilAsync` 让单角色沿逻辑时间自主生活。Mind 预测下一次思考，DM 先核对在办行动，驱动在每个实际边界重读。第五阶段基础样例从 09:00 运行到 09:25，外界在第 37.1234567 秒投递一封模拟来信。下列三条命令都不访问模型服务。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build --no-restore -- --life --baseline
dotnet run --project samples/Avls.MindLab -c Release --no-build --no-restore -- --life --replay docs/evidence/mind/life/archive.json
python -B tools/verify_life_loop.py
```

[架构与需求拆分](docs/architecture/mind_first.md) · [DM 语义与长期认知](docs/architecture/mind_semantics.md) · [LLM Agent 架构](docs/architecture/mind_agent.md) · [Agent 接入手册](docs/dev/mind_agent.md) · [模板注入与原文窗口](docs/architecture/mind_prompts.md) · [DeepSeek 历史对照实测](docs/dev/mind_history_report.md)

业务感知先进入 [Mind](docs/dev/mind.md)。Mind 提供可替换的[角色模板](src/Avls.Life.Mind/MindPrompts.cs)，默认组织九个栏目。Agent 只提供通用渲染、工具对话和有界原文窗口。DM 用[独立模板](src/Avls.Life.Dm/MeaningPrompts.cs)解释原话，业务权限留在程序中。Activity 负责实际执行和资源分配。完整装配见 [LifeAssembly.cs](samples/Avls.MindLab/LifeAssembly.cs) 和 [MindLab 服务接入](samples/Avls.MindLab/AgentRecord.cs)。

在 Release 构建后可运行离线探针、重演真实回答和检查历史证据。`--show-turn 11` 展示[离开六天后双方各自收到的提示与工具结果](docs/evidence/mind/agent/turn-11.txt)，完整回放通过后才输出。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build --no-restore
dotnet run --project samples/Avls.MindLab -c Release --no-build --no-restore -- --replay docs/evidence/mind/agent/life-05.json --show-turn 11
python tools/verify_mind.py
python -B tools/verify_agent.py
python -B tools/verify_history.py
```

在线模式使用进程环境中的 `DEEPSEEK_API_KEY`，会消耗账户额度。默认启用工具、原文历史和按风险复核。跨轮前缀最多 16 轮、48 KiB，按模拟时间满 6 小时移出。`--history-turns` 和 `--history-bytes` 可调整窗口。`--no-history` 仅关闭跨轮原文。`--thinking` 为角色启用 DeepSeek 原生思考，记录文件须以 `.local.json` 结尾，含私有明文，勿提交或分享。样例单次决定最多请求角色 3 次、独立 DM 4 次。`--full-review` 强制 DM 复核每次初判，`--classic` 选择第二阶段无工具协议。续跑继承原协议和复核方式，每次新增 1 至 12 轮，工具版累计上限 96 轮。以下命令使用虚构环境并要求新文件名，记录包含便签、可见文字和模拟回复，请按内容管理隐私。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build --no-restore -- --live --rounds 8 --record runtime/mind/new-run.json
dotnet run --project samples/Avls.MindLab -c Release --no-build --no-restore -- --live --resume runtime/mind/new-run.json --after-hours 144 --rounds 8 --record runtime/mind/continued.json
```

## 开发入口

- R4.1 的[修正指导书](docs/architecture/r41_guide.md)、[开发报告](docs/dev/r41_report.md)和[验收索引](docs/dev/r41_acceptance.csv)记录了同刻恢复、严格模型入口、批量排期与八日生活场景。

- 第一次写插件可从 [可运行的计数器](docs/dev/framework_dev_doc.md) 与 [生成器接入](docs/dev/framework_generators_dev_doc.md) 开始。
- 修改内核前阅读 [架构规格](docs/architecture/kernel_r4_architecture.md)、[设计决策](docs/architecture/adr_r4_decisions.md) 和 [开发规范](docs/dev/coding_and_comment_standards.md)。
- 从 R3.1 迁移请查阅 [API、删除与测试映射](docs/dev/r4_migration.md)。R3.1 到 R4 的升级包含破坏性变更。
- [文档索引](docs/README.md) 收录全部模块手册、[验收报告](docs/dev/r4_framework_v1_execution_report.md) 和 [性能口径](docs/dev/benchmark.md)。

本地复核依赖、可编译手册与基准可执行以下命令。前两项需要 Python 3。

```bash
python tools/verify_boundaries.py
python tools/verify_examples.py
dotnet run --project tools/Avls.Benchmarks -c Release --no-build --no-restore
```

## 开源许可证

[MIT License](LICENSE) · Copyright (c) 2026 carbonbromine.
