# Framework V1 增量生成器开发手册

## 1. 模块定位与真实依赖

`Avls.Framework.Generators` 运行在 .NET 9 SDK 的 Roslyn 编译器进程。业务插件以 Analyzer 引用它，以普通项目引用 `Avls.Framework`。框架和插件在运行时都不需要加载生成器。

```mermaid
flowchart LR
    C[带 PluginAttribute 的分部类] --> G[PluginGenerator.Initialize]
    G --> B[Build]
    B --> V[PluginChecks]
    V -->|声明合法| H[AppendHandler]
    V -->|错误| D[AVLS001 至 AVLS009]
    V -->|风险提示并继续生成| R[AVLS010]
    H --> M[显式 IAvlsPlugin.Declare]
    M --> S[PluginBuilder.RegisterState]
    M --> T[PluginBuilder.DeclareTransaction 或 Query]
    T --> K[ContractCodec]
    K --> N[ContractNode]
    K --> W[ContractJson]
```

调用方向以生成代码直接调用框架为准。框架的 `ContractNode` 仅读取已选中的封闭 CLR 类型和属性，绝不扫描业务程序集寻找处理方法。

## 2. 主要类型和不变量

| 组件 | 责任与约束 |
| --- | --- |
| `PluginGenerator` | 每个 `[Plugin]` 类型输出独立 `*.Manifest.g.cs`，无静态可变目录 |
| `PluginChecks` | 名称表和错误列表只属于当前插件。按命令和查询分开判重，不依赖安装次序 |
| `Handler` | 已核对的同步处理声明，决定注入上下文、触发模式、公开性、可用性和业务参数。`bool? Consumable` 保留省略、显式假、显式真三种来源 |
| `__AvlsArgsN` | 生成的私有参数记录。首个上下文参数由委托注入，不占用 JSON 字段。线上字段使用业务参数名的 camelCase |
| `StateRef<T>` | 只读实例字段和静态只读字段均自动登记，声明后不可替换。普通字段不进入权威状态 |
| `VoidResult` | 仅用于生成 void 返回适配器。输入无参数仍要求 `{}`，空返回为 `null`，成功回执的 `HasResult` 为真 |
| `ContractCodec<T>` | 单个类型的装配期契约，持有不可变 Schema 和约束树。验证不构造业务对象，每次读取独立解码 |

## 3. 生成、绑定与生命周期

1. `ForAttributeWithMetadataName` 定位带插件标记的类。语义模型覆盖所有分部文件，对明显引用 Kernel、Hosting 或直接调用已注册方法的位置报告诊断。同进程插件仍需可信，静态诊断不构成隔离沙箱。
2. 处理器必须同步、非泛型、无可选参数。命令和查询分别使用 `PluginTransactionContext` 和 `PluginQueryContext`。不可将上下文声明为普通业务参数。公开能力的 `Description` 和每个业务参数的 `[Description]` 均须非空。
3. 以当前递归栈识别循环，已完成集合允许同一 DTO 在多处共享。生成器把参数上的描述、数值范围、长度和单位标注复制到生成属性上。生成器显式传递集合返回值的元素引用可空性，避免只看泛型参数导致元数据丢失。
4. 每项声明生成私有参数记录与强类型委托，类内部可可靠调用私有处理函数。生成文本只需一次编译，无需第二个生成器读取新建的参数类型。事务策略从 Roslyn `AttributeData.NamedArguments` 读取，未书写时生成 `null`，由框架在所有提供者和主体登记之后核验。
5. 装配时 `ContractNode` 从已声明数据类型编译确定的构造路径。只读属性必须匹配同名同型构造参数，其余属性必须可公开赋值。存在多个公开构造函数时用 `[JsonConstructor]` 明确选择。类型标签、反射查找处理器、自定义 JsonConverter 和任意多态均不可用。
6. 输入逐层检查后再解码。整数按 int 或 long 实际宽度校验，浮点只接受有限值。枚举原名区分大小写，所有字段都必须出现，可空字段显式传入 null。重复字段按转义后的实际名称判重。生成的 Schema 与校验共享范围、数组 items、nullable、required、additionalProperties 和枚举集合。
7. 每个契约图最多 2048 个节点，最大深度 16，每个对象最多 64 项，集合最多 128 项，单字符串上限 4096 个 Unicode 码点，单个 UTF-8 载荷最多 65536 字节。解析、验证与读取分别随输入长度线性增长。属性查找平均为常数时间，判重只需一个 64 位位图。约束树只在构造期间修改，多个运行中的查询可安全复用，副本和文档随调用释放。

## 4. 公开声明、诊断及失败语义

| 输入或阶段 | 可观察结果 |
| --- | --- |
| `[Plugin("id", Version = "1.0")]` | 生成显式 `void IAvlsPlugin.Declare(PluginBuilder builder)`。未显式安装时不会创建任何运行时注册 |
| `[Transaction("op", Modes = Access.Invoke, Consumable = false)]` | 调用 `PluginBuilder.DeclareTransaction<TArgs,TResult>` 并传入显式 `false`。默认私有，显式添加 `[Export]` 才可授权 |
| `[Query("read")]` | 调用 `PluginBuilder.Query<TArgs,TResult>`。只注入只读查询视图 |
| `[AvailableWhen(nameof(Check))]` | 编译绑定 `bool Check(PluginReadContext ctx)`，仅用于导出声明 |
| AVLS001 / AVLS002 | 非顶层分部插件、上下文不匹配、异步或不可绑定的方法 |
| AVLS003 / AVLS004 | 重复名称、参数重名或公开说明缺失 |
| AVLS005 | 不支持的类型、递归 DTO、冲突的属性名或超出结构限制 |
| AVLS006 / AVLS007 | 插件直接访问内核或宿主，或直接调用注册处理方法 |
| AVLS008 / AVLS009 | 状态字段可替换或谓词签名错误 |
| AVLS010 | 已导出并带动态谓词的 Execute 或 Schedule 事务省略 Consumable。以 Info 标明源码位置。注册模型的应用在 Build 时拒绝该组合 |
| 不可重建 DTO、无效范围 | 装配失败，禁止以默认值填补遗漏的数据 |
| 外部输入非法 | 内核拒绝，请求没有 WorkId，处理函数不执行 |
| 状态写入或命令结果非法 | 执行根故障并回滚，不能等到回执解码才检查 |

