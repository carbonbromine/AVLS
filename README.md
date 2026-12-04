# AVLS — AI Virtual Life System（新内核重构 · Layer 0 + Layer 1 R2）

- **当前状态**：`Kernel Redesign · Layer 0 (Primitives)` 已冻结验收；**`Layer 1 (Runtime Foundation, D2-L1-R2)` 已完成第二轮独立重开发与全量自测验证**（待主架构独立复审）。
- **重要说明**：**当前仓库不包含 L2（Operations / Resources / Execution / Notifications）、完整 L3 Hosting、Life Core 人生模拟插件或旧 M1/M1 V2 兼容层。** `Avls.Kernel` 保持彻底语义失明。
- **技术栈基线**：`.NET 9.0 (net9.0)` · `C# latest` · `Nullable=enable` · `TreatWarningsAsErrors=true` · `GenerateDocumentationFile=true`
- **开源协议**：[MIT License](./LICENSE)

---

## 1. 当前架构分层与进度

```text
Application / Life Core / Content   [未开发] 内核外（领域规则与协调）
                  ↓
L3 Runtime Hosting                  [未开发] 完整装配与宿主生命周期
                  ↓
L2 Runtime Services                 [未开发] 任务、资源、外部执行、通知
                  ↓
L1 Runtime Foundation               [已实现 · R2] 状态、事务、通信、调度、运行协调
  ├── Avls.Kernel.Runtime           单逻辑写者、有界 FIFO 接纳与让渡、推进循环、恢复与最小静态装配
  ├── Avls.Kernel.Messaging         五类消息语义、强类型参与返回、R06 选择性状态变化路由
  ├── Avls.Kernel.Scheduling        半开区间、Int128 固定采样网格、预测源、R05 选择性边界触发
  ├── Avls.Kernel.Transactions      私有草稿、有界嵌套候选、局部/最终约束分离、防 ABA WorkId、有序工作索引、CommitRoot
  └── Avls.Kernel.State             运行实例作用域句柄、Direct/Codec 双路径深度隔离、持久化存储与快照
                  ↓
L0 Primitives                       [已冻结] LogicalInstant / NamespaceId / Revision / SymbolName
                  ↓
.NET Base Class Library (BCL)
```

模块依赖严格无环：`State -> Primitives`；`Transactions -> State, Primitives`（零引用 `Messaging`/`Scheduling`/`Runtime`）；`Messaging` 与 `Scheduling` 彼此独立且仅依赖 `Transactions, State, Primitives`；`Runtime -> 四模块 + Primitives`。

---

## 2. 仓库目录结构

