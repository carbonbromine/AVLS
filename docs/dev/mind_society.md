# 第二十阶段开发手册 · 让居民自主认识、协商和履约

第一次接入先运行[纸坊院](../evidence/mind/society/yard.json)，再打开[三人记录](../evidence/mind/society/fair.json)。两份记录由同一套插件生成。关于状态归属、期限和隐私，见[架构说明](../architecture/mind_society.md)。实验计量和局限见[验收报告](mind_society_report.md)。

## 1. 先看谁能做决定

```mermaid
sequenceDiagram
    participant A as 甲的模型
    participant M as 甲的 Mind
    participant D as 甲的 DM
    participant S as 甲的 Activity 与 Social
    participant E as Encounters
    participant B as 乙的 Social 与 Mind
    M->>A: 自己看见的外观、消息和当下机会
    A->>D: 本人原话和当下打算
    D-->>M: 语义转述需要再次核对
    M-->>A: 展示具体做法、对象和原话
    A->>D: 确认或重新选择
    D->>S: 仅为本次有效机会提交活动
    S->>E: 实际用时结束后交出尝试
    E->>E: 复核现场、版本、期限与双方条件
    E-->>S: 真实终态
    E-->>B: 只投递涉及乙的事实
    Note over B: 本人另行决定是否回应或改变看法
```

模型入口仅有 `lc.mind.observe` 与 `lc.dm.intend`。组内的受信驱动能查验本人的联系人、印象和账户。共享观察者能核验配对、预留和回执。不要把受信查询、诊断输出或其他居民的回放片段塞进角色历史。

## 2. 装配并核对初见

下面是完整的离线装配检查。在仓库根目录运行 [verify_examples.py](../../tools/verify_examples.py) 会编译并执行本节。例子只读受信快照，用来区分初见和已经认识。

```csharp
using Avls.Framework;
using Avls.Life.Society;
using Avls.MindLab;

var path = "samples/Avls.MindLab/Environments/society-yard.json";
var community = System.Text.Json.JsonSerializer.Deserialize<Community>(File.ReadAllText(path))
    ?? throw new InvalidDataException("缺少配置。");
await using var scene = LifeAssembly.BuildCommunity(community);
await scene.StartAsync();
await LifeAssembly.OrientCommunityAsync(scene);
var audit = scene.Client("observer").Query(new("encounters.audit")).Result.ReadAs<EncounterView>();
var meeting = audit.Pairs.Single();
if (meeting.Session == 0 || meeting.ToldA || meeting.ToldB || meeting.Offer is not null)
    throw new InvalidOperationException("初见时不应已有介绍或提案。");
foreach (var member in scene.ModelScopes)
{
    var own = scene.Client(member.Member("director"));
    var stranger = own.Query(new("social.contacts")).Result.ReadAs<Contact[]>().Single();
    if (!stranger.Here || stranger.Named || stranger.Recent.Length > 0)
        throw new InvalidOperationException("陌生人带入了未获得的信息。");
    Console.WriteLine(stranger.Name);
}
```

