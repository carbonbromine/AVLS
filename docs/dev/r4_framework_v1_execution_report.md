# AVLS Kernel R4 + Framework V1 开发与验收报告

2026-12-13，在本地分支 `codex/r4-framework-v1` 完成。源码验收提交 `6b82e4302995d0579df01f76a49dd008cf0edf21`。此后的交付提交只收录报告、迁移映射与证据。未推送、未合并。完整基线 `fe9c5853db52e2be67a34f274e4e337e606f4273`。

## 1. 验收结论与证据

|检查|实测结果|依据|
|---|---|---|
|基线|Release 零警告，109/109，用例归属 94 个方法|[基线与终验 TRX](../evidence/r4/tests-trx.zip)|
|终验构建|14 项目还原成功，0 警告、0 错误|[构建记录](../evidence/r4/build.txt)|
|全量回归|168/168，失败 0、跳过 0。内核与样例 138、Framework 10、生成器 20。另连续重复三轮，每轮 168/168|[四份 TRX](../evidence/r4/tests-trx.zip) · [94 个旧方法与新增矩阵](r4_migration.md)|
|SDK 和生成器|两个项目单独 Release 编译成功，分别复测 10/10、20/20。测试实际 Emit、加载程序集、调用和校验诊断|[生成器手册](framework_generators_dev_doc.md)|
|参考应用|设备、生命原型均正常退出|[设备输出](../evidence/r4/Avls.DeviceSimulation.txt) · [生命原型输出](../evidence/r4/Avls.LifeCorePrototype.txt)|
|工程规范|九份手册、生产和样例 XML、文件头、源代码和编译依赖检查通过。提取九份示例，在同一临时项目的独立作用域中编译并执行|[示例记录](../evidence/r4/examples.txt) · [依赖清单](../evidence/r4/boundaries.txt)|
|性能|五类负载全部执行并完成内部断言。100 插件常规步 p95 为 8.9498 ms|[终验基准原始输出](../evidence/r4/benchmark.txt) · [方法及前轮数据](benchmark.md)|
|差异检查|工作区及基线到源码提交的 `git diff --check` 通过|见第 6 节|

仓库内 TRX 仅替换本机用户名、计算机名及工作区绝对路径。测试 ID、名称、理论数据、时间和结果保留。ZIP 的 SHA-256 为 `f3732dcebb9af539e51e8b45061c63978cc286f8ffa3e77ae30029b7921f5068`。工作区 `TestResults/Baseline` 与 `TestResults/Final` 另有原始 TRX、完整日志、SDK 与 MSBuild 求值结果，不提交原始本机路径。

## 2. 核查与提交顺序

核读指定指导书全文后，对照旧架构和 ADR、工程规范 v0.4、项目文件、实际编译清单、测试与样例。指导书的 `32143f1` 与本地起点只相差 Primitives 说明。旧实现的双存储位于 ValueIsolation，派发重复分布在 TransactionRegistry、CapabilityCatalog 和 StructuredContracts，回执及 Host 按类型和结构化入口各自等待。这些差异直接决定了删除范围。工作区起始干净，未覆盖已有改动。

|阶段|提交|交付及检查重点|
|---|---|---|
|P0|`f0d2f37`|记录原始构建、两样例、旧项目清单和 TRX。冻结身份、协议、回执、文件归属和依赖顺序。|
|P1|`981d89b`|单一不可变载荷、非泛型身份、默认私有状态、读授权、验证器和事务投毒。同步三个 Foundation 手册及反例。|
|P2|`62d6919`|统一授权、查询、预测、调度、回执、租约与 Host。设备改用非 UTF-8 二进制。同步四份手册及内核和设备测试。|
|P3|`a18337a`|每实例声明与绑定、契约树、严格 JSON、受限视图、客户端和生命周期，补充装配测试与 Framework 手册。|
|P4|`7539a18`|增量生成器、实际 Emit 与诊断、生成器手册和测试项目。|
|P5|`7a7de97`|线性及自定义模型、时钟测试、四个独立插件、Case A–D、七日轨迹与负载工具，纳入解决方案。|
|P6|`6b82e43`|控制入口防重入、自动预算观察、MSBuild 与程序集检查、手册编译、CI、现行架构和规范、历史标记。|

内核组负责 K0、Dispatch、Scheduling，契约组负责类型树、生成器和负载夹具，样例组负责生命原型和四个插件。主控维护 Execution、Host、设备、Framework 运行与 SDK、共享工程和最终交叉审查。负载夹具在冻结方案后交由契约组实现，主控补入自动预算计数并复跑。收口时主控针对失败反例统一调整了只读守卫和控制入口。对比起点，Kernel 与 Hosting 45 个文件合计新增 1501 行、删除 7363 行，净减 5862 行，含注释与同目录说明。

## 3. 关键裁决及反例

