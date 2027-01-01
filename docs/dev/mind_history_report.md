# 第四阶段验收 · Mind 注入模板与跨轮原文

2026-12-29，在 `test-activity` 的 `3d97af6` 工作区上验证。实验使用虚构角色和模拟业务。真实请求发往 DeepSeek，业务行为仅发生在本机模拟世界。

[架构与所有权](../architecture/mind_prompts.md) · [开发接入](mind_agent.md) · [完整核验输出](../evidence/mind/history/acceptance.txt) · [第三阶段基线](mind_agent_report.md)

## 1. 结论

- **角色和解释者各自提供模板。** [MindPrompts](../../src/Avls.Life.Mind/MindPrompts.cs) 管理角色说明、栏目和工具文案。[MeaningPrompts](../../src/Avls.Life.Dm/MeaningPrompts.cs) 管理语义说明。Agent 只有通用模板、消息、工具和服务适配能力。依赖检查显示 Agent 的项目引用和包引用都为零。
- **保留原始对话可以提高前缀命中率。** 最终版本的 14 对实测中，角色保留历史时命中率为 88.9%，去掉历史时为 74.3%。保留历史多用了 29,465 个输入 token，按当期价格计算，输入费用增加 22.1%。本组输出较短，输入和输出合计费用低 2.0%。不能把这一个结果推断成稳定节省。
- **上下文有上限。** 跨进程重演第 13 轮时，角色带入 12 轮、23,744 字节原文。将容量改成 5 轮时，超限后只留下最近 2 轮。推进 6 个模拟小时，历史清零，已核对的一步进度和余额仍保留。另有 96 轮满输入的离线测试。
- **原生思考单独验证。** 8 轮共 23 次成功响应，角色侧 12 次，DM 侧 11 次。原生字段里有 8 条非空、4 条空字符串。三段记录都经私有离线回放，并与[公开计数](../evidence/mind/history/thinking-metrics.json)逐项核对。公开文件不含原生思考。

## 2. 怎样做同输入对照

先在全新实例里重放完整轨迹。收集所有已经带有历史的角色请求，只将 `Prior` 改为空。系统要求、工具声明、模型参数、本轮用户资料、已调用工具的原编号、实参和本地返回都与原请求相同。对照请求使用新的连接发往同一模型，回复只核对计量与信封形状，不执行工具、不写世界、不递交 DM。首轮没有先前历史，所以排除。两批各得到 14 对请求。

