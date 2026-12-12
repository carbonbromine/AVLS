> **R3.1 历史笔记（fe9c585）**。下文保留原记录。R4 已替换双调用入口、存储和身份契约，当前开发请参考 [Primitives 手册](../../../../docs/dev/primitives_dev_doc.md) 和 [Dispatch 手册](../../../../docs/dev/dispatch_dev_doc.md)。

# Kernel 1 Primitives
第一部分主要定义了内核的基本原语和数据结构，后面的执行和装配都依赖这一层
## 时间模块
### LogicalInstant
这个类是内核模拟时间用的，表示一个时间点，不可被更改（readonly struct）  
内部储存的是一个long整型，数值表示当前tick数，每一tick固定值为100ns
### LogicalInterval
一个辅助类，用于表示时间区间，内部存储两个LogicInstant，即start时间点和end时间点，要求end必须严格大于start。

## 身份系统
### NamespaceId && SymbolName：命名基础

本质上是经过验证的不可变字符串值类型，长度为 1 至 128 个 ASCII 字符，用于定义内核中所有者、事务、查询等对象的逻辑名称。

假设存在一个 Health 插件，将其 NamespaceId 定义为 `life`，SymbolName 定义为 `health`，则该所有者的逻辑名称为 `life.health`。

在运行前的装配阶段，插件向内核注册所有者，内核返回对应的 OwnerId。

``` C#
var healthOwner = builder.RegisterOwner(
    new NamespaceId("life"),
    new SymbolName("health")
);
```

假设 Health 内部存在一个 Recover 方法，希望将其开放给其他模块调用，或者参与内核的调度与预测机制，则需要将该方法作为委托注册到内核。

``` C#
var recoverHandle = builder.RegisterTransaction<Unit>(
    healthOwner,
    new NamespaceId("life.health"),
    new SymbolName("recover"),
    Recover,
    TransactionPermissions.InternalInvokable
);
```

内核将方法委托存储在事务注册表中，并返回对应的 TransactionHandle。该句柄包含内核实际用于定位事务的注册索引。

若希望其他模块无需持有句柄即可调用该方法，可以将其导出为公共能力，并设置 `ExportVisibility.RuntimeOwners`，向同一运行实例中的所有内部 Owner 开放相应调用权限。

```C#
// 其他模块通过公共能力名称调用
ctx.InvokeExport(
    "health.recover",
    StructuredPayload.EmptyObject
);
```

需要注意：

- NamespaceId 与 SymbolName 仅负责逻辑命名及注册唯一性检查，不是内核实际执行时使用的数字索引。
- 公共能力名称 PublicName 在导出时独立定义，不会根据 NamespaceId 与 SymbolName 自动生成。
- 持有句柄或知道公共能力名称，不代表拥有调用权限，实际调用仍需经过内核鉴权。
- 命名空间不存在层级权限继承关系。

### RuntimeId 与 RuntimeScopeToken：运行实例身份

用于标识和隔离不同的内核运行实例，确保不同 Runtime 之间的状态、事务、所有者和工作句柄不会被混用。

**RuntimeId** 是运行实例的可读名称，主要用于日志记录、调试和诊断。创建 KernelRuntimeBuilder 时可以主动指定：

```C#
var builder = new KernelRuntimeBuilder(
    new KernelRuntimeOptions
    {
        RuntimeId = new RuntimeId("life.simulation")
    }
);
```

RuntimeId 并不要求全局唯一，多个 Runtime 可以具有相同的 RuntimeId，默认值为 `avls.kernel`。

**RuntimeScopeToken** 是内核内部创建的实例作用域标识。每个 KernelRuntimeBuilder 都会生成一个独立的 RuntimeScopeToken，并将其绑定到该实例签发的 OwnerId、TransactionToken、StateKey、ExportId、WorkId 等身份对象中。

例如，同时创建两个运行实例：

```C#
var builderA = new KernelRuntimeBuilder();
var builderB = new KernelRuntimeBuilder();
```

即使两个实例拥有相同的 RuntimeId，并注册了完全相同的 Health 模块，它们的 RuntimeScopeToken 仍然不同。

内核通过对象引用比较判断身份是否属于同一运行实例：

