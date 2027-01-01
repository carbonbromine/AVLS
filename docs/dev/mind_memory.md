# Memory 开发手册

## 1. 只有进入注意的事才能成为经历

```mermaid
flowchart LR
  MindPlugin -->|Association| MemoryPlugin
  MemoryPlugin -->|读写私有 past| Experience
  MemoryPlugin -->|去重水位| Seen
  MemoryPlugin -->|读写私有 lasting| LastingImpression
  MemoryPlugin -->|Recollection| MindPlugin
```

[MemoryPlugin](../../src/Avls.Life.Memory/MemoryPlugin.cs) 运行在 Framework 根内。它接收主观材料，不读取世界、Activity、网络或角色草稿。

## 2. 记录字典

|记录|含义|
|---|---|
|Experience|以来源、主题、局部版本联合去重。Text 为角色经历，At 是进入注意或形成自身反馈的逻辑时刻。|
|Association|Present 最多五项，即最多四个焦点及一条反馈。Deliberate 表示来自本人的主动回想。Subject 可选择性限定本次回想范围。|
|Recollection|Past 至多两条，Distant 最多一条。没有命中时分别为空数组和 null。|
|past|插件私有 StateRef，保留最近 32 条首次编码的经历。提供方不能直接删除、覆盖或查询。|
|seen|最多 32 条普通线路、7 条个人线路和一条自身反馈水位，按来源、主题保存最高版本。已经遗忘的旧版不会被当作新证据。|
|lasting|最多 16 条长期印象，包括首条 Experience、最近有效印证的时间和版本、强度、后来是否见过不同描述和上次唤回时间。|
|ResultCue|DM 核对终态后关联的原感知来源、主题、自然语言短语与成功与否。没有执行目标、正文参数、能力名或授权。|

## 3. 编码、唤回和遗忘

1. 过滤达到保持期的记录。保留小时数为 1 加显著度，使用逻辑分钟比较，端点不含。过期清理发生在下次联想，查询观察没有清理副作用。
2. 普通联想只选相同来源和主题。宽泛的主动回想允许跨主题。明确回想某件事时只选对应来源主题，个人结果还必须与当时的做法相同，匹配的结果优先于一般印象。对本次过滤没有命中时不插入其他回忆。当前同一版本或同来源同主题同文字均排除，减少重复反馈。
3. 逐条检查水位，只让真实新版本参与巩固。显著度至少 85 的观察、已经核对的个人成功或失败能单次形成长期印象。普通原文需要在短期记录仍在时，间隔至少一小时收到同源、同主题、同文字和同结果关联的另一个版本。一般反思、未遂愿望、澄清问题都不会被巩固成个人结果。
4. 新版描述改变时，只给已实际见过的同源旧印象标上变化。没有访问提供者的真实状态。独立印证计数从 1 增加到至多 8，后续符合条件的新版仍可更新最近印证时间。最低保持 14 天，每多一次印证增加 7 天，最多 63 天，按最后一次有效印证计时。到达右端点时失效。反复回忆不刷新寿命。
5. 长期容量竞争按显著度、是否为个人结果、印证次数、年龄和变化标记排序。个人结果加 30 分，每份印证加 10 分，每半天减 1 分，见过不同描述减 15 分。同分按时刻、来源、主题和版本稳定排序。普通联想只召回一天前且主题相关的印象，同一印象六小时内不反复出现。主动回想可跨主题并把时间门槛降至一小时，优先唤回近期没提过的材料。
6. 短期排序分为显著度加相关主题的 35 分，再减去已经过的完整五分钟数。并列依次取新近时刻、较大版本、来源和主题。同来源、同主题、同文字只取一份。已由长期检索覆盖的旧事不会重复占用短期显示位置。
7. 编码结束后保留最近 32 条有效短期记录。三个槽与认知窗口同根发布或同根回滚。唤回结果没有进入 Focus 的通道。

设短期容量为 m，长期容量为 l，本轮进入注意的项目为 p。两个排序的上界为 O(m log m + l log l)，小集合交叉去重为 O(ml + p(m+l+40))。三个集合均有上限。全部操作使用当前应用的私有状态，程序集实例不缓存角色经历。

## 4. 契约

`lc.memory.associate(present, deliberate, subject) → Recollection` 只授予 `lc.mind` 的 Invoke。越权在处理器前失败。非法时刻、非正版本、无主动回想却指定主题、超长信号和超过 40 个独立来源主题都属于集成异常。主动回想无命中由 Mind 自己表达。应用重启不自动加载状态，MindLab 可从受检的完整轨迹在新实例重新建立认知。

## 5. 隔离检查

Memory 只引用 Mind 的数据契约和 Framework SDK。[Consolidation.cs](../../src/Avls.Life.Memory/Consolidation.cs) 使用来源主题与已确认的自身结果进行检索。只对已进入注意的记录建立印象，不会向语言模型或业务插件发送历史。未来打算归 Mind 所有，不写入该插件的长期印象。

## 6. 最小示例

```csharp
var memory = new Avls.Life.Memory.MemoryPlugin();
var experience = new Avls.Life.Mind.Experience("sensor", "sound", 1, "刚才有一阵响声。", 60, 0);
var cues = new Avls.Life.Mind.Association([experience], false);
if (cues.Present.Length != 1) throw new InvalidOperationException();
```

宿主把 memory 注册为插件。实际 associate 由 Mind 的 open 调用，外部不提供记忆写接口。

## 7. 验证矩阵

|检查|测试|
|---|---|
|R1 旧片段可回忆、无执行权|BoundaryTests.MemoryCannotAuthorize|
|跨主题主动唤回、保持端点|BoundaryTests.DeliberateRecallAndForgetting|
|记录饱和及回执淘汰|BoundaryTests.BoundedReplayAndStrongDistraction|
|草稿和未读内容隔离|AgentTests.LanguageOnlyAndNoDraftLeak、LifeTests.EditDuringReading|
|跨月印证饱和与遗忘、低显著度同版防复活|LongHorizonTests.StrengthSaturatesAcrossMonths、UnchangedCueDoesNotResurrectAnExpiredEpisode|
|长期印象和新证据变化、间隔印证|LongHorizonTests.DistantMemoryIsNeitherCurrentNorImmortal、SpacedIndependentEvidence|
|39 条获准线路与自身反馈并存，满额后继续接收新版|[PerceptionCapacityTests](../../tests/Avls.Life.Mind.Tests/PerceptionCapacityTests.cs)|
|真实结果关联、跨主题主动回想|LongHorizonTests.ResultKeepsItsProvenance|
|有主题的回想与宽泛联想对照|RecallTests.RecordedRecallUsesTheSameHistory、RecallCannotMakeAnAction|

## 8. 演进

2027-01-01，版本水位容量改为从 `SensePort.MaxPerMind` 加一推导。普通线路、人物线路与本人反馈全部出现时，记忆仍可接纳新版本。近期正文容量保持 32 条。

2026-12-29 第二阶段新增版本水位、结果关联、长期巩固及召回间隔。保留旧短期协议的默认构造参数，跨插件的新增字段需要所有者一起重编。

2026-12-29 首次引入独立情景记忆。现版采用可解释的有界关联检索。观察窗重建可以从自然语言记录复核，不能当作跨进程记忆存档。
