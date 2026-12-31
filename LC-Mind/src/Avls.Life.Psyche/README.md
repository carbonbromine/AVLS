# Avls.Life.Psyche

外部心理状态插件 `psy.state`。每个角色实例绑定一个承诺对象。它维护主观评价和私有回想，向独立读者提供有期限的关注线索。它不调度 Mind 的求解，不持有提案或行为许可。

## 高频观察与状态版本

每次 `observe` 和获准的 `cue` 都从当前上下文读取状态。心理快照按类型分组保存整数时钟、原始输入、关注位与双精度压力。回想使用的提示和最近一次原始提示分别保留，因此回想之后重发相同观察仍能识别。线索的调用者、撤权状态与期限逐次核验。

私有槽名为 `private_state_v2`。公开命令、查询和 SDK 类型保持不变。已验证新建宿主及输入重放，旧版私有快照的直接导入未经验证。升级保存旧状态的宿主时应从输入重放或先验证迁移。

## 安装

使用 .NET 9 SDK。应用项目添加对 `Avls.Life.Psyche.csproj` 的引用。默认使用本仓库 src 下的 Framework 与源码生成器。位置不同时通过 `-p:AvlsSource=绝对路径` 指定包含两个框架项目的源码目录。第三项依赖是本工程的纯契约项目 `Avls.Life.Mind.Sdk`。

```csharp
using Avls.Life.Psyche;

var psychology = new PsychePlugin(new PsycheOptions(
    Source: "stimulus",
    Supervisor: "tester",
    Instance: "R17",
    Profile: new PsycheProfile(100, 50, 30, 100),
    CueReader: "viewer",
    AutoRecall: true));
```

把实例交给应用构建器 `AddPlugin(psychology)`。先注册对应主体与来源插件。独立模式无须安装 Mind 或动机插件。在模拟时间零点投递下表的观察，截止选择第 200 分钟。基础压力 40，长期水平 80，活动吸引力 40。持续无变化时仅预约第 56 分钟的一次回想。第 57 分钟线索失效，读取不会续期。改为活动吸引力 90 则无需本次预约。

## 公开接口

| 入口 | 授权主体 | 载荷与结果 |
|---|---|---|
| `psy.state.observe` | Source · Invoke | 唯一参数 `input`，类型 `PsycheInput`。示例为 `new PsycheInput(1, "R17", TimeSpan.FromMinutes(200).Ticks, 0, 40, true)`。返回 `WriteAck` |
| `psy.state.cue` | CueReader · Query | 无参，返回 `CueView`。只传本实例、线索修订、关注标志和排他期限。过期返回 Hidden |
| `psy.state.inspect` | Supervisor · Query | 无参，返回仅限监督者的 `PsycheView`。该主体必须与线索读者分开 |
| `psy.state.feedback` | Source · Invoke，须配置 ResultAlias | 唯一参数 `request`，类型 `ReadKey`。只触发核验，已获准的请求统一返回 Checked，不向触发方透露结果 |
| `psy.state.revoke_cue` | CueAdministrator · Execute，默认关闭 | 无参。只撤销当前绑定的线索可见性与后续通知，不改变角色的私有回想或提案写权 |

来源在自己的装配器中通过 `RequireCommand` 声明命令依赖，投递时使用 `ctx.Invoke(new("psy.state.observe"), new { input })`。观察序号为来源的单调水位，同号同内容重放不重排，异内容冲突。容量不足返回 Busy，此时来源保留原序号和内容退避重试。承诺结束后以更高序号和 `Active = false` 关闭，旧预约与线索均失效。新的承诺实例需要独立装配。只有 `ClockSeen` 为真才更新主观剩余时间。

## 主动回想

`AutoRecall` 开启时使用私有模拟预约，没有逐帧轮询。普通事实变化会替换原预约。若还需要通知动机插件，配置 `CueReader = "motive.goal"`、`NotifyRecall = true`，并由动机插件独立授予 `motive.goal.recall`。该通知只要求对方稍后自行读取线索，通知拒收不会产生提案，原线索在有效期内仍可查询。主动通知与普通观察的触发方式分开，普通观察完成后由事实来源在后续事务中触发动机插件。

## 反馈、用途限制与撤权

默认没有结果读取依赖。配置 `ResultAlias` 后，要求 Mind 对 `psy.state` 单独授予 `lc.mind.problem_result`，且该别名、提案版本、结论代码和材料披露范围都必须适配当前承诺。来源只能传入获准的定位信息，不能填入结论。仅接受可见、有效、代码为 `feasible` 的摘要。同一修订只能产生一次临时缓解，初值 24，半衰期 25 分钟，最长使用 15 分钟。每次使用都复核当前读取结果及修订，到期、撤权、材料失效或无法确认时立即停止使用。查询不会替来源推进消费游标。

私有压力与对外线索的关注状态分别计算。默认对外线索、版本和预约都由无反馈基线生成。只有部署方确认事实拥有者、结果披露策略和心理插件共同允许向指定读者派生时，才可显式开启 `AllowDerived`。动态撤销结果可见性时，旧缓解停止影响投影。宿主可独立执行 `revoke_cue` 停止线索披露，即使已有通知在途，读取也只会得到 `Hidden`。恢复授权或更改派生用途需重新装配，不得向新实例移交旧授权和私有状态。

[定向测试](../../tests/Avls.Life.Mind.Tests/PsycheTests.cs) 覆盖静默折算、独立装配、模拟时钟、线索到期与权限分离。针对结果接收者的局部测试使用受限的测试摘要提供者，完整认知求解由集成场景单独验证。
