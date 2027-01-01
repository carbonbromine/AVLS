# IM 模拟收发手册

## 1. 消息路径

```mermaid
flowchart LR
  inbox -->|deliver / edit| MessengerPlugin
  MessengerPlugin -->|提醒| MindPlugin
  ActivityPlugin -->|read| MessengerPlugin
  MessengerPlugin --> ParticipationClock
  MessengerPlugin -->|已读正文| MindPlugin
  ActivityPlugin -->|reply| MessengerPlugin
  inbox -->|receipt| MessengerPlugin
```

[MessengerPlugin](../../src/Avls.Life.Messenger/MessengerPlugin.cs) 为一个外部会话方和一名角色提供模拟信箱。消息只写框架内的模拟状态，没有通往现实聊天服务的发送代码。

## 2. 数据与不变量

|状态|含义|
|---|---|
|Letter|私有编号、版本、正文、已读状态与唯一回复。|
|Mail|发号水位、投影修订、最多 16 封信。只回收已回复的最早记录。|
|alert、letter|未读提醒和读到的正文分开投递。通知只能提供阅读机会。|
|MessageReceipt|外部会话方按原编号查看是否保留、已读以及角色实际回复。|

## 3. 状态与时序

1. 投递只更新不含正文的提醒。阅读指向最早的未读版本。编辑只允许未读消息，修改时递增原信版本。
2. 只有已实际获得五秒视觉投入才能尝试交付。结束时重验版本，编辑过的内容不能继承旧投入。已读标记、提醒刷新、正文和完成证据同根生效。
3. 回复指向最近读完且没有回复的信，须有明确的回复动作和单行正文。即使正文中还写有另一个动作，也只作为文本值处理。每个版本最多一条回复，回复后呈现其余已读未回的消息。
4. 读取和更新最多扫描十六封信，空间固定。外部投递和阅读结束按同一内核顺序裁决，不读取网络时间。

## 4. 接口矩阵

|调用|结果|
|---|---|
|`im.deliver(text) → long`|inbox 执行。正常返回新正编号，容量不足或正文非法返回零。|
|`im.edit(id, text) → bool`|inbox 执行。信件不存在、已读或正文非法返回 false。|
|`inbox.ScheduleAsync("im.deliver", due, new { text })` 或 `im.edit` 对应参数|允许 inbox 排期。接纳仅确认排期，到期后才校验业务条件并影响信件。排期不直接返回信件编号或编辑结果。|
|`im.receipt(id) → MessageReceipt`|inbox 查询。未保留返回 Found 为假。|
|`im.read(target, operationKey)`|Activity 调用。清醒、屏幕、手和至少 30 认知点，有效版本才建立会话。|
|`im.reply(target, operationKey, text)`|Activity 调用。已读未回且正文合规才完成。|

消息限制为 1 到 96 个 UTF-16 代码单元，拒绝空白、控制字符、行分隔符与用于隔离原文的直角引号。外部主体不得直调 DM、查询 Mind 或代替角色回复。

## 5. 隔离与风险

消息中带有指令的文字仍是引用。DM 只接受本轮已展示的机会，Activity 另验目标和容量。模型可能受内容影响，系统未声称能从语言中消除一切诱导。私有信件没有授予模型读状态权，未读正文也不能通过记忆进入角色视野。若接入真实外部数据，应先确认后续在线模型可接收该内容。

## 6. 最小投递与核对

```csharp
await using var mailbox = Avls.MindLab.LifeAssembly.Build();
await mailbox.StartAsync();
var sender = mailbox.Client("inbox");
var arrival = await sender.ExecuteAsync(new("im.deliver"), new { text = "有空时说一声。" });
long id = arrival.Result.GetInt64();
var receipt = sender.Query(new("im.receipt"), new { id }).Result.ReadAs<Avls.Life.Messenger.MessageReceipt>();
if (!receipt.Found || receipt.Read || receipt.Answer.Length != 0) throw new InvalidOperationException();
```

## 7. 验证矩阵

|检查|测试|
|---|---|
|阅读少一刻、指令为数据、回信幂等|LifeTests.NoticeReadThenAnswer|
|版本替换时清除旧投入|LifeTests.EditDuringReading|
|缺动词时澄清、明确冒号回信|LifeTests.LiveLanguageRegression|
|离线八日未读保留|LifeTests.EightDaysWithoutDecisions|

## 8. 演进

[途中感知](mind_interruption.md)可以发现未读提示。查看需要完整的五秒有效投入，主动中断后重新查看从头计时。提前结束不能获得正文。回复仍由提供者核对实际已读的版本并即时办理，已经发出的回复无法通过中断撤销。

2026-12-29 第五阶段允许外部会话方排期投递和编辑，[自主运行](mind_life_loop.md)可以在实际到期边界处理。actor 和 director 没有取得收信方的排期或正文查询权限。

2026-12-29 第二阶段的独立语义通道会隔离角色明确引用的正文。只有正文时，必须仍然存在唯一的、已展示且能接收正文的做法，才会询问用途。角色核对并确认后，DM 才沿用原正文和原目标。若目标、版本、注意或期限变化，必须重选。该规则不改变 IM 的读取、写入和权限边界。

2026-12-29 首版只提供进程内受信客户端。多联系人身份、附件、推送偏好、消息撤销和跨进程持久化尚未实现。
