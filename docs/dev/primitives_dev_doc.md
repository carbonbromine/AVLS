# Foundation.Primitives 开发手册（Kernel R4，K0）

源码位于 `src/Avls.Kernel/Foundation/Primitives/`。本层只定义时间、身份、触发模式和不透明字节序列。涉及应用 DTO 的开发者应另读 [Framework 手册](framework_dev_doc.md)。

## 1. 定位与依赖

```mermaid
flowchart TD
    NamespaceId --> SymbolRules
    SymbolName --> SymbolRules
    RuntimeId --> SymbolRules
    RuntimeScopeToken --> RuntimeId
    RuntimeScopeToken --> PayloadValidator
    PayloadValidator --> EncodedValue
    CallerPrincipal --> OwnerId
    CallerPrincipal --> ExternalPrincipalId
    OwnerId --> RuntimeScopeToken
    ExternalPrincipalId --> RuntimeScopeToken
    TransactionHandle --> OwnerId
    QueryHandle --> OwnerId
    WorkId --> RuntimeScopeToken
    WorkOrderKey --> LogicalInstant
    LogicalInterval --> LogicalInstant
```

`RuntimeId` 可用于诊断。同名实例各自创建独立的 `RuntimeScopeToken`，后者只对内核内部可见。相同的注册次序、相同的运行实例名称和相同的局部名称都不能证明两个句柄来自同一实例。

## 2. 核心类型与字段不变量

| 类型 | 约束 |
|---|---|
| `EncodedValue` | 密封类，私有数组由工厂单次复制。长度可为零，不允许空引用替代结果。 |
| `PayloadValidator` | 同步纯函数，只能检查传入数据。装配者必须显式决定契约，对任意字节协议可传 `PayloadValidators.AnyBytes`。 |
| `LogicalInstant.Ticks` | 有符号 64 位坐标，一刻度为 100 ns，原点为零。负值合法。 |
| `LogicalInterval` | 正长度半开区间，差值须能用 `TimeSpan` 表示。 |
| `Revision.Value` | 非负逻辑提交序号，与经过的真实时长无关。 |
| `NamespaceId`、`SymbolName`、`RuntimeId` | 长度 1–128，每段匹配 `[a-z][a-z0-9_-]*`，点分段。默认值无效。 |
| `OwnerId`、`ExternalPrincipalId` | 各自有实例作用域、正序号与名称。外部主体没有写权帧。 |
| `CallerPrincipal` | 保留直接调用者的真实身份种类。管理员主体仅限内部构造。 |
| `TransactionHandle`、`QueryHandle` | 实例、注册序号、所有者和注册符号。事务额外包含触发权限及默认拒绝策略。无委托和 CLR 载荷类型。 |
| `WorkId`、`WorkOrderKey` | 前者跨回滚永不复用，后者仅按到期时刻和排序序号决定 FIFO。 |

## 3. 算法、生命周期与成本

1. `CopyFrom` 复制调用方片段。之后调用方可以复用源数组。状态、草稿、快照和排队工作可安全共享同一值对象。
2. `CopyTo` 写入调用方提供的空间，`ToArray` 每次给出独立副本。不存在公开的底层内存、数组段或指向私有数组的跨度。复制时间为 O(B)，其中 B 是载荷字节数。读取长度为 O(1)。
3. 每个使用入口在回调前另查上限，默认 65536 字节。工厂无法限定调用者预先分配的内存。运行作用域以线程本地槽跟踪同步验证器，进入前检查同实例的重入，离开时在 finally 清空。若验证器吞掉禁止访问异常，槽内的违规标记仍令验证失败。
4. 身份比较首先约束作用域引用。符号检查使用 O(L) 单次扫描，时间运算以 checked 防止溢出。交叉运行实例的比较顺序不应作为仿真排序依据。

## 4. 接口与失败矩阵

| 接口 | 成功 | 失败 |
|---|---|---|
| `EncodedValue.CopyFrom(ReadOnlySpan<byte>)` | 创建非空值对象，可为零长度 | 不检查业务内容，长度及内容在注册、接纳、写入或结算边界检查 |
| `CopyTo(Span<byte>)`、`ToArray()` | 副本由调用方持有 | 目标过短抛 `ArgumentException` |
| `CallerPrincipal.FromOwner`、`FromExternal` | 封装有效身份 | 未初始化子身份抛 `ArgumentException` |
| `LogicalInstant + TimeSpan`、两瞬时求差 | 精确刻度运算 | 溢出抛 `OverflowException` |
| `new LogicalInterval(start, end)` | 正区间 | 零长、逆序抛 `ArgumentOutOfRangeException`，过长抛 `OverflowException` |
| 符号 `TryParse` | 返回有效值 | 失败返回 false，构造器对非法符号抛参数异常 |

## 5. 依赖边界核查

`EncodedValue.cs` 不解释内容，`RuntimeIdentity.cs` 只管理身份和纯验证器隔离。`TransactionHandle.cs` 与 `CapabilityIdentity.cs` 不引用派发层。时间、身份和计数均属控制数据。业务协议不在此注册，也不能用内部帧辅助类型 `Unit` 代替业务载荷。

## 6. 可编译示例

在引用 `Avls.Kernel` 的 .NET 9 控制台运行。

```csharp
using System;
using Avls.Kernel.Foundation.Primitives;

byte[] bytes = [0xff, 0, 1];
var value = EncodedValue.CopyFrom(bytes);
bytes[0] = 0;
Span<byte> output = stackalloc byte[value.Length];
value.CopyTo(output);
if (output[0] != 255) throw new InvalidOperationException();
var interval = new LogicalInterval(LogicalInstant.Zero, new LogicalInstant(10));
Console.WriteLine(interval.Duration.Ticks);
```

## 7. 测试映射

| 文件或类 | 方法 / 编号 | 证据 |
|---|---|---|
| `tests/Avls.Kernel.Tests/Foundation/Primitives/PrimitivesTests.cs` | `LogicalInstant_OverflowBoundaries_ShouldThrowOverflowExceptionEvenInUncheckedContext` | 真实极值溢出 |
| 同上 | `TransactionHandleAndUnit_MetadataAndValidation_ShouldRespectContract`、`R31IdentityPrimitives_ScopeIsolationValidationAndOrdering_ShouldRespectContract` | 句柄无业务类型，跨作用域不相等 |
| `Foundation/State/StateIsolationTests.cs` | `EncodedOnly_NoBackingBufferOrObjectStorage`、`V01_V02_CopyFromAndCopyTo_NeverAlias`、V05/V06 | 表面反射、空值与原始非文本协议 |
| `Runtime/Dispatch/EncodedContractTests.cs` | C04 | 验证器异常和吞掉重入仍失败 |

## 8. 演进记录

R3 定义单一逻辑时间与 FIFO 身份。R3.1 引入外部主体及独立导出标识。2026-12-13 的 R4 将原事务和查询令牌提升为唯一句柄，移除独立导出标识、业务不可变证明标注及原语上的序列化标注。时间和版本如需作为载荷传输，应由上层契约明确映射。

### R4.1 实例内工作定位

`RuntimeScopeToken` 在第一次预约绑定时惰性生成私有认证密钥。凭据只作定位，权限仍由当前调用帧和工作表决定。重新启动后按业务代次重新绑定，不能比较两次运行中凭据的字节内容。范围、失效与重放测试见[预约手册](batch_r41.md)。
