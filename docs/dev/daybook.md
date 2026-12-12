# 街区日记开发手册

第一次来可以先看[一轮饮水的证据链](../architecture/daybook.md)，再运行第六节。写程序时先问自己，谁有资格说明这件事发生了，谁能知道它，需要花多久才算完成。

## 1. 从入口到插件

`TownSession` 是可信应用的入口。`IPolicy` 只看到一个人的 `Perspective`。插件使用 Framework 声明能力，所有状态由原有内核发布。下图实线表示装配和调用，虚线表示跨插件的能力调用。

```mermaid
flowchart TD
  Daybook["Avls.Daybook · Program"] --> TownSession
  TownSession --> Composition
  TownSession --> IPolicy
  Planner -->|"实现"| IPolicy
  DeepSeekPolicy -->|"实现"| IPolicy
  DeepSeekPolicy --> PromptComposer
  Composition --> App["AvlsApplicationBuilder"]
  App --> LifePlugin
  App --> WorldPlugin
  App --> WorkPlugin
  App --> IllnessPlugin
  App --> FieldNotesPlugin
  LifePlugin --> Attention
  LifePlugin --> Activities
  LifePlugin -.-> MemoryPlugin
  LifePlugin -.-> PersonalityPlugin
  LifePlugin -.-> PerceptionPlugin
  LifePlugin -.-> Chronicle
  Activities -.-> WorkPlugin
  Activities -.-> FieldNotesPlugin
  Activities -.-> WorldPlugin
  Activities -.-> BodyPlugin
  WorkPlugin -.-> EconomyPlugin
  WorldPlugin -.-> EconomyPlugin
  FieldNotesPlugin --> Album
  FieldNotesPlugin -.-> WorldPlugin
  IllnessPlugin -.-> BodyPlugin
  MemoryPlugin --> Diary
  WorldPlugin --> LocalActions
  WorldPlugin --> Interaction
```

## 2. 写代码前要认清的值

|类型和字段|所有者与不变量|
|---|---|
|`Scenario.People`、`District.Catalog`|宿主给初态。启动前验证并冻结，居民 1 至 2 人，类型最多 8 种，货架最多 32 件。标识以小写字母起始，后接小写字母、数字或下划线，总长至多 16|
|`Perspective.Actor / At / Turn`|本人、绝对逻辑刻度、认知轮次。人物接口从调用帧认人，重复投递不能重复行动。应用层持有所有身份，勿把 `TownSession` 交给模型|
|`Offer.Act / Minutes / Cents / Mode`|提供者给出可尝试的一步。动词、对象、去向三者组合唯一。目录 1 至 96 项，占用 1 至 720 分钟，报价非负，单位分|
|`ActivityMode`|`Atomic` 到期结算，`Focused` 与 `Relaxed` 可被强刺激中断，`Asleep` 抑制一般感知。`StartVerb` 只能绑定不可打断的行动|
|`Capacity`、`Signal`、`Outcome`|能力是此刻可用数值。刺激强度 0 至 100。`Outcome.Cause` 指向真实依据，`Continue` 只请求续办。提供者不能用响应选择另一个插件地址|
|`Observation`、`Memory.Kind / Sources`|感知边缘核对来源，再按门槛转成主观体验。前情、亲历、判断、反思分开，反思来源是本人的记忆序号。`Needs` 表示持续感受，旧回忆不会让人物再次口渴|
|`Inventory`、`Item.Owner / Container / LastMove`|世界独占写入。每件实物有唯一位置。借还改变保管位置，购买还改变所有权。已消耗物件留在 `spent`，不会重新上架|
|`Ledger`、`Job`、`Notebook`|银行维护总额守恒。工作区分录入、待核对、错行与检出。手记保留观察来源，整理后清空草稿|
|`Album.Page / Outline / Card`|图册保留本次取材的手记页、已完成线稿和最近一张成品的证据编号。中断上色不会损失线稿。`Shared` 仅说明当面展示过，不能推断对方的印象|
|`Entry.Id / At / Source / Fact.Parents`|`Chronicle` 依据直接调用者和内核时间追加。单根最多 48 条，一条最多 16 个前因。零表示初态，写入时移除。人物没有读权限|
|`Entry.MemoryId`|仅 `life` 可以登记。`memory.remember` 返回亲历序号，`memory.believe` 返回信念序号。即使亲历又产生了印象，也要引用原亲历，不能把印象当成新事实|

