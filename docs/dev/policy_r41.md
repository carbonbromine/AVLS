# R4.1 模型授权与契约依赖开发手册

## 1. 模块定位与调用关系

模型入口和依赖检查属于可信应用的装配阶段。生成器可以看见源码中写出的属性，只有 `AvlsApplicationBuilder.Build` 能看见完整的主体、导出和授权。Framework 在任何提供者清空声明之前检查这些关系。通过后，继续由同一套内核授权、门控、工作接纳与根结算机制处理每次调用。

```mermaid
flowchart TD
    A[PluginChecks] -->|保留 Consumable 声明来源| G[PluginGenerator]
    G --> M[IAvlsPlugin.Declare]
    B[AvlsApplicationBuilder.Build] --> M
    B --> C[IAvlsPlugin.Configure]
    M --> T[PluginBuilder.DeclareTransaction 或 Query]
    C --> I[PluginBuilder.Grant 和 GrantRead]
    C --> R[RequireCommand / RequireQuery / RequireState]
    B --> D[PluginBuilder.Register]
    D --> J[Bindings]
    B --> V[AvlsApplicationBuilder.ValidatePolicies]
    V --> E[PluginBuilder.ValidateRequirements]
    V --> F[PluginBuilder.ValidateFailureDeclarations]
    V --> P[PluginBuilder.ValidateModelGrants]
    E --> J
    F --> J
    P --> J
    E --> S[ContractCodec.BindingSchema]
    S --> N[ContractNode.Schema]
    B -->|通过全图校验| L[PluginBuilder.Bind]
    L --> K[KernelRuntimeBuilder.GrantAccess 和 GrantRead]
```

插件只在自己的声明作用域描述需求。模型角色由受信启动代码登记。生成器无法从身份字符串推断授权，也无法证明处理器内部的代理分派安全。

## 2. 核心类型与不变量

| 成员 | 生命周期与约束 |
| --- | --- |
| `Handler.Consumable`、`PluginBuilder.Policy.Consumable` | `bool?`。空表示源码省略，假表示显式必达，真表示允许消费业务拒绝。最终内核只有 MustSucceed 和 Consumable 两个策略 |
| `AvlsApplicationBuilder._models` | 由应用登记的主体到两个全限定入口的对应关系。与普通主体、插件名互斥，按序号区分大小写。路由配置只供构建使用 |
| `PluginBuilder._policies` | 装配期间按完整名称和是否为查询分开存放，记录是否导出、是否带动态谓词、策略与契约投影函数。不得用同名查询的导出证明一个命令可用 |
| `PluginBuilder._grants`、`_readers` | 提供方的暂存意图。每次 Bind 在交给内核后清除。依赖声明永远不能代替 Grant 或 GrantRead |
| `PluginBuilder.Requirement` | 记录提供者、目标、精确版本、触发组合和绑定类型。操作输入按 JSON 结构比较。结果按 JSON 结构及可空性比较。状态按 `StateRef<T>` 的完整闭合类型比较 |
| `Bindings` | 单次构建的实际操作、状态与可选缺失信息。绑定完成后冻结，运行时目录从内核已过滤的发现结果投影 |

## 3. 生成、装配和运行算法

1. Roslyn 从 `AttributeData.NamedArguments` 读取 `Consumable`。发现动态导出的 Execute 或 Schedule 命令省略策略时报告 AVLS010 Info。信息诊断保留清单，避免没有模型的旧应用改变行为。
2. 单线程完成声明和配置，冻结各插件的声明入口。保持原有 `Require` 和 `Optional` 的插件存在性与版本检查。依次为所有提供者登记实际符号和句柄，尚未创建 Host。
3. `ValidateRequirements` 在已齐全的目录中按最后一个点切分提供者与局部名，支持含点的插件名。核对种类、版本、导出、触发权限和直接调用方的授权并集。状态要求实际符号已授权。自有能力可以私有，仍受触发上限约束。跨插件预测还必须可消费。
4. 参数记录在提供者程序集内部生成，允许消费端使用不同 CLR 名称。两端都从严格 JSON 契约树产生用于比较的投影。按线上字段名和枚举名排序，移除展示说明，保留范围、单位、长度、可空性、元素限制和枚举值。额外的 `x-number-type` 同时出现在公开契约和装配比较中，防止相同范围内的 int 和 long 被误判为可互换。发现差异即报告首个字段路径。无参重载要求空对象。
5. 若存在模型，先检查所有动态导出的 Execute 或 Schedule 操作是否显式选择策略，包括暂时没有授予模型的操作。再对每个模型逐提供者检查所有 Grant 和 GrantRead。必须同时具有指定 Query 和指定 Execute，额外操作、混合位、排期、状态读授权均失败。意图还要核对声明为真和实际句柄的可消费策略。
6. 全图通过后才执行各提供者的 Bind。装配记录用完清除，内核运行时保留唯一授权表。装配器不可并发修改，构建失败也不能重用。失败不启动 Host，不进入插件生命周期。装配不会调用处理器或动态谓词来推测未来可用性。
7. 发现结果可能在执行前过期。旧模型意图在同刻执行时重检条件，受信主体已排期的动作在到期时重检。允许消费拒绝时，整份业务草稿回滚，单独结算该工作，后续合法输入可继续。必达拒绝、协议投毒或不变量破坏保持故障，已经发布的接纳根仍可检查。

