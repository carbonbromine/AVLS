# 第十二版接入手册 · 可替换世界与连续身体

先读[职责边界](../architecture/mind_habitat.md)，再看[实测记录和观察方法](mind_habitat_report.md)。功能阶段是第十六阶段，文件协议是第十二版。第十四版同时装配[经济与物件交互](mind_economy.md)。第十五版加入[班次与车次](mind_roster.md)，要求有 `Economy`。无班表且不含 `Economy` 的环境表仍然走第十二版。

## 1. 运行一段生活

在仓库根目录用 .NET 9 构建。默认使用离线探针，适合验证时间、授权和结算。新文件路径必须尚未存在。

```bash
dotnet build Avls.sln -c Release -warnaserror
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --habitat --rounds 12 --minutes 180
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --environment samples/Avls.MindLab/Environments/highland.json --minutes 1440 --rounds 2 --record hill-first.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --resume hill-first.json --away 2 15 --rounds 3 --record hill-wake.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay hill-wake.json
```

若已在父进程中设置 `DEEPSEEK_API_KEY`，可在新运行中加 `--live` 同时启用角色和独立解释模型。所选角色人设与其可感知内容将经项目适配器发送至官方服务，并产生 API 用量。请用模拟数据。示例只读进程变量，不会把凭据写入配置、档案或命令。可选 `--thinking` 产生的原生思考续接数据仅可保存为忽略的 `.local.json`，不能公开。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --live --environment samples/Avls.MindLab/Environments/highland.json --minutes 180 --rounds 8 --record hill-online.json
```

## 2. 宿主如何接入

```mermaid
flowchart LR
  H["Habitat"] --> W["WorldPlugin"]
  C["BodySeed"] --> B["BodyPlugin"]
  L["Link 数组"] --> T["TransitPlugin"]
  W --> P["感知端口和动作声明"]
  B --> P
  T --> P
  P --> A["LifeAssembly.Build"]
  A --> S["启动与首次定向"]
  S --> R["MindSession.RunUntilAsync"]
```

下例由 `tools/verify_examples.py` 提取、编译并运行。只有受信宿主能读这些审计入口。新运行若需要换掉默认身体和世界，应传 `environment`，或使用 `--life --habitat`。保留无环境参数的 `Build` 重载行为，以便老宿主和已有记录继续使用旧条件。

```csharp
using Avls.Framework;
using Avls.Life.Body;
using Avls.Life.World;
using Avls.MindLab;

var habitat = new Habitat("yard",
    [new("yard", "庭院", Day: 1), new("room", "屋内")],
    [new("jug", "水罐", "yard", 2, 300, Water: 250, Use: "喝一杯罐里的水", Seconds: 45),
     new("dish", "供餐处", "room", 2, 300, Energy: 320, Use: "在供餐处吃一份饭",
         Seconds: 300, Portable: false, RefillMinutes: 180, Hours: new(7, 20))]);
var context = new LivingEnvironment(habitat, new BodySeed(310, 430, 250),
    [new("yard", "room", "搭车去屋内", 5), new("room", "yard", "搭车去庭院", 5)]);
await using var resident = LifeAssembly.Build(environment: context);
await resident.StartAsync();
await LifeAssembly.OrientAsync(resident);
var audit = resident.Client("director");
var scene = audit.Query(new("world.habitat")).Result.ReadAs<HabitatView>();
var currentBody = audit.Query(new("body.physiology")).Result.ReadAs<BodyView>();
if (scene.Stocks.Length != 2 || currentBody.Capacity.Location != "yard")
    throw new InvalidOperationException("初始位置或批次数量不符。");
