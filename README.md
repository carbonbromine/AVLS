# AVLS — AI Virtual Life System（Kernel R3）

> 一个由外部驱动、具有唯一模拟时间、权威状态与统一原子事务能力的语义失明运行机器。

- **架构版本**：Kernel R3（两层六职责：`K0 Atomic Foundation` + `K1 Simulation Runtime`）
- **当前工程状态**：已完成 Kernel R3 全部生产模块（`Foundation.Primitives`、`Foundation.State`、`Foundation.Transactions`、`Runtime.Dispatch`、`Runtime.Scheduling`、`Runtime.Execution` 含 `BoundedKernelHost`）、两大参考样例（`Avls.DeviceSimulation` 与 `Avls.LifeCorePrototype`）、六份八要素同步活体开发手册及架构文档；R2 旧代码与旧 L0–L3 文档已从活跃工作区移除（保留于 Git 历史以便回溯）。
- **技术栈基线**：`.NET 9.0 (net9.0)`（`global.json` 锁定 `9.0.100` / `latestFeature`）· `C# latest` · `Nullable=enable` · `TreatWarningsAsErrors=true` · `GenerateDocumentationFile=true`
- **开源协议**：[MIT License](./LICENSE)

---

## 1. Kernel R3 核心定位与两层六职责

`Avls.Kernel` 是单一生产程序集（零 `ProjectReference`、零 `PackageReference`，仅依赖 .NET BCL），保持**彻底语义失明**：不包含任何健康、工作、运动、经济、注意力、行为、感知、认知、记忆、资源账本或 LLM 领域类型与规则。复杂人格与领域协调由内核外的 Life Core（LC）与业务插件承担。

```text
Application Host / External Adapters（并发输入缓冲、时间倍率、真实 I/O 与 LLM 适配，内核外）
        ↓ Execute / Schedule / Cancel / AdvanceTo / Step / BoundedKernelHost
Life Core / 业务插件 / 非人生领域模型（内核外）
        ↓ 通过稳定公共契约注册与组织联合事务
Kernel R3（Avls.Kernel · 单一生产程序集 · 语义失明）
  ├── K1 Simulation Runtime
  │     ├── Runtime.Execution      单逻辑驱动者步进控制、装配冻结、故障与预算、回执及 BoundedKernelHost
  │     ├── Runtime.Scheduling     逻辑时间边界选择、待执行安排表、全量预测与正区间演化调度
  │     └── Runtime.Dispatch       受控事务回调注册、类型化句柄、权限校验与统一分派
  └── K0 Atomic Foundation
        ├── Foundation.Transactions 统一原子提交根（CommitRoot）、共享草稿、调用帧切换与最终约束
        ├── Foundation.State        Owner 写权威、可选读权限、Direct/Codec 双向隔离与不可变快照
        └── Foundation.Primitives   唯一模拟时间坐标、区间、版本、命名符号与永不复用身份值对象
        ↓
.NET Base Class Library (BCL)
```

模块内部严格遵循无环依赖 DAG（由 `ArchitectureBoundaryTests` 静态及反射验证强制）：

1. `Foundation.Primitives` → 仅依赖 BCL
2. `Foundation.State` → `Foundation.Primitives`
3. `Foundation.Transactions` → `Foundation.Primitives`, `Foundation.State`
4. `Runtime.Dispatch` → `Foundation.Primitives`, `Foundation.State`, `Foundation.Transactions`
5. `Runtime.Scheduling` → `Foundation.Primitives`, `Foundation.State`, `Foundation.Transactions`, `Runtime.Dispatch`
6. `Runtime.Execution` → `Foundation.Primitives`, `Foundation.State`, `Foundation.Transactions`, `Runtime.Dispatch`, `Runtime.Scheduling`

---

## 2. 仓库目录结构

