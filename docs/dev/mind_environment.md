# 基础身体、空间和交通接入手册

本页描述前十一版的兼容装配和沿用的交通协议。第十二版起使用[可替换世界与连续身体](mind_habitat.md)。新世界不开放旧版即时饮水入口。

## 1. 依赖与边界

```mermaid
flowchart LR
  TransitPlugin -->|depart / arrive| WorldPlugin
  WorldPlugin -->|locate / hydrate| BodyPlugin
  BodyPlugin -->|读取 here| WorldPlugin
  BodyPlugin -->|rebalance| ActivityPlugin
  BodyPlugin -->|意识宽度与感受| MindPlugin
  WorldPlugin -->|可见物件| MindPlugin
  TransitPlugin -->|本地路线| MindPlugin
```

三个独立程序集不互相引用，使用显式名称、结构契约和状态读权合作。世界权威位置、身体容量、交通行程各有一个写入者。

## 2. 状态字典

|提供者|真值|允许交付|
|---|---|---|
|body|Vitals 的 Dry、AwakeTime、SleepLeft 按刻度保存。Capacity 是从身体与真实位置得到的投影。|主观感受、可主动短休的机会、注意宽度。`feeling` 附带不适程度和可感知的 `tired` 档位。只有感到疲惫为 1，其余为 0。|
|world|Site 名单、here、destination、饮水份数。最多 32 个地点。在途值 enroute 不能作为静态地点。|本地名称、有无可喝的水、绑定地点的做法。|
|transit|Link 有向边与原行程目标。一个起点至多四条外出边。|本地可见线路和预计分钟数，途中撤回路线。|

## 3. 时间与原子性

[个人倾向](mind_motivation.md)启用时，身体只表达已经能感受到的不适。重度口渴、疲劳、轻度口渴依次对应 `Tone` 为 −95、−70 和 −55，取第一个满足的档位，其余为零。Mind 决定主观影响与关注顺序。身体仍独占吞咽、清醒和容量的判定。

1. 口渴在 45 和 90 分钟切段，后者使容量减少 40。清醒累计 120 分钟后疲劳使容量减少 35，达到 240 分钟后进入 30 分钟的非自主睡眠。平时容量 100，严重受限时注意宽度降为二，失去意识时为零。数值是简化模拟参数，不代表真实人体规律。
2. 自主短休需要十分钟正式会话，完成后减少九十分钟累计疲劳。喝水要求清醒、能吞咽、获得一只手，真实位置和库存均须满足。世界扣减与身体补水同根成功。每个根末重新计算容量，位置偏离或库存增加均阻止发布。
3. 交通受理先建立被动会话再登记离开，原地的水同时失效。出发后经过线路规定的时间，世界确认原目的地才落位。容量位置与当地感知同步更新。时间推进可任意切段，状态按左端点积分。
4. 所有运行数据在各自状态内，配置在构造时复制。空间读取为 O(地点数)，路线选择为 O(边数)。没有全局逐秒轮询。

## 4. 入口和结果

|接口|行为|
|---|---|
|`body.feel`、`world.look`、`transit.orient`|director 仅首次初始化。重复调用不刷新机会。|
|`body.check`、`world.inspect`|director 审计实际状态，actor 无权查询。|
|`world.drink`|Activity 调用。成功 Drank，位置不符或无库存 Gone。|
|`body.rest`|Activity 调用。尚未疲劳时拒绝，完成前不扣疲劳。|
|`transit.ride`|Activity 调用，目标须为本地有向边。Started 只表示已经受理。|
|`world.depart/arrive`|仅 transit 可调用。开始检查起点，终结核对原目的地，失配阻止发布。|
|`body.locate/hydrate`|仅 world 可调用，同根更新投影。|

## 5. 隔离审查

若配置[疲惫目标](mind_value.md)，方向为从 1 降到 0。短休预估减少一档，完成后身体重新计算，可能仍然疲惫。只有本次休息结算附带个人变动，时间推进导致的自动恢复只更新现值。内部计时和容量不交给模型。

[BodyPlugin](../../src/Avls.Life.Body/BodyPlugin.cs) 不维护地点和库存。[WorldPlugin](../../src/Avls.Life.World/WorldPlugin.cs) 不决定清醒和行程耗时。[TransitPlugin](../../src/Avls.Life.Transit/TransitPlugin.cs) 只读世界的位置与地点编号清单，无权读取各地库存。带班车的环境会额外装配 [Station](../../src/Avls.Life.Transit/StationPlugin.cs)，它只读本站开放时间。到岗工作只向经济插件提供已登记场地的在场事实。详见[第十八阶段手册](mind_roster.md)。配置无有效地点、非法路线或负库存时装配失败。

## 6. 最小可运行示例

```csharp
await using var environment = Avls.MindLab.LifeAssembly.Build(dryMinutes: 90, water: 1);
await environment.StartAsync();
await Avls.MindLab.LifeAssembly.OrientAsync(environment);
var dry = environment.Client("director").Query(new("body.check"));
if (dry.Result.ReadAs<Avls.Life.Body.Vitals>().Dry != TimeSpan.FromMinutes(90).Ticks)
    throw new InvalidOperationException("初始身体状态失配。");
```

## 7. 验证矩阵

|行为|测试|
|---|---|
|位置、在途、实际消耗、手和身体|LifeTests.LocationHasOneOwner、WaterAndCapacity|
|失能、中断、休息与再决定|LifeTests.RestRequiresARealInterval、InterruptedStudyCannotGrantSkill、BlockedStartDoesNotTrapTheOnlyDecision|
|独立切段与长时间运行|LifeTests.PartitionIndependentAndOffline、EightDaysWithoutDecisions|

## 8. 演进与范围

启用[途中感知](mind_interruption.md)后，短休允许本人放弃，尚未休息完毕不会得到恢复。饮水即时生效，受理后的班车由提供者继续推进。被动途中可以注意新情况，不能用主动中断撤销行程。

2026-12-29 初版只实现饮水、清醒疲劳、主动短休、有限物件与固定耗时免费班车。后续扩展身体子系统、物件容器、空间可见性、售票、换乘与拥堵时，仍由各自所有者提供新投影与业务核验。
