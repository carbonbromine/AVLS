# AVLS Activity v0.7 开发与验收报告

2026-12-24 复核 · 插件 `lc.activity` 1.0 · `test-activity` 分支

## 1. 验收结论和基线

**本轮 452 项通过，0 失败，0 跳过。** Activity 122、Kernel 208、Framework 96、生成器 26。Release 构建 0 警告、0 错误。以 `c0e7c8d` 为基线，复现并修正试占收尾缺陷，补齐结果归属、事实版本下限与可选反馈。手机、交通和精确授权属于测试协作者。详见第 9 节和[本轮实测记录](../evidence/activity/review_c0e7c8d.txt)。

2026-12-18 针对 `15d0604` 的修正共 384 项通过，其中 Activity 54 项。补排受推进分段影响、试占意外挤走原会话、启动条件误停已开工会话三个问题的历史复现见第 8 节和[修正前后对照](../evidence/activity/review_15d0604.txt)。

首版 P0–P4、T01–T20 通过时共 372 项，其中 Activity 42 项。第 2–7 节保留首版交付记录。单独重跑的测试均未重复计入总数。

[开发手册与可运行示例](activity.md) · [首版命令和退出码](../evidence/activity/gates.txt) · [首版 TRX 摘要及实际轨迹](../evidence/activity/tests.txt) · [首版 Release 基准](../evidence/activity/benchmark.txt)

开工时本地 main 位于 `2ccdae2`。发布复核发现远端 main 已更新到指导书的基线 `851389bf30bdefb765b74a3cb53b2a23d445e44b`。从该提交创建 test-activity，按上游的版本化调用接口调整 Activity 后重新完成全部验收。原始附件保留在工作区，未纳入交付。环境为 Windows x64、SDK 9.0.311、MSBuild 17.14.41、.NET 9.0.13。解决方案由 14 项增加到 16 项。

已核对工程规范、CI、生成器声明、状态复制和读权、实际调用绑定、批量排期、可消费拒绝、预测、演化、协调及最终约束。保留 Kernel、Hosting、Framework、生成器、两套旧样例和独立 Attention 原型的运行代码。未增加业务运行依赖。

## 2. 交付文件与职责

|路径|交付内容|
|---|---|
|Avls.sln、src/Avls.Life.Activity/Avls.Life.Activity.csproj|纳入生产与测试项目。产品仅引用 Framework 和 Analyzer 形式的生成器。|
|src/Avls.Life.Activity/ActivityPlugin.cs|公开五个受限操作，私有 dispatch 和失效切段事务。|
|Sdk/Contracts.cs、Authority.cs、Actions.cs|请求、回执、调用扩展、精确共享投影、动作清单副本及泛型桥接。|
|State/Records.cs、Attention/Allocator.cs|独立活动槽、请求窗口、原子尝试键、预约代次、总账和确定性分配。|
|Runtime/Engine.cs、Plans.cs、Arguments.cs|绑定权限、去重、版本、授权、段变更、受限 JSON 和结果绑定。|
|Runtime/Execution.cs、Scheduling.cs、Waiting.cs、Balance.cs|单步执行、遗失核对、补排、证据等待、同根重算与最终约束。|
|tests/Avls.Life.Activity.Tests/|测试项目与 BindingTests、ContractTests、Harness、Participation、ParticipationTests、LeaveAndMind、Travel、JourneyTests、RecoveryTests、LimitTests 共十个 C# 文件。仅此项目持有测试代理。|
|tools/verify_boundaries.py、verify_examples.py、verify_activity.py|保留原样例依赖与九份模块手册约束。增加独立插件、专题示例、中文 XML、代码横幅与手册结构核查。|
|docs/README.md、docs/dev/activity.md、本文、docs/evidence/activity/|索引、八节手册、报告及去除本机绝对根路径的结果。|

## 3. 公开契约与实现调整

