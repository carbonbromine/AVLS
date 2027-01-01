# 从 Mind 开始的单角色编排与验收

本文保留第一阶段的实现与实测口径。后续演进见[第二阶段报告](mind_semantics_report.md)和[第三阶段 Agent 报告](mind_agent_report.md)。

2026-12-29，基于 test-activity 的 3d97af6 工作区变更。使用 .NET SDK 9.0.311。没有修改 Kernel、Hosting、Framework、生成器或既有 Activity 源码。

## 1. 当前能证明什么

每条实际动作都能追溯到角色当时看见的证据、自然语言意图、DM 的决定、Activity 的尝试和提供者的真实效果。记录中的角色能等待、回想、澄清或做出无法执行的表达。**真实模型能跑完整条链路，自由表达的理解仍然不稳定。**

[需求与决策](../architecture/mind_first.md) · [Mind](mind.md) · [Memory](mind_memory.md) · [DM](mind_dm.md) · [Agent 与 Conductor](mind_agent.md) · [持续会话](mind_participation.md) · [身体与空间](mind_environment.md) · [职业与账目](mind_commerce.md) · [IM](mind_im.md)

## 2. 架构执行顺序

```mermaid
sequenceDiagram
    participant P as 业务所有者
    participant M as Mind
    participant R as Memory
    participant C as MindSession
    participant A as Character
    participant D as DM
    participant X as Activity
    P->>M: 在事实根交付可见投影
    C->>D: 核对在办安排并请求开窗
    D->>M: open
    M->>R: 只联想已注意的材料
    R-->>M: 不含机会的过去片段
    C->>M: observe
    M-->>C: 原轮号及叙述
    C->>A: 只有自然语言
    A-->>C: 一句意图
    C->>D: 原轮号与意图
    D->>M: take
    alt 无法唯一绑定
      D->>M: 澄清或未遂反馈
    else 可以明确绑定
      D->>X: 有界单步决定
      X->>D: 原键 claim
      D->>M: 复核同一机会
      X->>P: 框架授权的真实调用
      P-->>X: 回执或后续会话终态
      C->>D: reconcile
      D->>X: 核对同一步骤与原键
      D->>M: 可确认的反馈
    end
```

角色自我认识和初始环境只在 [LifeAssembly.cs](../../samples/Avls.MindLab/LifeAssembly.cs) 配置，驱动不将后续行为写进时间表。抽象反例使用无领域含义的 [Rig.cs](../../tests/Avls.Life.Mind.Tests/Rig.cs)。Mind 和 DM 都不引用具体业务程序集。

## 3. 五组真实 DeepSeek 调用

