# Foundation.State 开发手册（Kernel R4，K0）

模块路径为 `src/Avls.Kernel/Foundation/State/`。权威状态只持有不可变字节值和逻辑版本，上层契约负责把业务对象编码为字节。

## 1. 组件与依赖

```mermaid
flowchart TD
    StateRegistry --> StateDescriptor
    StateRegistry --> StateStore
    StateDescriptor --> StateHandle
    StateDescriptor --> PayloadValidator
    StateHandle --> OwnerId
    StateSnapshot --> StateStore
    StateSnapshot -.实现.-> IReadOnlyStateView
    StateStore --> StateCell
    StateStore -->|校验完整句柄| StateRegistry
    StateCell --> EncodedValue
    StateCell --> Revision
```

注册表负责装配与冻结，每份状态树只保存指向相同冻结注册表的引用。外部主体不能通过运行时客户端获取管理员快照。

## 2. 类型与字段

| 类型 | 不变量 |
|---|---|
| `StateHandle` | 同时校验内部作用域、`SlotIndex`、`Owner` 和 `Name`，禁止只凭整数索引访问。 |
| `StateRegistrationOptions.ValueValidator` | 非空纯回调，初值与后续写入同规验证。 |
| `StateDescriptor.AllowedReaders` | 空集合表示私有，读权只在冻结前追加。所有者天然可读，无需在集合中出现。 |
| `StateCell` | `EncodedValue Value` 与 `Revision LastWriteRevision` 原子替换。初值版本为零。 |
| `StateStore` | 使用 `ImmutableDictionary<int, StateCell>` 共享未改写路径，不能直接发布草稿。 |
| `IReadOnlyStateView` | 只读契约，受限实现按回调帧校验线程和生命周期。 |
| `StateSnapshot` | 可信管理员持有的不可变快照，读取权覆盖全根，支持并发读取。 |

## 3. 装配、写入和并发

1. `Register` 验证所有者、名称、初始载荷和回调。失败不占名称或整数槽号。相同局部名称仅要求在同一所有者内唯一。
2. 所有主体、状态注册完成后，用 `GrantRead` 增补读取方，重复授权幂等，跨实例无效。冻结生成根时清空初值列表，防止初始化缓冲区在状态更新后被注册表长期保活。
3. 读取先解析完整句柄再校验读权，权限错误不会返回隐藏名称。`CanRead` 可用于已知句柄的目录投影。实际读取仍重新鉴权。
4. 写入先确认当前执行帧属于状态所有者，再验证长度与内容，最后替换持久树单元。验证器不能访问同实例状态。失败由事务上下文投毒，即使捕获异常也无法提交。
5. 访问持久树和更新路径成本为 O(log N)，内容验证成本另计。快照持有旧树引用，发布新根时旧版本保持不变。需要修改数组时用 `ToArray()`，写回必须重新创建编码值。

## 4. 接口与失败矩阵

| 入口 | 正常行为 | 异常或否决 |
|---|---|---|
| `RegisterState(owner, name, initialValue, options)` | 返回唯一状态句柄 | 初值非法、跨实例或缺验证器抛参数异常。重复或已冻结抛 `InvalidOperationException` |
| `GrantRead(handle, reader)` | 追加读权 | 非法句柄或读者抛参数异常，冻结后抛操作异常 |
| `CanRead(handle)` | 有权为真，未授权为假 | 默认、伪造或跨实例句柄抛参数异常 |
| `Read(handle)`、`GetLastWriteRevision(handle)` | 返回原始不可变值或版本 | 越权抛 `UnauthorizedAccessException`，包括受限查询与预测 |
| `TryRead(handle, out value, out revision)` | 仅单元缺失可返回假 | 不吞权限错误、过期或跨实例错误 |
| `IReadOnlyStateView.FailProtocol(message)` | 受限视图先通知所属回调记录故障，独立快照无待结算根 | 均抛 `InvalidOperationException`，捕获不能清除记录 |
| `TransactionContext.Write(handle, value)` | 修改当前草稿 | 越权、非法载荷、验证异常或非法作用域使根回滚 |

## 5. 依赖边界

`StateRegistry.cs` 与 `StateStore.cs` 只依赖 BCL 及同层 Primitives，不引用事务、运行时、宿主或业务契约。可信快照内部使用空读取身份。它与描述符上的读权限集合含义不同，后者永远非空引用。插件获得的预测、查询及约束视图必须绑定具体读取方。

## 6. 可编译示例

```csharp
using System;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Runtime.Execution;

var builder = new KernelRuntimeBuilder();
var writer = builder.RegisterOwner(new("demo"), new("source"));
var reader = builder.RegisterOwner(new("demo"), new("observer"));
var value = EncodedValue.CopyFrom([7]);
var key = builder.RegisterState(writer, new("counter"), value, new(v => v.Length == 1));
builder.GrantRead(key, reader);
using var runtime = builder.Build();
var snapshot = runtime.GetSnapshot(); // 只在可信装配端检查初始版本
if (!snapshot.TryRead(key, out var bytes, out var revision)) throw new InvalidOperationException();
Console.WriteLine($"{revision.Value} {bytes.ToArray()[0]}");
```

## 7. 反例测试

| 测试 | 验收点 |
|---|---|
| `tests/Avls.Kernel.Tests/Foundation/State/StateIsolationTests.cs` 的 `StateRegistry_ValidationAndRegistrationRules_ShouldBeEnforced` | 私有、初值、失败不占槽、单值上限、写入与冻结 |
| 同类的 `StateStoreAndSnapshot_AllowedReadersAndSnapshotImmutability_ShouldHold` | A01–A03 所有者自读、显式授权、无权读取和尝试写入、跨实例伪造、千次并发读取 |
| 同类的 `BinaryPrimitiveRoundTrip_PreservesNonZeroTimeAndVersion` | 非零时间、区间与版本经外层二进制协议往返 |
| `TransactionSessionTests` 的 F01–F05、F24 | 越权投毒、跨线程、临时写入和回滚 |
| `EncodedContractTests` 的 C05–C07 | 私有槽位非法写入与嵌套错误阻断提交，快照和约束中的协议失败 |

## 8. 演进记录

R3.1 及以前使用泛型状态键和不同存储分支。2026-12-13 的 R4 只保留 `StateHandle` 和 `EncodedValue`，撤销原先空读者列表隐式共享的行为。迁移时逐个登记跨所有者读取方，调用方需显式处理编码结果。