- 编排方使用 `ctx.SubmitActivity(request)`、`ctx.ControlActivity(request)`、`ctx.ActivityStatus(activityId)`。绑定名为 `lc.activity.submit`、`control`、`status`。角色由单实例确定，直接调用者决定控制权。只让控制者查询自己的记录。模型没有通用提交或执行权。
- 发布者只用 `signal(fact, subject, version)` 提示读取自己授权的 Evidence。容量和授权所有者使用无参 `rebalance()`。Work、Drink、Mind 分别只获本方 GrantView。审批、收费、进度、饮水量和行程均由相应业务插件持有。
- 上游已移除泛型 Invoke、TryInvoke 和 TryQuery。原适配代码在此基线上出现 6 处编译错误。现在用 `ActionBinding.For<TArgs,TResult>` 声明同构输入和结果，通过 CapabilityRef、JsonArguments、Invoke 和 Query 调用。可选失败检查 HasResult 后再读取结果，共享状态仍按精确 CLR 类型校验。示例直接从手册提取，单独运行和汇总运行都返回 `stamp completed S1`。
- ID、键、版本和逻辑时刻使用 long。每控制者保留八条摘要与原回执，另存高水位。摘要覆盖整个类型化请求和规范化静态对象。16 个槽仅回收最早终态，旧编号始终不能指向新记录。每个新段最多八步，每活动成功前缀加队列最多 24 步，队列与停止条件编码合计上限 24 KiB，给结果和收尾预留余量。
- 等待条件只暴露已知正事实，最低版本为 1。提醒通过 Progress.Reminded 交给控制者查询。段末未满足时追加仍受原条件约束。主动活动原会话按证据恢复，失能及授权失效会切分投入。受理中的订单不占主动资源。
- 每活动同刻最多八次私有回调，之后顺延一个 tick。初次排期失败返回 Busy。后继按最短 1、2、4 秒退避，在正边界补排。结果未知时只按同一键查询一次，无法证实则保留 Unconfirmed。撤回不会替业务插件撤单。

## 4. 分阶段验收映射

以下为测试方法全名的末段，类名、理论用例参数和执行耗时见 [逐项结果](../evidence/activity/tests.txt)。

|阶段|方法|已核验的结果|
|---|---|---|
|P0|T01_StructuralInputAndPrivateResult、T01_ResultWidthMismatchFailsAssembly、T01_WireSchemaAndAssembly|同构请求和不同 CLR 类型的私有结果往返，结果数值宽度不符、缺权和版本错误在装配期失败。|
|P0|T02_IdentityAndPrivateState、T02_ForeignProjectionFailsBuild|外部、伪造主体、提醒方、其他提供者均不能越权。|
|P1|T03_ReplayConflictStaleAndExpiry、T03_CapacityAndSlotReuse|重放、冲突、版本、窗口淘汰及终态回收正确。|
|P1|T04_FullIsACommittedChoice|无号保留 Full，零单据，等待新决定。|
|P1|T05_RejectInvalidInputBeforeEffects、T05_BoundsAndSingleUse|目标、保护字段、超限、嵌套重复、路径和单次授权均受控。|
|P2|T06_SipAndRestore、T06_FailedTemporaryGrantKeepsWork|无权等手。有权停 W3 五秒，水量 2→1，W3 仅启动一次。临时启动失败保留原投入。|
|P2|T07_DegradeAndRevoke|60 点产出为满速的 75%。40 点按许可转阅读，20 点停止，已撤销不恢复。|
|P2|T08_ExactFourMinutes|09:04 失能，两种推进到 09:10 均恰好产出 4 单位。|
|P2|T09_SameRootDisability、T09_ExpiryAndManualResume|普通和嵌套降容立即清空分配，饮水中止不扣水，失效定点切段。|
|P2|T10_StableHandsAndIsolation、T10_EitherHandCannotStealOnRebalance|反转声明与提交顺序，互斥、缺手零占用、独立实例及无权换手均正确。|
|P3|T11_BindingAndQuoteOnly、T11_PriceAndExpiry|引用 Q8 下单，仅询价不付费。3500 分超过 3000 分或报价超时均不扣。|
|P3|T12_FactOrderReminderAndAppend|早到、错源、旧版本、重复、追加和十分钟提醒均未绕过事实门槛。|
|P3|T13_LeaveRideAndHospital|复现下表，无号与唯一挂号单两组对照。|
|P3|T14_OfflineAndBoarding|无模型在线时行程和病程继续，上车前失能则无法登车。|
|P3|T15_WithdrawAndLateReceipt、T15_ReplaceKeepsCurrentSession|旧提案和迟到订单不复活安排，修改未来保留原饮水会话。|
|P4|T16_RootRejectAndLostWake、T16_PauseCannotReplayConsumedAttempt|拒绝无业务写入、无临时占用、无幽灵后继，起点到期遗失按原键核对。|
|P4|T17_FirstBusyIsAtomic、T17_BoundedReschedule、T17_JustDueIsNotLost|初次零接纳、有界补排和耗尽阻塞，刚到期的第九步正常执行。|
|P4|T18_UnknownUsesOriginalKey|有凭据确认原单，无凭据保持阻塞，实际只扣一次 800 分。|
|P4|T19_IndependentNestedProvider|票务插件独立使用嵌套输入、不同保护字段和 proof.number 结果路径。|
|P4|T20_AssemblyIsolation 及下表各门禁|运行时直接引用的 AVLS 程序集只有 Framework。源码边界、XML、手册、样例通过。|