生成器的 Error 诊断阻止该插件的整份清单生成。AVLS010 保留清单，是否存在模型身份由最终装配决定。描述供展示，单位还参与显式输入依赖的匹配，二者均不能扩大授权或自动换算。允许 bool、int、long、float、double、string、枚举、受支持的具体 DTO、单维数组和 List。尽量用普通数据属性和无副作用构造函数。可用 `[property: JsonPropertyName("road")]` 指定 DTO 线上属性名。V1 不支持省略参数、字典、接口类型、递归对象图、命名枚举别名和开区间 Range。

## 5. 分层和依赖自检

- `src/Avls.Framework.Generators/Avls.Framework.Generators.csproj` 从 `$(MSBuildToolsPath)/Roslyn/bincore` 引用 SDK 同版的两个编译器程序集，`Private=false`。无包、无项目引用。
- `src/Avls.Framework.Generators/{PluginGenerator,PluginChecks}.cs` 只处理符号和生成文本，未引用运行时框架、Kernel 或 Hosting。
- `src/Avls.Framework/Contracts/{Declarations,ContractCodec,ContractJson,ContractNode}.cs` 属于运行时框架，无 Roslyn 依赖。测试项目是编译器驱动的宿主，故单独引用 Roslyn 和生成器本体。
- 插件项目引用生成器时必须指定 Analyzer 和 `ReferenceOutputAssembly="false"`。参考 `samples/Avls.Life.Health/Avls.Life.Health.csproj`。

## 6. 最小可编译示例

在插件项目引用 `Avls.Framework`，并增加如下项目引用。相对路径按 `samples/Avls.Life.Health` 目录示例。

```xml
<ProjectReference Include="../../src/Avls.Framework.Generators/Avls.Framework.Generators.csproj"
                  OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
```

以下分部类对应测试中的真实编译输入。插件不自行实现 Declare、手写参数记录或调用 RegisterState。

```csharp
using Avls.Framework;

/// <summary>在当前执行帧清除私有标记。</summary>
[Plugin("demo")]
public sealed partial class Demo : IAvlsPlugin
{
    private static readonly StateRef<bool> Flag = StateRef.Define("flag", true);

    [Transaction("clear")]
    private void Clear(PluginTransactionContext ctx) => ctx.States.Set(Flag, false);
}
```

## 7. 可复现的测试映射

项目为 `tests/Avls.Framework.Generators.Tests`，通过 `dotnet test tests/Avls.Framework.Generators.Tests -c Release` 运行。

| 反例 | GeneratorTests 中的实际方法 | 关键断言 |
| --- | --- | --- |
| F04 | `VoidCommand_HasStableGeneratedManifestAndCompiles` | 完整快照逐字比较并 Emit，类型实现实际插件接口 |
| F05 | `UnsupportedDeclarations_ProduceNoAdapter` | 每个反例用 Roslyn 编译，核对诊断、零生成源、不可成功 Emit |
| F04、C01–C03 | `GeneratedAssembly_EnforcesSchemaBoundariesAndReturnsIndependentGraphs` | 加载实际程序集并通过受限客户端调用。检查嵌套属性、列表、枚举、范围、重复字段、缺失、非法 null、整数溢出和浮点溢出 |
| V03、V05 | 同一集成测试 | 验证含 List 的 readonly struct 初值、写入和读取隔离，校验 void 与可空结果 |
| V04 | `SharedSource_IsCapturedAtExecuteScheduleAndPrediction` | 同一 List 在三次编码后均被修改，执行轨迹仍按封存值 1、2、3 排列 |
| C06、F05 | `UnassignableReadonlyProperty_RejectsAssembly` | 无法可靠还原的只读结构体在装配阶段失败 |
| B01、B02 | `DynamicPolicy_PreservesSourceIntentThroughCompilation` | 六种动态 Execute 和 Schedule 组合经过实际编译、加载和装配。检查 AVLS010、普通应用的拒绝或故障、严格装配的允许或失败 |

## 8. 版本演进

2026-12-13，Framework V1 首次引入。原 Kernel 中由业务手填的 StructuredSchema 及编解码桥接迁至插件声明和框架受控契约。生成器使用 net9.0 以匹配仓库固定的 SDK 编译器环境，不承诺在仅支持旧运行时的分析器宿主中运行。

2026-12-13，R4.1 加入 AVLS010 和事务声明来源传递。旧 `Transaction(..., bool consumable, ...)` 保持可用，按显式布尔值处理。旧生成器已丢失省略和显式假的区别，切换到严格装配时需用当前生成器重新编译插件。详见[模型授权与契约依赖](policy_r41.md)。