```text
AIVirtualLifeSystem/
├── .github/workflows/build-and-test.yml        # CI 构建、测试、参考应用与 L0 原语冻结检查
├── Avls.sln                                    # 包含 Avls.Kernel、Avls.Kernel.Tests 与 Avls.Kernel.DeviceDemo
├── Directory.Build.props                       # 全局构建约束（net9.0、Nullable、WarningsAsErrors、XML 文档）
├── LICENSE                                     # MIT 开源许可证
├── README.md                                   # 活跃入口说明（本文档）
├── docs/
│   ├── architecture/
│   │   ├── kernel_architecture_baseline.md     # 原始总体架构基线（v0.1 原文）
│   │   ├── kernel_architecture_addendum_l1_r2.md # L1 五职责域增补说明
│   │   ├── layer0_spec.md                      # Layer 0 规格说明
│   │   ├── layer1_spec.md                      # Layer 1 实际公开契约与时序规格
│   │   └── layer1_decisions.md                 # Layer 1 ADR 决策与指导细节修正（FIX-01..10）
│   ├── dev/
│   │   ├── coding_and_comment_standards.md     # 现行中文代码注释与活体手册规范（v0.2）
│   │   ├── layer0_development_guide.md         # Layer 0 开发指导原文
│   │   ├── layer0_execution_report.md          # Layer 0 验收执行报告
│   │   ├── layer1_development_guide.md         # Layer 1 R2 开发指导与验收任务书（v0.2）
│   │   ├── layer1_execution_report.md          # Layer 1 R2 执行报告（F01–F16 / G01–G12 / 负载证据）
│   │   ├── state_dev_doc.md                    # State 模块八要素开发手册
│   │   ├── transactions_dev_doc.md             # Transactions 模块八要素开发手册
│   │   ├── messaging_dev_doc.md                # Messaging 模块八要素开发手册
│   │   ├── scheduling_dev_doc.md               # Scheduling 模块八要素开发手册
│   │   └── runtime_dev_doc.md                  # Runtime Coordination 模块八要素开发手册
│   └── history/                                # 非权威历史参考资料（handoff、L1 v0.1）
├── src/
│   └── Avls.Kernel/                            # 单一生产程序集（零 ProjectReference / 零 PackageReference）
│       ├── Properties/AssemblyInfo.cs          # 仅向 Avls.Kernel.Tests 开放 internal 极值测试钩子
│       ├── Primitives/                         # Layer 0（5 个 .cs 文件保持 ec68cdc 逐字节冻结）
│       ├── State/                              # Layer 1（7 个 .cs 文件）
│       ├── Transactions/                       # Layer 1（8 个 .cs 文件）
│       ├── Messaging/                          # Layer 1（5 个 .cs 文件）
│       ├── Scheduling/                         # Layer 1（5 个 .cs 文件）
│       └── Runtime/                            # Layer 1（7 个 .cs 文件）
├── samples/
│   └── Avls.Kernel.DeviceDemo/                 # 独立非人生设备控制参考控制台应用（仅引用 Avls.Kernel）
└── tests/
    └── Avls.Kernel.Tests/                      # xUnit 验收测试（L0 回归 + F01–F16 + G01–G12 + 负载实测）
        ├── Primitives/
        ├── State/
        ├── Transactions/
        ├── Messaging/
        ├── Scheduling/
        ├── Runtime/
        └── Scenarios/
```

---

## 3. 构建、测试与运行参考应用

环境要求：`.NET 9.0 SDK`（验证版本 `9.0.311`）。在仓库根目录执行：

```bash
dotnet restore Avls.sln
dotnet build Avls.sln -c Release --no-restore -warnaserror
dotnet test Avls.sln -c Release --no-build --no-restore --logger "console;verbosity=normal"
dotnet run --project samples/Avls.Kernel.DeviceDemo/Avls.Kernel.DeviceDemo.csproj -c Release --no-build --no-restore
```

查看解决方案工程与生产编译清单：

```bash
dotnet sln Avls.sln list
dotnet msbuild src/Avls.Kernel/Avls.Kernel.csproj -nologo -p:Configuration=Release -getItem:Compile -getItem:ProjectReference -getItem:PackageReference
```

---

## 4. 活跃文档与历史基线

- **Layer 1 规格与决策**：[layer1_spec.md](./docs/architecture/layer1_spec.md) · [layer1_decisions.md](./docs/architecture/layer1_decisions.md)
- **Layer 1 执行与验收报告**：[layer1_execution_report.md](./docs/dev/layer1_execution_report.md)
- **中文注释与手册规范**：[coding_and_comment_standards.md](./docs/dev/coding_and_comment_standards.md)
- **模块活体开发手册**：[State](./docs/dev/state_dev_doc.md) · [Transactions](./docs/dev/transactions_dev_doc.md) · [Messaging](./docs/dev/messaging_dev_doc.md) · [Scheduling](./docs/dev/scheduling_dev_doc.md) · [Runtime](./docs/dev/runtime_dev_doc.md)
- **历史基线说明**：
  - Layer 0 验收基线：`kernel-redesign/layer0@ec68cdc71b9e8bde583e106a5e995133041b5613`（`src/Avls.Kernel/Primitives/*.cs` 零修改）
  - Layer 1 第一轮历史提交：`17724e12c588556b271a0ca4519e4b3401b31eba`（仅用于审阅风险与 R01 前提，未作为本轮生产起点）
  - 旧版 M1 / M1 V2 历史基线：`main@4d5338943afdf84cb31803637bc5caf0347a69ed`（已移出活跃工作区）

---

## 5. 开源许可证

本项目采用 [MIT License](./LICENSE) 授权开源。Copyright (c) 2026 carbonbromine.
