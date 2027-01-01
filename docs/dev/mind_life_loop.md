# LC 自主运行与分段驱动手册

## 1. 调用关系与所有权

应用先启动各插件，由提供者提交初始感知。受信方只指定绝对逻辑时间和两项预算，之后按照[自主运行设计](../architecture/mind_life_loop.md)推进。

```mermaid
sequenceDiagram
    participant Host as 受信装配方
    participant S as MindSession
    participant F as AvlsApplication
    participant D as DmPlugin
    participant M as MindPlugin
    Host->>S: RunUntilAsync
    loop 未到停止点
        S->>F: AdvanceOneAsync 清理当刻
        S->>D: lc.dm.next
        opt 没有在办或待交原话
            D->>M: lc.mind.wake
        end
        D-->>S: Direction 及本次查询版本
        alt 需要核对
            S->>D: lc.dm.reconcile
        else 可以思考
            S->>S: RunOnceAsync 复用单轮流程
        else 等环境变化
            S->>F: AdvanceOneAsync 传入预测上界和版本
        end
    end
    S-->>Host: LifeRun
```

`actor` 仍只有观察和表达权限。`director` 查询驱动方向并执行核对。`inbox` 可以送达或排期模拟来信。模型没有时钟、活动编号或交接接口。

## 2. 数据与不变量

|类型或字段|含义与约束|
|---|---|
|`MindRhythm(MinimumPause, RevisitAfter)`|两个正 `TimeSpan`，默认两秒和五分钟。装配 `MindPlugin` 时使用具名参数 `rhythm`。后续可选参数 `profile` 见[个人倾向手册](mind_motivation.md)。|
|`Attention.ReadyAt`、`Revisit`|同次窗口消费计算出的绝对刻度。临近最大值时饱和，禁止回绕。明确请求单轮时无需等待 `ReadyAt`。|
|`Awakening(Cause, At)`|只读预测。时间为绝对刻度，可空。基础原因有 `Unconscious / Window / EndOfTime / Urgent / Feedback / NewImpression / Reminder / Revisit / Quiet`。个人倾向还可产生 `Need`（内在需要跨档）与 `Reorient`（落选的新线索重新竞争）。|
|`Direction(Mode, Cause, At, Latest)`|DM 返回的可信建议。`Latest` 只含已提交的最近判定。预测无权签发活动。查询回执另含根版本。|
|`LifeEvent(At, Cause, Latest, Decision, Watch)`|每个决定、独立核对或在办观察一条。观察带 `Watch`，取舍的 `Latest.Turn` 仍属于原行动。`At` 为请求开始时刻。核对的 `Decision` 为空，失败时 `Latest` 可能仍属于上一轮。|
|`LifeRun(Stop, Detail, Now, Target, Steps, Turns, Events, Next)`|本段真实停止点。`Events.Count ≤ Steps ≤ maxSteps`，`Turns ≤ maxTurns`。尚未结清或中断时 `Next` 可以为空。|
|`AdvanceResult.CanContinue`|只标记步数或提交数软上限。遇到同刻硬限制不能据此恢复。|

诊断含受信侧资料和角色原话，不得直接拼入下一轮提示。历史窗口与业务账本分别由受信驱动和提供者维护。建议在生产环境按访问权限筛选和保存事件。

## 3. 状态转换、复杂度与并发

1. 新分段先清理当前时刻。同刻还有工作时继续单步，预算用完时保留实际位置。若上一项已接纳工作缺少终态，停止并保留原 `WorkRef`。
2. DM 对一个根做判断。`Reconcile` 只核对变更或清理过期原话。`Activity` 等原活动的下一边界。`Observe` 仅写途中感知，`Reconsider` 等待对原行动表态。`ReviewRequired` 保留原位置。`Mind` 可能是续交原话，也可能是需要新观察。
3. 到点后才占用一轮。解释失败时保留同一个窗口内的草稿。角色失败、限流、投递失败均停下，禁止自主重试。模型等待不占用事务或切片门。真实业务效果只能通过原授权路径产生。
4. 尚未到点时带着查询版本推进到已知上界。一次最多走一步且最多一个提交。期间若先有提交，重新清理和预测。每次非空推进、版本冲突、独立核对、决定尝试各计一步。空的清理查询不扣步数。
5. 反馈与行动分别提交。取消不回滚已接纳的工作。事务草稿拒绝时由框架丢弃，恢复时先查原回执，不重发外部输入。达到时限后允许保留长行动。
6. 单应用的各 `MindSession` 共用驱动占用标记、服务限额、迟到任务、未决引用和历史选择。每窗口至多两次，每逻辑时刻至多八次，每个实际服务分钟至多二十四次决定尝试。独立应用分别计数。同一会话并发的显式 `ThinkAsync` 可共享一次在途单轮。独立核对和分段均要求独占。外层负责在运行期间不另行显式推进时钟。

