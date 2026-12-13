# R4.1 基础设施修正与验收记录

2026-12-13 · `carbonbromine/AVLS` · `main` · Kernel R4.1 / Framework V1.1

开发前核对了本地 `main` 与远端 `main`，二者均为 `d69226c1c611997eb016a4f6d373d4f487481b75`。本轮只使用主线。用 `git diff d69226c..HEAD` 审查相对原 297 项测试基线的变化。

## 复现和行为变化

在该提交的独立导出副本上运行探针。H-01 和 F-01 使用真实演化、插件和取消令牌。H-02 在首条接纳处理返回后注入宿主哨兵异常，不让业务处理器抛错。门闩确定先后顺序，超时仅防止测试挂死。

| 路径 | 修复前的实测结果 | 修复后实测终态 |
|---|---|---|
| H-01，A=100 的回调中取消，在 Now=0 接入 B=50 | A 已取消。旧步提交至 100，手动 Pump 抛参数异常，B 一直等待。自动模式驱动退出。 | 仅 B 报参数异常，Now=100。后续请求能继续推进。 |
| H-02，Execute 已接纳但未结算 | Close 抛出哨兵异常，Execute 仍在等待，Runtime 仍为 Running，驱动租约未释放。 | Execute 和 Close 均能观察原异常。Runtime 关闭，租约释放，后来请求收到 Closed。 |
| F-01，启动插件等待 Stopping | Stop 与 Run 外部取消均未置位停止令牌，手工放行插件才能退出。预取消 Run 仍启动并停止了第一个插件。 | 两种入口均在插件返回前发布停止。直接 Start 合作式取消，Run 正常收尾。预取消跳过整个启动。 |

先在旧路径上运行新增测试。H-01 的五行中两行失败，F-01 最先加入的三行全部失败。修复 H-01 后仅接入故障注入点时，Hosting 十三行中仍有六行失败。单独的跨层用例还复现了驱动已提交、框架已停止而推进任务仍未结束。

## 改动与并发边界

- [BoundedKernelHost.cs](../../src/Avls.Hosting/BoundedKernelHost.cs) 在切片门内读取已发布时刻和版本。认领下一单步和取消摘槽由同一把短锁决定先后。旧步可以收尾，取消不阻塞同步回调，也不撤销提交。新请求从首次取得处理权时统计。入口已过期仍同步抛错，后来过期只结束该任务，同刻仍处理到期工作。
- 宿主使用原有队列、局部批次、Execute 等待表和推进槽。已准备的回执逐项交付，尚无结果的请求以宿主异常结束。收到异常时，调用者不能据此推断未执行或自动重试。正常关闭和严重异常共用一次关闭，驱动发起后不等待自身。即使关闭报告错误，也尝试解除受阻信号和释放租约。Kernel 的结构化 Faulted 回执仍走原有恢复路径。
- [AvlsApplication.cs](../../src/Avls.Framework/Runtime/AvlsApplication.cs) 以短锁协调请求停止、插件启动认领和运行阶段发布。先赢得发布的一方仍持有生命周期门，清理必须等它交还 Host 和 Clock。先赢得停止的一方禁止后续启动。插件正常返回时先计入成功前缀，再检查取消。插件忽略停止信号时仍须等它返回，失败项自行清理尚未交付的资源。
- Run 在启动前接入外部取消。首次取消任务保留到清理，Host 先关闭，再等待回调、时钟，最后逆序停止成功插件。加入同一轮关闭者共享结果。Framework 清理完后的 Stop 和 Dispose 幂等成功，Host 则始终返回同一个关闭任务，包括其异常。
- [Hosting 项目](../../src/Avls.Hosting/Avls.Hosting.csproj) 只向已有测试程序集开放内部故障接缝。无新增生产依赖、公开故障配置、第二条驱动路径或常驻任务。Kernel 实现、状态载荷、授权、预算算法与 LC 模型均未修改。

## 测试与文档入口