使用官方 [对话接口](https://api-docs.deepseek.com/zh-cn/) 的 deepseek-flash。每组独立建立相同初始实例，八轮各有两次短文本请求，合计 **80 次正常响应、23,185 个服务端报告的 token**。只使用项目已有凭据，模型请求限虚构角色的语言环境。归档剔除凭据、HTTP 头和草稿，不含现实联系人。IM 回复只写模拟会话。

|实测记录|用量|完成的动作|结果与改动|
|---|---:|---:|---|
|[01](../evidence/mind/deepseek-01.json)|4,511|0|独立“先”前缀及复合句未识别。补充整句归一化，复合句交回角色确认。|
|[02](../evidence/mind/deepseek-02.json)|4,749|2|饮水、读消息完成。回复常只给正文或使用冒号。允许明确做法加冒号和原话，不能替角色指定收件目标。|
|[03](../evidence/mind/deepseek-03.json)|4,827|6|两次澄清后分别完成阅读与学习。最终完成工作，余额 12 元。当前代码可离线逐轮复现。|
|[04](../evidence/mind/deepseek-04.json)|4,384|2|修饰语导致反复未执行，随后只完成饮水和阅读。新增只询问、不直接执行的相近短语路径，并检查紧邻窗口有效性。|
|[05](../evidence/mind/deepseek-05.json)|4,714|4|饮水、阅读、回复、乘车完成。一次澄清、一次等待、两次学习表达未识别。最终技能 0 级、余额 0 元。可离线逐轮复现。|

各组之间调整了程序或扮演说明。五组用于定位问题，不能按成功次数推导上线成功率。第一、二、四组是旧实现的失败证据，当前版本只对第三、五组要求逐窗一致。最后一组没有触发相近短语确认路径，该路径的正反证据来自真实原句回归与确定性测试。

## 4. 怎样读一次决定

以第三组为例。原始记录中 At 是本轮开始的逻辑刻度。Cycle.Experience 是角色视野，Cycle.Intention 是最终意图。Submitted、Started、Settled 分别记录提交、同刻排期排空以及推进后复核结果。后续世界、账户、身体和消息字段只供调度侧验收。

- 第 2 轮，模型在“查看手机消息”后附带自己想象的正文。只得到 Clarify，尝试键为零，消息仍未读。第 3 轮真实阅读五秒后才标为已读。第 4 轮首次看见来信原话并明确回复。
- 第 5 轮附加练习细节，没有学习成果。第 6 轮练习取得真实投入，技能才由 0 变为 1。第 7 轮出发先得到 Accepted，由世界确认到达共享工作室。
- 第 8 轮的原尝试键为 6。工作开始没有工资，完成时真实账目由雇主 100 元转为 88 元，角色从 0 元变为 12 元。观察间隔可能晚于实际结算点，工资流水中的 At 才是入账时刻。

第五组复现时，末轮“先练一会儿校对”未完全对应当时的可见短语。系统保留未执行事实，不能据角色说要学习而让技能增加。该表达体现了下一步需要扩展的意图理解能力。

## 5. 复核与证据

在仓库根目录按顺序运行。最后两项检查只消费本地数据。

```powershell
dotnet restore Avls.sln
dotnet build Avls.sln -c Release --no-restore -warnaserror
dotnet test Avls.sln -c Release --no-build --no-restore
python -X utf8 tools/verify_boundaries.py
python -X utf8 tools/verify_examples.py
python -X utf8 tools/verify_activity.py
python -X utf8 tools/verify_mind.py
dotnet run --project samples/Avls.MindLab -c Release --no-build --no-restore -- --replay docs/evidence/mind/deepseek-05.json
```

|验证|结果|
|---|---|
|Release 解决方案|29 项目，构建 0 警告、0 错误。|
|测试|Kernel 208、Framework 96、生成器 26、Activity 122、Mind 41，共 493 项通过，零失败、零跳过。另重复运行生成器 26 项。|
|依赖与中文手册|MSBuild 直接依赖与包检查通过。八份新增手册示例和原有示例编译、执行通过。文件头与 XML 审核通过。|
|旧样例|设备热控及 Case D 完成，连续生活得到 4 次决定、24 餐、24 次休息、8 次睡眠。|
|回放|两份真实记录的 16 轮叙述、意图、阶段和快照全部一致。篡改副本最后余额一分钱时失败。离线探针写入和回读通过。|
|基准|运行原有 Release 基准，覆盖原基础设施负载；不代表新认知层的吞吐量或模型时延。|

[验收摘要和测试清单](../evidence/mind/acceptance.txt) · [原有负载基准](../evidence/mind/benchmark.txt) · [自动校验脚本](../../tools/verify_mind.py)

## 6. 范围与剩余风险

- 目前每实例一名角色，一个在办安排。处理短语、有限别名、显式引语和保守澄清。开放式多步骤规划、任意改写、多人并发和长期人格一致性仍需进一步验证。
- 记忆以 32 条有界经历联想，离线回放重建初态并再次执行。没有跨进程恢复未决活动或持久记忆的承诺。
- 身体只覆盖口渴、疲劳和休息。世界只覆盖位置和饮水库存。交通是有向免费班车。经济只实现单币种、简单学习和远程定额工。IM 是受限进程内接口。附件里的完整生态仍有后续工作。
- 确认路径不授权任意命令。模型仍可能受看到的文字影响，提供者须保证上送内容符合可见性约束。未知结果保留原键，在缺乏可靠终态时需要受信调度方核查。
