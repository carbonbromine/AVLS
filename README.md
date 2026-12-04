# AVLS — AI Virtual Life System

AVLS 是一个面向持续人生模拟的程序与 LLM 混合系统：客观世界和个体自主随时间演化，注意力选择信息，LLM 参与开放语义决策，行为反馈改变世界，通用内核保障一致性。不是简单的聊天机器人或所有事件都触发 LLM 的任务系统。

**当前基线：Kernel L0 + L1 R2。** L0 四原语已验收；L1 第二轮独立开发已有生产源码、测试、参考应用、实现 Agent 报告，待主架构独立复审。L2、完整 L3、Life Core、外围业务插件及 LLM 集成尚未实现。以下上层架构是研究方向，不是当前功能清单。

## 架构

~~~text
Application Host / LLM Adapter            [候选]
  Life Extensions / Content / World       [候选] Health, Work, Economy, Social...
  Life Core                              [候选] 人格运行、注意力、认知、行为
    领域契约、动力学、记忆/Brain、Wakeup、Prompt/工具装配
  ---------------------------------------------------
  L3 Runtime Hosting                     [待开发] 装配、配置、生命周期
  L2 Runtime Services                    [待开发] Operations / Resources / Execution / Notifications
  L1 Runtime Foundation                  [R2 已实现，待复审]
    Runtime / Messaging / Scheduling / Transactions / State
  L0 Primitives                          [已验收]
    NamespaceId / SymbolName / LogicalInstant / Revision
  .NET BCL
~~~

Kernel 彻底语义失明；删除全部 Life Core 和业务插件仍可独立运行。层级是依赖边界而非固定调用链。L1 单逻辑写者、统一提交根、独立 Owner、类型化状态、深度隔离、联合事务与候选、有序工作、逻辑时间和选择性边界；R06 只安排必要后续工作，不修复同事务非法状态。L1 的最小装配不等于完整 L3。L2 资源账本及长期 Operation 仍须原型论证。人格核心负责资源策略、感知与唤醒、行为；LLM 不能直接写 State。外围插件通过领域贡献与工具扩展，不要求 Health 知道所有 Work/Driving 等消费者。

详见 [架构交接 v3](docs/architecture/architecture_continuity_handoff.md) 与 [完整文档地图](docs/README.md)。

## 目录与阅读路径

| 路径 | 用途 |
|---|---|
| [docs/architecture](docs/architecture/) | 总体基线、R2 增补、L0/L1 规格、ADR、最新研究交接 |
| [docs/dev](docs/dev/) | 工程规范、开发任务书、五模块手册、执行报告 |
| [docs/history](docs/history/) | 历史原文及旧方案（非现行契约） |
| [src/Avls.Kernel](src/Avls.Kernel/) | 单一生产程序集，L0/L1 |
| [samples/Avls.Kernel.DeviceDemo](samples/Avls.Kernel.DeviceDemo/) | 独立非人生设备参考应用 |
| [tests/Avls.Kernel.Tests](tests/Avls.Kernel.Tests/) | 原语回归、F/G 验收及场景/负载测试 |

新架构 Agent：先读 [交接](docs/architecture/architecture_continuity_handoff.md)、[文档地图](docs/README.md)、[总体基线](docs/architecture/kernel_architecture_baseline.md) + [R2 增补](docs/architecture/kernel_architecture_addendum_l1_r2.md)。
开发/审阅：读 [L1 规格](docs/architecture/layer1_spec.md)、[R2 任务书](docs/dev/layer1_development_guide.md)、[ADR](docs/architecture/layer1_decisions.md)、[执行报告](docs/dev/layer1_execution_report.md) 与对应手册。工程必须遵守 [中文注释及开发手册规范](docs/dev/coding_and_comment_standards.md)，CI 通过不替代源码独立审阅。

## 构建、测试与参考应用

.NET 9 SDK；实现报告使用 9.0.311。C# latest，Nullable=enable，TreatWarningsAsErrors=true，GenerateDocumentationFile=true。根目录执行：

~~~bash
dotnet restore Avls.sln
dotnet build Avls.sln -c Release --no-restore -warnaserror
dotnet test Avls.sln -c Release --no-build --no-restore --logger "console;verbosity=normal"
dotnet run --project samples/Avls.Kernel.DeviceDemo/Avls.Kernel.DeviceDemo.csproj -c Release --no-build --no-restore
dotnet sln Avls.sln list
dotnet msbuild src/Avls.Kernel/Avls.Kernel.csproj -nologo -p:Configuration=Release -getItem:Compile -getItem:ProjectReference -getItem:PackageReference
~~~

CI：[build-and-test.yml](.github/workflows/build-and-test.yml)。构建/测试数字及负载数据参见执行报告和对应 SHA 的 Actions；不要将旧 CI 当作当前提交证据。

## 基线与下一步

- L0 冻结基线：[ec68cdc](https://github.com/carbonbromine/AVLS/tree/ec68cdc71b9e8bde583e106a5e995133041b5613)
- L1 R1 历史参考：[17724e1](https://github.com/carbonbromine/AVLS/tree/17724e12c588556b271a0ca4519e4b3401b31eba)
- L1 R2 本次文档整理基线：[4b3001d](https://github.com/carbonbromine/AVLS/tree/4b3001db238c1b9d37d6102fbef7b2a3ce7927d0)
- 旧 M1/V2：[4d53389](https://github.com/carbonbromine/AVLS/tree/4d5338943afdf84cb31803637bc5caf0347a69ed)，不进入活跃构建。

下一步以 R2 主架构独立复审为先，随后以非人生及复杂生命场景论证 L2/L3、LC 的最小纵向原型。允许反例反馈调整设计，不提前冻结候选或把旧实现当作新能力。

## License

[MIT License](LICENSE) · Copyright (c) 2026 carbonbromine.
