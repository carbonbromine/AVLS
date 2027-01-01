# 经济、职业与学习接入手册

本页介绍职位与工资。按时到岗、原班份额和工时核验见[第十八阶段手册](mind_roster.md)。涉及实际支出、随身工具和商家时，需同时阅读[第十七阶段的接入手册](mind_economy.md)。新环境将岗位累计工资与余额分开投递，旧计量实验使用的余额主题只适用于原协议。

## 1. 有限职位清单

```mermaid
flowchart LR
  LifeAssembly -->|Job 数组| CommercePlugin
  CommercePlugin -->|已知条件与当前机会| MindPlugin
  ActivityPlugin -->|engage| CommercePlugin
  CommercePlugin --> ParticipationClock
  CommercePlugin --> Accounts
```

[CommercePlugin](../../src/Avls.Life.Commerce/CommercePlugin.cs) 负责远程任务、学习资格、技能以及双方账目。工作与学习都走同一个实际投入协议。

## 2. 记录字典

|记录|定义|
|---|---|
|Job|配置编号、名称、技能、等级门槛、学习时长、最低资格时的劳动时长和实际工资 `PayFen`。可选 `EstimatedPayFen` 只用于公告与事前估计。两种金额均为 1 至 10,000,000 分。可选 `RequiredTool` 指定工作必需的随身工具类别。|
|SkillLevel|按技能名复用同一熟练度，范围零至三级。|
|Accounts|角色余额、雇主余额、技能和最近十六笔工资。可选 `Market` 保存收款方和消费流水。金额以整数分计。|
|Wage|已结算的流水，保存连续编号、职位、金额和逻辑时刻。启用消费时保留劳动原键。淘汰历史不会重置编号。|

## 3. 结算逻辑

[在办感知](mind_interruption.md)可读取学习和工作的预期时长。本人选择放弃时，业务方只结束原周期，不升等级、不转账。重新开始要取得新许可并付足这一次的投入。暂停期间仍保留原周期剩余量。

1. 初始化时冻结一至两个正在展示的职位。相同技能只开放一项练习。等级足够、雇主资金充足且携带所需工具时才可接单。技能高于最低等级时每级节省一分钟，至少仍需一分钟。
2. 条件在开始和结束各验证一次。投入要求清醒、屏幕、可用手和至少 50 认知点。会话中断期间不累计劳动。超时、资格不符、尚未完成均不能得到技能或工资。
3. 练习只修改目标技能。完成工作按同一金额扣雇主、增角色、追加流水。根末验证非负余额与双方差额守恒。枚举职位和查找技能在当前上限内常量有界。状态由各应用独立持有，外部不能直接写账。

[搁置与接续](mind_resumption.md)在同一原键上进行。劳动和练习共用本提供者唯一的业务位置。`RetainsSlot` 使搁置期间的候选集只留下原做法。重新选择后仅在正式获配时累加剩余量。错过期限或明确放弃不修改账本。

## 4. 能力与异常

|接口|允许方及语义|
|---|---|
|`offers()`|director 首次送达已知条件，重复为空操作。|
|`engage(target, operationKey)`|Activity 发起。选择过期返回 Declined，有效开始返回 Started。|
|`finish()`|私有预测入口。真实完成后才更新技能或转账。|
|`audit() → Accounts`|director 读取核查快照。模型只能从主观文字理解可见余额。|

负资金、重复职位、非法时长或技能等级使构造失败。扩展者提供数据，不能从载荷注入运行代码。

## 5. 隔离核查

本程序集依赖 SDK、生成器、Mind、Activity、Participation 和 Payments。除价目和交付外，可选读取工作所需的随身工具类别，不读取地图、库存明细或身体私有状态。是否符合劳动条件由 Activity 核定，是否付薪由 Commerce 判断。

## 6. 添加独立职业

```csharp
var illustration = new Avls.Life.Commerce.Job("ink", "插画", "素描", 1, 2, 4, 750);
await using var office = Avls.MindLab.LifeAssembly.Build(jobs: [illustration], treasury: 900);
await office.StartAsync();
await Avls.MindLab.LifeAssembly.OrientAsync(office);
var account = office.Client("director").Query(new("commerce.audit")).Result.ReadAs<Avls.Life.Commerce.Accounts>();
if (account.Treasury != 900 || account.Skills.Single().Level != 0) throw new InvalidOperationException();
```

## 7. 验证

|约束|测试|
|---|---|
|扩展职位、资格、临界时间、收支|LifeTests.EarnedNotPromised|
|失能后无成果、释放未启动的安排|LifeTests.InterruptedStudyCannotGrantSkill、BlockedStartDoesNotTrapTheOnlyDecision|
|真实模型先学习后获酬|第三轮 DeepSeek 记录第六和第八个窗口|

## 8. 结算与可见条件

第八阶段为 `desk` 声明 `balance_fen`。[计量目标](mind_value.md)只依据本人注意过的有效余额判断。未配置预估时明确告知定额。配置预估时公告仅说明预估，实际金额只参与雇主资格和结算，核对后才以个人结果进入经验。练习不会发出工资变动。对照数据见[收入预估](../evidence/mind/value/forecast.json)。

接入[长期规划](mind_purpose.md)后，提供者根据同一公告里本人已知的门槛和技能等级，给仍有资格缺口的练习标出准备关系。可重复投入的标记只支持本人估算计划。实际资格、投入时长和工资仍由原有路径核验。

2026-12-29 采用一个资金池、单币种、远程定额工作和三档进阶。职业配置开放扩展。第十七阶段增加了[支付与物品交付](../architecture/mind_economy.md)。第十八阶段补充了[按地点、时间和技能结算的计件岗位](../architecture/mind_roster.md)。长期雇佣合同、借贷、多雇主市场及完整课程体系仍需独立设计。