接下来使用[共同世界驱动](mind_community.md#2-在一个应用中装配)。每人一个 `MindSession`、角色服务和解释服务，向 `MindSession.RunTogetherAsync` 传入全部会话。面向真实服务的实现见 [ResidentChannel](../../samples/Avls.MindLab/CommunityRecord.cs)。只负责说话的 `ICharacter` 可以行动。需要主动留个人印象时使用 `IPlanningCharacter` 和 `AgendaEdit.Judgment`。

## 3. 只配置世界的初始条件

从 [society-yard.json](../../samples/Avls.MindLab/Environments/society-yard.json) 复制配置，替换人设、地点、物品、工作和委托即可。`Community.Society` 缺省时保留第十九阶段的匿名共同世界。

| 字段 | 含义与检查 |
|---|---|
| `People` | 2 至 8 位独立居民。每人一个作用域。人设加介绍用名后不超过 240 字符 |
| `Society.Faces` | 每人一项，`Member` 对应 `People.Id`。`Appearance` 最长 12，`Name` 最长 6，使用互异的字母、汉字或数字 |
| `Society.Orders` | 0 至 6 种双人委托。每种需给定唯一编号、名称、有效地点、每人所需秒数、总报酬和有限件数 |
| `OfferSeconds` | 每版提案的有效期，默认 300 秒。还价产生新版本和新有效期 |
| `WorkSeconds` | 双方接单后的交付期限，默认 1200 秒。期限须长于个人工时，两个期限均限定在 30 至 86400 秒 |
| `People[].OpeningBag` | 可省略。每条 `Id` 和 `Units` 指向一个有价可携的有限批次。期初分配不收费，扣除公共库存并计入个人负重 |
| `OpeningFen`、`EmployerFen`、`RewardFen` | 全部按分配置。私人收付、雇主工资与共同委托分别核算。委托每件至少 2 分，至多 10000000 分 |

[渡口环境](../../samples/Avls.MindLab/Environments/society-ferry.json) 用期初持有表示已有货物。[旧货集](../../samples/Avls.MindLab/Environments/society-fair.json) 从店铺有限库存开始。提供自定义 `Perception` 时保留使用方的需求连接。省略时样本装配会为默认的社交需要加入个人感知线路。

## 4. 让角色用自然语言表达

观察里出现的做法随所在地点、对方、库存及当前提案变化。用 `MindPrompts.Social` 注入表达说明。DM 的独立解释模型只取动作部分、是否存在正文、可见短语和必要的澄清线索。受信适配层把本人原话绑定到该次动作。

| 做法 | 本人提供的内容 | 提交结果 |
|---|---|---|
| 交谈、自我介绍 | 最多 96 字符的一句话 | 用时结束且仍连续共处，才把原话交给对方 |
| 报价、求购、还价、改分成 | 引语里只写一个正数，单位元，至多两位小数 | 发布一版提案。改分成时填自己想拿的数额 |
| 邀请、接受、谢绝、撤回、退出 | 可以另带一段本人原话 | 在线带附言时需再核对，附言不能变更已有条件 |
| 合作出力 | 选择当前承诺对应的工作 | 记录这一个人的有效投入 |
| 再考虑 | 本人选择翻看其他机会 | 花 3 秒更换当前对象的选项页 |

普通聊天中谈价不会扣款。`QuantityInput` 声明单位、精度和以最小单位计的上限。输入含两种可能金额、指数、负数或超出精度时，DM 让角色重新报数，提供者还会再次校验。重述工具将动作和原话分栏，金额放入 `words`。语言模型不能替另一方同意。

## 5. 更新对人的认识

每人每条个人线路固定对应一位居民。陌生时只出现外观，收到介绍后用其称呼。印象跟着线路走，换称呼不会拆出第二个人。

普通窗口出现可评价对象时，`arrange` 可附一个 `impression`。`about` 必须匹配当轮提示。`view` 是本人至多 72 字符的看法。`trust` 与 `warmth` 各自选择增加、不变或降低。可整项省略。工具提案需和最终的本人表态一起成功消费才生效。确认、重述、行动中复核不开放这项输入。

要检查一次变化，先在 `People[].Opinions[].Recent` 找 `Number`，再到同一人的 `Contacts[].Recent` 和当时的 `Decision.Experience` 核对依据。若近窗已滚出该条，回到较早的批次。按同一序号核对 `Encounters.Recent` 的发生时刻与方向。不要拿另一人的意见代替证据。

## 6. 运行、重放与续接

需要 .NET 9 和 Python 3。以下命令在仓库根目录执行，无需密钥。

```powershell
dotnet build Avls.sln -c Release -warnaserror
dotnet test tests/Avls.Life.Mind.Tests -c Release --no-build --filter "FullyQualifiedName~Society"
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --community --replay docs/evidence/mind/society/fair.json --reverse
python -B -X utf8 tools/verify_society.py
python -B -X utf8 tools/verify_community_long.py --society --minutes 60
```

真实实验需要给运行进程提供 `DEEPSEEK_API_KEY`，会消耗服务额度。使用新的输出文件名保留原始记录。

```powershell
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --community --live --settings samples/Avls.MindLab/Environments/society-yard.json --minutes 60 --batches 12 --record yard-first.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --community --live --resume yard-first.json --batches 12 --record yard-next.json
```

`--minutes` 是从起点算的时间上限，范围 1 至 1440。`--batches` 一次 1 至 12 批，整档最多 96 批，每批可能有多人表态。到达时间上限后结束。`--resume` 不允许换环境、改时间或覆盖记录。加载前缀上限为 24 MiB。服务失败时若有新的完整批次会保存 `.prefix.json`。先验证完整前缀，再使用在线服务。未完成批次已经产生的请求另行核算。

## 7. 增加一种共同活动

1. 先确定双方各自可知道的事实，以及各自需要明确做出的动作。把私有库存、资格和钱留在对应提供者。
2. 在 [Opportunities](../../src/Avls.Life.Society/Opportunities.cs) 里投影本人的机会和条款，给每项机会稳定的动作语义、对象和有效版本。新动作需要在装配时显式注册权限、DM 路由和 Activity 资源。
3. 在 [Negotiation](../../src/Avls.Life.Society/Negotiation.cs) 核对连续在场、提案者、受领者、投入及版本。竞争必须在公共协调边界处理。让每人可以拒绝或根本不答。
4. 给提交前、提交后、同刻冲突和超时各写一项反例。现金或实物变化要在各自账本与公共核验中配对。原话只能在明确的接收方投影中出现。
5. 补大小时步与逆序装配验证。改变模型输入或回放结构时，检验既有存档，无法重现的旧记录须有明确的版本边界。

## 8. 复核行为和限制

- [独立核验器](../../tools/verify_society.py) 核对每个实际回执、原话、金额和印象，再按两种装配顺序重新运行模型记录。需要单独检查资源竞争时运行 [第十九阶段脚本](../../tools/verify_community.py)。
- 读取一位居民的余额用 `commerce.audit`，读实际物权和负重用 `world.habitat`，查看刚才的个人经历用 `social.contacts`，看私人印象用 `lc.mind.opinions`。这些读取仅供受信调试者使用。
- 协议 18 装配社会插件。协议 16 和 17 对应原有匿名世界。共同记录含模拟人物的交流、主观评价和服务计量，应按实验资料管理。
- 本期交易单位为一份物品，合作单位为两人一件。跨地传话、多人合约、借租和欠款没有可执行凭证。外部 IM 仍按收件、主动阅读和回复流程工作。
