# 街区日记

这是 `test2` 上可运行的 AVLS 应用。主角林然在办公室核对数据，周宁可以作为另一位独立决策的同事加入。两人共享街区、货架和公共柜，各有自己的家、身体、记忆、账户和日程。

## 三分钟看一次真实决策

在仓库根目录使用 .NET 9。第一次运行需要还原和编译，之后可以在 `-c Release` 后加 `--no-build`。

```bash
dotnet run --project samples/Avls.Daybook -c Release -- --load docs/evidence/daybook/deepseek.json --html runtime/model.html
```

打开 `runtime/model.html`。默认选中 09:54 的饮水决定。点击「追溯前因」查看 #35 和 #42 两次录入的风险与样本、#37 和 #44 的两次核对，以及 #46 的注意力分数。

在「当时所见」中找到印象 M6，点「查看亲历」就能核实它来自哪两次体验。点「查看原话」可核对过去的猜测。编号链接是给回放读者的。切到「提示词」能看到模型实际接收的资料，其中没有这些链接、私有病程、未揭晓的库存或下一次随机数。

这条命令离线重建已记录的选择。它不接触密钥，也不会重新请求模型。回放是一个可以直接打开的文件，不需要本地服务器。

## 从同一刻换一种选择

```bash
dotnet run --project samples/Avls.Daybook -c Release -- --load docs/evidence/daybook/deepseek.json --before 6 --minutes 90 --save runtime/fork.json --html runtime/fork.html
dotnet run --project samples/Avls.Daybook -c Release -- --load runtime/fork.json --why 107
dotnet run --project samples/Avls.Daybook -c Release -- --load runtime/fork.json --minutes 1440 --save runtime/next.json --summary
```

`--before 6` 指第六次外部决定之前，不是第六个内核事件。程序先验证整份母本，再重新执行前五次选择，停在 10:15 的观察边界。此后的默认决策器是离线规划器。原记录继续核对，分叉改去找体温计。分叉中 #107 的仪器读数可以追溯到 #98 付款、#99 交货和 #103 拿到手。终态里可从药箱中的实物直接跳到最后一次存放。

想自己做第六次决定，在第一条命令加 `--manual`。输入清单编号，可以在空格后写一句个人想法。输入 `q` 停止。配置了 `--save` 时会保留已经提交的进度，主动停止的退出码是 130。双人手动模式会轮流给出各自的视角。

## 运行新的一天

```bash
dotnet run --project samples/Avls.Daybook -c Release -- --case pair --minutes 1440 --html runtime/pair.html --save runtime/pair.json --summary
dotnet run --project samples/Avls.Daybook -c Release -- --case pair --minutes 10080 --html runtime/week.html --save runtime/seven-days.json --summary
dotnet run --project samples/Avls.Daybook -c Release -- --case healthy --seed 9 --minutes 54 --trace
dotnet run --project samples/Avls.Daybook -c Release -- --seed 0 --compare 128
```

|开局|改变的条件|
|---|---|
|`office`|默认。9 点开工地点为办公室，林然有一件外套，公共柜库存尚未确定|
|`healthy`|只把林然的负担增长速率调为零，睡眠与初始水分不动|
|`pair`|加入携带电子体温计的周宁，提高林然主动沟通的倾向|
|`empty` / `stocked`|只强制公共柜中测量用品没有或有一支，存在时一定能看见。其他类型保留各自的规则|
|`broke`|公共柜无测量用品，林然只有 1 元|
|`no-meter`|移除整个测量用品定义。不能把这个开发边界当成角色搜索失败|
|`no-water`|关闭办公室饮水服务，仍可寻找或购买饮品|

首日设为周一。`--minutes` 是从当前时刻继续的模拟分钟数。新场景默认 180，读档或分叉默认 0。`--compare N` 从给定种子开始，固定每次都选择继续工作，做 N 对有无病程的实验，独立于自由模拟。支持 1 至 500 组。

