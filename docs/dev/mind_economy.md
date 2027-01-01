# 第十七阶段接入手册 · 经济与物件交互

[架构与提交边界](../architecture/mind_economy.md) · [实测和局限](mind_economy_report.md) · [工作与练习](mind_commerce.md) · [生活环境与身体](mind_habitat.md)

## 1. 首次试跑

在仓库根目录用 .NET 9 构建。第一条运行使用内置[旧街环境](../../samples/Avls.MindLab/Environments/market.json)。第二条用[创意园](../../samples/Avls.MindLab/Environments/workshop.json)和[外部职位表](../../samples/Avls.MindLab/Environments/workshop-jobs.json)替换初始条件。以下命令均可离线运行。记录路径须尚不存在。

```bash
dotnet build Avls.sln -c Release -warnaserror
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --market --minutes 300 --rounds 12
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --environment samples/Avls.MindLab/Environments/workshop.json --jobs samples/Avls.MindLab/Environments/workshop-jobs.json --minutes 300 --rounds 12 --record studio-first.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay studio-first.json
```

离线探针用来验证运行路径。希望观察 LLM 自主行为时，使用已在本地安全配置 `DEEPSEEK_API_KEY` 的进程。`--live` 发往官方接口并消耗额度。请勿把凭据放进环境表、角色描述、命令参数或记录。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --live --environment samples/Avls.MindLab/Environments/harbor.json --minutes 300 --rounds 12 --record port-first.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --live --resume port-first.json --rounds 12 --record port-more.json
```

## 2. 宿主装配

```mermaid
flowchart LR
    E[环境与职位表] --> L[LifeAssembly]
    L --> W[World 价格和工具]
    L --> T[Transit 票价]
    W -->|价表| C[Commerce]
    T -->|价表| C
    C -->|岗位与个人收支| M[Mind]
    L --> A[Activity 实际动作]
    A --> W
    A --> T
    A --> C
```

`LifeAssembly.Build()` 保留原有的基础装配。传入 `environment` 启用连续身体和新世界。下面把一家商店放进只有一个地点的新环境。示例会由 `tools/verify_examples.py` 提取、编译并执行。

```csharp
using Avls.Framework;
using Avls.Life.Commerce;
using Avls.Life.Payments;
using Avls.Life.World;
using Avls.MindLab;

var pen = new Goods("supply", "旧手写板", "room", 1, 520,
    Price: new Price("drawing", "旧货行", 350), PickupSeconds: 25, Tool: "绘图板");
var place = new Habitat("room", [new Place("room", "工作间")], [pen], BagGrams: 800);
var setup = new LivingEnvironment(place, new(610, 500, 100), [],
    Economy: new EconomySeed(0, EmployerFen: 2000, WalletSeconds: 15));
Job[] jobs =
[
    new("basic", "文字整理", "整理", 0, 2, 4, 400),
    new("art", "封面绘制", "绘画", 1, 3, 6, 1100, RequiredTool: "绘图板")
];
await using var demo = LifeAssembly.Build(environment: setup, jobs: jobs);
await demo.StartAsync();
await LifeAssembly.OrientAsync(demo);
var supervisor = demo.Client("director");
var account = supervisor.Query(new("commerce.audit")).Result.ReadAs<Accounts>();
var stock = supervisor.Query(new("world.habitat")).Result.ReadAs<HabitatView>().Stocks.Single();
if (account.Balance != 0 || account.Treasury != 2000 || account.Market?.Spent != 0 ||
    stock.Left != 0 || stock.Shelf != new Shelf(1, 0, 0))
    throw new InvalidOperationException("初始货物和资金归属错误。");