```

## 3. 设计另一份环境

从[山地配置](../../samples/Avls.MindLab/Environments/highland.json)开始，或将公开档案中的 `Environment` 对象单独另存。文件上限 65,536 字节，字段名区分大小写，重复、缺少必要字段和未知字段均拒绝。环境是受信宿主的公开模拟数据。背景和说明会进入角色输入，不要放入秘密信息或隐藏谜底。

| 对象 | 范围与语义 |
|---|---|
| `World.Start / Places` | 一至三十二处。地点及批次编号为 1–32 位 ASCII 字母数字。地点保留 `enroute` 和 `bag`。起点必须存在 |
| `Background / Description` | 全局已知背景、当前地点可察觉描述各至多 28 字符，均可省略 |
| `Day / Night / Quiet` | 昼夜冷热各为 −2 至 2，0 表示舒适。是否安静影响恢复。途中冷热为 0，环境嘈杂 |
| `Dawn / Dusk` | 默认 6 点至 18 点为白天，取整数小时，前含后不含 |
| `BagGrams / SurveySeconds` | 载重上限 0–50,000 克。每处首次查看耗时 1–3,600 秒 |
| `Goods` | 至多 12 批。每批 1–100 份，每份 1–50,000 克，`Hidden` 控制是否须亲自查看 |
| `Water / Energy / Use / Seconds` | 单份成分非负且总量至多 450。含成分时摄入短语必填，时长 1–3,600 秒。二者都为零时使用短语留空，仅能搬运 |
| `Portable / LifeMinutes` | 默认可整批带走，每次搬运 30 秒。寿命从世界启用起算，0 不失效。随身变质物仍有重量，清理用时 30 秒 |
| `RefillMinutes / Hours` | 固定来源可设补给间隔和开放时段。0 表示无补给。补给与失效规则互斥。开始、结束整点必须不同，允许跨午夜 |
| `Links` | 有向路线，单起点最多四条。每条 1–1,440 分钟。不会推导反向通路 |
| `Body` | `Water / Energy / Strain` 为 0–1,000，`Pressure` 为 0–999。全部是模拟量 |
| `StartHour / DeliverySeconds` | 初始小时 0–23，来信相对延迟 0–10,800 秒 |

地点名、物品名和摄入说法分别最多 24、20、40 字符。两批物品只要有可能同时出现在手边，名称和非空的摄入说法就必须分别可区分。固定在不同地点的设施可以同名。

角色只能感知已安装的端口。样例用 `LifeAssembly.Resident` 按端口建立需要关联。自定义 `--profile` 只能引用本次装配中的真实来源、主题和机会，不能沿用旧的 `world.surroundings/drink`。物品主题为 `world.item_` 加批次编号，允许的动作键由该批次的实际能力决定。

## 4. 每个动作怎么结算

| 意向 | 真实条件 | 足额后的事实 |
|---|---|---|
| `survey` | 身在尚未仔细查看过的地点 | 仅揭示这里的隐藏批次 |
| `carry / store` | 身在当地，有一只手，载重允许或已经持有 | 批次整体迁移，身体负重随之更新 |
| `consume` | 在手边且未到期，来源开放，清醒可吞咽，有一只手 | 减少一份并进入消化队列，原键只结算一次 |
| `discard` | 变质的可搬运物件在手边，处于实际地点 | 释放相应重量，丢弃量单列 |
| `rest` | 存在疲倦感，清醒且获配短休 | 每段有效时间恢复，十分钟结束，停止时不补发收益 |
| `sleep` | 已经困倦且清醒 | 开始睡眠。成功回执只证明入睡，恢复继续随时间发生 |

所有物品操作都从真实机会开始。收尾时重新验证原地点与到访次数。错过开放期或寿命不扣减。手边物品机会可以在暂时咽不下时存在，Activity 最终会以身体容量为准。角色能通过 DM 重新表达选择。

## 5. 读懂身体量表

`body.check` 保留饮水间隔、连续清醒和剩余睡眠的逻辑刻度。`body.physiology` 增加 `State`、`Capacity`、`Workload` 和 `Resting`。`State` 前六个储备和负担字段除以 `TimeSpan.TicksPerMinute` 即得模拟量，`IngestedWater` 与 `IngestedEnergy` 已经是累计整单位。

下表给出本版虚构参数，调整时同时更新[生理规则](../../src/Avls.Life.Body/Physiology.cs)和边界测试。除法均向下取整，区间实际积分保留不足一分钟的部分。

| 量 | 每逻辑分钟 |
|---|---|
| 负荷 `L` | 已分配注意力点数加每只占用手的 10 点，上限 120。睡眠时取 0 |
| 负重档 `B` | 每满 1,000 克一档，上限 3。睡眠与短休期间取 0 |
| 水分消耗 | 清醒 2 或睡眠 1，加炎热档、`L / 40`、`B` |
| 能量消耗 | 1 加寒冷档、`L / 30`、`B`，总消耗上限 8，避免消化时在分配阈值两侧反复切换 |
| 吸收 | 待吸收的水分最多转入 12，能量最多转入 8。可用储备封顶 1,000，多余成分不产生额外库存 |
| 睡眠压力 | 清醒时增加 `1 + L / 30 + B`。实际短休且无其他负荷时安静恢复 12，嘈杂恢复 6。睡眠安静恢复 3，嘈杂恢复 2 |
| 冷热负担 | 不舒适时按冷热档的绝对值增加，舒适时每分钟恢复 4 |

待吸收总量超过 450 时关闭吞咽，降回 450 后重开。水分低于 200、能量低于 180、睡眠压力达到 650 和 850、冷热负担达到 120 和 300 都会削减容量。每满一千克负重额外削减 5 点，最多 20 点。清醒时保留下限 20 点以支持基本动作。少于 50 点最多兼顾两项。睡眠时主动能力与注意宽度为零。

压力达到 240 可短休，达到 480 可主动入睡，达到 1,000 进入非自主睡眠。睡眠持续刻度为入睡时压力刻度除以 3，哪怕中途气温改变也不会提前兑现整段恢复。

## 6. 观察和证据

`world.inspect` 提供唯一当前位置以及兼容旧档的地点列表。第十二版勿从旧 `Sites.Water` 读库存，真实批次在 `world.habitat`。每段的 `Moment` 是决定时的注意快照，`Run.Events` 包含意向和实际交接，`World / Habitat / Body / Physiology` 是段末的事实。

`actor` 只有 `lc.mind.observe` 和 `lc.dm.intend`。接入语义服务时用 `semantic: true`，由项目现有的角色与独立解释服务衔接。禁止把审计快照、隐藏地图和世界配置完整注入角色模板。用户可从[当前角色手册](mind_subjective.md)查看代理接入方式。

## 7. 回放和失败处理

- 第十二版 `--minutes` 支持 1–1,440 分钟，早期版本仍为 1–180。它是时限，每次 1–12 轮，累计最多 48 轮，先达到限制即停止。`--away` 在两次独立决定之间推进指定小时，不能跳过在办交接。
- `--resume` 继承环境、人设和历史，先从空实例核对全部前缀。原档必须停在轮数上限且有下一次思考或复核。真实档续跑仍需 `--live`，离线 `--replay` 不需要密钥。
- 若离开后到时限都不能再次决定，`End` 保存无新决定的世界和身体，`Parts` 只记录真正发生的决定。此类档案仅供重演。
- `--subjective` 显式创建第十一版，`--recorded` 创建第十版。第十二版通过环境表设置初始身体和来信，旧版的 `--start` 不能混入。

## 8. 验收

```bash
dotnet test tests/Avls.Life.Mind.Tests -c Release --no-build --filter "FullyQualifiedName~Habitat|FullyQualifiedName~Physiology"
python -B -X utf8 tools/verify_habitat.py
python -B -X utf8 tools/verify_examples.py
```

第一组检查物理边界和能力。第二组从头重演存档并独立核对份数、重量、可达性、摄入、吸收速度上界、身体容量和计量，还会尝试篡改前缀，并检查最小和最大规模的环境表。第三组编译运行手册中的接入代码。无需访问互联网或提供模型密钥。
