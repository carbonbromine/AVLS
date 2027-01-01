# 第六阶段验收 · 动机、情绪、需求竞争与注意转移

2026-12-29，Windows x64，.NET SDK 9.0.311，Release。基于 `test-activity` 的 `3d97af6` 和前五阶段工作区。[架构说明](../architecture/mind_motivation.md) · [接入手册](mind_motivation.md) · [验收输出](../evidence/mind/motivation/acceptance.txt)

## 哪一处变化可以稳定重现

最直观的差异发生在第七轮。固定离线探针、世界、外部输入和业务发布，只把联系需要的初始压力从 62 调到 98。两组前六轮的行动、身体、地点、账本和信件回执逐段相同。之后角色可以同时想到的事情数发生了变化。

|时刻|[默认倾向](../evidence/mind/motivation/offline.json)|[联系需要更迫切](../evidence/mind/motivation/offline-connection.json)|
|---|---|---|
|09:00:00|主导需要为生活保障，强度 62，另外还在意身体感受|主导需要为联系，强度 86。入选的三项初始证据与左侧完全相同|
|09:03:00|未读提示的需要贡献为 37|同一提示的需要贡献为 59|
|09:16:07|读完信，随后回复。开窗后的激活度为 47|同样读完信并回复。开窗后的激活度为 49|
|09:16:09|感受到回复结果，激活度为 51。可以兼顾三项，返程机会入选，探针选择出发|激活度为 55。注意范围收窄为两项，返程机会落选。探针没有看到未试过的新做法，选择等待|
|09:21:09|已在返程途中|回顾时激活度恢复到 33，重新注意到路线，这才出发|
|09:25:00|已回到住处，余额 1200 分|仍在返程，余额同为 1200 分。在途接纳没有记作抵达|

[离线探针](../../samples/Avls.MindLab/Program.cs)只尝试主观叙述中尚未尝试过的做法。这个对照能验证个人需要经过结果评价、注意宽度和可见机会改变决定的路径。数值 55 是本实现的可检查分界，不能据此断言现实中的人会在同样情形下等待五分钟。

## DeepSeek 真实测试

用项目的 [DeepSeekModel](../../src/Avls.Life.Agent/DeepSeekModel.cs) 与[工具对话](../../src/Avls.Life.Agent/DeepSeekTools.cs) 请求官方 `https://api.deepseek.com/chat/completions`。请求模型为 `deepseek-flash`，角色与语义解释各用独立客户端，沿用默认有界原文历史，未启用原生思考字段。只使用合成角色与模拟来信。授权凭据限测试进程使用，程序、配置和公开证据中均不保存凭据。

每组从空实例的 09:00:00 开始。外界在 09:00:37.1234567 投递模拟来信。时间上限 25 个逻辑分钟，轮数上限 10。三组都先到达轮数上限，所以实际结束时间不同。前两组在线完成后补强了超时、等待排序和恢复时机，均已在最终程序逐轮重演。第三组由修正后的程序直接在线运行。

|记录|只相对默认值改变|完成活动|终点|核查到的行为|
|---|---|---:|---|---|
|[默认](../evidence/mind/motivation/deepseek.json)|无|4|09:03:21|喝水、练习、读信、回复。第一次说想回复时未提供正文，DM 要求澄清。第十轮只是提出工作，余额仍为零。|
|[联系需要更迫切](../evidence/mind/motivation/deepseek-connection.json)|[联系初值 62 → 98](../evidence/mind/motivation/connection.json)|5|09:08:19|同样先喝水、练习、读信。第一次提出回复即有原话，核对后发送。收到结果后联系需要强度由 78 降到 38，主导动机转为生活保障。确认工作后实际投入五分钟，余额增加 1200 分，雇主余 8800 分。|
|[较窄视野](../evidence/mind/motivation/deepseek-narrow.json)|[注意上限 3 → 2](../evidence/mind/motivation/narrow.json)|4|09:11:19|第一轮只有练习机会，角色仍能说想喝水，DM 只提议延期练习。第二轮确认延期，无业务效果。第三轮注意到饮水机会，第四轮才确认并实际喝水。之后练习、乘车、读信，到上限时尚未回复。|

前两组第七轮看到信件时激活度分别升至 60、62。该轮选择时都有三个位置，下一轮才收窄至两个。第三组最后一次交接正好完成阅读，下一次思考原因是 `Urgent`，没有提前将正文拼进最后一轮的观察。

同一配置下模型仍可能作出不同表述。是否主动提供回复正文、是否换乘、最终收入等属于这三次实际采样，不能单凭它们断言哪种性格更高效。主导需要和可见范围的因果关系由固定探针、无业务含义的反例及精确时序测试另行验证。

