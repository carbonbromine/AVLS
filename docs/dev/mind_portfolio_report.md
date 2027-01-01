# 第十一阶段验收 · 多项未完事务、遗忘与调度

2026-12-30 在 `test-activity` 工作区的既有十阶段实现上扩展。核心路径见[架构](../architecture/mind_portfolio.md)，装配与重演见[接入手册](mind_portfolio.md)。所有时刻均为单角色的逻辑时刻，金额为模拟账户余额。

## 1. 结论与边界

同一人可以保留多份进度，仍然只能做一件前台工作。第五组实测还出现了暂时想起、继续手中工作、随后又想不起来的过程。可以逐轮分辨实际保留、本人想起、当下能选和最终完成。

这些样本检验执行链路。每组在线条件只对应一次完成归档的轨迹，模型输出有随机性，不能估计人类遗忘概率，不能用不同轨迹的余额差给能力提升做统计推断。需求、保持时间和权重是本次模拟的配置。日历、多人分工和跨进程世界存档不在本次范围内。

## 2. 同一段投入如何走出不同结果

[通常保持](../evidence/mind/portfolio/live-pair.json)和[短时保持](../evidence/mind/portfolio/live-forgotten.json)只改 `RetentionMinutes`，由 20 调至 1。没有向角色指定开始哪项、何时中断或先接回哪件。两次恰好留下相同的前两笔搁置凭据，模型原话并不完全相同。

|时刻|共同事实|保持 20 分钟|保持 1 分钟|
|---|---|---|---|
|09:00:02|本人确认资料整理，需投入 40 分钟|开始|开始|
|09:01:00|封面项目出现，原工作已投入 58 秒|搁置原工作|搁置原工作|
|09:01:04|本人确认封面项目，需投入 18 分钟|开始|开始|
|09:04:00|模拟来信。封面已投入 176 秒|保留第二份|保留第二份|
|09:04:02|两份进度都真实存在|封面强度 99，资料强度 76，两项都可见|封面强度 96，资料强度 21，只看清封面|
|09:04:17|读信、回复以后本人再选封面|沿原键接回|沿原键接回|
|09:19:21|封面完成|接下来选择原工作|想去寻找资料整理的机会，未接回原工作|
|各自观察终点|角色仍有可能再改主意|09:58:27，实收 12 元|09:45:02，余额 0，原工作保留 58 秒|

通常保持组的资料整理于 09:19:23 接回。先前做过 58 秒，随后做了 39 分 02 秒，09:58:25 才由业务方支付 1200 分。共投入 2400 秒，离开 1103 秒没有计入劳动。下一轮的 `Valuation.Received.FromTurn` 为 2，经验归于最初决定。封面两次共投入 176 + 904 秒，离开 17 秒。

短时保持组的工作最晚 11:01:00 才需要接回，观察终点尚未过期。不能把余额 0 说成永远损失了收入。角色后来仍提及想做资料整理，说明旧对话中的文字并未被擦去。未选中的旧进度没有自动接续，也没有被当成全新工作重复启动。

### 需要唤回以后仍可选择继续

[需要较快上升](../evidence/mind/portfolio/live-recalled.json)从短时保持组单独调整了保障需要的初值与增长周期，分别从 87、8 小时改为 76、48 分钟。仍然是 1 分钟保持时间。这组只用于观察线索出现后的处理。

- 第 15 轮 09:16:17，原任务强度只剩 3，牵引升至 97。`Cue=Need`，进入 `Visible` 和 `Reminded`。角色收到原进度说明，选择继续做封面。
- 第 16 轮 09:19:21，封面做完。复述过一次的记忆又降至 28，低于自发回忆阈值 35。原来做过的 58 秒没有变化。
- 截至 09:34:31，角色仍未接回资料整理。提醒不构成授权，反复遗忘也没有产生新的业务损失记录。

## 3. 官方 DeepSeek 调用和计量