```C#
ReferenceEquals(scopeA, scopeB)
```

因此，实例 A 注册的 Health OwnerId、状态句柄或事务句柄无法直接用于实例 B。

两者的职责区别：

| 类型                | 作用                  |
| ----------------- | ------------------- |
| RuntimeId         | 提供运行实例的可读名称，用于诊断    |
| RuntimeScopeToken | 提供真正的运行实例身份，用于隔离和校验 |

RuntimeScopeToken 仅在当前运行实例生命周期内有效，不属于可跨进程、跨存档复用的永久身份。

### OwnerId：所有者身份

Owner 是内核中的权威所有权单位，用于确定状态、事务、查询以及演化回调等对象的归属。

插件在装配阶段通过 `RegisterOwner` 获得对应的 OwnerId：

```csharp
var healthOwner = builder.RegisterOwner(
    new NamespaceId("life"),
    new SymbolName("health")
);
```

后续注册状态、事务等对象时，均需要指定其所属的 OwnerId。

OwnerId 主要具有以下作用：

- **状态所有权**：只有对应 Owner 的执行上下文才能修改其所属状态。
- **执行身份**：事务及演化回调以注册时指定的 Owner 身份执行。
- **权限管理**：作为公共能力的访问授权对象。

例如，Work 无法直接修改 Health 所拥有的健康值，但可以通过内核调用 Health 开放的 Recover 事务，由 Health 完成状态修改。(通过内核调用其他主体的公开方法时需要传入ownerID以确定是否具有权限)

Owner 与 Plugin 并非强制一一对应。一个插件可以注册多个 Owner，以划分不同的权威所有权范围。

### ExternalPrincipalId：外部主体身份

用于标识不直接拥有权威状态，但需要与内核进行交互的外部主体，例如 LLM、玩家及外部脚本。

```csharp
var llmPrincipal = builder.RegisterExternalPrincipal(
    new NamespaceId("external"),
    new SymbolName("llm")
);
```

ExternalPrincipalId 与 OwnerId 具有相似的身份结构，但不能作为状态、事务及演化回调的所有者，只能通过获得授权的公共能力与内核交互。

例如，LLM 可以调用 Health 开放的就医能力，但不能直接修改 Health 所拥有的健康状态。

ExternalPrincipalId 不属于 `ExportVisibility.RuntimeOwners` 的默认授权范围，需要由装配层显式授权。

### CallerPrincipal：统一调用主体

用于统一表示内核中的调用者，使权限验证机制能够同时处理内部所有者与外部主体。

当前支持三种有效调用身份：

- `Owner`：内部所有者。
- `External`：外部调用主体。
- `RuntimeAdmin`：内核内部使用的管理身份。

```csharp
var healthCaller =
    CallerPrincipal.FromOwner(healthOwner);

var llmCaller =
    CallerPrincipal.FromExternal(llmPrincipal);
```

CallerPrincipal 不会创建新的身份，也不会赋予额外权限，仅对已有身份进行统一封装，供内核进行调用识别、权限验证及来源追踪。

## TransactionToken、QueryToken 与 ExportId：能力身份

这三种身份用于标识内核管理的不同能力，分别解决事务定义、查询定义和公共能力导出的问题。

### 1. TransactionToken：事务身份

用于唯一标识一个已经注册到内核的事务定义。

例如 Health 注册 `Recover` 方法后，内核会为其分配 TransactionToken，并将其与对应的 Owner、逻辑名称、参数类型、返回类型及 Handler 委托关联。  

这一步只能注册内部回调，其他插件访问此方法需要持有对应handle，极其不便。主要作用还是用于统一方法注册的内核接口，并且将其接入内核的一些固定回调，如Execute，Schedulable，Predictable等。需要开放给其他插件使用的话最好还是使用export导出

```csharp
var recoverHandle = builder.RegisterTransaction<Unit>(
    healthOwner,
    new NamespaceId("life.health"),
    new SymbolName("recover"),
    Recover,
    TransactionPermissions.InternalInvokable
);
```

注册后返回的 `TransactionHandle` 包含对应的事务身份，可供插件通过强类型方式引用和调用。

### 2. QueryToken：查询身份

