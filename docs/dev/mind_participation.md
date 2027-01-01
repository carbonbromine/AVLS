# 提供者持续会话手册

## 1. 授权与业务分离

```mermaid
flowchart LR
  ActivityPlugin -->|启动原键| Provider
  Provider -->|Begin / Finish| ParticipationClock
  ParticipationClock -->|区间起点只读| GrantView
  ParticipationClock -->|写入提供者自己的状态| Evidence
  ParticipationClock -->|signal| ActivityPlugin
```

[ParticipationClock](../../src/Avls.Life.Participation/ParticipationClock.cs) 是插件内部组合对象，复用 Activity 的 Session 与 GrantView 协议。它没有自己的插件身份、全局时钟或业务处理权。

## 2. 数据字典

|对象|不变量|
|---|---|
|TargetInput|冻结目标和原尝试键。调用方不能直接提供尝试键。|
|EffectResult|Started 带会话编号，Declined 要求重选。Done 供即时角色动作使用。|
|Period|一条在办会话，记录原对象、原键、剩余投入和最晚收尾刻度。|
|Evidence|当前会话和本次刚结束的会话。开始版本为 1，结束版本为 2。|

## 3. 时长、失去投入与恢复

1. 业务方先核对资格，再用 Begin 申请。所需区间大于零且不超过一天。时钟设置四倍所需时长的收尾上限。可选 `finishBy` 指定绝对逻辑时刻，只能收紧上限。默认同一提供者只能有一个周期。开启进度保留时，可显式配置多个不同目标的位置。
2. 主动过程只按区间左端正式 Grant 计量，零点但合法的投入也可计时。没有投入即暂停。被动过程由已确认的受理开始，后续不再申请资源。预测器选取可完成时刻与截止时刻中较早的一个。一次演化只写提供者自己的剩余量与本人可见的 `EffortReading`，投入连续变化时保留原会话版本。
3. 剩余量为零才调用同步结算。截止时仍欠时长则明确失败。先写完成证据再通知 Activity。信号与真实效果同根发布或回滚。查询投入为 O(g)，g 不超过本提供者的分配项，其他空间为常量。

## 4. 接口与失败

|方法|结果|
|---|---|
|`Register(PluginBuilder)`|声明 period、evidence、分配只读权与预测器，提供者必须实现私有 finish 预测命令。|
|`Bind(key, command, mode)`|返回固化的 ActionBinding，按构造参数设置 Running 或 Accepted。|
|`Interrupt(ctx, sessionId, operationKey)`|主动提供者显式开启 `interruptible` 后使用，校验调用者、原会话、原键、剩余投入和期限。清除占用、写入未完成终态，无结算回调。|
|`IsOpen(ctx, target)`|提供者只读查询该目标是否仍占用位置，含搁置和暂失分配的会话。它不能证明当前有投入或已经完成。参见[工具变化与工作资格](../architecture/mind_economy.md)。|
|`Begin(ctx, target, key, duration, finishBy)`|重复目标、容量已满、非法时长、时间溢出风险或连续投入仍来不及时返回 Declined。最后一项可省略。恰在截止时做满可以结算。|
|`Effective(ctx, key)`|提供者核对原键累计获得分配的时间。已结束或不存在的键返回空，终态另查业务凭据。见[到岗和候车](mind_roster.md)。|
|`Finish(ctx, (target, operationKey, effortTicks) => ...)`|结算回调得到本次原对象、原尝试键和完整模式下的实际投入刻度。只在所需投入已足时调用。用于核对[本人可感知的变动](mind_value.md)，等待、失去资源和暂停不计入投入。|
|`Finish(ctx, settle)`|尚未到点为空操作。结算返回 false 表示业务前提失效。发生协议异常则整根回滚。|

## 5. 隔离

使用[在办感知](mind_interruption.md)时，主动提供者选择是否支持中断。业务方必须实现 `interrupt` 并转交同名计时器方法。被动过程与此开关互斥。临时失去分配可以恢复同一周期，真正中断会释放周期，下一次要从头计时。

开启 `resumable: true` 还须同时启用 `interruptible: true`。此时向 Activity 提供原周期的 `FinishBy` 作为硬期限，暂停只冻结投入，不会推迟截止时刻。`Effort.Expected` 必须是确定的总工作量。只有近似预报的自定义时钟应省略 `FinishBy`。详见[进度保留](mind_resumption.md)。

只依赖 Framework 与 Activity SDK，不访问具体提供者的消息正文、劳动报酬或目的地。委托仅为当前插件同步结算方法，不进入载荷、不跨事务保留。支持按完整模式计时，多档速率需使用独立积分器。

`capacity` 默认为 1。支持保留投入时可设为 1 至 5，允许同一提供者同时持有不同目标。重复目标或原键不能覆盖已有会话。只对实际获配的原会话扣减工作量。同刻收尾先发布全部会话终态，再分别通知 Activity。`Finish` 的三参数回调交付原目标、尝试键和有效投入，可参考[个人项目](../../src/Avls.Life.Projects/ProjectPlugin.cs)与[多项管理](mind_portfolio.md)。

共同世界中，一人同一业务一次只有一份待裁决申请。单会话的主动提供者在 `Begin` 成功后用同一键调用 [ClaimPort.Apply](../../src/Avls.Life.Participation/Claims.cs)。可选参数 `availableFor` 是从本次申请到资源失效的正时长。它只缩短新会话的可用时间，不能延长原截止。个人不得自行宣布分配结果。公共提供者通过 [ClaimDesk](../../src/Avls.Life.Participation/ClaimDesk.cs) 在下一刻度核对并裁决。若可用期提前结束，业务提供者在 `Finish` 后还须调用 `Expire` 归还未兑现的占用。详见[共同世界](mind_community.md)。

## 6. 最小声明

```csharp
var clock = new Avls.Life.Participation.ParticipationClock("reader");
var read = clock.Bind("read_note", "reader.open", new("visual", 10, 20, Awake: true, Screen: true));
ArgumentNullException.ThrowIfNull(read);
```

实际启动与结束示例见 [MessengerPlugin](../../src/Avls.Life.Messenger/MessengerPlugin.cs) 的 Read 与 Finish，以及 [TransitPlugin](../../src/Avls.Life.Transit/TransitPlugin.cs) 的被动会话。一个插件只组合一个时钟。

## 7. 验证矩阵

|反例|测试|
|---|---|
|少一刻度不得已读或发薪|LifeTests.NoticeReadThenAnswer、EarnedNotPromised|
|零点参与、失能超时|LifeTests.RestRequiresARealInterval、InterruptedStudyCannotGrantSkill|
|被动出发不代表到达|LifeTests.LocationHasOneOwner|
|资源提前失效、关门或重新开放|PublicObjectTests.AvailabilityEndsBeforeDelivery|
|在分配本身的那个刻度失效|PublicObjectTests.ExpiryAtTheAllocationBoundary|

## 8. 演进

2026-12-29 以提供者组合对象形式引入，沿用既有 Activity 1.0 契约，不改动分配、反馈窗口和核对实现。