- **对象隔离。** readonly struct 可以携带可变列表。注册、Set、Execute、Schedule 和候选参数在各自边界编码，每次读取重新解码。V04 实际处理值为 1、2、3，调用方列表已改为 4。非法初值与写入、无效输出、验证器异常均有反例。
- **授权。** 句柄仅定位。所有者公开动作也复核 Availability，跨所有者预测要求可消费。查询、Invoke 和外部请求共同使用同一策略。嵌套调用以当前帧为直接调用者，保留原始来源。Grant 意图在装配后清除，SDK 不裁决最终权限。
- **租约竞争。** 受阻直接驱动期间签发租约，修复前 F23AndF24 未得到预期异常。修复后签发和直接驱动共用互斥检查，无关线程竞争不会投毒合法事务。本地保留 `TestResults/lease_before.log` 和 `lease_after.log`。
- **查询逃逸。** 在外层事务内捕获刚结束查询的非法访问，修复前 T02 实际返回 Committed。现用同一实例当前线程的活跃回调栈登记违规，结果为 Faulted，原值保留。详见 `TestResults/expired_before.log`、`expired_after.log` 和终验 TRX。
- **宿主。** 原回调若等待自身持有的切片门，内核无法及时检查重入。现控制入口先走租约守卫。C04 同时核对超长请求不入队、取消前无验证回调、内容校验只发生在安全点。保留万次物理取消、双总预算、在途关闭和版本连续性断言。
- **时钟。** 目标按单调时间锚点计算。一次 60 秒通知在 2 步预算下实际耗尽 5 次，最终抵达全部阈值。自定义模型返回错误首交 tick 时，ClockCompletion 报错且提交数为零。状态停在原时间。
- **接入文档。** 示例验证曾发现计数器未公开便授权，以及公开参数缺描述。补齐 [Export] 和参数说明后通过编译和实际调用。该检查已接入 CI。

## 4. 参考应用与完整轨迹

设备直接引用 Kernel，最终 09:00、Revision 9、温度 75、累计处理 388.8，Case D 操作目录 3→1→3，观察者可见 1 项，失效计划拒绝 1 次。生命原型保留工作进度 50、容量 40→25、恢复后隐藏 ICU、职业变化后拒绝 1 项、过期下车请求拒绝并抵达 Clinic。七日计数依次为 70、168、161、7、62。详见 [样例测试说明](life_examples.md)。

|示范时刻|可观察断言|
|---|---|
|09:00|初值 80，工作中。模型发现 write_novel 后停在未完成任务，第二个应用独立运行。|
|09:01|跨过正区间后精确结算 checkpoint。|
|09:01:30|健康到 30，严重状态、注意力分配 (40, 0) 和工作暂停在同一边界生效。过去工作进度 1.5，写作工具退出目录。|
|09:02 及之后|控制台继续到 09:02，集成测试继续到 09:03。第二个检查点已发生，未响应模型仍在等待。迟到动作由内核拒绝，拒绝码 CAPABILITY_UNAVAILABLE。|
|独立实例的 09:00|在此之前保持 80 与 Revision 0。另行施加 70 点损伤后变为 10，接纳后只增加一次业务提交，注意力、暂停及感知一起生效。|

时间、阈值和容量均为确定性测试参数。模型通过可控异步任务模拟，未访问外部网络服务。

## 5. 性能评估

本机 Intel Core i5-13500H，进程可见 16 个逻辑处理器，Windows 10.0.22631 x64，SDK 9.0.311，运行时 9.0.13，Release，工作站 GC。常规步和调用链每档建根 3 次，每轮预热 20 次后采集 100 次。分位数采用最近秩，分配取进程总分配差，非存活内存。以下采用源码验收提交的最后一次完整命令输出。

|常规规模|p50 µs|p95 µs|步/秒|B/步|
|---:|---:|---:|---:|---:|
|10|482.70|1018.40|1077.0|71426|
|50|2995.90|5567.10|304.9|359734|
|100|3811.30|8949.80|216.9|730223|

本轮以 100 插件常规步 p95 低于默认 60 秒周期的千分之一（60 ms）作为本机验收参考，终验满足。该阈值是主控结合本次负载选取的复核标准，未加入不同硬件的硬性 CI 延迟断言。开发轮同规模 p95 为 3.3798 ms，终验 8.9498 ms。两轮都有较大环境波动可能，未固定主频、后台负载、分层 JIT 或 GC，不能据此推断具体回归来源。每步约 730 KB 的分配值得继续分析，优先检查重复解析、反射读取、对象图和持久索引，未恢复解码缓存或省略验证。

