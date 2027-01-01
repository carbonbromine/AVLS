# Framework V1.1 插件装配与运行手册

## 1. 组件与依赖

`src/Avls.Framework` 的公开类型使用 `Avls.Framework` 命名空间。业务项目引用本项目，生成器只作为 Analyzer 加载。插件程序集由启动端显式安装。插件必须可信，不能把同进程程序集当作安全沙箱。

```mermaid
flowchart TD
  Plugin[插件分部类] --> Plan[PluginBuilder]
  App[AvlsApplicationBuilder] --> Plan
  Plan --> Bindings[每实例 Bindings]
  Plan --> KernelBuilder[KernelRuntimeBuilder]
  Plan --> Tree[契约树与严格 JSON]
  KernelBuilder --> Runtime[KernelRuntime]
  Client[CapabilityClient] --> Bindings
  Client --> Reader[RuntimeClient]
  Reader --> Runtime
  Client --> Host[BoundedKernelHost]
  Clock[AvlsApplication 时钟] --> Host
  Host --> Lease[KernelDriverLease]
  Lease --> Runtime
```

## 2. 对象与生命周期

|对象|职责与边界|
|---|---|
|`IAvlsPlugin`|生成器实现 Declare，业务 Configure 只补充依赖、模型或授权。普通事务参数由生成器归并。|
|`StateRef<T>`|本地名、说明、初值字节和受控契约。Define 立即封存初值，不绑定运行时。不得把业务可变字段当作权威状态。|
|`CapabilityRef`|名称与版本的静态契约，调用者也可按全名提交匿名参数对象。没有权限位。|
|`Bindings`|本实例私有的名字、种类、版本、契约和句柄映射。冻结后只读，能力发现只投影本次内核发现结果。|
|`PluginReadContext / PluginQueryContext`|受限状态和当前时刻，查询可嵌套只读调用。只在本次同步回调的当前线程有效。|
|`PluginTransactionContext`|读 Before、写本地符号、Invoke、Schedule、Reject、Discover。Origin 是最初来源，Caller 是本帧直接调用者，Owner 是当前插件。|
|`IPluginLifetime`|启动按安装顺序，停止逆序。外部异步任务监听 Stopping，在 StopAsync 中回收。禁止在内核回调等待网络。|

### 启动、运行与停止

1. `StartAsync()` 按安装顺序调用每个生命周期插件。生命周期门串行化启动，排队者取得门后重新检查状态。每项调用前，启动者在短锁内检查停止并取得该插件，随后在锁外调用。正常返回即交付资源，框架先记录成功前缀再检查取消。抛错或取消的插件必须自行释放未交付的资源。
2. `StopAsync()` 和 `RunAsync(ct)` 的外部取消都能在启动期间发布 `Stopping`，无需先取得生命周期门。`RunAsync` 在启动前注册外部信号，直到收尾后才解除注册。预取消直接关闭未启动的实例，不启动插件、宿主或时钟。插件若暂时忽略令牌，停止仍要等它返回，不会并发调用同一插件的启动和停止。
3. 完成最后一个插件并采样单调时间后，启动者在同一短锁内检查停止并认领运行阶段。停止先到则跳过宿主和时钟。认领先到则启动者持生命周期门完成构造，清理者等它交还后回收全部已创建资源。时间源、宿主构造和插件调用均在短锁外执行。
4. 首次取消同步置位令牌，应用保留 `CancelAsync()` 返回的回调任务。启动者在等待清理前释放生命周期门。唯一清理者先关闭宿主，尚无宿主时释放运行实例，随后依次等待首次取消回调、自动时钟，最后逆序停止成功插件。这个顺序允许回调等待已排队的宿主请求。回调和插件自身不能反过来等待应用关闭完成。
5. 启动和清理各遍历至多一次生命周期插件，框架只用计数记录连续成功项。等待时长取决于已开始的宿主单步、回调和插件何时返回。各阶段错误独立收集，宿主报告故障后仍尝试其余清理。

|调用场景|调用者观察到的结果|
|---|---|
|直接启动途中被停止|合作式取消。已正常交付的插件即使刚刚收到停止也会被释放一次。关闭后再启动抛出 `InvalidOperationException`。|
|`RunAsync` 收到停止信号|已发出停止请求后，携带应用令牌或无令牌的合作式取消在清理成功时正常完成。停止前主动取消或携带其他令牌的取消仍传播。清理错误通过 `AggregateException` 传播，真实启动错误不会因同时停止而丢失。|
|插件启动失败|清理成功时传播原始异常和堆栈。清理也失败时以 `AggregateException` 同时报出启动错误和各阶段失败。|
|并发停止和释放|清理中的 `StopAsync`、`DisposeAsync` 等待同一结果。清理结束后重新调用成功返回，不重试、不重复报告。已参与的运行入口仍会看到该轮清理错误。|

