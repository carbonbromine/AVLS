# AVLS · AI Virtual Life System

Kernel R4.1 负责逻辑时间、状态、权限与事务提交。Framework V1.1 负责插件装配、受控 JSON 契约、预测模型和目标时钟。独立的 Hosting 协调并发外部请求。项目使用 .NET 9，SDK 选择规则见 [global.json](global.json)。

## test2 · 街区日记

想知道林然为什么突然放下工作去喝水，先运行一次，再打开本地的 `runtime/day.html`。点「追溯前因」查看具体错行、核对时间和注意力变化，点「提示词」检查角色知道什么。换成双人开局，另一位居民可以独立决定是否借出手里的东西。

```bash
dotnet run --project samples/Avls.Daybook -c Release -- --case office --minutes 180 --html runtime/day.html --save runtime/day.json
dotnet run --project samples/Avls.Daybook -c Release -- --case pair --minutes 10080 --html runtime/week.html --summary
dotnet run --project samples/Avls.Daybook -c Release -- --load docs/evidence/daybook/deepseek.json --html runtime/model.html --summary
```

以上三条命令都在本地运行。第二条推演两位同事的一周，打开 `runtime/week.html` 并在地址末尾加上 `#4292`，可以从周日归还的书追到周六的购买和借出。第三条重放一次实测时已经采用的选择。开启新一轮模型调用需要显式指定 `--deepseek`，交互终端会隐藏输入。模型只能看自己的资料，实体转移、读数和付款全部由插件复核。

- [场景、命令和修改初态](samples/Avls.Daybook/README.md)
- [从一次异常读懂各层协作](docs/architecture/daybook.md)
- [开发手册与可运行示例](docs/dev/daybook.md)
- [真实模型记录、种子对照与已知限制](docs/evidence/daybook/README.md)

## 运行

```bash
dotnet restore Avls.sln
dotnet build Avls.sln -c Release --no-restore -warnaserror
dotnet test Avls.sln -c Release --no-build --no-restore
dotnet run --project samples/Avls.DeviceSimulation -c Release --no-build --no-restore
dotnet run --project samples/Avls.LifeCorePrototype -c Release --no-build --no-restore
```

[设备样例](samples/Avls.DeviceSimulation) 直接使用二进制内核接口。[生命原型](samples/Avls.LifeCorePrototype) 安装健康、注意力、工作和感知插件。这两个基线应用保持独立，均可离线运行。

## 开发入口

- R4.1 的[修正指导书](docs/architecture/r41_guide.md)、[开发报告](docs/dev/r41_report.md)和[验收索引](docs/dev/r41_acceptance.csv)记录了同刻恢复、严格模型入口、批量排期与八日生活场景。

- 第一次写插件可从 [可运行的计数器](docs/dev/framework_dev_doc.md) 与 [生成器接入](docs/dev/framework_generators_dev_doc.md) 开始。
- 修改内核前阅读 [架构规格](docs/architecture/kernel_r4_architecture.md)、[设计决策](docs/architecture/adr_r4_decisions.md) 和 [开发规范](docs/dev/coding_and_comment_standards.md)。
- 从 R3.1 迁移请查阅 [API、删除与测试映射](docs/dev/r4_migration.md)。R3.1 到 R4 的升级包含破坏性变更。
- [文档索引](docs/README.md) 收录全部模块手册、[验收报告](docs/dev/r4_framework_v1_execution_report.md) 和 [性能口径](docs/dev/benchmark.md)。

本地复核依赖、可编译手册、街区回放和基准可执行以下命令。前三项需要 Python 3。

```bash
python tools/verify_boundaries.py
python tools/verify_examples.py
python tools/verify_daybook.py
dotnet run --project tools/Avls.Benchmarks -c Release --no-build --no-restore
```

要在本地一次复核[实验记录](docs/evidence/daybook/README.md)里的双人一周、128 组对照和整月重放，可将第三项换为 `python tools/verify_daybook.py --extended`。

## 开源许可证

[MIT License](LICENSE) · Copyright (c) 2026 carbonbromine.
