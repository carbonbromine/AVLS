# Framework V1 插件装配与运行手册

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
|`CapabilityRef<TArgs,TResult>`|名称与版本的静态契约，调用者也可按全名提交匿名参数对象。没有权限位。|
|`Bindings`|本实例私有的名字、种类、版本、契约和句柄映射。冻结后只读，能力发现只投影本次内核发现结果。|
|`PluginReadContext / PluginQueryContext`|受限状态和当前时刻，查询可嵌套只读调用。只在本次同步回调的当前线程有效。|
|`PluginTransactionContext`|读 Before、写本地符号、Invoke、Schedule、Reject、Discover。Origin 是最初来源，Caller 是本帧直接调用者，Owner 是当前插件。|
|`IPluginLifetime`|启动按安装顺序，停止逆序。外部异步任务监听 Stopping，在 StopAsync 中回收。禁止在内核回调等待网络。|

## 3. 声明、绑定与执行

1. 先收集插件身份、版本和外部主体，再按显式安装顺序收集所有声明。Validate 封闭声明并验证依赖。允许循环依赖，不在声明时查找对方的真实句柄。依赖不自动授予权限。
2. 首轮创建 Owner、状态、事务和查询。第二轮处理公开策略、预测、状态读授权与能力授权。检查本地所有权、主体种类和触发模式，随后清除装配期授权清单。装配失败不会交付半成品。
3. 由生成的参数记录和已声明 DTO 形成受控类型树，驱动说明、Schema、编码、验证与解码。拒绝多余字段、重复键、缺字段、错误 null、非有限数及超限值。无参使用 `{}`，void 结果有独立的 VoidResult 类型。受信构造器和 getter 必须无副作用。详见 [契约及诊断](framework_generators_dev_doc.md)。
4. 每次 Get 都产生独立业务值，Set 立即编码。内部查询读当前草稿，外部查询读已提交根。嵌套调用的成功只代表当前帧结束。上下文内编解码错误会通过 FailProtocol 标记违规，即使业务捕获异常也不能发布半成品。
5. 外部宿主调用 Client 时固定身份，仅交付该客户端。模型获得 Discover 返回的描述和 Schema，通过 QueryJson 或 ExecuteJsonAsync 回传名称和参数。每次由内核复核授权、动态条件及实际状态。不得向模型传递应用对象、句柄、调用者选择器或未过滤异常。

## 4. 接口与失败矩阵

|入口|语义|失败处理|
|---|---|---|
|`AddPlugin / AddPrincipal / Build`|按安装顺序固定身份，默认版本 1.0，跨主体操作先标记 [Export] 再 Grant|重名、重复状态、非法授权、缺必需依赖、已安装但版本不符，拒绝装配|
|`Require / Optional / Grant / GrantRead`|精确版本、最小操作集，状态只授予插件读取|未装的可选依赖在 TryInvoke 时返回 NotAvailable。未知外部主体不能签发客户端|
|`States.Get / GetBefore / Set`|本地 StateRef 或只读全名，Set 只接收 StateRef|无权限、失效帧、错误类型或非法写入使当前回调失败|
|`TryInvoke / Invoke / Query`|按名字或支持的静态引用同步访问|必要 Invoke 无结果时 Reject。对可选公开操作检查 TryInvoke 状态，处理 Unauthorized、InvalidInput、NotAvailable|
|`ExecuteAsync / Query / ExecuteJsonAsync / QueryJson`|检查 Status 和 HasResult，再读 Result。JSON 返回原始结果文本|未知名字、私有能力不泄露目录。编码失败 InvalidInput，接纳失败可返回 Rejected，回调错误 Faulted|
|`ScheduleAsync`|绝对时刻，仅确认接纳，回执工作号只作关联|过去时间拒绝，执行时重新检查，不能把接纳当作完成|
|`StartAsync / AdvanceToAsync / StopAsync`|手动推进返回本次提交。关闭停止新请求，释放租约后逆序清理|手动预算耗尽可再次推进同一目标。自动故障由 ClockCompletion 暴露。停止收集清理异常，已停止不可重启|

## 5. 预测、时钟与依赖检查

- `builder.Linear(level, _ => -1).OnCrossBelow(30, "stop")` 用每秒速率注册。`OnCrossAbove` 同理。模型以起点值建立区间函数，首个满足阈值的正 tick 和演化共用同一公式。初始等于阈值时不重发。同刻按注册和产生次序。自定义 `Model` 由 IIntervalModel 提供精确首交解，框架检查邻近 tick，求解器仍负责全区间首次性。
- `Predict` 提供候选，`Evolve` 按过去区间积分，`Coordinate` 在边界末尾运行，`Constraint` 校验最终状态。离散伤害直接在写入事务 Invoke 必要调整。插件不能等待下一次时钟修补硬约束。
- 默认每分钟按单调时间提出目标。`UseManualClock` 禁止自动请求，`UseAcceleratedClock` 使用有限正倍率。Pause 暂停新目标，Resume 重建锚点，SetSpeed 保留旧倍率累计量，已提交请求仍能结算。定时通知合并不会丢失累计时间。单次只推进一个目标，自动预算耗尽让出调度后续推，无版本进展则报告故障。应用的 `AutomaticBudgetExhaustions` 只累计自动目标实际收到的预算耗尽回执。
- Framework 只引用 Kernel 和 Hosting。没有第二份状态、事件队列、最终权限表或时间边界裁决。依赖检查见 `tools/verify_boundaries.py`。

## 6. 最小可编译示例

控制台引用 Framework 和 [生成器手册](framework_generators_dev_doc.md) 所示 Analyzer，启用隐式 using。业务方法不接触真实句柄。

```csharp
using Avls.Framework;

await using var app = AvlsApplication.CreateBuilder().UseManualClock()
    .AddPrincipal("console").AddPlugin<CounterPlugin>().Build();
await app.StartAsync();
var reply = await app.Client("console").ExecuteAsync<int>("counter.add", new { delta = 2 });
if (!reply.HasResult || reply.Result != 2) throw new InvalidOperationException();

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

## 7. 测试映射

|路径|核查点|
|---|---|
|tests/Avls.Framework.Tests/AssemblyTests.cs|循环依赖、可选缺失、非法装配、解码隔离、协议故障与实例隔离|
|tests/Avls.Framework.Tests/ClockTests.cs|可控单调时钟、十阈值、同刻次序、暂停、预算、错误求解器与自动推进故障传播|
|tests/Avls.Framework.Generators.Tests/GeneratorTests.cs|真实编译、DTO、严格解码、错误诊断|
|tests/Avls.Kernel.Tests/Acceptance/LifeCoreAcceptanceTests.cs、R31DomainCasesAcceptanceTests.cs|独立程序集协作、模拟模型、离散与连续路径|

## 8. 演进

V1 将 JSON 和业务类型移到可信 SDK。生成器与 Framework 共用声明，手写注册入口供生成代码和诊断负载使用。应用一次装配，不支持运行期换插件、任意程序集激活或持久化恢复。