## 3. 一次决定怎样落地

1. `TownSession.RunUntilAsync` 只在真实时间边界之间接收选择。先结束同刻已有的提交，再按人物标识顺序询问空闲者。终点只兑现已经发生的事情，允许调用者在终点接管。外部模型等待期间逻辑时间保持不动。
2. `LifePlugin.Intend` 复核调用者、时刻、代次与当下机会。写入可错的信念、开始记录及内核预约。移动额外执行 `world.begin`，此刻离开原地。
3. `LifePlugin.Complete` 验证到期凭据，`Activities.Settle` 调用已绑定的 `finish`。完成时要重新验证可变资源。真实的失败可以正常提交。程序契约损坏则当根回滚，先前已经提交的出发或耗时不会随它消失。
4. `Notice` 将可察觉的结果交给记忆和人格。连续活动会重新评估注意力、习惯和机会。更早到达的强刺激可通过 `CancelReservation` 取消在途的可中断单元。未完成的录入没有错行抽样。
5. `Collect` 每个内核提交边界后读取连续审计窗口。`Explain` 只沿父引用回溯。记录版号与摘要可发现规则偏移，用于可信本地重演，没有认证功能。

每个会话一个驱动者。逐次 `await`，在驱动之间查询、存盘，以 `await using` 释放。重叠推进、提交或存盘会抛错。不同街区独立。自定义插件只在 `StateRef<T>` 保存运行状态，不能把计数器存在普通实例字段里。

设当前有 M 条记忆、A 个机会、N 个物件。记忆排序约 `O(M log M)`，M 至多 40，每次取至多 10 条。机会去重平均 `O(A)`，世界更新需复制并扫描有限的实体表，按类型找货还要多次扫描。核心最近观察保留 12 条。应用日志和决定帧占用随历史线性增长，重复访问 `Events`、`Frames` 会重新复制。回溯 K 个相关节点还需 `O(K log K)` 排序。读档执行完整历史，分叉会再重建一次前缀。

## 4. 选用接口和处理失败

|实际入口|成功或正常空操作|拒绝和故障|
|---|---|---|
|`TownSession.StartAsync(Scenario, params ActivityModule[])`|新建、启动并返回 `Task<TownSession>`|配置非法抛 `ArgumentException`。缺失依赖或授权会在构建阶段失败|
|`Observe(string)` 和 `TryAsync(Perspective, Intent)`|本人空闲返回观察，忙时为 `null`。`true` 仅表示开始已提交|过期、不可用或无效意图返回 `false`，不形成经历。协议故障抛 `InvalidOperationException`|
|`RunUntilAsync(TimeSpan, IPolicy?, CancellationToken)`|传绝对时刻。相同时刻不重复决策。策略留空只推进自主变化和已有活动|倒退抛 `ArgumentOutOfRangeException`。取消抛 `OperationCanceledException`。非法策略提案或内核阻塞会停止本次驱动|
|`IPolicy.ChooseAsync(Perspective, CancellationToken)`|得到 `ValueTask<Proposal>`。`Planner.Rank` 可查看离线路线和分数|`PromptComposer.Parse` 对无效 JSON 返回空。`DeepSeekPolicy` 有补位时标记 `fallback`，没有补位时抛错，调用者主动取消不会补位|
|`Record()`、`Recording.ReplayAsync(modules, ct)`、`ReplayBeforeAsync(number, modules, ct)`|导出输入或重建可继续使用的会话。决定序号从 1 起|不兼容清单、损坏的输入或摘要不符抛 `InvalidDataException`。分叉越界抛 `ArgumentOutOfRangeException`|
|`Explain(long)`|返回本事件及直接、间接前因的 `Entry[]`|目标事件不存在抛 `ArgumentOutOfRangeException`。事件号、决定序号、个人记忆序号彼此独立|
|`MemoryOrigin(string, long)`|以人物与个人记忆号查审计事件号。对印象分别查 `Sources` 里的每个编号|前情、印象本身和没有记录的编号返回 `null`。审计编号不进入模型视角|

## 5. 改一个地方，先找到它的所有者

