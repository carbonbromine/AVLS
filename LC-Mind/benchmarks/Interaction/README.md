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
