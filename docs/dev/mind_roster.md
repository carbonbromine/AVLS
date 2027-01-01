# 第十八阶段接入手册 · 到岗工作与通勤

[分层与时间语义](../architecture/mind_roster.md) · [实测与复核](mind_roster_report.md) · [经济与工具](mind_economy.md) · [参与时钟](mind_participation.md)

多个居民同时应聘时，岗位、已付班额和雇主资金由[共同世界](mind_community.md)统一维护。本文的单人入口和第十五版录制继续保留。

## 1. 运行与版本

仓库根目录需要 .NET 9。`--life` 现在默认加载[生活区](../../samples/Avls.MindLab/Environments/district.json)和[职位表](../../samples/Avls.MindLab/Environments/district-jobs.json)。下列命令全部离线。

```bash
dotnet build Avls.sln -c Release -warnaserror
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --minutes 240 --rounds 12
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay docs/evidence/mind/roster/day.json
python -B -X utf8 tools/verify_roster.py
```

| 新建参数 | 记录协议 | 装配 |
|---|---|---|
| `--life` | 15 | 默认生活区和两类岗位 |
| `--life --environment 文件 --jobs 文件` | 按内容 | 岗位有 `Shift` 或线路有 `Service` 时启用 15，要求提供 `Economy` |
| `--life --market` | 14 | 旧街集市，钱包收支独立发布 |
| `--life --habitat` | 12 | 连续身体与无经济的原始小镇 |
| `--life --subjective` | 11 | 主观判断实验 |

自定义环境若不传 `--jobs`，宿主使用 `LifeAssembly.DefaultJobs`。不含班表的外部环境根据是否含 `Economy` 分别使用第十四或十二版。`--market` 不能叠加外部环境或到岗职位。回放和续跑从档案还原其原始装配，包括第十三版的旧联合公告。

## 2. 接入插件

```mermaid
flowchart LR
    E[环境表和职位表] --> L[LifeAssembly]
    L --> W[World]
    L --> C[Commerce]
    L --> T[Transit]
    W -->|在场和工具| C
    T -->|本站登乘窗口| S[Station]
    C -->|岗位公告| M[Mind]
    T -->|本地线路| M
    M --> P[角色]
    P --> D[DM]
    D --> A[Activity]
    A --> S
    A --> T
    A --> C
```

下面在内置环境中更换岗位。校验只读宿主查询，业务行为仍须由角色决定。手册检查程序会编译并执行这个例子。

```csharp
using Avls.Framework;
using Avls.Life.Commerce;
using Avls.Life.Transit;
using Avls.MindLab;

var neighborhood = LivingEnvironment.District;
Job[] roster =
[
    new("print", "排印", "排版", 1, 4, 12, 1850,
        Shift: new WorkShift("press", 480, 555, 2, PostLastStart: true)),
    new("notes", "校稿", "校对", 0, 3, 8, 450)
];
await using var app = LifeAssembly.Build(environment: neighborhood, jobs: roster);
await app.StartAsync();
await LifeAssembly.OrientAsync(app);
var host = app.Client("director");
var pay = host.Query(new("commerce.audit")).Result.ReadAs<Accounts>();
var trip = host.Query(new("transit.audit")).Result.ReadAs<TransitView>();
if (pay.Roster is not [{ Job: "print", Total: 0, Last: null }] ||
    pay.Balance != neighborhood.Economy!.OpeningFen || trip.Latest is not null)
    throw new InvalidOperationException("装配不能自动开工、发薪或代购车票。");
```

`LifeAssembly.Build()` 无参用法和命令行的默认环境各自独立。想在代码里复现默认环境，需要同时传入 `LivingEnvironment.District` 和 `LivingEnvironment.DistrictJobs`。班表使用模拟世界的当地时间，不读机器的日期和时区。

## 3. 增加一个现场岗位

```json
{
  "Id": "sort", "Title": "分拣", "Skill": "理货", "Minimum": 1,
  "StudyMinutes": 4, "WorkMinutes": 15, "PayFen": 2450,
  "Shift": { "Site": "hall", "Opens": 420, "Closes": 520, "Limit": 1, "PostLastStart": true }
}
```

把对象放进职位数组。每次可装一至两个职位，编号和标题分别唯一。`Site` 引用世界已有地点。未配置 `Shift` 时仍走远程工作。`Opens`、`Closes` 是自午夜起的分钟数，范围 0 至 1439。结束早于开始表示跨夜，二者相等无效，窗口至少容纳一份基础工作。

`Limit` 默认 1，最大 100。`PayFen` 以分计。可选 `EstimatedPayFen` 只影响事前报价。`RequiredTool` 仍要求本人确实随身携带对应工具。相同技能共用等级，练习不发薪，超过最低门槛后每级省一分钟，至少一分钟。`PostLastStart` 仅在公告中补充当前工时推算的最晚开工时间，默认关闭。多岗位公告总长度上限为 160 字符，按可能出现的最长内容预检。