使用项目中的 [DeepSeekModel](../../src/Avls.Life.Agent/DeepSeekModel.cs) 与[工具通道](../../src/Avls.Life.Agent/DeepSeekTools.cs)，请求发往 `https://api.deepseek.com/chat/completions`，请求模型为 `deepseek-flash`。角色与独立解释分开计量。本次没有开启供应商原生思考，采用默认有界历史，上限 16 轮、49,152 个 UTF-8 字节，寿命 6 个逻辑小时。归档不包含密钥或原生思考字段。下表按最终记录去重，续段没有再次计入前缀。

|记录|轮数|角色 / 解释调用|输入|输出|命中|未命中|
|---|---:|---:|---:|---:|---:|---:|
|[两项个人项目](../evidence/mind/portfolio/live-personal.json)|28|39 / 21|248,617|2,208|195,456|53,161|
|[工作与封面](../evidence/mind/portfolio/live-work.json)|24|32 / 13|195,463|1,755|144,512|50,951|
|[两份进度接回](../evidence/mind/portfolio/live-pair.json)|21|28 / 17|175,699|1,722|132,352|43,347|
|[短时保持](../evidence/mind/portfolio/live-forgotten.json)|22|34 / 19|222,624|2,350|191,872|30,752|
|[需求唤回](../evidence/mind/portfolio/live-recalled.json)|22|31 / 14|187,263|1,860|153,472|33,791|
|完整记录|117|164 / 84|1,029,666|9,895|817,664|212,002|
|含未归档失败轮|—|166 / 88|1,034,316|10,085|820,480|213,836|

完整记录累计 248 次调用，输入命中率 79.41%。加上有用量明细的失败轮，共 254 次，输入命中率 79.33%。按命中输入之和除以总输入计算。没有换算金额，也没有把不同记录之间的差异归因于某一个缓存优化。

角色的 26 次途中表态中有 11 次与本地倾向不同。另有 15 次途中观察只在本地更新，没有索取角色表态。所有决定以真实模型返回及事务结果为准。归档有 52 次独立语义解释，解释过程合计使用 84 次模型调用。按当时的未完事项逐项核对，29 项次在可见候选中，19 项次未进入解释候选。角色可以在原话中提到旧事，解释服务不能凭这句话制造当轮没有的机会。

两项个人项目组只同时搁下过一份进度，先做完速写，再于 09:59:33 做完手记。工作与封面组也只同时搁下过一份，先做完封面，10:08:27 收到 12 元。后二者检验原尝试接续，不能算作两份同时保留的样本。

### 不完整尝试

1. [首次语义解释不合法](../evidence/mind/portfolio/invalid-meaning.txt)。第一轮以 `InvalidMeaning` 停止。角色 2 次，解释 4 次，输入 4,650、输出 190、命中 2,816、未命中 1,834。没有补写合法解释、退回探针或保存不完整的业务记录。随后使用相同输入另起一次运行。
2. [首次跨过 24 轮时被限流](../evidence/mind/portfolio/replay-limit.txt)。离线恢复占满真实服务分钟，新增调用 0 次。样例复用既有 `ReplayClock`，只为已恢复的离线段隔开计量窗口。随后从相同的 24 轮前缀接到 28 轮，原有窗口限额和在线频率限制保留。验证器还从空实例重建了超过 36 轮的离线运行。

## 4. 在线输入和复现方法

在仓库根目录先构建 Release。以下文件相对 [portfolio 证据目录](../evidence/mind/portfolio/)。表中的追加轮数依次对应每次运行的新预算。联网会产生实际调用。精确复查已有结果只需 `--life --replay 文件`，无需密钥。

|记录|`--start`|`--minutes`|项目表|配置|各段轮数|
|---|---|---:|---|---|---|
|live-personal|44 119 120|90|personal-projects.input.json|interests.input.json|6 + 10 + 8 + 4|
|live-work|44 119 180|100|work-projects.input.json|professional.input.json|6 + 10 + 8|
|live-pair|0 0 240|100|work-projects.input.json|professional.input.json|8 + 11 + 2|
|live-forgotten|0 0 240|100|work-projects.input.json|brief.input.json|10 + 12|
|live-recalled|0 0 240|100|work-projects.input.json|rising.input.json|12 + 10|

