# AVLS · AI Virtual Life System

Kernel R4.1 负责逻辑时间、状态、权限与事务提交。Framework V1.1 负责插件装配、受控 JSON 契约、预测模型和目标时钟。独立的 Hosting 协调并发外部请求。项目使用 .NET 9，SDK 选择规则见 [global.json](global.json)。

## 运行

```bash
dotnet restore Avls.sln
dotnet build Avls.sln -c Release --no-restore -warnaserror
dotnet test Avls.sln -c Release --no-build --no-restore
dotnet run --project samples/Avls.DeviceSimulation -c Release --no-build --no-restore
dotnet run --project samples/Avls.LifeCorePrototype -c Release --no-build --no-restore
```

[设备样例](samples/Avls.DeviceSimulation) 直接使用二进制内核接口。[生命原型](samples/Avls.LifeCorePrototype) 安装健康、注意力、工作和感知插件。两个应用都可离线运行，无需模型密钥。

## 开发入口

- R4.1 的[修正指导书](docs/architecture/r41_guide.md)、[开发报告](docs/dev/r41_report.md)和[验收索引](docs/dev/r41_acceptance.csv)记录了同刻恢复、严格模型入口、批量排期与八日生活场景。

- 第一次写插件可从 [可运行的计数器](docs/dev/framework_dev_doc.md) 与 [生成器接入](docs/dev/framework_generators_dev_doc.md) 开始。
- 修改内核前阅读 [架构规格](docs/architecture/kernel_r4_architecture.md)、[设计决策](docs/architecture/adr_r4_decisions.md) 和 [开发规范](docs/dev/coding_and_comment_standards.md)。
- 从 R3.1 迁移请查阅 [API、删除与测试映射](docs/dev/r4_migration.md)。R3.1 到 R4 的升级包含破坏性变更。
- [文档索引](docs/README.md) 收录全部模块手册、[验收报告](docs/dev/r4_framework_v1_execution_report.md) 和 [性能口径](docs/dev/benchmark.md)。

本地复核依赖、可编译手册与基准可执行以下命令。前两项需要 Python 3。

```bash
python tools/verify_boundaries.py
python tools/verify_examples.py
dotnet run --project tools/Avls.Benchmarks -c Release --no-build --no-restore
```

## 开源许可证

[MIT License](LICENSE) · Copyright (c) 2026 carbonbromine.