- 三个模型各十阈值，预热一轮再执行三轮。每轮 245 个有效候选、30 个动作、15 个边界，整次推进 p50 1680.20 µs、p95 2136.60 µs。
- 跨插件链 1、5、20 层，提交 p95 分别 102.50、203.70、564.80 µs，回滚分别 140.30、205.00、598.10 µs。独立一字节内核探针的编码次数和验证次数相同，提交为 3、15、60，回滚为 2、14、59。该计数不包括 Framework 内额外的 JSON 解析。
- Host 预热 3 批、实测 30 批，队列峰值 64、容量拒绝 8、取消 16、补位后接纳 64、结算 65 步。接纳和结算每批 p95 分别为 377.80、335.40 µs，分配分别为 178474 和 148522 B。
- 每种虚拟日方式预热一日并实测三次。每分钟一个目标中位耗时 176.36 ms，1464 个提交，未耗尽预算。一次显式整日目标中位 1.98 ms，48 个提交，预算耗尽 2 次。1440 倍自动目标中位 2.62 ms，48 个提交，每轮真实记录预算耗尽 2 次。工作量不同，不能据此比较单步加速比。整进程峰值工作集 58519552 B。

## 6. 复现命令

在仓库根目录运行。最初沙箱内 NuGet 认证失败，基线及最终正式还原均使用本机 SDK 完成。首轮 `TestResults/Baseline` 与以下终验采用相同 Release 参数。终验日志按命令分别保存至 `TestResults/Final`，此处省略文本重定向。Windows 使用 Python 命令，Linux CI 使用 python3。

```bash
git status --short --branch
git rev-parse HEAD
dotnet --info
dotnet sln Avls.sln list
dotnet restore Avls.sln
dotnet build Avls.sln -c Release --no-restore -warnaserror
dotnet test Avls.sln -c Release --no-build --no-restore --logger "console;verbosity=normal" --logger "trx" --results-directory TestResults/Final
dotnet run --project samples/Avls.DeviceSimulation/Avls.DeviceSimulation.csproj -c Release --no-build --no-restore
dotnet run --project samples/Avls.LifeCorePrototype/Avls.LifeCorePrototype.csproj -c Release --no-build --no-restore
dotnet msbuild src/Avls.Kernel/Avls.Kernel.csproj -nologo -p:Configuration=Release -getItem:Compile -getItem:ProjectReference -getItem:PackageReference
dotnet msbuild src/Avls.Hosting/Avls.Hosting.csproj -nologo -p:Configuration=Release -getItem:Compile -getItem:ProjectReference -getItem:PackageReference
dotnet build src/Avls.Framework/Avls.Framework.csproj -c Release --no-restore -warnaserror
dotnet test tests/Avls.Framework.Tests -c Release --no-build --no-restore --logger "console;verbosity=normal"
dotnet build src/Avls.Framework.Generators/Avls.Framework.Generators.csproj -c Release --no-restore -warnaserror
dotnet test tests/Avls.Framework.Generators.Tests -c Release --no-build --no-restore --logger "console;verbosity=normal"
python tools/verify_boundaries.py TestResults/Final/msbuild
python tools/verify_examples.py
dotnet run --project tools/Avls.Benchmarks/Avls.Benchmarks.csproj -c Release --no-build --no-restore
dotnet test Avls.sln -c Release --no-build --no-restore --logger "console;verbosity=minimal"
git diff --check
git diff --check fe9c585 HEAD
```

MSBuild 实际求值覆盖 11 个非测试项目。Kernel 编译 44 个源文件、无项目或包。Hosting 编译 2 个源文件，仅依赖 Kernel。Framework 仅依赖 Kernel 与 Hosting。生成器仅使用 SDK Roslyn，未复制为运行时依赖。设备仅依赖 Kernel。四个独立插件均依赖 Framework 和编译期 Analyzer，原型另引用四插件。负载工具引用三个运行项目。所有非测试项目零包。程序集引用和载荷反射另由 Z01 检查。

## 7. 与建议步骤的差别及限制

1. P1 至 P5 为依赖顺序的审查提交，未将每个中间提交作为独立可发布版本。P2 没有另建过渡性的 raw LifeCore，而是让样例直接迁至插件实现。P3 先实现装配及同步适配契约，装配测试随 P4 的生成器测试项目编译。时钟基础代码随应用生命周期进入 P3，P5 接入模型并验证完整时序。最终全量门禁以集成提交为准。
2. 验证器使用 bool 加异常区分内容非法与协议故障。生成清单采用分部类显式 Declare 和强类型委托，编译期参数记录与运行时绑定的类型树共同生成 Schema。跨程序集使用公开的生成器注册方法，诊断夹具也调用它们，正常业务插件不手写注册桥。支持的类型范围与诊断见 [生成器手册](framework_generators_dev_doc.md)。
3. 仅支持可信、显式安装的插件。编译器和运行时无法保证任意业务代码纯净，禁止在 DTO 构造、属性或验证回调中引入副作用。自定义模型要自行保证首交，邻近 tick 校验无法证明任意非单调函数的全区间正确性。
4. 验收使用可注入单调时钟和模拟模型，没有真实模型网络调用、长时间实墙钟耐久测试、远端 GitHub Actions 或异机性能对照。没有引入插件热替换、任意类型激活、持久化恢复或进程沙箱。未建立远程 PR。
