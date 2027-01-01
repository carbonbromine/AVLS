# MindLab 历史实验

这里保存旧版 Mind 的行为，便于逐轮复现实验和检查过去的真实模型记录。它只编入 `Avls.MindLab`，生产项目 `Avls.Life.Mind` 没有对样例的引用。保留历史规则会增加样例的代码量，换来旧版请求、数值和结果仍可逐项验证。

`LifeAssembly.CreateMind` 根据受信装配方传入的配置选择唯一插件。只有显式传入 `Avls.MindLab.Archive.RecordedProfile` 才会选择 `RecordedMindPlugin`。两个实现不能同时安装到同一个应用。当前业务请使用 `MindProfile`、`MindPlugin` 和[当前手册](../../../docs/dev/mind_subjective.md)。

|用途|样例入口|
|---|---|
|当前默认，协议十一|`--life`，生成感知配置 `Perception` 和本人记事 `Journal`|
|第十四阶段的协议十|`--life --recorded`，旧配置文件用 `--life --recorded --profile 文件`|
|明确选择更早的实验|`--baseline`、`--motivation`、`--planning`、`--valuation`、`--adaptive`、`--resumable`、`--portfolio`、`--reflection`、`--identity` 之一，配合 `--life`|
|从旧档重演或续跑|`--life --replay 文件` 或 `--life --resume 文件`，协议由原档决定|
|早期固定步长实验|不使用 `--life` 的固定步长入口，保持当时的请求格式|

新增能力放到正式项目或独立实验里。历史规则和测试不跟着改成新行为，否则就无法解释当时的观察、请求、表态、开支和结果。