### 修复后保留的回归反例

复核时先得到三个失败用例，随后修复并纳入最终套件。按 `dotnet test tests/Avls.Life.Activity.Tests -c Release --filter "FullyQualifiedName~T06_Failed|FullyQualifiedName~T10_EitherHand|FullyQualifiedName~T16_Pause"` 可复跑。

1. 原会话要求显式恢复，临时占用后新业务返回拒绝，曾误入 Paused。现在按已提交起点和最终分配决定是否需要重新确认。
2. 无抢占许可的任意手会话从临时右手转正，一度挤掉左手会话。现在保护其他合法最低向量。
3. 子事务拒绝后，正边界前的暂停曾可接受，恢复有重新发起风险。现在撤销已被消费的启动会转入 PendingCheck。

## 5. 真实就医轨迹

从最终 TRX 的 T13 无号分支提取，活动 A2。资源列为编码及手机的认知点。审批账为仅供断言的客观数据，角色已知记录由 Mind 单独提供。未导出预约凭据。

|逻辑时间|版本、步骤、尝试键|阶段|编码 / 手机|业务与可见结果|
|---|---|---|---|---|
|09:00|v2 send · 2|Waiting / WaitFact|80 / 0|申请 R17 发出，W3 继续。|
|09:05|v4 price · 3|Waiting / NeedDecision|0 / 0|取消旧提醒，保留 R17，取得报价 Q8，尚未支付。|
|09:06|v6 car · 4|Waiting / Receipt|0 / 0|按上限 3000 分成交，订单 T1，尚未到达。|
|09:12|v6 car · 4|Waiting / Receipt|0 / 0|已上车，客观审批通过，角色未读。降至 19 点只停止处理消息。|
|09:15|v6 car · 4|Waiting / Receipt|0 / 40|Mind 首次记录已读 R17，未重复叫车。|
|09:30|v9 book · 6|Waiting / NeedDecision|0 / 40|已到院，挂号 Full，保留上一个有效引用 T1，无挂号费用。|

尝试键 5 属于手机活动。只改变医院号源的对照组在 09:30 得到 B6、Booked、Closed / Completed，医院账恰有一张单。

## 6. 命令与退出码

下列命令均在仓库根执行。原始输出与重试差异见 [门禁证据](../evidence/activity/gates.txt)。

