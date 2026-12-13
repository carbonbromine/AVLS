# K0 · Foundation.Primitives 入门（Kernel R4.1）

K0 为内核提供名称、身份、句柄、编码值和时间等基础类型。以诊所插件的签到事务为例，沿着注册、调用和结算三个环节，可以看出这些值各自能证明什么。

## 从注册到调用

**命名与所有权。** [NamespaceId](NamespaceId.cs) 和 [SymbolName](SymbolName.cs) 分别表示命名空间和符号名。诊所插件在 `life` 下注册所有者 `clinic`，也可以在 `appointment` 下注册事务 `check_in`。注册事务时传入的 `OwnerId` 决定事务的 `Owner`。事务命名空间可以与插件命名空间不同，内核不会从字符串前缀推导权限。

**实例隔离。** [RuntimeId](RuntimeIdentity.cs) 用于标识和诊断。每个运行实例都有独立的内部作用域 `RuntimeScopeToken`，身份与句柄均受作用域约束。即使另一个实例使用相同的运行名称、符号和注册顺序，也无法凭名字或索引重建本实例的有效能力。

**句柄与授权。** [StateHandle](../State/StateHandle.cs)、[TransactionHandle](TransactionHandle.cs) 和 [QueryHandle](CapabilityIdentity.cs) 用于定位状态、事务和查询。持有句柄不会授予访问权。事务句柄只带有注册信息，实际处理委托由派发层保存。调用方还要满足对应操作的权限条件。

**导出与发现。** `Export` 为已有能力配置公开规则，沿用原句柄和调用入口，无需独立的 `ExportId`。`GrantAccess` 可向指定主体授予指定模式。`Discover` 返回调用者在当时可见的能力和可用模式快照。执行时内核会重新检查权限与动态可用性，即使调用者刚刚发现过该能力，也要处理拒绝回执。

**执行身份。** 假设前台客户端发起诊所签到，诊所事务再同步调用账务事务。在账务事务的执行帧中，`Owner` 是账务所有者，决定当前帧的状态写入边界。`Caller` 是直接发起调用的诊所所有者。`Origin` 仍是前台客户端，用于追溯根来源。诊所必须具有调用账务事务的权限，不能自动继承前台的授权。

## 读懂一次执行回执

Framework 负责业务 DTO、Schema 与编解码。Kernel 保存不透明的 [EncodedValue](EncodedValue.cs)，在注册初值、接纳参数、写入状态和验证返回值等边界检查长度并调用对应的纯验证器。`CopyFrom` 复制输入字节，允许长度为零。应先检查回执状态和 `HasResult`，再读取 `Result`。

下面的 .NET 9 控制台示例只需引用 `Avls.Kernel`。签到协议约定参数和确认结果都编码成零字节。两个客户端使用相同的事务句柄，只有前台获得执行授权。

```csharp
using System;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Runtime.Execution;

var builder = new KernelRuntimeBuilder();
var clinic = builder.RegisterOwner(new("life"), new("clinic"));
var desk = builder.RegisterExternalPrincipal(new("client"), new("desk"));
var guest = builder.RegisterExternalPrincipal(new("client"), new("guest"));
var checkIn = builder.RegisterTransaction(clinic, new("appointment"), new("check_in"),
    (_, input) => input, TransactionPermissions.ExternalExecutable,
    new(RejectionPolicy.Consumable, input => input.Length == 0, result => result.Length == 0));
builder.Export(checkIn, new());
builder.GrantAccess(checkIn, CallerPrincipal.FromExternal(desk), CapabilityAccessModes.Execute);

using var runtime = builder.Build();
var empty = EncodedValue.CopyFrom([]);
var denied = runtime.Execute(runtime.CreateClient(guest), checkIn, empty);
if (denied.Status != ExecuteStatus.Rejected || denied.WorkId is not null || denied.HasResult || denied.Result is not null)
    throw new InvalidOperationException("访客应在接纳前被拒绝，无返回值。");

var accepted = runtime.Execute(runtime.CreateClient(desk), checkIn, empty);
if (accepted.Status != ExecuteStatus.Committed || !accepted.HasResult || accepted.Result?.Length != 0)
    throw new InvalidOperationException("前台应获得有效的零字节结果。");
if (accepted.Now != LogicalInstant.Zero || accepted.SettlementRevision.Value <= accepted.AdmissionRevision.Value)
    throw new InvalidOperationException("同刻接纳和结算应发布不同版本。");
```

## 从一次工作到一次活动

- [WorkId](WorkIdentity.cs) 标识运行实例签发的一次工作，回滚后也不复用。领域层可以自定义 `ActivityId` 串联同一次就诊的签到、检查和结算。取消某个 `WorkId` 不会自动取消整次活动。
- `WorkOrderKey` 先按到期时刻 `DueAt` 排序，同刻再按 `OrderSequence` 先入先出。排序序号不表达业务优先级，急诊分流等规则由领域逻辑决定。
- [Revision](Revision.cs) 记录提交版本，[LogicalInstant](LogicalInstant.cs) 表示逻辑时刻，每刻度 100 纳秒。示例中接纳和结算都发生在零时刻，版本却已递增。要计算经过的时间，应取两个逻辑时刻之差。

完整约束见 [Primitives 手册](../../../../docs/dev/primitives_dev_doc.md)。授权与动态可用性见 [Dispatch 手册](../../../../docs/dev/dispatch_dev_doc.md)。业务类型接入见 [Framework 手册](../../../../docs/dev/framework_dev_doc.md)。在仓库根目录运行 `python tools/verify_examples.py` 可编译并执行上面的示例。