|需求|从这里开始|边界|
|---|---|---|
|换人物、调参数、加一款饮料|[Scenario.cs](../../src/Avls.Town/Scenario.cs) 和 [Catalog.cs](../../src/Avls.WorldCore/Catalog.cs)|优先改导出的 JSON。配置只能复用已经授权的用途|
|开发新活动|[FieldNotesPlugin.cs](../../src/Avls.Activities/FieldNotesPlugin.cs)、[Actions.cs](../../src/Avls.LifeModel/Actions.cs) 和 [Composition.cs](../../src/Avls.Town/Composition.cs)|业务只引用 LifeModel、Framework 及作为 Analyzer 的生成器。活动通过 `ActivityModule` 安装，状态归提供者|
|让活动保留多个阶段，或邀请同伴参与|[Album.cs](../../src/Avls.Activities/Album.cs) 和 [Borrowing.cs](../../src/Avls.WorldCore/Borrowing.cs)|完成每一阶段再提交进度。开始展示或借出时有人在场，不保证结束时仍能交接|
|调整感觉措辞或加入一种新刺激|[PerceptionPlugin.cs](../../src/Avls.LifeEdges/PerceptionPlugin.cs)、[Sensation.cs](../../src/Avls.LifeCore/Sensation.cs)|感知同时核对提供者与种类。一般活动已有 `activity`、`unavailable`。领域专属刺激需要明确登记来源。持久需要另设解除规则|
|调整人物和回忆|[Diary.cs](../../src/Avls.LifeEdges/Diary.cs)、[PersonalityPlugin.cs](../../src/Avls.LifeEdges/PersonalityPlugin.cs)|只读本人的信念和体验，不从全局日志补写|
|调整打断或自主变化|[Attention.cs](../../src/Avls.LifeCore/Attention.cs)、[BodyPlugin.cs](../../src/Avls.LifeEdges/BodyPlugin.cs)、[IllnessPlugin.cs](../../src/Avls.Activities/IllnessPlugin.cs)|时间交给内核预测、演化与预约。不要在业务或控制台另起计时循环|
|新增消费、转账或物品后果|[Interaction.cs](../../src/Avls.WorldCore/Interaction.cs)、[EconomyPlugin.cs](../../src/Avls.Activities/EconomyPlugin.cs)|结算时在同一个事务内复查、扣款、交付。物品没有按属性名访问状态的通道|
|增加一种决策方式|[IPolicy.cs](../../src/Avls.Decisions/IPolicy.cs)、[PromptComposer.cs](../../src/Avls.Decisions/PromptComposer.cs)、[Goals.cs](../../src/Avls.Decisions/Goals.cs)|这个项目只有 LifeModel 依赖。LLM 能看到新机会，独创目标要单独教给离线策略|

`Avls.LifeCore`、`Avls.LifeEdges`、`Avls.Activities`、`Avls.WorldCore` 互不引用。内核无领域依赖，Hosting 仍只引用 Kernel。执行 `python tools/verify_boundaries.py` 验证真实依赖。[Framework 手册](framework_dev_doc.md)介绍授权、符号和状态，[生成器手册](framework_generators_dev_doc.md)介绍代码生成和诊断。

## 6. 三个可运行的小练习

仓库根目录运行 `python tools/verify_examples.py` 会提取下列三个代码块，用正式生成器构建后逐段执行。独立使用时选择 .NET 9，启用隐式 using 和可空检查，应用引用 `Avls.Town`，含插件的项目另按 [Avls.Activities.csproj](../../src/Avls.Activities/Avls.Activities.csproj) 设置生成器。每段的顶层代码分别运行。

### 练习 A · 在自动推演和手动接管之间切换

```csharp
using Avls.Decisions;
using Avls.Town;

await using var town = await TownSession.StartAsync(Scenario.Office(9));
var planner = new Planner();
await town.RunUntilAsync(new TimeSpan(9, 54, 0), planner);
var view = town.Observe("lin") ?? throw new InvalidOperationException("还没有认知机会");
Console.WriteLine(view.Reason);
var accuracy = view.Memories.Single(m => m.Event == "accuracy");
foreach (long memoryId in accuracy.Sources)
    Console.WriteLine($"M{memoryId} 来自 #{town.MemoryOrigin(view.Actor, memoryId)}");
var selected = await planner.ChooseAsync(view);
if (!await town.TryAsync(view, selected.Intent)) throw new InvalidOperationException("提交失败");
if (await town.TryAsync(view, selected.Intent)) throw new InvalidOperationException("旧轮次竟被接受");
await using var restored = await town.Record().ReplayAsync();
Console.WriteLine(restored.Status("lin").Act);
```