令感知线路数为 n，步骤预算为 s。每次预测的感知排序至多 O(n log n)，打算数量有固定上界。驱动本身最多执行 O(s + 1) 次判断，保留至多 s 条固定字段、有长度限制的事件。业务结算、内核步骤及模型请求各按其自身成本核算，步数不等于网络请求数。

## 4. 入口与失败处理

|入口|行为|
|---|---|
|`MindSession(..., TimeProvider? serviceClock = null)`|最后一个可选参数只计量服务分钟。第一个成功装配的会话绑定该应用的单调时间源，默认 `TimeProvider.System`。后续省略时继承，指定不同对象抛 `InvalidOperationException`。离线测试可独立控制计量，角色逻辑时刻和网络超时不随其变化。|
|`MindSession.RunUntilAsync(TimeSpan target, int maxTurns = 16, int maxSteps = 512, CancellationToken cancellation = default) → Task<LifeRun>`|目标含边界。轮数允许 0 至 256，步数 1 至 4096。参数越界或回退抛 `ArgumentOutOfRangeException`。自动时钟或驱动冲突抛 `InvalidOperationException`。已释放会话抛 `ObjectDisposedException`。|
|`lc.mind.wake() → Awakening`|限 DM 查询。不开窗、不消费、不更新记忆。|
|`lc.dm.next() → Direction`|限 director 查询。只提供上界和建议，不代表对应操作必然仍可执行。|
|`lc.dm.reconcile() → Review`|限 director 提交。重查交接与失效原话，允许在无意识时结清。|
|`AvlsApplication.AdvanceOneAsync(TimeSpan target, long? expectedRevision = null, CancellationToken ct = default) → Task<AdvanceResult>`|限定 `IsManualClock`。版本过时返回 `NotAvailable`，重读后再选择上界。遇到软限制先处理同刻工作。详见[框架手册](framework_dev_doc.md)。|

|`LifeStop`|调用方处理|
|---|---|
|`Horizon`|已处理至目标时刻。可传入更晚目标，已有活动可能跨段。|
|`TurnLimit`|下一次思考已到点，本段没有名额。用正轮数续跑。零轮数可以只推进到第一次需要角色的时刻。|
|`StepLimit`|下段可以传入相同目标。必须先清当前时刻，不能自行假定此刻已全部结清。|
|`ReviewRequired`|保留原键，交受信方核实。确认缺失时不重复下单。|
|`Blocked`|框架预算阻塞。检查宿主限制和已接纳工作的结果，运行器没有恢复授额权限。|
|`Incomplete`|查看 `Detail` 和原工作结果。可能发生限流、失效、服务错误或结果未知。等条件允许再显式续跑。|
|`Cancelled`|用户取消或会话关闭。已完成的提交继续有效，检查实际 `Now` 后决定是否继续。|
|`Unavailable`|应用停止、故障或必要能力无法使用。先处理宿主状态和授权。|

## 5. 分层自查

- [Awakening.cs](../../src/Avls.Life.Mind/Awakening.cs) 只读自身认知，和开窗共用判断。业务新事件通过受限投影进入。
- [Direction.cs](../../src/Avls.Life.Dm/Direction.cs) 依赖 Mind 和 Activity 的受限视图，调用[核对逻辑](../../src/Avls.Life.Dm/Outcomes.cs)的同一判定。
- [LifeLoop.cs](../../src/Avls.Life.Conductor/LifeLoop.cs) 通过 [MindSession](../../src/Avls.Life.Conductor/MindSession.cs) 调用已有角色与解释服务，无业务状态表、台词或动作分支。
- [AvlsApplication](../../src/Avls.Framework/Runtime/AvlsApplication.cs) 和 [BoundedKernelHost](../../src/Avls.Hosting/BoundedKernelHost.cs) 只认识通用版本、推进目标和预算。没有引入 LC 类型。
- [Autonomous.cs](../../samples/Avls.MindLab/Autonomous.cs) 负责装配、输入、证据和复核。只有这里的受信验收代码可以检查具体业务事实。

## 6. 最小可执行示例

使用示范装配，角色只说等一等。初始距饮水 44 分钟，下一分钟出现新感受。第二次决定正好发生在要求的目标时刻，早于默认主动回顾。