[DeepSeek 上下文缓存](https://api-docs.deepseek.com/zh-cn/guides/kv_cache/)由服务端尽力提供。下表先累加服务逐次返回的命中和未命中，再计算比例。[Flash 公开价格](https://api-docs.deepseek.com/zh-cn/quick_start/pricing/)在两种时段的相对倍率相同。以一个未命中输入 token 的价格为单位，输入费用等价量等于 `未命中 + 命中 / 50`，总费用等价量再加 `4 × 输出`。

|批次和设置|输入|命中|未命中|命中率|输出|输入费用等价量|总费用等价量|
|---|---:|---:|---:|---:|---:|---:|---:|
|初版，保留历史|44,768|29,056|15,712|64.9%|578|16,293.12|18,605.12|
|初版，移除历史|14,424|6,528|7,896|45.3%|617|8,026.56|10,494.56|
|最终版，保留历史|48,069|42,752|5,317|88.9%|557|6,172.04|8,400.04|
|最终版，移除历史|18,604|13,824|4,780|74.3%|878|5,056.48|8,568.48|

[初版轨迹](../evidence/mind/history/initial.json) · [初版逐请求对照](../evidence/mind/history/initial-control.json) · [最终轨迹](../evidence/mind/history/default.json) · [最终逐请求对照](../evidence/mind/history/default-control.json)

初版在 `required`、指定函数和 `none` 之间切换，实际未命中输入偏高。最终版的普通决定与本人核对采用固定的 `auto` 声明和一致的工具顺序，阶段权限仍由程序校验。单独的重述阶段换用另一份工具表。两批的角色行为、缓存热度和请求时间不同，不能把批次间所有变化都归因于这个调整。

对照在原轨迹之后运行，可能受原轨迹预热影响。最终组有 3 条对照回复与原本所需的工具或正文信封不一致，这三条也计入对照成本。程序没有让对照组的回复改变下一次输入。因此这里衡量的是同一批请求的开销，不能比较两组完整行为的质量，也没有证明原生思考提高了决策正确率。

## 3. 真实运行与恢复

下表只统计各段新增的请求。命中率为角色侧统计，调用数和总 token 包含独立 DM。续跑的旧轮次仅用于离线重算。

|记录|新增轮数|角色调用|DM 调用|总 token|角色命中率|
|---|---:|---:|---:|---:|---:|
|[默认窗口](../evidence/mind/history/default.json)|10|16|6|55,963|88.5%|
|[立即续跑](../evidence/mind/history/continued.json)|3|6|2|40,131|94.8%|
|[从相同十轮再离开六小时](../evidence/mind/history/expired.json)|2|4|2|7,801|80.4%|
|[小窗口](../evidence/mind/history/small.json)|4|6|2|12,426|76.9%|
|[小窗口续跑](../evidence/mind/history/small-continued.json)|4|8|5|28,078|73.7%|
|[原生思考，四轮加两轮加两轮](../evidence/mind/history/thinking-metrics.json)|8|12|11|48,076|75.7%|

最终配置的六项运行合计 **80 次响应、192,475 个 token**，其中 57 次有完整公开的模拟轨迹，23 次只公开私有轨迹的数字投影。计入最终版 14 次对照则为 94 次、211,957 个 token。初版轨迹和对应对照另有 38 次。这些合计均为指定文件的统计，不代表账户账单。

**默认窗口与续跑。** 角色喝水、阅读、发出自己的回复、练习和工作。第 10 轮首笔工资结算为 1,200 分。第 11 轮只是新的工作提议，第 12 轮本人确认后才完成，余额升至 2,400 分。第 13 轮的练习仍待确认。离线重演在第 12 轮后重建驱动和连接，第 13 轮仍能重建相同的完整请求。

**同一个起点，六小时后。** 从最初的十轮独立分叉。第 11 轮的 `Prior` 为 0 轮、0 字节，累计移出 10 轮。`Recent` 和 `Memos` 为空，长期任务仍记得已确认的 1 步。第 12 轮只带入回来后的第一轮，账本保持 1,200 分。

**容量裁减。** 每轮实际带入的历史数为 `0、1、2、3、4、5、2、3`。第 5 轮发言缺少本人原话，DM 保留歧义。第 6 轮角色经 `express` 重新表达。第 7 轮裁减已发生，只有本人核对通过后才提交发言。没有把前缀重用或便签解释为许可。

**原生思考。** 角色使用低强度思考，DM 保持独立输入。三段角色命中率依次为 83.0%、91.8%、44.6%。最后两轮有一次专门重述，系统说明和工具表变化，命中率回落。第 8 轮带入 7 轮、19,452 字节。私有记录遵循[带工具的思考模式协议](https://api-docs.deepseek.com/zh-cn/guides/thinking_mode/)，空字符串照原样保存，不能当作缺失。

## 4. 失败路径和已知限制

1. 固定工具声明的三个过渡版本在第 5 轮收束时被本地协议拒绝。后两次诊断表明，便签已返回，但最终回复不符合只收正文的阶段。没有把中途停止的运行发布成成功轨迹。最终分离重述工具、明确阶段要求，且保留原有严格验收。仍有可能出现不合规回复，此时返回 `InvalidReply`。
2. 最初的对照程序沿用了生产回复验收，遇到回答形式改变便中止。现在使用独立的 `MeasureAsync` 统计有完整用量的回复，并单列格式差异。早期探索、被拒绝和未形成完整文件的调用也可能计费，无法从这些成功记录还原其完整账单。
3. 缓存命中由服务决定。改变工具组、修改系统模板、长时间间隔、轮数和字节回落都可能打断旧前缀。即使服务端一次都没命中，本机的权限、限额和回放仍需成立。
4. 角色原文包含曾经看过的历史快照。上限约束的是每次请求能带回多少对话。旧信息仍有可能被后续对话引用。清除窗口不会删除本地存档或服务商留存。`.local.json` 是受 Git 忽略的明文文件，禁止作为公开材料。

## 5. 离线复核

Release 构建 29 个项目，零警告、零错误。全量测试通过 662 项，其中 Mind 210 项，没有跳过。另行复测 26 项生成器测试，设备模拟、生命原型、MindLab 探针、依赖检查、中文 XML、手册示例与前面三阶段的历史验证均通过。第一次恢复依赖时沙箱无法取得 NuGet 审核索引，联网后沿用原设置成功。首次手册编译与回放并行时遇到 DLL 被占用，改成顺序执行后通过。

每次从新进程独立重演，含启动与核验，不含网络。两批各运行 7 次，默认 10 轮中位耗时分别为 779.7、884.9 毫秒，续跑 13 轮为 855.3、962.3 毫秒。第二批使用提取通用消息导出接口后的最终代码。进程启动与系统负载未隔离，不能由此推断接口开销。[原始计时和测试明细](../evidence/mind/history/acceptance.txt)保留每次读数。[框架基准](../evidence/mind/history/benchmark.txt)单独测量运行时负载，不能据此估计服务端延迟。

在仓库根目录执行。核查脚本移除子进程中的模型凭据，不发在线请求。

```bash
dotnet build Avls.sln -c Release --no-restore -warnaserror
dotnet test Avls.sln -c Release --no-build --no-restore
python -B tools/verify_history.py
dotnet samples/Avls.MindLab/bin/Release/net9.0/Avls.MindLab.dll --replay docs/evidence/mind/history/continued.json --show-turn 13
dotnet samples/Avls.MindLab/bin/Release/net9.0/Avls.MindLab.dll --replay docs/evidence/mind/history/default.json --check-comparison docs/evidence/mind/history/default-control.json
```

[历史核查脚本](../../tools/verify_history.py)重建两侧请求，核对逐条计量、长期进度、收支、历史窗口和应用切换。故意更改配对号、回答摘要、前缀计量、空正文、私有字段、思考模式、预算或对照摘要均会失败。请求摘要可发现不一致，不证明服务来源。公开仓库允许核对原生思考的计量自洽性，只有持有三段原始私有记录的运行方才能逐次重演该部分。

## 6. 新建真实实验

显式提供进程级 `DEEPSEEK_API_KEY` 后才能使用 `--live`。下面的命令会消耗额度，要求每次使用新文件名。`--resume` 沿用原模式和预算。`--compare-history` 只接受 1 至 12 帧、开启历史且没有原生思考的模拟档案，对照最多 36 次。不要向该命令传入他人的材料。

```bash
dotnet samples/Avls.MindLab/bin/Release/net9.0/Avls.MindLab.dll --live --rounds 8 --record runtime/mind/run.json
dotnet samples/Avls.MindLab/bin/Release/net9.0/Avls.MindLab.dll --live --compare-history runtime/mind/run.json --record runtime/mind/control.json
dotnet samples/Avls.MindLab/bin/Release/net9.0/Avls.MindLab.dll --live --thinking --history-turns 8 --history-bytes 32768 --rounds 4 --record runtime/mind/native.local.json
dotnet samples/Avls.MindLab/bin/Release/net9.0/Avls.MindLab.dll --live --resume runtime/mind/native.local.json --rounds 2 --record runtime/mind/next.local.json
```

不指定 `--record` 时可只在内存中使用。`--no-history` 仍会传递当前一轮的工具回复和 Mind 的认知资料。公开模拟记录的读写上限为 4,000,000 字节，`.local.json` 的读写上限为 32 MiB。文件上限独立于模型每次请求的字节上限。