|命令|实际结果|
|---|---|
|<code>dotnet restore Avls.sln</code>|PASS 0|
|<code>dotnet build Avls.sln -c Release --no-restore -warnaserror</code>|PASS 0，0 警告、0 错误|
|<code>dotnet test tests/Avls.Life.Activity.Tests -c Release --no-build --no-restore</code>|PASS 0，42/42|
|<code>dotnet test Avls.sln -c Release --no-build --no-restore --logger "console;verbosity=normal" --logger trx --results-directory TestResults/Activity/release851389b</code>|PASS 0，372/372|
|<code>dotnet run --project samples/Avls.DeviceSimulation -c Release --no-build --no-restore -p:UseAppHost=false</code>|PASS 0，Completed、388.8、拒绝工作 1|
|<code>dotnet run --project samples/Avls.LifeCorePrototype -c Release --no-build --no-restore -p:UseAppHost=false</code>|PASS 0，决策 4、进食 24、休息 24、睡眠 8|
|<code>python tools/verify_boundaries.py TestResults/Activity/msbuild</code>|PASS 0，12 个产品、样例及诊断项目|
|<code>python tools/verify_examples.py</code>|PASS 0，原有示例和 Activity 汇总编译运行|
|<code>python tools/verify_activity.py</code>|PASS 0，产品 13 份、测试 10 份手写源码，Activity XML 260 项、测试 XML 88 项|
|<code>dotnet test tests/Avls.Framework.Generators.Tests -c Release --no-build --no-restore</code>|PASS 0，26/26|
|<code>dotnet run --project tools/Avls.Benchmarks -c Release --no-build --no-restore -p:UseAppHost=false</code>|PASS 0，三轮 Release 工作负载|
|<code>git diff --check</code>|PASS 0|

另从手册代码围栏生成独立控制台，仅引用 Activity、Framework 和生成器，以 `dotnet run --project TestResults/Activity/Standalone -c Release -p:UseAppHost=false` 验证通过。中文 XML 核查以编译器警告为基础，检查中文摘要、实际标签、手写横幅、枚举与公开构造参数，人工核对关键回滚和时间路径。自动生成的清单和编译器合成成员无需重复手写。

开发期间曾遇到沙箱内 NuGet 源不可达和 Windows 本机启动器等待。发布复核时还原正常，样例和基准采用 `-p:UseAppHost=false` 通过 dotnet 运行 Release 产物。未修改项目安全审计、编译和警告设置。完整 TRX 和 MSBuild 求值记录在本机忽略目录 `TestResults/Activity/`。

基准环境为 16 个逻辑处理器、非服务器 GC，预热 20、每轮 100 个样本。最终复跑 10 / 50 / 100 插件步进 p50 为 274.10 / 1428.20 / 3081.10 微秒，峰值工作集 59,785,216 字节。该基准验证既有基础设施，未测 Activity 专项吞吐量，也没有以此推断性能增减。

## 7. 剩余限制与复核路径

T01–T20 范围内没有已知未修复的复现失败。以下限制在本版保留。

- 独立进程恢复、外部真实模型、多角色与危险交接未实现。代理离线通过不安装模型并仅推进手动时钟验证。演示协作者在测试项目，不可作为实际医疗或支付服务。
- 单角色资源算法是确定性贪心，持续高优先级占用可能使其他活动饥饿。运行 T06 无抢占分支并维持工作，饮水会停在 Resources / Hands。
- 未推进正时间时，拒绝后的原预约可能仍显示 Armed。运行 T16，在第一次同刻排空与下一正边界之间读取即可观察。无核对凭证时保留阻塞。按 T17 的持续占位分支可观察补排耗尽。
- 生产接入需由业务方维持稳定授权引用和尝试防重、授权证据、主动投入积分及同根通知。不存在独立于 Framework 的第二个驱动或事务根。

## 8. 评审复现与修正