```csharp
await using var simulation = Avls.MindLab.LifeAssembly.Build(dryMinutes: 44);
await simulation.StartAsync();
await Avls.MindLab.LifeAssembly.OrientAsync(simulation);
await using var session = new Avls.Life.Conductor.MindSession(simulation, new LifeHandbookActor());
var goal = simulation.Now + TimeSpan.FromMinutes(1);
var result = await session.RunUntilAsync(goal, maxTurns: 2);
if (result.Stop != Avls.Life.Conductor.LifeStop.Horizon || result.Turns != 2 || result.Events[^1].At != goal)
    throw new InvalidOperationException("没有在实际身体变化时再次思考。");

/// <summary>只返回自然语言的手册示例角色。</summary>
sealed class LifeHandbookActor : Avls.Life.Conductor.ICharacter
{
    /// <summary>不主动发起行动，让下一次机会由环境决定。</summary>
    /// <param name="experience">当下主观叙述。</param>
    /// <param name="cancellation">调用截止信号。</param>
    /// <returns>本次原话。</returns>
    public Task<string> DecideAsync(string experience, CancellationToken cancellation) => Task.FromResult("先等等");
}
```

需要断点时设小步数。只在 `StepLimit` 或已补充思考名额的 `TurnLimit` 时继续使用同一应用和目标。不要把所有停止原因写成一个无限重试循环。

## 7. 自动验证

|关注点|覆盖入口|
|---|---|
|预测权限、无副作用、排序、半开时间与提醒|`AwakeningTests`|
|等待、原键、软硬预算、原话恢复、整段与逐步等价|`LifeLoopTests`|
|并发、外部输入、取消、关闭、极端时刻、重连限额与服务分钟边界|`DriveOwnershipTests`|
|实际投入到期和被动受理|`EngagementTests`|
|全天分段等价、睡眠期间核对、跨时刻消息、工资和在途|`AutonomousLifeTests`|
|历史策略随实际驱动切换|`RoleJournalTests.JournalFollowsActualDriver`|
|版本、接纳和重入|`RecoveryTests`、`HostInfrastructureTests`、`HostAndReentrancyR31Tests`|
|证据重建、篡改和不兼容的旧回答|[verify_life_loop.py](../../tools/verify_life_loop.py)|

## 8. 演进与兼容

目前 `--life` 默认使用[协议十五](mind_roster.md)。用 `--life --subjective` 可重现[协议十一](mind_subjective.md)。角色自己决定追求、计划、途中取舍与长期看法。Mind 只保留可见体验、本人原文与已核对进度。续跑继承人设、感知配置与历史策略。

`--life --recorded` 可复现第十四阶段的[价值观形成、冲突与整合](mind_values.md)。协议十保留 `Values.Last` 的原选择条件和 `Values.Principles` 的当前认识，重演与续跑分别核对两者。

第十三阶段的 `--life --identity` 启用[自我概念与人格连续性](mind_identity.md)。协议九区分 `Identity.Last` 决定前的偏好和段末 `Identity.Positions`。允许多次按累计轮数安排离开，续跑只能追加尚未发生的间隔。

第十二阶段的 `--life --reflection` 启用[自我反思](mind_reflection.md)。协议八的 `Reflection.Last` 用于检查本轮实际消费的判断，段末 `Recent` 可能包含之后才收到的凭据。

第十一阶段的 `--life --portfolio` 支持[多项未完事务](mind_portfolio.md)。协议七保留 `Portfolio` 和 `Projects`，区分决定前的回忆、事后的进度与真实业务结果。每次至多新增 12 轮，同来源累计至多 48 轮，旧协议保留原上限。

第十阶段的 `--life --resumable` 支持[搁置、记起与接续](mind_resumption.md)。协议六在每段末尾另记 `Resumption`，普通窗口可以重新选择唯一可见的原事项。`--away` 可在 `Mind` 边界离开，回来先核对未完事项。

第九阶段的 `--life --adaptive` 使用[在办感知与主动中断](mind_interruption.md)。自主协议五记录初始条件、途中观察和重新规划。观察消耗步数，请本人表态才占角色轮次。`--jobs` 可用于计量或在办配置，续跑继承原配置。

第八阶段的 `--life --valuation` 保留[行动价值与达标](mind_value.md)。自主协议四增加冻结的职位表、个人条件和每轮估计。

第七阶段增加 `GoalReview` 思考动因。`--life --planning` 保留当时的 [Mind 长期规划](mind_purpose.md)，`--away` 只允许在确认无在办交接的边界离开，`--resume` 先重建并核对整段自主记录。旧版档案按原协议重演。

第五阶段增加分段入口、单步推进和各自的查询。已有手动 `ThinkAsync`、`ReconcileAsync` 和批量推进仍然可用。历史记录只作为经检查的回答来源，不迁移旧业务终态。单人入口每人对应一个前台位置和至多一个明确暂停的原会话。[第十九阶段](mind_community.md)以作用域划分各人的主体、交接关联、服务预算和私有历史，由全员共享一次时间推进。可执行命令和验收数字见[本阶段报告](mind_life_report.md)。