用于唯一标识一个已经注册到内核的查询定义。

与 TransactionToken 类似，但 Query 用于只读查询，不允许修改内核权威状态，也不产生事务提交。

例如：

```csharp
var getHealthHandle = builder.RegisterQuery<Unit, double>(
    healthOwner,
    new NamespaceId("life.health"),
    new SymbolName("get_health"),
    GetHealth
);
```

注册后返回 `QueryHandle`，供其他代码通过强类型方式引用和执行查询。

### 3. ExportId：公共能力身份

用于唯一标识一个已经导出到内核公共能力目录的能力。

插件注册事务或查询后，可以选择将其导出，使其他插件或外部主体通过公共接口访问，而不必直接持有原始 Handle。

例如：

```csharp
var recoverExport = builder.ExportTransaction(
    recoverHandle,
    new ExportRegistrationOptions
    {
        PublicName = "health.recover",
        Description = "恢复健康值",
        InputSchema = inputSchema,
        Visibility = ExportVisibility.RuntimeOwners
    }
);
```

导出后，内核会为该公共能力分配 ExportId，并在 CapabilityCatalog 中维护其公共名称、关联的内部定义及导出契约。

其他插件可以通过公共名称调用：

```csharp
ctx.InvokeExport(
    "health.recover",
    StructuredPayload.EmptyObject
);
```

ExportId 标识的是公共导出能力，而不是原始事务或查询本身。

### 4. 三者之间的关系

| 类型 | 主要职责 |
|---|---|
| TransactionToken | 标识内部事务定义 |
| QueryToken | 标识内部查询定义 |
| ExportId | 标识对外开放的公共能力 |
| TransactionHandle | 提供强类型事务引用 |
| QueryHandle | 提供强类型查询引用 |

三者的关系可以理解为：

```text
Health Plugin
    │
    ├── RegisterTransaction
    │       └── TransactionToken
    │               └── TransactionHandle
    │
    ├── RegisterQuery
    │       └── QueryToken
    │               └── QueryHandle
    │
    └── ExportTransaction / ExportQuery
            └── ExportId
                    └── PublicName
```

**核心区别：**
- TransactionToken 和 QueryToken 解决内核如何识别、管理和执行内部能力。
- ExportId 解决内核如何识别、管理和开放公共能力。
- Handle 是开发者使用强类型方式引用内部能力的入口。
- PublicName 是跨插件通过公共目录发现和调用能力的名称。


## InputSchema 与 OutputSchema：结构化数据契约

`InputSchema` 和 `OutputSchema` 用于定义公共 Export 的输入与输出数据结构，使不同插件及 LLM 能够在不直接依赖对方 C# 类型的情况下进行通信。

### 1. InputSchema（输入 Schema）

定义调用一个 Export 时所需的输入参数结构及约束，包括：
- 字段名称与数据类型（String、Integer、Number、Boolean、Object、Array 等）。
- 必填字段与可选字段。
- 数值范围、字符串长度、枚举值及嵌套对象结构。

`InputSchema` 为必填项。内核在执行公共调用前会校验输入数据，不符合 Schema 的请求将返回 `InvalidInput`，不会执行目标事务。

### 2. OutputSchema（输出 Schema）

定义 Export 执行后返回的数据结构，使调用方能够提前了解返回值的字段、类型及约束。

`OutputSchema` 为可选项，主要用于能力发现（Discover）和公共接口描述。**当前内核不会自动执行 OutputSchema 校验**，如需保证输出符合契约，应由插件的结果 Codec 主动校验。

### 3. 工作流程

1. 调用方根据 Export 的 InputSchema 构造 JSON 输入。
2. 内核验证输入是否符合 InputSchema。
3. 使用 IStructuredCodec 解码为插件定义的强类型参数。
4. 执行目标插件的事务处理逻辑。
5. 使用结果 Codec 将返回对象编码为 StructuredPayload。
6. 调用方接收结构化结果，并根据 OutputSchema 理解其数据结构。

**设计原则：** Schema 定义通信契约，Codec 负责数据转换，插件负责业务逻辑与权威状态管理。三者相互独立，避免插件之间产生不必要的类型依赖。