从 `15d060445d035a4dc0997bccbbaace21ae6a38c3` 导出独立生产源码，使用本轮同一套测试对照。按名称逐项核对 TRX，基线 43 通过、11 失败，修正后 54 全部通过。新增 12 项中有一项在两版都通过，检验同根失能后不能恢复旧投入。原有 T13 加强了订单归属断言。

|问题|独立复现|处理与复验|
|---|---|---|
|R01 · T17 补排|队列唯一位置被占 60 秒或 7 秒时，分段推进扣 800 分，直达两分钟扣 1600 分。占用 2 秒时金额相同，直达少执行一次票务回调。|ActivityPlugin 和 Engine 用私有预测合并补排与失效边界，保留原协调、派发及遗失检测顺序。占用 60 秒、7 秒均只成交一张并阻塞，2 秒成交两张并完成两次回调。工作授权在第 2 或 3 秒到期时，积分也精确截止。|
|R02 · T06、T09、T10 试占|W3 原占左手，W4 使用右手。购票拒绝、瞬时成功、未知回执及被动叫车受理都可能使 W3 丢失投入。|Execution 统一收尾，Balance 只将调用前分配用于偏好，按最新草稿复核。W3 恢复左手并取得新版本，W4 右手版本不变。启动中失能再正常返回失败时，资源清空且仍需确认。|
|R03 · 启动与持续资格|工作会话建立后关闭新申请，既有会话也被判定为不可用。|Balance 分开核对新启动入口和当前会话证据。两项等待资源的请求仅首项开工，第二项在派发时被拦截，后续重复提交也被拒。首分钟投入 80 点，撤销资格后同根归零，第二分钟无新增产出。|

改动限 Activity 运行代码、测试和文档。保留分配算法、私有状态格式、公开 SDK、Kernel、Framework、Hosting 与生成器。未新增任何业务依赖或独立定时器。

**当时的取舍。** 1.0 的 Progress 没有标记历史引用的来源。T13 已核对挂号无号时的 T1 属于行程，医院账为空，成功时的 B6 对应挂号尝试 6。直接增加历史引用归属和 WaitFact 最低版本参数会改变严格匹配的 JSON 契约。后续通过第 9 节的独立入口解决。超过 24 步时仍明确拒收，避免旧输出引用失效。

**本机复验。** SDK 9.0.311。独立基线首次还原遇到 NU1900，恢复 NuGet 访问后还原成功。解决方案还原、Release 零警告构建、全量测试、生成器单测、两套参考样例、依赖边界、手册编译与中文 XML 检查均通过。基础设施基准三轮完成，未测 Activity 专项吞吐。完整 TRX 位于本机忽略目录 `TestResults/Activity/review15d0604/`。复跑新增用例可用 `dotnet test tests/Avls.Life.Activity.Tests -c Release --filter "FullyQualifiedName~R01_|FullyQualifiedName~R02_|FullyQualifiedName~R03_"`。

## 9. v1.1 评审复核与接入验证

### 9.1 基线和判断

实际 HEAD 为 `c0e7c8d3af69e1eb00a6d3d2f5524398861aec66`。开始时跟踪文件干净，附件单独存放。核对评审包的正文、对照测试、补丁和历史结果后，在独立基线运行了 8 个历史观察用例。它们复现了原夹具的简化行为，例如 20 点且熄屏仍可获知、司机回调直接上车、目的地限额许可可买同价 Q9。历史观察不纳入正式套件。下表区分实现缺陷、接口缺口和示例适用范围。

