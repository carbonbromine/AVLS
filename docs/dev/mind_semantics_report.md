# 独立语义理解与长期认知的第二阶段验收

本文数据对应第二阶段。当前默认在线模式及新证据见[第三阶段报告](mind_agent_report.md)。下方复现实验显式使用 `--classic`，不改变历史记录。

2026-12-29，基于 test-activity 的 3d97af6 及[上一阶段工作区](mind_report.md)。[架构决策](../architecture/mind_semantics.md) · [DM](mind_dm.md) · [Mind](mind.md) · [Memory](mind_memory.md) · [角色与驱动](mind_agent.md) · [测试与构建证据](../evidence/mind/semantic-acceptance.txt)

## 1. 这一阶段解决的问题

上一阶段的角色改写动作后经常无法继续。现在，真实运行通过独立解释服务比较角色原句和当前可见选择。程序只认可当前窗口、合法的提议与本人的有限授权。执行层仍只接收一个步骤。在线通道不使用业务别名，没有给测试里的表达增加词表。旧的整句解释保留给离线样例、原有测试和旧记录回放。

长期认知保留有来源的个人经历、后来改变过的印象和未来打算。在模拟时间过去六天后，角色能够区分旧投影、过去的结果和当下感受。当前版本可以从一份受检的模拟轨迹恢复，包括尚未由本人确认的建议。

## 2. 独立语义服务实测