## 3. 声明、绑定与执行

1. 先收集插件身份、版本和外部主体，再按显式安装顺序收集所有声明。Validate 封闭声明并验证依赖。允许循环依赖，不在声明时查找对方的真实句柄。依赖不自动授予权限。
2. 首轮创建 Owner、状态、事务和查询。第二轮处理公开策略、预测、状态读授权与能力授权。检查本地所有权、主体种类和触发模式，随后清除装配期授权清单。装配失败不会交付半成品。
3. 由生成的参数记录和已声明 DTO 形成受控类型树，驱动说明、Schema、编码、验证与解码。拒绝多余字段、重复键、缺字段、错误 null、非有限数及超限值。无参使用 `{}`，void 结果有独立的 VoidResult 类型。受信构造器和 getter 必须无副作用。详见 [契约及诊断](framework_generators_dev_doc.md)。
4. 每次 Get 都产生独立业务值，Set 立即编码。内部查询读当前草稿，外部查询读已提交根。嵌套调用的成功只代表当前帧结束。上下文内编解码错误会通过 FailProtocol 标记违规，即使业务捕获异常也不能发布半成品。
5. 外部宿主调用 Client 时固定身份，仅交付该客户端。严格模型经 [受限适配器](life_r41.md) 获得固定工具和已感知事实。受信适配器保管客户端，禁止向模型转交原始 Discover 元数据和执行回执。每次由内核复核授权、动态条件及实际状态。不得向模型传递应用对象、句柄、调用者选择器或未过滤异常。

### 跨插件调用迁移

- 调用方使用 `ctx.Invoke(new("clinic.register", "1.0"), new { session = "am" })`。动态发现时使用 `new CapabilityRef(tool.Name, tool.Version)`。同一套参数编码支持匿名对象、受支持的 DTO、JsonElement 或显式包装的原始文本 `new JsonArguments(text)`。普通字符串保持字符串含义。
- 直接读取 `receipt.Result.GetProperty("number").GetInt32()`。也可用 `receipt.Result.ReadAs<LocalReceipt>()` 在本地严格检查并构造副本。无需引用对方类型。先检查回执与空值，局部映射不产生新的调用，外部映射失败不能撤销已提交的执行。
- 原有泛型调用、Try 系列调用和 JSON 专用入口合并。必要 Invoke 前置失败拒绝根，必要 Query 失败抛异常。显式选择 `failure: FailureMode.Optional` 只改变前置失败处理。子处理器 Reject 和协议故障仍向外传播。业务返回 false 仍属于成功调用。
- `RequireCommand("clinic.register")` 与 `RequireQuery("clinic.status")` 核对存在、版本、模式与授权。需要提前锁定结构时使用泛型依赖声明，输入和输出均按规范化契约比较。状态读取维持原有类型检查。

### 同一个应用内安装多组插件

`PluginScope` 为本组主体和插件分配单段前缀。用同一个作用域对象调用 `AddPrincipal`、`AddModelPrincipal` 和 `AddPlugin` 的作用域重载。局部调用和状态声明保持原名，顶层插件需要显式导入。其使用权限仍由原授权决定。只有全局主体能以完整名称引用已获授权的局部成员。不能把另一个组的前缀作为公共导入，不能重用组名伪装已有成员。

内核始终使用完整真实身份。应用宿主用 `scope.Member("director")` 取得组内身份的全名，客户端用局部名字发起原调用。对模型入口逐个检查最小白名单。`app.ModelScopes` 按名称序数顺序枚举有模型身份的组。见[多组装配](mind_community.md)。

## 4. 接口与失败矩阵

|入口|语义|失败处理|
|---|---|---|
|`AddPlugin / AddPrincipal / Build`|按安装顺序固定身份，默认版本 1.0，跨主体操作先标记 [Export] 再 Grant|重名、重复状态、非法授权、缺必需依赖、已安装但版本不符，拒绝装配|
|`Require / Optional / Grant / GrantRead`|精确版本、最小操作集，状态只授予插件读取|未装的可选依赖在可选调用时返回 NotAvailable。未知外部主体不能签发客户端|
|`States.Get / GetBefore / Set`|本地 StateRef 或只读全名，Set 只接收 StateRef|无权限、失效帧、错误类型或非法写入使当前回调失败|
|`Invoke / Query`|按名称和版本引用同步访问|必要 Invoke 无结果时 Reject。对可选公开操作显式传入 FailureMode.Optional 并检查状态，处理 Unauthorized、InvalidInput、NotAvailable|
|`ExecuteAsync / Query`|检查 Status 和 HasResult，再读 Result。返回独立 JsonElement|未知名字、私有能力不泄露目录。编码失败 InvalidInput，接纳失败可返回 Rejected，回调错误 Faulted|
|`ScheduleAsync`|绝对时刻，仅确认接纳，回执工作号只作关联|过去时间拒绝，执行时重新检查，不能把接纳当作完成|
|`StartAsync / AdvanceToAsync / StopAsync`|手动推进返回本次提交。关闭停止新请求，释放租约后逆序清理|手动步数或提交数耗尽可再次推进同一目标。同刻限制须先解除。自动故障由 ClockCompletion 暴露。停止收集清理异常，已停止不可重启|
|`AdvanceOneAsync(TimeSpan target, long? expectedRevision = null, CancellationToken ct = default)`|只适用于 `IsManualClock`。至多一步且至多一个提交。目标等于 Now 时只清到期工作。可传查询版本，让宿主在安全点核对。|版本已变返回 `NotAvailable` 和空记录。`Succeeded` 表示已到目标且同刻已清。`CanContinue` 仅在触及步数或提交数软限制时为真。遇到同刻硬限制停下，不能自动授额。|