用第二条命令跑一周后，打开 `runtime/week.html`，在地址末尾加上 `#4292` 并回车。周宁归还的书昨天是谁买的？沿着物品的前因可以找到购买与借出记录。再点「查看终态」，从林然的图卡追到她看到那只鸟的时刻。记录标题上方的编号可以复制为本地链接。序号对应默认种子 9 的这次离线运行。

|需要查看的内容|选项|
|---|---|
|人物决定、感受和习惯|不加显示选项|
|所有已提交的客观证据和直接父节点|`--trace`|
|一条记录的完整因果链|`--why 49`，使用左侧的事件编号|
|一轮的首条系统消息及个人资料|`--prompt 2 --summary`，按所有人的外部选择从 1 排序|
|只看终态和计数|`--summary`|
|保存完整的可重演输入|`--save runtime/run.json`|
|重建并核对摘要|`--load runtime/run.json`|
|导出独立的本地回放页|`--html runtime/run.html`|
|完整参数清单|`--help`|

## 用真实模型

```bash
dotnet run --project samples/Avls.Daybook -c Release -- --deepseek --calls 12 --minutes 110 --save runtime/live.json --html runtime/live.html
```

凭证从进程的 `DEEPSEEK_API_KEY` 或交互终端的隐藏输入获取。没有命令行密钥参数。默认 `--model deepseek-flash`，目标固定为 DeepSeek 官方 HTTPS 地址，关闭重定向。只向服务发送虚构角色在这一轮的个人资料、提取的回忆和可选动作。自定义场景中的内容也可能被发送，勿填入私人信息。

- 模型调用发生在两次内核操作之间，期间逻辑时钟暂停。每次请求最多等待 30 秒。通过 [JSON 输出模式](https://api-docs.deepseek.com/guides/json_mode/) 和本地解析器双重限制输出。格式错误最多重试一次，预算包含重试。
- 用尽预算或服务异常时，控制台和记录使用 `fallback` 标出离线补位。整次尝试联网却没有一次可用回复时返回 3。终端另报请求数、采用数和服务返回的令牌数。
- 整段联网不是确定性过程。要复核一次结果，保存当次记录再用 `--load`。`--prompt` 复现本版首次组装内容，格式重试只追加纠正说明。
- 存档含未公开的初始物资、人物前情和已经采用的想法。页面另有全局审计和提示词。只加载可信文件，分享时把它们当成完整的实验资料。`runtime/` 已排除在版本控制之外。

## 先改配置，再写代码

```bash
dotnet run --project samples/Avls.Daybook -c Release -- --case pair --export-config runtime/town.json
dotnet run --project samples/Avls.Daybook -c Release -- --config runtime/town.json --minutes 600 --html runtime/changed.html
```

两个命令之间，用文本编辑器修改导出的 JSON。把第一人的 `growth` 改为 30 可延迟负担增长，把 `self.waterHabit` 调到 95 可观察就近喝水的习惯。把 `district.visibility` 调到 0 可以让已存在的公共物资第一次也找不到。

可以在 `district.catalog` 增加一种饮品。价格单位为分，概率单位为万分之一，时长单位为分钟。

```json
{
  "kind": "tea",
  "name": "罐装茶",
  "use": "Hydrate",
  "minutes": 3,
  "price": 320,
  "stock": 2,
  "cabinetChance": 1500,
  "working": true
}
```

同类物品复用 `Measure`、`Warm`、`Food`、`Hydrate`、`Leisure` 五种用途。需要全新机制时，从 [FieldNotesPlugin](../../src/Avls.Activities/FieldNotesPlugin.cs) 或[开发手册](../../docs/dev/daybook.md)开始。人物供给、商品数量和载荷都有小规模限制，见 [Scenario.Freeze](../../src/Avls.Town/Scenario.cs)。

## 如何判断结果

[实验记录](../../docs/evidence/daybook/README.md)区分了两次真实调用、一次保留前缀的离线分叉和 128 组固定工作对照。模拟的生理曲线和心理参数都用于虚构角色。系统没有诊断能力，也没有医院业务。医院大厅只提供实际登记的场所服务。