| 编号 | 可执行验证 |
|---|---|
| H-T01–04 | [HostInfrastructureTests](../../tests/Avls.Kernel.Tests/Runtime/Execution/HostInfrastructureTests.cs) 覆盖自动和手动接替、同刻到期、未来目标起点与提交归属、取消与过期先后胜出。 |
| H-T05–09 | 同一组测试分开注入接纳、单步、回执交付与关闭故障，检查所有请求持有位置、已知提交、关闭任务身份、独立错误和租约回收。 |
| F-T01–06、F-T12 | [LifecycleTests](../../tests/Avls.Framework.Tests/LifecycleTests.cs) 控制启动交付、预取消、并发启动、最后一个插件返回和暂不合作的插件。 |
| F-T07–11 | 同一组测试覆盖清理加入者、逆序释放、启动与清理同时出错、取消回调等待排队请求和首次取消任务阻塞。 |
| 跨层 | [HostLifecycleIntegrationTests](../../tests/Avls.Kernel.Tests/Runtime/Execution/HostLifecycleIntegrationTests.cs) 验证缓存关闭任务仍检查回调重入，以及驱动、取消回调和插件同时失败时三项错误各报告一次。 |

[Hosting 手册](hosting_dev_doc.md) 和 [Framework 手册](framework_dev_doc.md) 说明调用者可观察的结果。[Primitives 入门](../../src/Avls.Kernel/Foundation/Primitives/README.md) 替换已标明版本的 R3.1 历史笔记。D-01 属于学习入口改进。[示例验证器](../../tools/verify_examples.py) 编译并运行新增的零字节签到示例。

另外覆盖了两种取消时序。插件在没有停止信号时自行抛出取消异常，Run 保留该异常。应用先请求停止后，插件可以通过不附带令牌的 `TrySetCanceled()` 响应。两种场景在初版修复中各有一项失败，调整为在启动失败触发清理前区分取消来源后通过。

## 完整验收

在仓库根目录以 .NET SDK 9.0.311 执行。[复现与命令输出](../evidence/r41_infrastructure.txt) 包括样例、项目引用及十轮复测记录。

| 检查 | 结果 |
|---|---|
| Release 构建 | 0 警告，0 错误。保留 Nullable、XML 文档与警告即错误。 |
| 全量回归 | Kernel 测试 208 项，生成器 26 项，Framework 94 项。合计 **328 项通过，0 失败，0 跳过**。 |
| 定向复测 | Hosting 新增 14 项，跨层 2 项，Framework 新增 15 项。两程序集并行执行这 31 项，连续 10 轮共 310 次全部通过。 |
| DeviceSimulation | L06 正常完成，09:00、版本 9，Case D 查询成功。 |
| LifeCorePrototype | R4.1 输出 4 次决策、24 次进餐、24 次休息、8 次睡眠。 |
| 依赖与示例 | 11 个生产和诊断项目的编译项、项目引用与包限制通过。9 份手册、2 份专题及 1 份 README 中的 13 个 C# 代码块编译运行通过。 |
| 变更检查 | 工作区及暂存变更通过 `git diff --check` 与 `git diff --cached --check`。 |

```powershell
dotnet build Avls.sln -c Release -warnaserror -m:1 -p:UseSharedCompilation=false
dotnet test Avls.sln -c Release --no-build -m:1
$env:UseAppHost = "false"
dotnet run --project samples/Avls.DeviceSimulation/Avls.DeviceSimulation.csproj -c Release --no-build
dotnet run --project samples/Avls.LifeCorePrototype/Avls.LifeCorePrototype.csproj -c Release --no-build
Remove-Item Env:UseAppHost
python tools/verify_boundaries.py
python tools/verify_examples.py
git diff --check
git diff --cached --check
```

两个样例在各自的进程环境中使用 `UseAppHost=false`，由系统 dotnet 承载同一 Release 程序集。没有改写项目配置。等待者仍按工作身份定位，单步只查看该次提交列出的撤销明细。批量终止等待者时直接从原等待表准备交付项，不增加每次提交的全表扫描。未引入无界历史或持续后台任务，按本轮范围未另跑整套性能基准。
