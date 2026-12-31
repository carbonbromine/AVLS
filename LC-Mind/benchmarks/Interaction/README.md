# 心理状态与动机的逐帧压力测试

需要 Windows 和 .NET 9 SDK。计时器调用 Windows 等待句柄。压测通过 [Stress.targets](Stress.targets) 显式选择入口，常规构建和验收不加载该入口。

从 `LC-Mind` 目录执行下列 PowerShell 命令。每次 `dotnet` 运行都会建立独立的宿主进程。复跑时请更换批次名，以免同名结果被覆盖。

```powershell
$targets = (Resolve-Path 'benchmarks/Interaction/Stress.targets').Path
$out = Join-Path $PWD '.artifacts/interaction'
dotnet build tests/Integration/Integration.csproj -c Release -warnaserror -m:1 --disable-build-servers `
  "-p:CustomAfterMicrosoftCommonTargets=$targets" "-p:ArtifactsPath=$out" `
  -p:ShouldUnsetParentConfigurationAndPlatform=false
if ($LASTEXITCODE) { throw 'Integration build failed' }

$app = Join-Path $out 'bin/Integration/release/Integration.dll'
dotnet $app "$out/data" smoke aware:2:10:60:60
dotnet $app "$out/data" r60 aware:13:1600:3600:60
dotnet $app "$out/data" r180 aware:13:1600:10800:60
```

参数依次为输出目录、批次名和 `负载:人数:预热帧数:采样帧数:节拍`。上面的 smoke 只检查入口。两次正式采样都先预热 1,600 帧，然后分别运行 1 分钟和 3 分钟。JSON 记录写入 `.artifacts/interaction/data/runs/`。

| 负载 | 每个角色每帧执行的工作 |
| --- | --- |
| `sense` | 直接感知，使用独立装配 |
| `aware` | 更新心理状态，读取线索并比较动机，保持低刺激 |
| `think` | 全员更新材料，提交提案并求解 |

[角色负载](Actors.cs) 逐人核对输入、求解、调用与答案。[帧循环](FrameTest.cs) 同时放行所有角色，在最后一人返回时结算。`work` 记录实际处理时间，`delivered` 从计划起帧计时，包含起帧延后和积压。60 Hz 下，后者超过 1/60 秒就计入 `misses`。用 `serverGc` 和 `highResolutionTimer` 核对实际运行配置。

同一人数至少用两个独立进程各跑满 3,600 帧，其中至少一次达到 10,800 帧。只有该档全部长测均为零超时才计为通过。各负载分别测量，人数不能相加。结果不包含渲染、物理、网络或外部模型的耗时。

## v0.5 同机前后对照

心理和动机各自用新格式保存私有状态，按类型分组，按需写入投递信息。模拟时间与版本号仍为 64 位整数。压测中的典型一帧有 3 次读取和 2 次写入，两份状态的编解码分配从 32.65 降到 12.66 KiB。插件仍逐次检查授权、处理事件和记录事务。

AMD Ryzen 5 9600X（6 核 12 线程），Windows，.NET 9.0.23，SDK 9.0.321，Release。两版配对复测 135 轮，各 354,000 帧、7,746,480 次角色更新。下表只汇总其中工作站 GC 的 21 轮 `aware` 长测，每版 118,800 帧。

| 指标 | 优化前 | 优化后 |
| --- | ---: | ---: |
| 分配量（KiB / 人 / 帧） | 87.828 | 67.834 |
| 处理时间中位数（ms） | 0.5113 | 0.4150 |
| 含起帧延后的 P99（ms） | 2.2118 | 2.2330 |
| 含起帧延后的最慢帧（ms） | 30.9679 | 59.4060 |
| Gen 2 回收次数 | 236 | 186 |
| 超过预算的帧数 | 21 | 56 |

**单次交互的分配量降低 22.8%，处理时间中位数降低 18.8%。长帧仍未解决。** 新版 56 个超时帧中有 28 帧没有当帧回收标记，20 帧的实际处理时间在预算内。探针也观察到线程等待、起帧延后和上帧积压。无法把全部超时归因于垃圾回收。

在 13、17、21、24、48 人五档独立交替复核时，每档按旧版 1 分钟、新版 1 分钟、新版 3 分钟、旧版 3 分钟运行。两版各 72,000 帧，超时从 91 帧降至 35 帧。两组结果方向相反，选档和采样时段也不同，应分开阅读。

| 满足全部零超时条件的最高实测档位 | 优化前 | 优化后 |
| --- | ---: | ---: |
| 直接感知 | 15 人 | 15 人 |
| 心理和动机持续交互 | 13 人 | 9 人 |
| 全员同时思考 | 7 人 | 7 人 |

9 人补测为 0 / 14,400 帧超时，10 人为 1 / 14,400。通过某档不能推断所有更低档都能通过。加入短时过载和 Server GC 后，135 轮全样本超时分别为 931 和 2,010 帧。

[逐轮汇总](runs.csv) 收录 135 轮配对、10 轮交替复核（`paired`）和 9 轮新版补测（`extra`，旧版栏留空）。`server` 标明 GC 类型，`warm` 与 `frames` 分别为预热与采样帧数。`before_` 与 `after_` 后的 `missed` 为完整截止超时帧数，`pureMiss` 只看实际处理，`meanKiB` 为每人每帧分配量，`work50` 为处理时间中位数，`p99` 与 `worst` 含起帧延后，时间均按毫秒计。总体分位数按原始帧样本计算，无法通过平均各轮分位数还原。