第一组用默认职位，其他组使用 [long.json](../evidence/mind/interruption/long.json)。以两份进度接回组为例，凭据仅由在线进程的环境提供。新运行与已有记录的模型输出可能不同，只有同来源且到达轮数上限的有效前缀才能续跑。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --live --start 0 0 240 --minutes 100 --projects docs/evidence/mind/portfolio/work-projects.input.json --profile docs/evidence/mind/portfolio/professional.input.json --jobs docs/evidence/mind/interruption/long.json --rounds 8 --record pair-first.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --live --resume pair-first.json --rounds 11 --record pair-next.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --live --resume pair-next.json --rounds 2 --record pair-last.json
```

## 5. 离线机制对照

离线探针按当轮文字选择，途中按本地权衡表态。它的选择只是为了检验闭环。下表的遗忘轮数统计 `Last.Ranked` 中至少有一项低于自发阈值的决定，含有线索而被重新唤回的情况。

|运行|决定数|最多同时保留|最多同时可见|含模糊记忆的轮数|搁置 / 接回 / 过期|
|---|---:|---:|---:|---:|---:|
|[默认](../evidence/mind/portfolio/default.json)|12|0|0|0|0 / 0 / 0|
|[竞争](../evidence/mind/portfolio/competition.json)|40|3|2|0|10 / 9 / 1|
|[保持时间缩短](../evidence/mind/portfolio/fleeting.json)|24|3|1|18|4 / 1 / 2|
|[每次只提取一项](../evidence/mind/portfolio/narrow.json)|24|3|1|0|7 / 4 / 1|
|[离开一小时](../evidence/mind/portfolio/absent.json)|12|2|2|1|3 / 1 / 2|
|[延长保持后离开一小时](../evidence/mind/portfolio/retentive.json)|12|2|2|0|3 / 1 / 2|

各运行的终点不同，不直接用整段累计次数估计优劣。默认组没有出现搁置，保留这一结果。其余组使用相同的个人项目表及初始条件。短时保持组只把 20 分钟改为 1 分钟，提取宽度组只把 2 改为 1。离开组均在第六轮后离开一个逻辑小时，保持时间分别为 20 和 120 分钟。

### 可行顺序、本人选择和真实期限

- 竞争组第 14 轮 09:08:36，旅行手记因提醒到期先被想起，优先分为 100，练习校对为 116。第 15 轮 09:08:38，速写优先分 124，高于练习的 116，排程却把练习放在前面。速写还要 546 秒，练习最迟 09:11:00 就要接回。第 16 轮同样先排低分项。
- 第 18 轮评估得到两项按所选顺序最晚应于 09:11:00 开始，预留 2 秒决定间隔，在 09:10:58 唤起 `Schedule`。第 19 轮本人停止手中的事。第 20 轮选择先接回速写，在 09:11:00.0000001 失去练习的进度。两件事分别核对，速写于 09:18:16 完成，手记于 09:51:25 完成。
- 第 23 与第 30 轮之前，角色都曾想换一件事，搁下又直接返回。该次重新评估时原来的替代机会仍有效，等待损失按实际反复次数折减。长跑仍可能重复改变主意。首次观察到 11 次暂停，加入这条经验后同一离线输入为 10 次，不能推断具有普遍改善。
- 保持时间缩短组在 09:45:36.0000001 失去速写原键 5。后来真实完成使用了新键 12，重新足额投入 14 分钟，没有把旧工作量记到新尝试。
- 两组离开实验在 10:02:02 都先处理已经过期的练习。手记强度分别为 20 和 55，当前牵引均为 91。需要唤回使较弱的记忆也能进入回忆。该轮两者都没有看清实际做法，不能直接接回。
- 自动化反例还覆盖两项都能单独完成、但只剩一种可行顺序，以及再晚一点只能保住其中一项的情况。另有四份原投入在硬期限同刻失效、第五项独立完成的测试。反向装配和多停一个刻度仍须只交付一份成功。

## 6. 验收方法

[独立验证器](../../tools/verify_portfolio.py)清除进程的在线凭据，从空实例重演 11 份最终记录，共 241 个决定。另对原键、实际投入、暂停累计时长、截止、能力边界、目标收益归属、记忆强度、提醒与优先分逐轮核算。用全排列重新比较所有可见事项的有序子集，同时检查先做完当前行动的预估。需要压力与目标承诺使用记录中的认知读数，确定性重演另行校验这些读数的来源。

6 份离线档由初始配置重建，另用 5 + 7 轮切分复核 3 条前缀。把两个项目都改名、反转项目表，再还原文字后比较全部前 12 轮。五个新项目在四段离线运行中达到 48 轮，从空实例重演并拒绝追加第 49 轮。另检验 10 份异常记录或续跑请求及 12 组非法输入。

```bash
dotnet build Avls.sln -c Release --no-restore -warnaserror
dotnet test Avls.sln -c Release --no-build --no-restore
python -B tools/verify_portfolio.py
python -B tools/verify_activity.py
python -B tools/verify_examples.py
```

## 7. 工程验收

Release 使用 `-warnaserror`，零警告、零错误。两次解决方案测试均为 1,070 项通过，失败和跳过均为零。Kernel 211、Framework 100、生成器 26、Activity 153、Mind 580。与上阶段工作区相比新增 43 项，覆盖如下。

|测试入口|重点|
|---|---|
|[PortfolioTests](../../tests/Avls.Life.Mind.Tests/PortfolioTests.cs)|原决定分离、逆序恢复、精确放弃、资源不足和可行顺序|
|[PortfolioMemoryTests](../../tests/Avls.Life.Mind.Tests/PortfolioMemoryTests.cs)|时间与干扰、回忆宽度、需要唤回、同时到期、参数边界|
|[PortfolioSchedulingTests](../../tests/Avls.Life.Mind.Tests/PortfolioSchedulingTests.cs)|联合时限、语义确认、过期与前台完成交错|
|[PortfolioBoundaryTests](../../tests/Avls.Life.Mind.Tests/PortfolioBoundaryTests.cs)|四项保留与一个前台同刻收尾、遗忘旧顺序、无效切换的折减和重置|

独立复跑生成器测试 26 项通过。设备模拟与 LifeCore 原型均以成功状态退出。依赖边界、中文 XML、手册结构与全部 C# 例子通过。双事务例子记录两份分别为 30 秒和 28 秒的原投入，完成数为零。旧版 Mind、语义、Agent、原文历史、生活循环、动机、目标、价值、在办与单项接续的离线验证通过。验证器已接入 [CI](../../.github/workflows/build-and-test.yml)，本次结果来自本机执行。

### 框架基准

在单元测试和手册运行完成后、全部回放核验结束后，分别单独执行 `dotnet run --project tools/Avls.Benchmarks -c Release --no-build --no-restore`。Windows x64，.NET 9.0.13，16 个逻辑处理器。每次预热 20 次，三轮，每轮 100 份样本。下表单位均为微秒。

|插件数|第一次 p50|第一次 p95|复测 p50|复测 p95|
|---:|---:|---:|---:|---:|
|10|589.40|1,140.90|548.20|1,130.60|
|50|2,752.80|4,425.50|3,195.70|4,487.30|
|100|3,710.20|7,036.30|3,157.60|6,736.60|

`grant_and_advance` 恢复路径 p95 分别为 64.80 和 63.60 微秒。进程峰值工作集分别为 60,596,224 和 61,628,416 字节。两次单步耗时都高于[上阶段记录](mind_resumption_report.md)。基准只运行框架负载，未装配 Mind，本阶段也没有改动基准、Kernel、Hosting 或 Framework 源码。机器负载未受控，耗时差异的原因尚未确定。不能用这些结果推断模型延迟或排程吞吐。