## 4. 增加一条定时线路

```json
{
  "Origin": "dock", "Destination": "hall", "Phrase": "乘快船去南岸水产市场", "Minutes": 7,
  "Fare": { "Code": "ferry", "Seller": "江上客运", "Fen": 300 },
  "Service": { "Minutes": [429, 449, 469], "BoardingMinutes": 5, "PostArrival": true }
}
```

把对象放进环境的 `Links` 数组。外层 `Minutes` 表示路程，`Service.Minutes` 是每日发车时刻，最多 24 班。装配时复制并排序，含跨夜的相邻两班不得重复或重叠。`BoardingMinutes` 默认 3，可设 1 至 60，和路程合计不超过一天。`PostArrival` 默认关闭，开启后同一张公告列出登乘、出发和抵达。`Fare` 留空表示免费，`Service` 留空表示随到随走。单向线路要另配回程。

07:29 发车，提前五分钟开放。07:24:00 至 07:29:00 之前可以选择登乘。07:24:04 上船，支付一次并离开原点。若路程七分钟，07:36 才能到岗。候车完成、没有钱、错过发车或撤销决定均不会自动换到另一条路。

## 5. 读懂权限与进度

| 行动 | 责任方 | 条件 |
|---|---|---|
| `waitride` | Station | 清醒、5 点注意力，允许中断。等待不会预扣票款 |
| `ride` | Transit | 登乘时清醒、10 点注意力，随后为被动行程 |
| `attend` | Commerce | 清醒、双手、55 点注意力。实际到场且满足班次、技能和工具 |
| `engage` | Commerce | 清醒、一只手、屏幕、50 点注意力。练习或远程劳动 |

`Activity` 根据身体提供的能力分配资源。`ParticipationClock.Begin` 的可选 `finishBy` 为绝对截止。`Effective(ctx, key)` 只读尚未释放的会话。途中观察可以继续、暂停或中断，能否暂停取决于实际的在办协议。暂停不会凭空延长截止，已经交付的车费也不会因错过岗位而撤销。

## 6. 检查角色与解释者

时钟由 `MindRhythm.ShowClock` 开启。角色只看自然语言，不能看到内部编号、脚本、雇主预算和未来结果。`MindPrompts.WithRestatementRepair` 为完整的两个文本字段提供一次格式补问。失效表述留在工具对话中，不成为最终意图。字段缺失、未知工具或二次失败仍中止。`PlanningCharacter` 不填充模型没有给出的决定。

解释者仅使用本轮合法选择。在双步骤解释得到不完整顺序时，严格检查两项均在范围内，经过原有一次补正仍不能配对则丢弃整对。DM 保留多意图状态，不给任何一步分配操作键。缺字段、越界和不合法 JSON 仍然拒绝。旧协议沿用原处理。

## 7. 真实运行与续跑

在已经安全设置 `DEEPSEEK_API_KEY` 的进程中使用以下命令。`--live` 使用官方 DeepSeek 服务并消耗额度。原始回复和本人的私有资料可能出现在记录中，分享前应审查内容。下列文件名要求尚未存在。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --live --environment samples/Avls.MindLab/Environments/wharf.json --jobs samples/Avls.MindLab/Environments/wharf-day-jobs.json --minutes 240 --rounds 12 --record first.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --live --resume first.json --rounds 12 --record second.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay second.json
```

每次至多新增 12 轮，累计至多 48 轮。重演前缀必须与原档一致才会建立新的在线通道。中止的片段不会成为可继续的记录，从上一份完整档继续时会取得新的决定。离线探针可去掉前两条中的 `--live`，不能用它替换真实角色续跑。复现实测的精确人设与条件请读取[原档](../evidence/mind/roster/day.json)。

## 8. 排查差异

- `Run.Events` 区分提议、确认、受理、进行和完成。先看同一操作键的时间，再查 `Transit.Latest` 的 `BoardedAt`、`Departure`、`Due` 和 `ArrivedAt`。在途时实际抵达为空。
- `Economy.Roster[].Last` 给出工单的开始、要求、投入、截止及结果。`Window`、`Units` 对应最后一次已付班次。`Total` 是该职位累计支付份数。`Recent` 是工资明细，`Market.Recent` 是收费或拒付明细。它们各自有上限。
- 时间字段使用 .NET 刻度，每秒一千万刻度。模拟跨午夜时第一天凌晨的上一个开班刻度可能为负。`Run.Now` 是本段结束时刻，不能直接拿它代替每个事件的发生时刻。
- [受控测试](../../tests/Avls.Life.Mind.Tests/ShiftTests.cs) 改变路线或一个刻度，检查规则本身。[自由记录](mind_roster_report.md) 只描述本次行为。重跑模型可能选择别的事情。`tools/verify_roster.py` 不需要在线密钥。