### 练习 B · 卖一种新饮品

本例只加一行商品，沿用世界、交易和背包。三分钟是购买用时，物品定义里的两分钟是使用用时。试把开局现金改为 300 分，检查失败时的库存。

```csharp
using Avls.Town;

var basis = Scenario.Office();
var tea = new Avls.WorldCore.ItemType("tea", "罐装茶", Avls.WorldCore.Use.Hydrate, 2, Price: 320, Stock: 1);
var setup = basis with
{
    People = [basis.People[0] with { Place = "shop" }],
    District = basis.District with { Catalog = [.. basis.District.Catalog, tea] }
};
await using var shop = await TownSession.StartAsync(setup);
var atCounter = shop.Observe("lin") ?? throw new InvalidOperationException();
var offer = atCounter.Offers.Single(o => o.Act == new Avls.LifeModel.Act("buy", "tea"));
if (!await shop.TryAsync(atCounter, new(offer.Act))) throw new InvalidOperationException();
await shop.RunUntilAsync(shop.Now + TimeSpan.FromMinutes(offer.Minutes));
var can = shop.World().Items.Single(i => i.Kind == "tea");
if (can.Container != "bag:lin" || can.Owner != "lin" || shop.Accounts().Count != 1)
    throw new InvalidOperationException("交付与账本不一致");
Console.WriteLine(can.Id);
```

### 练习 C · 写一个可以独立装卸的活动

让林然在公园练习哼唱。这里不需要新的身体效果、工具或位置系统。`offer` 是纯查询，`finish` 是到期事务。活动得到地点权限，没有获得借款、测量或查看隐蔽库存的权限。完成后使用已有的普通体验。要让它有长期进度，参考手记插件新增属于自己的 `StateRef<T>`。

```csharp
using System.ComponentModel;
using Avls.Framework;
using Avls.LifeModel;
using Avls.Town;

var module = new ActivityModule("humming", () => new Humming(), NeedsPlace: true);
var initial = Scenario.Office();
var park = initial with { People = [initial.People[0] with { Place = "park" }] };
await using var day = await TownSession.StartAsync(park, module);
var before = day.Observe("lin") ?? throw new InvalidOperationException();
var song = before.Offers.Single(o => o.Act.Verb == "hum");
if (!await day.TryAsync(before, new(song.Act))) throw new InvalidOperationException();
await day.RunUntilAsync(day.Now + TimeSpan.FromMinutes(song.Minutes));
await using var replay = await day.Record().ReplayAsync([module]);
Console.WriteLine(replay.Events.Single(e => e.Source == "humming").Fact.Detail);

/// <summary>公园内可尝试的短时哼唱练习。</summary>
[Plugin("humming")]
internal sealed partial class Humming : IAvlsPlugin
{
    /// <summary>仅生命核心能安排本活动，练习只需要查询地点和追加事实。</summary>
    /// <param name="builder">本插件一次性的声明器。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Grant("offer", "life", Access.Query);
        builder.Grant("finish", "life", Access.Invoke);
        builder.RequireQuery<ActorRef, string>("world.place");
        builder.RequireCommand<Evidence, long>("trace.add");
    }

    // 共享一个普通的业务判定。注册的处理器之间不能直接调用，否则会绕过调用帧检查。
    private static bool InPark(PluginQueryContext ctx, string actor) =>
        ctx.Query<string>("world.place", new ActorRef(actor)) == "park";

    [Query("offer", Description = "公园有哼唱机会。"), Export]
    private static Offer[] Offer(PluginQueryContext ctx, [Description("练习者")] string actor) =>
        InPark(ctx, actor)
            ? [new(new("hum"), "轻声哼一段旋律", 4, "leisure", Mode: ActivityMode.Relaxed)] : [];

    [Transaction("finish", Description = "完成一段实际练习。"), Export]
    private static Outcome Finish(PluginTransactionContext ctx, [Description("练习者")] string actor,
        [Description("本轮选择")] Act act, [Description("开始的证据")] long start)
    {
        if (act != new Act("hum") || !InPark(ctx, actor)) return new(start, [new("unavailable", 50)]);
        long proof = ctx.Invoke<long>("trace.add", new Evidence(actor, "practice", "哼完一段旋律", [start]));
        return new(proof, [new("activity", 50, "哼唱练习", Topic: "leisure")]);
    }
}
```