## 5. 预测、时钟与依赖检查

- `builder.Linear(level, _ => -1).OnCrossBelow(30, "stop")` 用每秒速率注册。`OnCrossAbove` 同理。模型以起点值建立区间函数，首个满足阈值的正 tick 和演化共用同一公式。初始等于阈值时不重发。同刻按注册和产生次序。自定义 `Model` 由 IIntervalModel 提供精确首交解，框架检查邻近 tick，求解器仍负责全区间首次性。
- `Predict` 提供候选，`Evolve` 按过去区间积分，`Coordinate` 在边界末尾运行，`Constraint` 校验最终状态。离散伤害直接在写入事务 Invoke 必要调整。插件不能等待下一次时钟修补硬约束。
- 默认每分钟按单调时间提出目标。`UseManualClock` 禁止自动请求，`UseAcceleratedClock` 使用有限正倍率。Pause 暂停新目标，Resume 重建锚点，SetSpeed 保留旧倍率累计量，已提交请求仍能结算。定时通知合并不会丢失累计时间。单次只推进一个目标，短预算用尽让出调度后续推，同刻硬限制等凭据解除或关闭。应用的 `AutomaticBudgetExhaustions` 只累计自动目标实际收到的预算耗尽回执。
- Framework 只引用 Kernel 和 Hosting。没有第二份状态、事件队列、最终权限表或时间边界裁决。依赖检查见 `tools/verify_boundaries.py`。

### 同刻恢复与结算

- `WithRuntimeLimits(maxSameInstantWork, maxPendingWork, maxExtraWork, maxRecoveries, historyCapacity)` 分别默认 256、4096、4096、16、256。前两项正数，后三项非负，与 `WithBudgets` 顺序独立。禁止把提升限额当成自动恢复。
- 受信端读取 `Blocked` 并调用 `RecoverAsync(block, additional)`。过期、越限或已停止返回空，暂停时确认授额并等自动恢复。只允许正增量。即时执行受阻也要推进 Now。自动时钟只保留一个活动目标，原请求的 Steps 与 Commits 是当次切片的实际工作。
- `client.Inspect(reply.Work)` 校验主体和实例，再查已发布的工作表与历史。Pending 包括真实故障保留下来的工作。Committed、Rejected、Cancelled 只代表已观察到终态。UnknownExpired 下不能假定成功或补发。当前读取成本与待处理量及保留的历史和取消明细总量相关，客户端不缓存载荷。
- `client.CancelAsync(work)` 和 `app.CancelAsAdminAsync(work)` 通过宿主排队。成功返回是否实际移除，重复取消为 false。模型与无权主体不能取消。取消令牌只撤回未接纳请求。事务内取消、批量排期、可选查询见 [专题](batch_r41.md)，主体声明和契约依赖见 [装配专题](policy_r41.md)。

### 积分和最终验证

用 `EvolveFromBefore(Action<IntervalContext>)` 从 Start、Duration 和 Before 计算本插件 Set 的终值。读取对象与可写对象类型分离。一次性产出必须有业务去重，连续量按整数单位保留余数。旧 Evolve 继续用于确实需要读取当前草稿的规则。用 `ValidateTransition(Action<TransitionContext>)` 核对 Before、Current、Now、Duration 和 WrittenKeys。`Now` 是草稿的绝对逻辑时刻，`Duration` 是与上一根的时间差。核对票据时间或到岗截止时应使用前者。离散根即使时间差为零也有绝对时刻。初始两端相同，无写入。写回同值也计入，写集按可见全名排序，枚举时扫描状态槽。越权、逃逸及不变量破坏都会阻止根发布。

## 6. 最小可编译示例

控制台引用 Framework 和 [生成器手册](framework_generators_dev_doc.md) 所示 Analyzer，启用隐式 using。业务方法不接触真实句柄。