设插件数为 P，导出前的操作声明总数为 O，授权总数为 G，模型数为 M。模型部分的最坏扫描次数为 `O(O + M × (P + G))`。每项依赖只扫描其提供者的有关授权列表，另有两端契约构建、排序和逐字段比较。含 N 个节点、单对象最多 F 个字段的投影，排序开销上界为 `O(N log(F + 1))`，临时空间随契约节点与显示文本总量增长。全图检查保留声明、符号和按需生成的比较对象，不保存对每一对主体和操作的授权副本。以上成本发生在 Build，执行时不反复比较 Schema。

## 4. 公开接口和失败矩阵

| 签名 | 语义 |
| --- | --- |
| `AvlsApplicationBuilder AddModelPrincipal(string id, string observation, string intent)` | 添加一个受限外部主体，触发严格检查。只声明角色与指定入口，仍须提供方分别授权 |
| `void DeclareTransaction<TArgs,TResult>(string name, string description, Access modes, bool? consumable, bool exported, Func<PluginReadContext,bool>? available, Func<PluginTransactionContext,TArgs,TResult> handler, bool nullableResult, string? resultNullability = null)` | 生成器和手写声明共享的单一注册实现。旧 `Transaction` 的 `bool` 参数必须传值，原样转交 |
| `void RequireCommand<TArgs,TResult>(string target, Access modes = Access.Invoke, string version = "1.0", bool nullableResult = false, string? resultNullability = null)` | 要求一个事务支持指定的非空 Invoke、Schedule、Predict 组合。返回 void 时填 VoidResult |
| `void RequireQuery<TArgs,TResult>(string target, string version = "1.0", bool nullableResult = false, string? resultNullability = null)` | 要求可按契约查询。命令和查询都可只写 TResult 泛型实参表示无参 |
| `void RequireState<T>(string target, string version = "1.0")` | 要求可以按 T 读取绑定符号。跨插件只授予读取权 |

引用类型的可空标记在泛型实参中可能被擦除。根结果可空时传 `nullableResult: true`。集合结果按从外到内的元素可空性传位串，1 表示可空，0 表示不可空。例如 `List<string?>` 传 `resultNullability: "1"`，`List<List<string?>>` 传 `"01"`。多余层级或不合法字符导致装配失败。传输对象内部属性按实际元数据判断，不需要另附位串。

| 情形 | 处理结果 |
| --- | --- |
| 主体重复、入口格式错误、依赖模式无效 | 声明时报 ArgumentException。空白或空引用也适用对应参数异常 |
| 已构建后继续声明、缺提供者、类型或限制不符、缺授权、模型配置过宽 | InvalidOperationException。依赖差异包含消费者、提供者、完整目标与期望及实际值 |
| 同一主体对同一操作分次授权 | 正常合并授权位，重复同一权限没有额外效果。每次授权均须合法 |
| 普通应用缺省策略 | 保留原有必达策略。显式 false 也表示必达 |
| 严格应用中动态公开的 Execute 或 Schedule 省略策略 | Build 失败。可信必达命令可显式选择 false |
| 模型意图为 false 或省略，包括无动态谓词的命令 | Build 失败。只有显式 true 可作为指定意图 |
| 模型直接排期或取消 | 排期拒绝且无 WorkId，取消返回 Unauthorized。授权排期的事件主体须另行登记 |
| 已接纳的可消费入口业务失效 | 立即执行返回 Rejected，到期出现 RejectionSettlement，工作不再待处理 |
| 必达拒绝、非法结果、约束失败 | Faulted，当前草稿不发布，后续推进仍报告故障 |

## 5. 分层与安全自检

- `src/Avls.Framework.Generators/{PluginChecks,PluginGenerator}.cs` 仅操作 Roslyn 符号和生成源码。AVLS010 与原 AVLS001 至 AVLS009 的错误编号互不冲突。
- `src/Avls.Framework/Runtime/{ApplicationBuilder,ModelPolicy}.cs` 管理可信身份和装配顺序。模型角色没有硬编码名称。运行阶段只保留取消限制所需的模型身份集合，授权仍由内核决定。
- `src/Avls.Framework/Assembly/{Bindings,PolicyChecks,Requirements}.cs` 保存短期装配证据。`Contracts/{ContractCodec,ContractNode}.cs` 使用同一份可信类型信息进行输入验证和依赖比较，公开 Schema 保留数值宽度。
- `src/Avls.Framework/Capabilities/WorkRef.cs` 在提交取消请求前检查身份。模型客户端由应用保管。严禁直接把 CapabilityClient、原始回执或管理接口交给模型。适配器仍须过滤观察内容、版本、工作号和内部错误，并执行限流与重复请求合并。
- 只检查直接授权无法证明任意代理的内部行为。意图处理器必须校验来源、目标、时限、回合和白名单，严禁把请求中的任意字符串直接交给 Invoke。动态拼接名称和未声明的调用仍依赖内核运行时核验。插件及应用装配代码属于可信代码。

