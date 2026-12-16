# Life Core 原型与插件验收手册

## 1. 模块与程序集

`samples/Avls.LifeCorePrototype/LifeScenarios.cs` 负责显式安装、外部主体和启动。`Program.cs` 运行脚本，所有变更都经过受限客户端或插件事务。图中虚线是跨程序集业务调用，实线是编译期引用。

```mermaid
flowchart LR
  App[Avls.LifeCorePrototype] --> H[Avls.Life.Health]
  App --> A[Avls.Life.Attention]
  App --> P[Avls.Life.Perception]
  App --> W[Avls.Life.Work]
  App --> F[Avls.Framework]
  H --> F
  P --> F
  A --> F
  W --> F
  H -. apply_capacity_effect .-> A
  H -. record_symptom .-> P
  A -. pause .-> W
  H -. latest .-> P
```

四个独立插件及应用仅在编译时引用 `Avls.Framework.Generators`。命令参数记录、装配代码及对私有方法的委托由生成器提供。插件不传递运行时句柄，状态符号和业务依赖分开声明。

## 2. 数据与权限

| 主体或契约 | 边界 |
| --- | --- |
| `HealthPlugin` | 私有指数、诊断证据、治疗状态。已知症状仅经 `health.get_known_conditions` 提供，未确诊病因和真实数值不会出现在返回值中。 |
| `AttentionPlugin`、`WorkPlugin` | 健康调整容量，注意力通知工作暂停。恢复执行容量不会重算过去进度或自动解锁。 |
| `PerceptionPlugin`、`AdvicePlugin` | 感知记录摘要。通勤时触发带路线代次与到期刻度的建议。响应仅能确认或申请下车。 |
| `llm` | 发现和执行获准工具，不能注入路况、直接修改容量或查询验收数据。 |
| `events`、`emergency`、`audit` | 分别注入脚本事件、模拟确诊和读取特定验收投影。没有向任何主体提供全局状态快照。 |
| `probe` | 负例专用的工作插件测试动作，演示名称泄漏后的越权尝试。不能把它当作线上管理入口。 |
| `Plan`、`ActivityEntry` | 容量承诺与行为执行分别保存，最终约束核对总量和逐活动份额。运行时状态使用有界列表，解除来源影响不会清空其他来源。 |

所有领域参数均为虚拟示例，不能用来评估人体状态。逻辑时间一律使用显式起点，跨契约时间用绝对刻度 `long`，应用接口使用 `TimeSpan`。列表与历史受 V1 JSON 上限约束，长期运行需设计独立的业务归档或裁剪策略。

## 3. 时序与回滚

短时故事以 09:00 的指数 80 开始，每秒下降 50/90，首个满足指数不高于 30 的刻度为 09:01:30。09:01 提交检查点，下一轮预测读取刚提交的根。09:01:30 的边界在同一次发布中写入失能标志、执行容量 40、工作分配 0 及暂停状态。进度保留 1.5。模型仍在等待时，09:02 的第二个检查点也可以结算。迟到的写作指令在真实执行时被拒绝。另一个应用在原时刻注入 70 点冲击，80 直接变成 10，复用相同的私有协调动作。

历史 Case A 与 C 采用每分钟下降 2 点，从 60 跨过 50 时进入严重状态。Case C 的道路、工作期限和站点变更分别排在 09:02、09:07、09:08。09:10 先发布到达乙站的预测边界，再结算到期请求。超时日志读取到乙站，转去三千米外的诊所，09:16 到达，09:22 才恢复。三维计划按优先级和名称稳定排序，复杂度为 O(n log n)，听觉和运动容量不能替代执行容量。到达和过期不是两个独立时钟。

## 4. 接口与失败

| 操作 | 结果与观察 |
| --- | --- |
| `LifeScenarios.HealthAsync(fast: true)` | 启动手动应用，调用方使用 `await using` 释放。应用相互隔离。 |
| `CapabilityClient.Discover(Access.Execute)` | 过滤当前可用工具。结果只对该次观察有效。 |
| `ExecuteAsync("health.apply_damage", new { amount = 70 })` | `events` 可提交。越界触发同根协调。缺失或非法入参不会产生有效工作号。 |
| `work.resign_then_write`、`health.recover_then_request` | 第一项嵌套操作暂时成功，第二项在当前草稿不可用，外层拒绝，撤销整根业务变更。 |
| 越权访问私有事务或排期 | 即使业务捕获异常，协议违规仍为 `Faulted`，工作保留。公开未授权调用返回失败，必要调用适配器将其转为根拒绝。 |
| `cognition.submit_decision` | 非法字段、过期请求、路线版本变化、已关闭站点或代理越权均拒绝。成功响应重复到达返回 `duplicate-idempotent`。 |
| `app.StopAsync()` | 可用 `app.Stopping` 取消模型等待。旧客户端不能继续提交。 |

## 5. 依赖自检