### 服务用量

|记录|角色调用|DM 调用|输入 token|输出 token|命中输入|未命中输入|
|---|---:|---:|---:|---:|---:|---:|
|默认|15|8|51,528|959|40,704|10,824|
|联系需要更迫切|15|6|49,694|826|43,008|6,686|
|较窄视野|15|5|48,544|830|42,752|5,792|
|合计|45|19|149,766|2,615|126,464|23,302|

共 64 次真实请求，全部有用量明细，合计 152,381 token。按全部输入 token 加权，缓存命中率为 84.44%。角色侧为 116,608 / 135,514，解释侧为 9,856 / 14,252。三组测试可能共享稳定前缀，未隔离服务端缓存状态。没有用命中率推算账单，也没有把离线重演计入在线请求。

## 工程验证

- Release 构建 29 个项目，0 警告，0 错误。整套 745 项测试通过，无跳过。Kernel 211、Framework 100、生成器 26、Activity 122、Mind 286。相对第五阶段增加 37 项，另单独重复生成器测试。见[分项目统计和用例清单](../evidence/mind/motivation/acceptance.txt)。
- [需求测试](../../tests/Avls.Life.Mind.Tests/MotivationTests.cs)保持信号相同，只调整一项初值能反转焦点。未响应即失效的观察不吞掉提醒。延迟回答按原窗口核销，保留期间升高的新档。未进入注意的感受、越权投影、回滚和伪造成功均不能写入主观结果。
- [情感测试](../../tests/Avls.Life.Mind.Tests/AppraisalTests.cs)检验成功与失败、预期和边际变化、撤回、重复交接与独立恢复。只有同一真实机会的成功反馈才缓解对应内在压力。
- [注意测试](../../tests/Avls.Life.Mind.Tests/AttentionCompetitionTests.cs)检验强刺激打断、原对象核对、同名换版、注意惯性、不同到期次序、计划与任务暂停。故意切分时间不能使弱线索提早获得注意。旧焦点在第八秒消失时，仍有效的短暂线索能及时进入。宽度恢复时恰好过期与多存活一个刻度的结果不同。
- [全天测试](../../tests/Avls.Life.Mind.Tests/AutonomousLifeTests.cs)同时覆盖基础与五项需要装配。常规分段和每步重建会话、反向安装插件、反向排列需要及关联的决定序列和最终心境一致。五次睡眠内无新决定。另一条在办活动睡中被中止，醒来才产生受挫感，没有获得技能或薪酬。
- [新验证器](../../tools/verify_motivation.py)重新生成两条离线记录，从空实例重演三条真实轨迹，逐轮核对心境、时间、角色观察、原操作键、账本和两路用量。拒绝十种错误证据与九种非法配置或选项。[基础验证器](../../tools/verify_life_loop.py)继续拒绝十二种错误记录。重演验证程序与记录的一致性，不能证明一份任意来源记录的真实性。
- 已在本机通过历史与旧协议回放、源码依赖、中文 XML、手册示例编译运行、设备样例、生命原型及基础探针。新增校验加入 [CI 工作流](../../.github/workflows/build-and-test.yml)。本报告只列本机实跑结果。

## 性能与复现

每份真实记录独立启动进程预热一次，再计时七次，包含 .NET 进程启动、完整模拟和逐段比对。默认、联系需要更迫切、较窄视野的中位耗时分别为 1147.0、1240.6、908.5 毫秒。测量全程离线，和模型网络耗时无关。各次读数见[验收输出](../evidence/mind/motivation/acceptance.txt)，框架通用负载见[基准记录](../evidence/mind/motivation/benchmark.txt)。

在仓库根目录执行，下列命令不调用在线模型。

```bash
dotnet restore Avls.sln
dotnet build Avls.sln -c Release --no-restore -warnaserror
dotnet test Avls.sln -c Release --no-build --no-restore
python -B -X utf8 tools/verify_motivation.py
python -B -X utf8 tools/verify_life_loop.py
dotnet run --project samples/Avls.MindLab -c Release --no-build --no-restore -- --life --replay docs/evidence/mind/motivation/deepseek-narrow.json
```

有意重新在线测试时，使用受信方式向测试进程提供 `DEEPSEEK_API_KEY`，执行 `dotnet run --project samples/Avls.MindLab -c Release --no-build --no-restore -- --life --motivation --live --rounds 10 --minutes 25`。另两组分别附加 `--profile docs/evidence/mind/motivation/connection.json` 或 `--profile docs/evidence/mind/motivation/narrow.json`。在线测试消耗实际额度。需要留档时再附加 `--record` 和新文件名，记录中可能含模拟通信原文。