## 6. 最小可编译接入

下例作为 .NET 9 控制台的 Program.cs，启用隐式 using，引用 Framework 并按[生成器手册](framework_generators_dev_doc.md)配置 Analyzer。示例展示受信测试代码通过客户端验证授权，模型本身只接触应用适配器。

```csharp
using Avls.Framework;

await using var app = AvlsApplication.CreateBuilder().UseManualClock()
    .AddModelPrincipal("pilot", "gate.observe", "gate.intent")
    .AddPlugin(new Gate()).AddPlugin(new Data()).Build();
await app.StartAsync();
var client = app.Client("pilot");
Console.WriteLine(client.Query(new("gate.observe")).Result.GetInt32());
Console.WriteLine((await client.ExecuteAsync(new("gate.intent"))).Status);

/// <summary>模型只能使用受信应用绑定的观察与意图入口。</summary>
[Plugin("gate")]
internal sealed partial class Gate : IAvlsPlugin
{
    public void Configure(PluginBuilder b)
    {
        b.RequireQuery<int>("data.read");
        b.Grant("observe", "pilot", Access.Query);
        b.Grant("intent", "pilot", Access.Execute);
    }

    [Query("observe", Description = "观察已授权数值"), Export]
    private int Read(PluginQueryContext ctx) => ctx.Query(new("data.read")).Result.GetInt32();

    [Transaction("intent", Modes = Access.Execute, Description = "提交固定请求", Consumable = true), Export]
    private void Submit(PluginTransactionContext ctx)
    {
        if (ctx.Query(new("data.read")).Result.GetInt32() == 0) ctx.Reject("STALE", "请求失效。");
    }
}

/// <summary>只向模型入口授权查询，外部模型本身没有读权。</summary>
[Plugin("data")]
internal sealed partial class Data : IAvlsPlugin
{
    public void Configure(PluginBuilder b) => b.Grant("read", "gate", Access.Query);

    [Query("read", Description = "读取已取得的证据"), Export]
    private int Read(PluginQueryContext ctx) => 1;
}
```

示例的主体只获两个入口，`data.read` 的直接授权对象为 gate。观察返回 1，提交回执为 Committed。把提供端的 Grant 删除后，Build 会指出 gate 缺少 data.read 查询权。

## 7. 测试与复核

```powershell
dotnet test tests/Avls.Framework.Generators.Tests -c Release --no-restore
dotnet test tests/Avls.Framework.Tests -c Release --no-restore --filter "FullyQualifiedName~Policy"
```

| 验收点 | 实际测试 | 证据 |
| --- | --- | --- |
| B01、B02 | `GeneratorTests.DynamicPolicy_PreservesSourceIntentThroughCompilation` | 真实编译、加载并执行六组 Execute 与 Schedule 的省略、显式假、显式真声明 |
| B01 | `ModelPolicyTests.StaleIntent_RejectsWithoutChangingStateOrBlockingLaterWork` | 发现后改变条件，模型直排零工作，直提与受信排期到期拒绝，后续提交成功 |
| B02 | `ModelGrantViolations_FailDuringBuild`、`ModelIdentity_CannotBeShadowedOrPartiallyRegistered` | 额外提供者、状态读、模式位、非法路线、身份重复在交付前失败 |
| B02 | `ManualRegistrations_ShareStrictPolicy` | 手写注册与生成声明混用，私有、未显式声明、错误策略被拒，合法手写声明可执行 |
| B05 | `MandatoryOrPoisonedWork_FaultsAndRollsBackRoot` | 三项故障保持接纳根，读回状态无变化，后续推进报告 Faulted |
| E01 | `DependencyPolicyTests.RequiredCapabilities_HandleForwardAndCircularReferences` | 两个安装方向均启动成功，真实双向查询、调用和授权读得到相同结果 |
| E01 | `Mismatches_AreActionableBeforeStartup` | 26 种名称、版本、类型、字段、授权、触发或可空性问题，均在生命周期启动前失败 |

## 8. 版本演进与兼容

2026-12-13，R4.1 加入显式模型身份、三态事务声明和消费端依赖。旧 `AddPrincipal`、`Require`、`Optional`、`Transaction(..., bool consumable, ...)` 保持可用。旧生成器已把省略和显式假都写成同一个布尔值，二进制清单无法还原源码意图。迁移到严格装配时用新版生成器重编插件，逐项核实 AVLS010，再按真实业务含义选择策略。装配器即使接到旧的手写或生成清单，也不接受 false 作为模型意图。
