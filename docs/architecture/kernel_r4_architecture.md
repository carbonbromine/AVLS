# AVLS Kernel R4 与 Framework V1

```mermaid
flowchart LR
 App[应用] --> Framework[Avls.Framework]
 Plugins[静态安装的插件] --> Framework
 Generator[Avls.Framework.Generators] -.编译期.-> Plugins
 Framework --> Host[Avls.Hosting]
 Framework --> Execution
 Host --> Execution
 subgraph Avls.Kernel
 Execution --> Scheduling --> Dispatch --> Transactions --> State --> Primitives
 end
```

权限、时间与提交只由 Kernel 裁决。插件安装侧收集声明，分配身份和绑定句柄后统一授予读权、操作模式，再冻结并验证初始根。对外的名称只作查表，发现时取同一已提交根过滤，实际接纳及执行仍走内核。业务 DTO 在边界编码，待处理工作、状态与结果都持有独立不可变的字节值。见 [决策与迁移契约](adr_r4_decisions.md)。

## P0 核查

基线 Release 构建无警告、109/109 通过。设备 09:00 版本 9、温度 75，Case D 目录 3→1→3。生命原型工作进度 50，A 恢复后隐藏 ICU，B 消费过时拒绝一次，C 到达 Clinic。首次沙箱 NuGet TLS 失败，使用本机同一 SDK 9.0.311 重新还原并运行。原始 MSBuild 清单、日志和 TRX 位于本地 TestResults/Baseline。

## 权威边界

|层|拥有的决定|不应持有的内容|
|---|---|---|
|K0 Primitives / State / Transactions|运行作用域、不可变载荷、私有读写、事务帧、草稿、工作索引和根裁决|业务类型、动态激活、外部队列|
|K1 Dispatch / Scheduling / Execution|注册、ACL、查询、候选选择、区间顺序、驱动互斥、提交发布|墙钟、网络、JSON、插件依赖|
|Hosting|持有唯一租约，接纳有界队列、按安全点切片，完成等待者|业务授权、持久业务状态|
|Framework|显式安装、符号绑定、协议树、SDK、生成驱动目标|第二个提交点、独立调度器、独立权限表|
|Generator|检查静态声明，生成参数记录和同步委托|运行时程序集依赖、插件实例、真实句柄|
|应用与插件|选择安装及主体、声明授权、约束与业务规则，异步适配模型|给模型交付管理员快照或任意身份切换|

## 读取与调用

`EncodedValue` 从输入跨度复制，Read 允许共享不可变值，导出数组再复制。空引用非法，空字节可用在允许它的原始协议中。SDK 无参为 `{}`，成功 void 的结果为 JSON null，HasResult 为真。失败、未接纳或仅接纳均不能声称取得业务结果。上限按单值字节数计，不能代表整棵根的总内存。

注册只返回定位句柄。状态所有者永久可读写，其他插件需 GrantRead，外部只能经公开查询获取投影。调用按定义的触发权限与授权模式取交集。RuntimeOwners 仅对实例内所有者生效，跨所有者预测仍需明确授权且应为可消费。公开动作的所有者也要通过 Availability。Discover 使用同一可见根上的时间与版本，实际调用重新检查。线程和帧归属可阻止回调逃逸，不能替代操作系统的进程隔离。

## 提交与时间

```mermaid
sequenceDiagram
  participant C as 绑定客户端
  participant H as 有界宿主
  participant R as 唯一驱动
  participant D as 当前草稿
  participant S as 已提交根
  C->>H: 不可变字节和句柄
  H->>R: 安全点接纳
  R->>R: 校验身份、参数及调度条件
  R->>S: 发布接纳记录和工作
  R->>D: 依次摘除到期工作、复核授权
  D->>D: 业务帧、嵌套调用、输出验证、约束
  alt 成功
    D->>S: 发布状态与工作表
  else 可消费业务拒绝
    D->>S: 只结算本项
  else 必要工作失败或协议故障
    D-->>R: 保留原根与工作，停止
  end
  R-->>H: 单步结算
  H-->>C: 接纳版本和实际结算状态
```

每次 Step 最多发布一个根。先处理当前时刻的到期工作，再在目标和最近未来工作之间全量重算候选。最早合法正边界内依次执行 Before 积分、全部同刻动作、末端协调、最终约束，再整体发布。计划和衍生工作在该时刻继续按顺序结算。失败保留原时间，重试时重预测。没有后台扫描状态变化的分派器，离散变更必须在当前事务明确协调。

## 插件和时钟

应用一次性收集插件身份与外部主体。声明、依赖与版本检查后，按安装序注册并在第二轮解析授权。Framework 只投影 Kernel 返回的可用能力和真实访问模式。每次 Get 重新解码，只有 Set 能写回。契约树绑定已知 DTO，限制为 65536 字节、16 层、对象 64 个字段、数组 128 个元素、字符串 4096 个 Unicode 标量。限制与类型子集见 [生成器手册](../dev/framework_generators_dev_doc.md)。

默认每分钟按单调时间计算一次目标。自动与手动请求串行。R4.1 按预算来源决定后续操作。单次步数或提交数耗尽时让出后续推，同刻硬限制等待批准追加或取消，真正故障仍通过时钟任务传播。暂停期间不启动新的自动切片。完整的恢复和模型边界见 [R4.1 指导书](r41_guide.md)。关闭通知外部等待者，完成宿主请求，回收时钟，逆序停止已启动插件。模型的决策等待放在事务和驱动之外。