|批次|实际问题和判断|处理与证据|
|---|---|---|
|A01|饮水在启动根内失去吞咽资格。旧逻辑只因建立了主动会话就沿用试占分配。09:00 收尾时 W4 改用左手，W3 丢失。|Execution.Settle 统一传入试占前偏好，Balance 根据最新草稿重新分配。两个自动恢复取值、免手降级获准和未获准共四个反例，基线 54 通过、4 失败，修正后 58 全过。原 W3、W4 各 10 点、启动总数 2，不能吞咽时不耗水。|
|A02|旧 Progress 可同时展示下一步的键和上一步的回执。修改既有字段含义会影响原客户端。|Handoff、Execution、Waiting 在清理队首前记录来源。独立 handoff 查询区分当前尝试和最近判定。T13 无号保留旧 T1 兼容行为，挂号判定独立返回 Full 和空引用。技术错误走 RepairOrRecheck，未核实走 Reconcile。|
|A03|旧 WaitFact 允许已有正事实。需要新一版时缺少显式下限。|Plans、Engine 和 Waiting 新增 submit_since，旧入口仍从 1 起。实际 Gate 与未来 StopMinimumVersion 分开。A2、B4 早到或迟到、同号跨入口冲突、错源及错误版本均通过。|
|A04|四分钟时两份 Progress 相同，仍可能相差两分钟工作。轮询无法恢复其中的历史。|选择性安装 Feedback。只读一份有界投影，事务根提交瞬时事实，正时间区间确认持续投入。重入、拒绝、权限、覆盖和补读均使用真实 Framework 验证。|
|A05|旧消息与车辆用例省略了实际阅读、上车和下车。|在 PhoneParticipation、TripParticipation 中拆分动作与被动等待。保留原 T11–T15，不向生产 Activity 添加应用领域分支。|
|A06|同一目的地的限额委托允许替换合规报价，不能据此证明人物只同意 Q8。|ExactConsent、ConsentTests 用已有 TargetField、Choice、FeeField 和原键核对区分授权。决定方验证已显示的不可变报价，限一次，截止于报价失效。无需增加报价专用 SDK。|
|A07|单独组件通过仍可能在旧提醒、晚答、离线推进或旧单据关联处出错。|ParticipationJourneyTests 串联独立插件。比较相同输入下一次到 09:30 和 8 个分段时点，车单、扣费、地点、医院账、获知及行动发生时刻一致。|

### 9.2 权限、状态与兼容

|角色|最小读写范围|
|---|---|
|Activity|写私有计划、预约、分配、结果、参与表及可选窗口。读取授权、容量和获准证据。未增加 Kernel、Host、Framework、生成器或旧样例的代码依赖。|
|控制者 dm|只查询自己活动的 status、handoff，通过 submit、submit_since 和 control 编排。测试中另读合法展示，绑定问题、活动、进展和展示尝试。其他控制者和未知编号同样返回 Hidden。|
|决定方 auth|签发、撤销并按原键占用次数。仅接受受信控制者的签发请求。授权与业务同根回滚。|
|观察者 observer|只读 feedback，自己持有游标和缺口。未获得活动控制、他人分配或业务原账。reader 只接收受信提示和阅读交付，独立发布已知事实。|
|提供方|Health 写容量和位置，Work 依据自己的分配积分。Office 独占审批，Phone 读取对应信件并对目标会话计时。Trip 保存不可改指的报价、车单和会话，Hospital 保存独立的挂号账。测试审计查询只开放给测试主体。|

旧构造器、严格 DTO、状态所有者与命令版本保持不变。新入口共享序号窗口。私有 Plan 只保留一个 OutcomeView，最大合法短标识、正数长整型及最长分类的测试结果为 335 字节，连同 last、stopMinimumVersion 两个字段及标点，按当前紧凑 JSON 计算最多增加 384 字节。三段各八步成功，第 25 步返回 Capacity，前缀、授权占用和上次回执不变。

### 9.3 反馈及业务实测

连续 4 分钟与工作 1 分钟、停 2 分钟、恢复 1 分钟，分别产出 320 与 160 点·分钟。同为 W3，启动和授权占用各 1 次。后者的 Started、Interrupted、Resumed 分别发生于第 0、1、3 分钟。09:01 起停工的证据在一次推进时于 09:03 记录，细分后可于 09:02 记录。合法零点分配仍计入参与。同刻暂停再恢复、试占回滚、无正式投入的饮水都不产生虚假经历。