`HealthPlugin.cs`、`WorkPlugin.cs`、`AttentionPlugin.cs`、`PerceptionPlugin.cs` 位于相应同名程序集目录。其直接业务依赖均为 Framework。测试同时核对四个运行时程序集独立且无直接内核和宿主引用。`ScriptedLlmAdapter` 只保留一个绑定到模型的 `CapabilityClient`。领域代码中没有管理员取消、宿主租约、内核建构器或厂商调用。

## 6. 接入示例

在引用 `Avls.LifeCorePrototype` 的控制台项目中可执行以下代码。仓库中的完整脚本还会检查拒绝码、实际到达时刻与计划回执。

```csharp
using System;
using Avls.Framework;
using Avls.Life.Work;
using Avls.LifeCorePrototype;

await using var app = await LifeScenarios.HealthAsync(fast: true);
var model = app.Client("llm");
var events = app.Client("events");
await events.ScheduleAsync("work.checkpoint", LifeScenarios.Start + TimeSpan.FromMinutes(1));
var result = await app.AdvanceToAsync(LifeScenarios.Start + TimeSpan.FromMinutes(2));
if (result.Status != CallStatus.Succeeded) throw new InvalidOperationException();
var work = model.Query(new("work.get_status"));
if (work.HasResult) Console.WriteLine(work.Result.GetProperty("progress"));
```

```powershell
dotnet run --project samples/Avls.LifeCorePrototype -c Release --no-build --no-restore
dotnet test tests/Avls.Kernel.Tests -c Release --no-build --no-restore --filter "FullyQualifiedName~LifeCoreAcceptanceTests|FullyQualifiedName~R31DomainCasesAcceptanceTests"
```

## 7. 旧测试映射及新增反例

原测试类仍在 `tests/Avls.Kernel.Tests/Acceptance/`。下表前缀对应保留的原方法名，单独列出新增分支。`Observe.Read` 统一断言查询状态与实际结果，`Reach` 同时断言推进回执和应用时间，`Run` 检查实际提交与结果标志。

| 原场景 | 迁移后验证 |
| --- | --- |
| LifeCoreAcceptanceTests L01 | 连续预测与外部突发走相同协调函数，过去进度、主观刺激、到期处置分别断言。 |
| L02 | 运动和严重损伤的两个容量来源共同生效，工作与运动按剩余容量重新分配。 |
| L03 | 容量不足、强刺激、零认知容量，验证不遗留无效超时工作。 |
| L04 | 两项活动并行、降级、完成、显式暂停、插入和恢复，核对每项份额。 |
| L05 | 真实异步等待、幂等应用、超时和旧代次拒绝。 |
| 新增 L07_FrameworkWeek | 在原内核负载之外，框架执行七天规模并核对 70、168、161、7 和 62 次事件或预测。 |
| R31DomainCasesAcceptanceTests R31_L01 | 原健康时间线、知情边界、稳定能力、同根恢复回滚及过期请求。越权拆至 `CaseA_LeakedNames_CannotActAsHealth` 和 `CaseA_RoguePrediction_NeverMovesTime`。 |
| R31_L02 | 排期失效结算匹配 WorkId 和拒绝码，职业变更不更换定义，认知建议独立过期。 |
| R31_L03 | 全部通勤时间点、里程、三维配额、不可转发权限、无效参数、超时审计、恢复时刻和幂等回包。另有 `CaseC_TimelyExit_IsAtomicAndDoesNotRepeat` 验证及时下车与重复回包。 |
| R31_L04 | 显式安装钓鱼插件，早期拒绝、目录变化、投竿及只读回查。 |
| 新增 F01_F03_F06_P04_P05 | 四程序集、双应用、模型等待、分钟内边界、迟到工具和突变协调。 |
| 新增 F08_StopCancelsPendingModelAndClosesClient | 关闭时取消等待，迟到请求可观察为 Closed。 |

## 8. 迁移记录

2026-12-13，R4。移除原型中自行维护的结构化桥、泛型业务句柄和集中回调注册。此前通过导出标识比较能力身份，现核对名称、契约版本、Schema 与定义数量。此前在业务测试内直接清除故障并以管理员身份取消工作，现将越权尝试隔离至各自实例，核对故障后保留的工作和零业务写入。清除故障与管理员取消仍由 `Runtime/Execution/ReceiptContinuityAndFaultTests.cs` 在可信宿主侧验证。

模型必须显式提交所有参数，未指定站点传 JSON null。未公开私有动作的越权和公开动作的未授权按 R4 分别结算。禁止把模型提交的任意动作名转发成拥有更高权限的内部调用。活动、响应和工具目录均通过受限契约观察，观察者不再读取全局快照。

### R4.1 连续生活

本页的直接工具调用保留为旧行为对照。连续运行使用 [ContinuousLife 与受限模型会话](life_r41.md)，模型只取得固定工具、已感知信息和接收确认。参考程序最后执行八日场景。