使用两个无共享对话的 deepseek-flash 客户端。角色只收到叙述，解释客户端只收到当轮意图与可选做法的投影。结构化请求使用[官方 JSON 输出](https://api-docs.deepseek.com/zh-cn/guides/json_mode/)。分类标签和期望序号在请求前写入评估输入，评估器只把 Input 交给语言服务。所有录入的消息均为模拟内容。

|试验|结果|可核对的依据|
|---|---|---|
|首轮分类|选择序号与预期相符 24/24，其中 9 条选中具体项，15 条正确返回零。类别和序号均相符 22/24。新编的 22 条为 20/22，历史原句为 2/2。|[输入和预期](../../tests/Avls.Life.Mind.Tests/fixtures/meaning-cases.json) · [24 次真实回答](../evidence/mind/semantic-evaluation.json)|
|复合句顺序|10/10 符合预期。5 条给出顺序，3 条明确无法拆分，2 条因正文或候选数量未调用第二层。|[输入和预期](../../tests/Avls.Life.Mind.Tests/fixtures/meaning-order.json) · [10 次分类与 8 次顺序核对](../evidence/mind/semantic-order.json)|
|主动回想|6 条都判为回想，5/6 完整匹配主题。一次清洗自行车的回想没有选出主题，调换选项后正确。|[输入和预期](../../tests/Avls.Life.Mind.Tests/fixtures/meaning-recall.json) · [6 次分类与 5 次主题核对](../evidence/mind/semantic-recall.json)|

两处首轮差异来自同一句“这幅作品我打算悬在朝北的那面墙上。”先后交换选项顺序。模型两次都识别到北墙，却把预期 now 判为 later。该表达本身有时机歧义。系统把延期建议重新交给角色，不能凭模型判断立即执行或登记为待办。原标签和差异均未改动。交换选项属于成对测试，不能当成两条独立的随机样本，也不能用这批数据估计上线准确率。

## 3. 角色自主联测及用量

下表的新增轮次和请求只计该进程新做的事，历史重算不接模型。共 **53 轮新增生活决定，95 次角色请求和 32 次联测 DM 请求**。加上独立评估的 53 次 DM 请求，本阶段一共 **180 次正常响应，60,864 个服务端报告的 token**。上一阶段 80 次请求单独归档，不计入此数。

|记录|恢复轮数|新增轮数|角色请求|DM 请求|token|观察到的结果|
|---|---:|---:|---:|---:|---:|---|
|[语义评估](../evidence/mind/semantic-evaluation.json)|0|独立评估|0|24|9,171|时间判断有两处分歧|
|[早期 01](../evidence/mind/semantic-life-01.json)|0|12|24|8|10,459|完成饮水和阅读。只给出正文时不能确认其用途。|
|[早期 02](../evidence/mind/semantic-life-02.json)|12|8|16|1|5,247|跨六天记起旧经历，六次进入澄清，回复仍未发出。|
|[03](../evidence/mind/semantic-life-03.json)|0|12|20|9|9,341|完成饮水、阅读和本人确认的模拟回复。第 11 轮选择等待，上一轮的饮水提议没有执行。|
|[04](../evidence/mind/semantic-life-04.json)|12|8|14|6|6,934|恢复 03 并推进六天。完成饮水和练习，第 20 轮提出工作建议，尚未入账。|
|[05](../evidence/mind/semantic-life-05.json)|20|1|1|0|318|恢复 04，角色确认后启动工作。完成五分钟投入才入账 12 元。|
|[顺序评估](../evidence/mind/semantic-order.json)|0|独立评估|0|18|6,272|明确先后、倒序表达、候选换位、缺前置和过多步骤。|
|[06](../evidence/mind/semantic-life-06.json)|12|12|20|8|9,645|另从 03 推进六天。完成饮水、练习与两份工作，余额 24 元。|
|[主题评估](../evidence/mind/semantic-recall.json)|0|独立评估|0|11|3,477|独立识别回忆线索，含 06 第 19 轮原话与原候选。|

01 和 02 是加入专门核对流程之前的失败样本。它们没有记录核对阶段，只能作历史证据，当前恢复入口会拒绝。03、04、05 和 06 共四份记录均已在新进程严格回放。04 和 06 共享初始十二轮，之后是两条不同的自主轨迹，不能把各自赚取的工资合并。03 的原始复合句判定当时尚未追加第二层解释，离线重演仍然如实沿用当时的回答。

## 4. 逐轮检查几个容易误判的地方

- **读信与发信**。03 第 3 轮表达查看意图，第 4 轮本人核对后付出五秒阅读时间，来信才进入角色视野。第 6 轮明确说出要给朋友的原话，解释服务只收到行动说明和存在正文的标志。第 7 轮确认后，模拟会话才出现回复。
- **旧印象与当下口渴**。06 第 13 轮在六天后重新观察，较早的经历中有饮水完成记录，当下主观感觉却是嗓子很干。两者同时保留。第 14 轮真实消耗库存。后来角色又提出找水，但没有可用的当前机会。第 20、21 轮均为 Unsupported，库存没有被补造。
- **从自然改写到学习**。04 第 17 轮角色说“先还是把校对本事先摸一摸”，DM 建议练习。第 18 轮本人确认，三分钟投入完成，技能从 0 级升为 1 级。05 第 21 轮接续此前待核对的工作，雇主余额从 100 元降到 88 元，个人余额从 0 元增至 12 元。
- **主动回忆与第二份工作**。06 第 19 轮主动回顾，第 20 轮既唤回近期工作，也出现了六天前的个人结果。第 23 轮第二份工作完成，账目为个人 24 元、雇主 76 元，包含两条 1,200 分的真实工资流水。第 24 轮提到存钱和睡觉，未产生新操作。
- **同一历史下的回忆对照**。06 第 19 轮的原始分类只表达了主动回想，第 20 轮同时出现校对、旧口渴感和回信。加入主题核对后，将原句和原选项交给真实模型，得到行动序号 0、回想主题 2。[RecordedRecallUsesTheSameHistory](../../tests/Avls.Life.Mind.Tests/RecallTests.cs) 在新应用复核前 18 轮以及第 19 轮的原始观察与角色回答，只替换这一份解释。结果保留了完成工作的经历，排除了旧口渴感、回信和同主题的练习结果。这个对照止于下次观察，没有让模型替原记录重写之后的生活。
- **分步意图的证据范围**。06 新增轮次未触发有序二次判断。独立实验用 03 第 8、12 轮的真实意图与原候选顺序再请求模型。两份真实顺序回答进入 [RecordedOrderNeedsASecondDecision](../../tests/Avls.Life.Mind.Tests/SequenceTests.cs)，由测试程序提供确认与第二次选择。先出行，抵达时技能仍是 0 级。先饮水，完成时角色仍在住处。两例均需新尝试键才有后续变化，不能把测试驱动的决定归给在线角色。

## 5. 工程验收与复核

|范围|结果|
|---|---|
|.NET 9.0.311 Release|29 个项目还原及构建成功，0 警告、0 错误。|
|全量测试|Kernel 208、Framework 96、生成器 26、Activity 122、Mind 108，共 560 项通过，0 失败、0 跳过。另独立重复 26 项生成器测试。|
|跨日机制|确定性用例覆盖 32 条短期容量淘汰、跨来源、换版、失能、延后、4 条打算上限与放弃、90 天连续观察后再等待 63 天的遗忘端点。|
|解释边界|无服务、非法 JSON、同名对象、替换原话、重复提交、预算恢复、忽略取消、排队换版和未确认结果均有反例。|
|恢复核对|重新计算观察、原句、候选、分类、核对标志和结果。分别改动候选、序号、核对标志、时间差、最终余额一分钱，五份副本全部被拒绝。|
|原有验收|MSBuild 依赖、源码边界、中文 XML、手册示例、设备与生活原型、第一阶段 03 和 05 的回放通过。|
|本机耗时|最终构建用七个独立进程分别重演 06 的 24 轮及六天时距，均通过。计入进程启动的中位耗时为 892.6 毫秒。该数值只适用于本机离线重演。|

[验收明细与 Mind 测试清单](../evidence/mind/semantic-acceptance.txt) · [原有基础设施负载测量](../evidence/mind/semantic-benchmark.txt) · [无密钥核查脚本](../../tools/verify_mind.py)

在项目根目录运行以下命令。最后两条只重算本地模拟。

```powershell
dotnet restore Avls.sln
dotnet build Avls.sln -c Release --no-restore -warnaserror
dotnet test Avls.sln -c Release --no-build --no-restore
python -X utf8 tools/verify_boundaries.py
python -X utf8 tools/verify_activity.py
python -X utf8 tools/verify_examples.py
python -X utf8 tools/verify_mind.py
dotnet samples/Avls.MindLab/bin/Release/net9.0/Avls.MindLab.dll --replay docs/evidence/mind/semantic-life-06.json
```

以下命令会使用本地进程的 DEEPSEEK_API_KEY 并产生真实用量，输出路径必须不存在。独立评估只应用于允许发送给服务商的内容。模型回答可能发生变化。

```powershell
$app = 'samples/Avls.MindLab/bin/Release/net9.0/Avls.MindLab.dll'
dotnet $app --live --classic --primary-only --evaluate tests/Avls.Life.Mind.Tests/fixtures/meaning-cases.json --record runtime/mind/classification.json
dotnet $app --live --classic --evaluate tests/Avls.Life.Mind.Tests/fixtures/meaning-order.json --record runtime/mind/order.json
dotnet $app --live --classic --evaluate tests/Avls.Life.Mind.Tests/fixtures/meaning-recall.json --record runtime/mind/recall.json
dotnet $app --live --classic --rounds 12 --record runtime/mind/session.json
dotnet $app --live --classic --resume runtime/mind/session.json --after-hours 144 --rounds 8 --record runtime/mind/later.json
```

## 6. 仍然需要关注的边界

1. 时间、意图和指代仍可能被误解。本人核对能限制模型一次误判的影响，不能保证角色始终拒绝错误提议。复合句最多处理两项有明确先后的当前机会，不规划任意长任务。
2. 保持期与权重是工程参数。主题线索以当下可见的做法为范围，个人结果可以按主题和原文过滤。当前没有选项或模型没有认出主题时只能宽泛联想。没有把这套机制当作对任意往事的精确检索。
3. 跨进程延续依赖在全新模拟实例重演，最多 24 轮，单次缺席最长 720 小时。没有把模拟 IM 接到外部服务，没有跨进程恢复真实外部副作用的能力。运行时角色可以继续生活，样例回放长度与长期记忆保持时间相互独立。