在隔离副本仅对反馈两个写入点加计数。连续组新增参与表和窗口写入各 1 次，中断恢复组各 3 次，细分不变。旧装配不注册两项状态。满载 64 条最大字段窗口经 Framework 编解码为 20,751 字节。真实写入 68 条、回收活动槽后保留序号 5–68。读者明确登记丢失 1–4，消费回滚后重读相同 7 条，再取剩余 57 条。原始命令、金额和审批结果不进入窗口。

|实际测试输入|车单数|净车费（分）|结果|
|---|---:|---:|---|
|仅询价、离线未答、拒绝、暂缓、过期答复或原活动撤回|0|0|无精确支付许可。|
|确认 Q8，重复回答、同号重放或回执未知但原键可核|1|3000|只调用一次支付，接驾会话与车单分号。|
|仅准 Q8，静态指定同价 Q9、绑定换目标、覆盖金额或键|0|0|业务调用为零。|
|获准后等待资源，期间降至 2900、过期、撤销或地点变化|0|0|降价导致旧报价失效，业务拒绝一次。其他三组均未调用付款。|
|普通车固定总价委托 4000，报价 3900|1|3900|目标、时限和条件均满足。|
|报价 4001、估价、车型变化或目的地不符|0|0|业务或目标校验拒绝。|
|业务写入后整根拒绝|0|0|付款占用、车单、后继和成功反馈均未提交。保留原键待核。|

严格就医场景在 09:00 提交 R17 一次，工作 5 分钟产出 400 点·分钟。09:05 暂停工作并替换旧等待，展示 Q8，扣费为零。09:06 确认后扣 3000 分，以独立授权衔接后续参与。09:10 司机到达并满足主动上车条件。09:12 批准和拒绝两组均只收到相同提示。09:15:05 目标会话阅读满五秒，才分别交付正文。09:30 主动下车后尝试挂号，有号时医院只记一笔，无号时返回 Full 和空回执。旧等待与提醒均未复活。

清醒零点或 09:09 预测失能时，09:10 仅司机到达，09:11 交通方登记 Missed。此时 Activity 仍可处于 Resources。09:12 恢复后复查时窗，不能补登车或到院。车内熄屏一秒导致阅读失败，车辆照常到站。登车后撤回仍保留车单，人留在车内，没有自动下车和挂号。上述失约、撤回场景保留原车费，未模拟退款。

### 9.4 验收及交接

- Windows x64、SDK 9.0.311、.NET 9.0.13。强制重新还原解决方案，使用已配置的 NuGet 源及本机包缓存。零警告构建、全量 452 项、Activity 单跑 122 项、生成器单跑 26 项均通过。按 TRX 用例名比对原有 54 项均保留，新增 68 项。单跑和历史观察不重复计数。
- 依赖检查、中文 XML、手册示例、DeviceSimulation、LifeCorePrototype、基础设施基准均通过。手册示例同时核对旧进展与新结果。基准三轮完成，仅验证基准可运行。计数器只存在于忽略目录的测量副本。
- 运行 `dotnet test tests/Avls.Life.Activity.Tests -c Release --filter "FullyQualifiedName~ParticipationJourneyTests|FullyQualifiedName~FeedbackTests"` 可集中复查联调及反馈。完整命令与工作轨迹见[验收记录](../evidence/activity/review_c0e7c8d.txt)，本机 TRX 位于 `TestResults/Activity/pack11-838feea6/`。
- 交付为本地工作区改动。未纳入原始附件、参考补丁、历史探针、测量副本和构建产物。生产改动限于 Activity 插件，测试由脚本明确给出答复。未验证真实语言理解、支付服务、生产 Mind、长期记忆、跨进程恢复或 Activity 专项吞吐。可据此开展单角色观察接入，读者依然需要处理窗口缺口。