`ActivityModule` 是可信的应用配置，`Create` 每次返回新对象。插件行为或参数变化时要提高 `Revision`。存档只保存扩展名、权限和版本信息，读档仍需调用方明确提供相同的工厂。默认命令行只接受内置街区，不会从存档自动加载外部代码。插件是进程内可信代码，Framework 限制能力访问，不提供恶意程序集沙箱。

## 7. 把每项承诺落在一个反例上

运行 `dotnet test tests/Avls.Town.Tests -c Release`。测试使用显式逻辑时刻和本地传输替身，不消耗模型额度。

|承诺|[测试工程](../../tests/Avls.Town.Tests/)中的核对点|
|---|---|
|病程不能生成工作错误，录入和检出分离|`CausalityTests.HospitalNeverInventsWork`、`OnlyReviewCanRevealAnError`、`LifeTests.SameSamplesDifferentCapacityDifferentOutcome`|
|习惯需要真实资源，睡眠与人格会改变行为|`LifeTests.HabitNeedsResourceAndConsumesTime`、`BoundaryTests.SleepingFiltersSignalsUntilWaking`、`PersonalityChangesConsent`|
|公共柜不可重抽、同物同刻只有一个得主|`WorldTests.SearchCostsTimeWithoutRevealingTruth`、`OneCabinetOneItem`、`RaceForLastProduct`|
|位置和书写素材保留到次日|`WorldTests.SameItemNextDay`、`ActivityTests.DraftSurvivesTheNight`|
|要亲眼见到货架和图卡，借出的书能够跨日归还|`ContinuityTests.OnlyAnEyewitnessKnowsTheShelfIsEmpty`、`RealPageToDrawingToSharedCard`、`BorrowedBookComesBackAtTheNextMeeting`、`NoEndlessPackingWhileOwnerIsAway`|
|同刻同话不会串人，遗忘不会抹去审计|`ContinuityTests.MemoryOriginsSurviveForgettingWithoutCrossingPeople`、`ReflectionCanBeInspectedBackToTwoRealChecks`|
|相同时间的预测只执行一次，多种初态能重放|`ScenarioTests.SimultaneousPredictionsAreDrainedExactlyOnce`、`UnscriptedChoicesRemainReplayable`、`FullCatalogStillFitsTheFramework`|
|账实一致，购买和交付可以整体回滚|`WorldTests.NoPartialPurchase`、`BoundaryTests.FailureAfterSettlementRollsBackEveryOwner`|
|模型没有审计入口，提示词不会交出隐藏事实|`CausalityTests.ModelHasOnlyTwoEndpoints`、`ModelTests.PromptExcludesObjectiveSecretsAndSeparatesBeliefs`、`FallbackIsVisibleAndBounded`|
|分段推进、重放、分叉的前缀一致|`ReplayTests.SplitRunsAndOfflineReplayAgree`、`ForkKeepsOnlyTheCommittedPrefix`、`InvalidReplaysFailClosed`|
|新活动独立装配，不可冒充仪器|`ModuleTests.IsolatedActivityCanBeInstalledAndReplayed`、`ExtensionGrantsAreOptIn`、`CannotForgeMeasurementThroughSignals`|

## 8. 版本和迁移

2026-12-13 · `test2` 首版，基于 `d69226c` 保留 Kernel R4.1、Framework V1.1 和既有样例。街区单独装配，未改动 `test` 或原生命原型的数据契约。文件保存初态、被接受的选择、终点、可选扩展信息与摘要。

`Recording.CurrentVersion = 2`。读取第一版时按原字段核对完整记录。再次保存会按第二版生成摘要，其范围增加了个人记忆出处与图册，输入选择保持原样。可以用 `python tools/verify_daybook.py` 检查[真实模型母本](../evidence/daybook/README.md)的迁移和篡改拒绝。其他版本、旧原型或试制版文本无法直接导入。改变核心规则时应在明确版本上做迁移，勿跳过重演校验。