```csharp
using Avls.Framework;

await using var app = AvlsApplication.CreateBuilder().UseManualClock()
    .AddPrincipal("console").AddPlugin<CounterPlugin>().Build();
await app.StartAsync();
var reply = await app.Client("console").ExecuteAsync(new("counter.add"), new { delta = 2 });
if (!reply.HasResult || reply.Result.GetInt32() != 2) throw new InvalidOperationException();

/// <summary>通过授权入口累加私有状态。</summary>
[Plugin("counter")]
public sealed partial class CounterPlugin : IAvlsPlugin
{
    private static readonly StateRef<int> Count = StateRef.Define("count", 0);

    /// <summary>控制台只可执行累加。</summary>
    /// <param name="builder">当前插件声明。</param>
    public void Configure(PluginBuilder builder) => builder.Grant("add", "console", Access.Execute);

    [Transaction("add", Modes = Access.Execute, Description = "增加计数并返回新值。")]
    [Export]
    private int Add(PluginTransactionContext ctx, [System.ComponentModel.Description("增加量")] int delta)
    {
        var next = checked(ctx.States.Get(Count) + delta);
        ctx.States.Set(Count, next);
        return next;
    }
}
```

下面在同一逻辑时刻显式恢复第二次提交。验证过程中不重新发起业务动作。

```csharp
using Avls.Framework;

await using var limited = AvlsApplication.CreateBuilder().UseManualClock()
    .WithRuntimeLimits(maxSameInstantWork: 1).AddPrincipal("console").AddPlugin<CounterPlugin>().Build();
await limited.StartAsync();
var client = limited.Client("console");
await client.ExecuteAsync(new("counter.add"), new { delta = 1 });
var second = await client.ExecuteAsync(new("counter.add"), new { delta = 1 });
if (limited.Blocked is not { } blocked || second.Work is not { } work ||
    client.Inspect(work) != WorkState.Pending) throw new InvalidOperationException();
var resumed = await limited.RecoverAsync(blocked, 1);
if (resumed?.Status != CallStatus.Succeeded || client.Inspect(work) != WorkState.Committed)
    throw new InvalidOperationException();
```

## 7. 测试映射

|路径|核查点|
|---|---|
|tests/Avls.Framework.Tests/AssemblyTests.cs|循环依赖、可选缺失、非法装配、解码隔离、协议故障与实例隔离|
|tests/Avls.Framework.Tests/LifecycleTests.cs，F-T01–06、F-T12|直接与外部停止、预取消、等待不合作插件、成功前缀、并发启动、时间源屏障覆盖运行阶段认领前后|
|tests/Avls.Framework.Tests/LifecycleTests.cs，F-T07–11|多方共享清理结果、独立错误传播、停止回调等待排队 Execute 回执、首次取消回调尚未退出|
|tests/Avls.Framework.Tests/ClockTests.cs|可控单调时钟、十阈值、同刻次序、暂停、预算、错误求解器与自动推进故障传播|
|tests/Avls.Framework.Generators.Tests/GeneratorTests.cs|真实编译、DTO、严格解码、错误诊断|
|tests/Avls.Kernel.Tests/Acceptance/LifeCoreAcceptanceTests.cs、R31DomainCasesAcceptanceTests.cs|独立程序集协作、模拟模型、离散与连续路径|
|tests/Avls.Framework.Tests/RecoveryTests.cs|自动和手动受阻、代次、并发关停、保留期、序列化|
|`RecoveryTests.AdvanceOneHonorsObservationRevision`、`AdvanceOneReturnsAtTheFirstBoundaryAndPreservesFifo`、`AdvanceOneCannotMaskHardLimit`|旧查询拒绝、先处理实际边界和到期工作、短预算不能覆盖硬限制|
|tests/Avls.Framework.Tests/TransitionTests.cs|起点积分、写集、约束、视图失效|
|tests/Avls.Framework.Tests/PluginScopeTests.cs|作用域身份、公开依赖、调度归属、隔离回滚与每个模型主体的白名单|

## 8. 演进

2027-01-01，支持在一个内核中装配独立作用域和公共提供者。未使用作用域的插件保持原命名。

2026-12-29，增加手动单步和可选查询版本。原批量推进预算和自动时钟行为保持。见[按需选择推进上界的应用示例](mind_life_loop.md)。

2026-12-13，V1.1 基础设施修正将停止通知提前到插件启动阶段，统一启动失败、外部取消和主动关闭的收尾流程。

2026-12-13，V1.1 增加原工作查询、受信恢复、受限前后视图和严格模型身份。原有位置构造和解构保持，新增属性参与记录相等性。

V1 将 JSON 和业务类型移到可信 SDK。生成器与 Framework 共用声明，手写注册入口供生成代码和诊断负载使用。应用一次装配，不支持运行期换插件、任意程序集激活或持久化恢复。