```text
AIVirtualLifeSystem/
├── .github/workflows/build-and-test.yml      # R3 CI：.NET 9 构建（-warnaserror）、测试、样例运行与零依赖检查
├── Avls.sln                                  # 包含 Avls.Kernel、Avls.Kernel.Tests 及两个参考样例工程
├── Directory.Build.props                     # 全局构建约束（net9.0、Nullable、WarningsAsErrors、XML 文档）
├── global.json                               # 锁定 .NET 9 SDK（9.0.100, rollForward: latestFeature）
├── LICENSE                                   # MIT 开源许可证
├── README.md                                 # 仓库入口说明（本文档）
├── docs/
│   ├── README.md                             # R3 文档总索引
│   ├── architecture/
│   │   ├── kernel_r3_architecture.md         # R3 两层六职责架构、依赖 DAG、6 阶段 Step 与隔离/故障模型
│   │   └── adr_r3_decisions.md               # D01–D10 架构决策与旧 R2 机制删除记录
│   └── dev/
│       ├── coding_and_comment_standards.md   # R3 中文注释、八要素活体手册与零警告门禁规范（v0.3）
│       ├── primitives_dev_doc.md             # Foundation.Primitives 模块手册
│       ├── state_dev_doc.md                  # Foundation.State 模块手册
│       ├── transactions_dev_doc.md           # Foundation.Transactions 模块手册
│       ├── dispatch_dev_doc.md               # Runtime.Dispatch 模块手册
│       ├── scheduling_dev_doc.md             # Runtime.Scheduling 模块手册
│       └── execution_dev_doc.md              # Runtime.Execution（含 BoundedKernelHost）模块手册
├── src/
│   └── Avls.Kernel/                          # 单一生产程序集（零 ProjectReference / 零 PackageReference）
│       ├── Properties/AssemblyInfo.cs
│       ├── Foundation/
│       │   ├── Primitives/                   # K0 基础值与唯一时间原语（11 个 .cs 文件）
│       │   ├── State/                        # K0 权威变量管理与双向隔离（6 个 .cs 文件）
│       │   └── Transactions/                 # K0 统一原子变更与防逃逸会话（8 个 .cs 文件）
│       └── Runtime/
│           ├── Dispatch/                     # K1 受控回调注册与分派（4 个 .cs 文件）
│           ├── Scheduling/                   # K1 全量边界规划与演化调度（3 个 .cs 文件）
│           └── Execution/                    # K1 单驱动运行控制与有界宿主（7 个 .cs 文件）
├── samples/
│   ├── Avls.DeviceSimulation/                # 非人生工业设备控制参考样例（仅引用 Avls.Kernel）
│   └── Avls.LifeCorePrototype/               # 最小 Life Core 原型参考样例（仅引用 Avls.Kernel）
└── tests/
    └── Avls.Kernel.Tests/                    # R3 xUnit 验收测试集（Foundation / Runtime / Acceptance）
```

---

## 3. 构建、测试与运行参考应用

环境要求：`.NET 9.0 SDK`（由 [`global.json`](./global.json) 锁定）。在仓库根目录执行：

```bash
dotnet restore Avls.sln
dotnet build Avls.sln -c Release --no-restore -warnaserror
dotnet test Avls.sln -c Release --no-build --no-restore --logger "console;verbosity=normal"
dotnet run --project samples/Avls.DeviceSimulation/Avls.DeviceSimulation.csproj -c Release --no-build --no-restore
dotnet run --project samples/Avls.LifeCorePrototype/Avls.LifeCorePrototype.csproj -c Release --no-build --no-restore
```

查看解决方案工程与 `Avls.Kernel` 零依赖清单：

```bash
dotnet sln Avls.sln list
dotnet msbuild src/Avls.Kernel/Avls.Kernel.csproj -nologo -p:Configuration=Release -getItem:Compile -getItem:ProjectReference -getItem:PackageReference
```

---

## 4. 文档导航

- **文档总索引**：[docs/README.md](./docs/README.md)
- **R3 核心架构规格**：[docs/architecture/kernel_r3_architecture.md](./docs/architecture/kernel_r3_architecture.md)
- **R3 架构决策记录（ADR）**：[docs/architecture/adr_r3_decisions.md](./docs/architecture/adr_r3_decisions.md)
- **工程研发与中文注释规范**：[docs/dev/coding_and_comment_standards.md](./docs/dev/coding_and_comment_standards.md)
- **六份模块活体开发手册**：[Primitives](./docs/dev/primitives_dev_doc.md) · [State](./docs/dev/state_dev_doc.md) · [Transactions](./docs/dev/transactions_dev_doc.md) · [Dispatch](./docs/dev/dispatch_dev_doc.md) · [Scheduling](./docs/dev/scheduling_dev_doc.md) · [Execution](./docs/dev/execution_dev_doc.md)

---

## 5. 开源许可证

本项目采用 [MIT License](./LICENSE) 授权开源。Copyright (c) 2026 carbonbromine.