```

这里的 `director` 仅用于装配后的核查。给模拟 AI 的客户端仍然只有 `lc.mind.observe` 与 `lc.dm.intend`。不要把账户、完整目录、审计快照或内部编号塞进角色上下文。

## 3. 环境和报价

|位置|含义与边界|
|---|---|
|`Economy.OpeningFen`|期初个人余额，非负整数分。与雇主预算之和不得超过有符号 64 位整数上限|
|`Economy.EmployerFen`|雇主初始可支付预算，省略时为 10,000 分。工资耗尽后只撤回付不起的岗位|
|`Economy.WalletSeconds`|可选手机查账。1–3,600 秒，省略时不安装主动查账。已发生的交易仍有个人通知|
|`Price` 或 `Fare`|`Code` 是全场唯一的 1–32 位 ASCII 字母数字编号。`Seller` 为 1–12 个字母或数字，可用汉字。同名商家按名称归集。`Fen` 为 1–10,000,000 分，免费时整个字段省略|
|`Goods.Price`|可携带时按份购买。不可携带时为现场使用一次的定价，须有可摄入成分，`Use` 最长 28 字|
|`Goods.PickupSeconds`|仅限定价且可携带的物件，1–3,600 秒，默认 30 秒。使用耗时继续由 `Seconds` 表示|
|`Goods.Tool` 与 `Job.RequiredTool`|1–8 个字母或数字，可用汉字。按类别精确匹配，不猜测显示名。工具必须可携带、不能食用、不设失效期|
|`Links[].Fare`|同一起点可给同一目的地设置一条免费和多条付费线路。每起点至多四条，带票价的完整时刻表不超过 160 字|

经营时段前含后不含，可跨午夜。过期规则适用于整批物品，按世界启用时刻计时。不能同时设置定时补货和整批失效。商户售出的物件能在闭店后继续使用。可购买至同批携带 100 份，仍受背包总重量限制。放下该批后须亲自取回才可往非空批次追加。普通物资和隐藏物品继续遵循[原有约束](mind_habitat.md)。

## 4. 工资、工具和选择

职位表为一至两个同时展示的 `Job`。相同技能共用熟练度，零至三级。`StudyMinutes` 和 `WorkMinutes` 分别为提升一级和达到最低等级时完成一单的有效分钟数。超过门槛每级节省一分钟，至少一分钟。`EstimatedPayFen` 用于可选的公告预估，工资取 `PayFen`。

工具取自 World 的真实携带事实。可购买，也可以从已经能够合法带走的普通物品取得。未售货物、放在别处的设备和同名异类物件都不能满足岗位条件。练习本身不要求工具。当前支持可重复使用的工具，每单完成后仍在原处。

`ProjectSpec.DiscloseTerms` 控制是否事前说明个人项目不计酬。第十四版的内置个人项目默认开启，外部 `--projects` 可逐项指定。个人事项的完成记录只归 Projects，任何目标、记忆或模型自述都没有发薪权限。

## 5. 对接另一个收费提供者

1. 引用 [Payments](../../src/Avls.Life.Payments/PaymentPort.cs)。为真实业务定义固定 `Price`，初始化 `PaymentPort`，在插件声明中调用其 `Register`。
2. 宿主把 `Prices` 和实际插件名作为 `PriceBook` 登记在 `MarketSetup.Books`。同一来源只登记一次。新装配使用 `commerce.Desk` 和 `CommercePlugin.ReceiptPort`，不要手填历史版的计量名。使用手机查账时另装 `WalletPlugin`。
3. 通过已授权的 Mind 主题发布带真实单价的自然做法。每项报价绑定内部不可混用的目标，在 DM 注册可解释的能力，并在 Activity 绑定所需资源。没有模型可调用的支付动作。
4. 以当前真实项目和 Activity 原键调用 `Check`。足额后开始业务会话，交付前复核。所有可能的业务拒绝都要在 `Deliver` 前处理。随后把扣款和具体履约效果放在同一次事务内。
5. 在 `ValidateTransition` 用 `Change` 对照业务证据，证明交付的确发生。只写了凭据却没有物理变化时必须回滚。参考 [World 具体实现](../../src/Avls.Life.World/Retail.cs)和[故障注入测试](../../tests/Avls.Life.Mind.Tests/PaymentTests.cs)。

当前端口面向单个前台成交。付款操作可以中断，不支持搁置后跨过更新的消费键再扣款。工作和个人项目仍可按原会话保留进度。

## 6. 核对行动与后果

|记录位置|核查方法|
|---|---|
|`Run.Events`|`Decision.Intention` 是原话，`Latest.Stage` 是实际交接。`Proposed` 等待确认，`Unsupported` 没有当前做法，`Blocked` 未获所需能力，`Declined` 需继续查看拒绝原因|
|`Economy.Recent`|最近十六笔工资。用 `OperationKey` 连接原工作，核对 `Job`、`Fen` 和实际完成时刻 `At`|
|`Economy.Market.Recent`|最近十六笔交易或拒付，每笔对应一份 `PaymentReceipt`。`Price.Fen` 是原报价，只有 `Paid=true` 才是实付，`BalanceAfter` 是当笔处理后的余额|
|`Economy.Market.Merchants`|各收款方累计营业收入，合计等于 `Spent`。拒付不增加金额|
|`Habitat.Stocks`|定价时 `Shelf.Remaining` 才是店内可售库存，`Left` 是已交付还可用的份数。`Used` 只统计实际使用|
|`Physiology`|检查 `IngestedWater` 和 `IngestedEnergy` 是否增加，再看待吸收区、储备与可用注意力。储备变化还包括同时发生的自然消耗|

这些字段属于核查记录。发薪和消费分开计数，不能用一段时间的净余额变化充当工资。第十四版消费刷新收支，不给职位换版。搁置期间同一工作的条件仍有效时，原投入和截止时间不变。

## 7. 重演与兼容

- `--life --market` 使用第十四版经济环境。第十三版保留本阶段首次实测时的联合公告，重演它也会重复旧版的进度撤回现象。当前默认的第十五版见[到岗工作和通勤](mind_roster.md)。
- `--life --habitat` 或不含 `Economy` 且没有到岗或班车的 `--environment` 使用第十二版。第十一版用 `--subjective`。环境中出现收费项目却不给钱包和预算配置时拒绝启动。
- 新环境时长 1–1,440 分钟。每次增加 1–12 轮，累计至多 48 轮。续跑须从轮数上限结束的同一来源记录开始。应用从头验证每段历史，校验通过后才请求下一轮。它不会直接载入一份修改过的账本。
- 原始记录保留版本、起始条件、角色、职位、项目、请求计量和分段结果。`--replay` 不需要联网。改动环境、资格、物资、账本或行动证据后不能再冒充原来的运行。

## 8. 验收入口

```bash
dotnet test tests/Avls.Life.Mind.Tests -c Release --filter "FullyQualifiedName~EconomyTests|FullyQualifiedName~MarketTests|FullyQualifiedName~EquipmentTests|FullyQualifiedName~PaymentTests"
python -B -X utf8 tools/verify_economy.py
python -B -X utf8 tools/verify_habitat.py
python -B -X utf8 tools/verify_examples.py
```

独立核账从期初账户、原价表和行动时间重新计算，逐段核对库存、负重、摄入和执行能力，另由真实宿主从空状态重演。负例会伪造金额、原键、收款方、货架和交付时刻，检查重演及续跑能否拒绝。实测记录用于举证，不向下一次模型采样规定行动顺序。
