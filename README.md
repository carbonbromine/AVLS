# AVLS — AI Virtual Life System（新内核重构 · Layer 0 阶段）

> **当前状态**：`Kernel Redesign · Layer 0 (Primitives)` 已完成首次实现与独立验收测试。  
> **重要说明**：**当前仓库尚无可启动的 Runtime、L1–L3 内核服务、Life Core、插件宿主或任何人生模拟业务功能。**  
> **技术栈基线**：`.NET 9.0 (net9.0)` · `C# latest` · `Nullable=enable` · `TreatWarningsAsErrors=true` · `GenerateDocumentationFile=true`  
> **开源协议**：[MIT License](./LICENSE)

---

## 1. 当前架构分层与进度

新内核按单向依赖分层建设，彻底保持语义失明（删除全部领域与业务模块后仅剩通用交互式运行时机制）：

```text
Application / Life Core / Content   [未开发] 不属于 Kernel
                  ↓
L3 Runtime Hosting                  [未开发] 装配与生命周期
                  ↓
L2 Runtime Services                 [未开发] 任务、资源、外部执行、通知
                  ↓
L1 Runtime Foundation               [未开发] 状态、事务、通信、调度
                  ↓
L0 Primitives                       [已实现] 纯基础不可变值对象（本阶段）
                  ↓
.NET Base Class Library (BCL)
```

本阶段（**D2-L0**）仅在 `Avls.Kernel.Primitives` 命名空间中提供四个独立、不可变、零第三方依赖的公开值对象，以及一个内部校验辅助类：

| 类型 | 可见性 | 简要职责 |
|---|---|---|
| `NamespaceId` | `public readonly record struct` | 分段 ASCII 命名空间值对象（仅组织名称，不表达身份、权限或归属权） |
| `SymbolName` | `public readonly record struct` | 机器可读分段 ASCII 符号名值对象（与 `NamespaceId` 类型独立，无隐式转换） |
| `LogicalInstant` | `public readonly record struct` | 逻辑时间轴有符号 100ns 刻度坐标，内部显式 `checked` 算术，不含时钟服务 |
| `Revision` | `public readonly record struct` | 非负整数提交版本号（`0..long.MaxValue`），不含递增算术或全局计数器 |
| `SymbolRules` | `internal static class` | `NamespaceId` 与 `SymbolName` 共享的纯 ASCII 字符扫描校验 |

完整公开契约、默认值语义、异常边界与明确非目标请见 [Layer 0 规格说明](./docs/architecture/layer0_spec.md)。

---

## 2. 仓库目录结构

```text
AIVirtualLifeSystem/
├── Avls.sln                                    # 仅包含 Avls.Kernel 与 Avls.Kernel.Tests
├── Directory.Build.props                       # 全局构建约束（net9.0、Nullable、WarningsAsErrors、XML 文档）
├── LICENSE                                     # MIT 开源许可证
├── README.md                                   # 活跃入口说明（本文档）
├── docs/
│   ├── architecture/
│   │   └── layer0_spec.md                      # Layer 0 实际公开契约与非目标
│   └── dev/
│       └── layer0_execution_report.md          # Phase 0 清理与 D2-L0 验收执行报告
├── src/
│   └── Avls.Kernel/
│       ├── Avls.Kernel.csproj                  # 零 ProjectReference、零 PackageReference
│       └── Primitives/
│           ├── NamespaceId.cs
│           ├── SymbolName.cs
│           ├── SymbolRules.cs                  # internal
│           ├── LogicalInstant.cs
│           └── Revision.cs
└── tests/
    └── Avls.Kernel.Tests/
        ├── Avls.Kernel.Tests.csproj            # xUnit 测试工程，仅引用 Avls.Kernel
        └── Primitives/
            ├── NamespaceIdTests.cs
            ├── SymbolNameTests.cs
            ├── LogicalInstantTests.cs
            ├── RevisionTests.cs
            └── CompositionTests.cs
```

---

## 3. 构建与测试

环境要求：`.NET 9.0 SDK`（当前验证版本 `9.0.311`）。

在仓库根目录执行：

```bash
dotnet restore Avls.sln
dotnet build Avls.sln -c Release --no-restore -warnaserror
dotnet test Avls.sln -c Release --no-build --no-restore
```

查看当前解决方案包含的工程：

```bash
dotnet sln Avls.sln list
```

---

## 4. 活跃文档与历史基线

- **活跃规格**：[docs/architecture/layer0_spec.md](./docs/architecture/layer0_spec.md)
- **执行与验收报告**：[docs/dev/layer0_execution_report.md](./docs/dev/layer0_execution_report.md)
- **历史基线说明**：旧版 M1 / M1 V2 源码、测试与规格文档已从当前重构分支活跃工作区移除，不再参与编译、测试或作为活跃开发依据；其完整历史状态保留在 Git 提交 `main@4d5338943afdf84cb31803637bc5caf0347a69ed`，可通过 `git show 4d5338943afdf84cb31803637bc5caf0347a69ed:<path>` 或独立 worktree 随时查阅恢复。

---

## 5. 开发与贡献约束

- **零警告门禁**：仓库通过 [`Directory.Build.props`](./Directory.Build.props) 强制启用 `Nullable=enable`、`TreatWarningsAsErrors=true` 与 `GenerateDocumentationFile=true`，所有公开类型及成员必须提供完整 XML 文档注释。
- **语义失明与最小契约**：`Avls.Kernel` 禁止引入人生模拟领域概念、隐式全局可变状态或未经批准的跨层抽象。后续层（L1–L3）须在主架构审查通过当前 Layer 0 交付后按阶段设计实现。

---

## 6. 开源许可证

本项目采用 [MIT License](./LICENSE) 授权开源。Copyright (c) 2026 carbonbromine.
