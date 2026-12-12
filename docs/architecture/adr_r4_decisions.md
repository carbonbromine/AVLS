# R4 决策与迁移契约

基线 fe9c585 仅比 32143f1 增补 Primitives 说明。开发分支 codex/r4-framework-v1。主控负责共享契约、Execution、Hosting、Device、Runtime/Execution 与其余验收、Framework 装配/SDK/时间、工程配置、CI、负载及总审查。内核组独占 Foundation、Dispatch、Scheduling 及同名测试和五份手册。契约组独占 Framework/Contracts、Generators、生成器测试及其手册。样例组独占 LifeCore 原型及插件、LifeCoreAcceptanceTests 和 R31DomainCasesAcceptanceTests。目录内项目由对应组创建，解决方案仅主控编辑。提交按阶段分组，P1/P2 共用一次破坏性接口迁移，后续阶段可先按冻结契约准备，集成按依赖顺序检查。

## R4-01 身份与存储

若 readonly struct 内部有 List，字段只读也不能防原地修改。删除白名单、Codec 和双存储。Primitives 中 EncodedValue、PayloadValidator(EncodedValue) 返回 bool，PayloadValidators.AnyBytes 显式放行内容，最大 65536 可配。TransactionToken / QueryToken 直接改名为 TransactionHandle / QueryHandle（Primitives 中），移除泛型包装及 ExportId。StateHandle 在 State，保留 StateKeyId 原身份。StateRegistrationOptions(PayloadValidator ValueValidator)，GrantRead(handle, reader)。所有者始终可读，默认私有。验证执行期间禁止上下文访问及重入，异常按协议故障处理，拒绝前不分配工作号。

## R4-02 统一鉴权与回执

通过同一 Owner 的句柄执行公开动作也必须检查 Availability，否则在工具已隐藏时仍能运行。注册与导出分离。Dispatch 中 TransactionRegistrationOptions(RejectionPolicy DefaultRejectionPolicy, PayloadValidator InputValidator, PayloadValidator OutputValidator)，QueryRegistrationOptions(PayloadValidator InputValidator, PayloadValidator OutputValidator)，CapabilityExposure(ExportVisibility Visibility = ExportVisibility.ExplicitGrantsOnly, AvailabilityPredicate? Availability = null)。Builder 的 RegisterState(owner,name,initialValue,options)、RegisterTransaction(owner,ns,name,handler,permissions,options)、RegisterQuery(owner,ns,name,handler,options)、Export(handle,exposure)、GrantAccess(handle,CallerPrincipal grantee,CapabilityAccessModes modes)。Discover(modeFilter) 返回 CapabilityCatalogSnapshot.Exports，每项 TransactionHandle? Transaction / QueryHandle? Query / AllowedModes。ctx.Invoke(handle,args) 返回 InvokeReceipt(Status,HasResult,Result,Diagnostic)，InvokeStatus 沿用 ExportInvokeStatus 各状态。QueryReceipt 同原泛型版去泛型。QueryContext 支持只读 Query。Schedule 参数顺序保留 handle,args,dueAt,override。PredictionCandidate.Create(at,handle,args,override)。ExecuteReceipt、SubmitExecuteAsync、SubmitScheduleAsync 去泛型，原 Status 和参数顺序不变。旧 Export 调用全部删除。非法输入返回 InvalidInput 或接纳 Rejected。执行中协议错误投毒优先于业务拒绝，后者可消费时只提交结算。预测先校验静态权限和数据，演化后按真实状态再判定。

## R4-03 装配与生成

Avls.Framework 单命名空间。编译期生成同一 partial 插件的接口实现、参数记录和强类型委托，契约组通过内部受控类型树生成严格 JSON 契约。SDK 只绑定当前应用的符号，静态字段无运行时身份。声明、验证、注册、授权、建根分期，不维护第二份运行时授权表。插件端方法只接收 PluginTransactionContext 或 PluginQueryContext。外部 CapabilityClient 仅返回受限 JSON 或解码后的结果和结算信息。单调时钟仅向原 Host 发送目标，保持边界选择在 Kernel。离散写入由业务事务显式协调，连续模型使用 Before。

## R4-04 关闭与竞争

签发租约与直接驱动共用同一互斥点。在阻塞处理器运行期间尝试签发，旧顺序会让新宿主在直接驱动未完成时取得所有权。现在先争取驱动权，再校验租约。宿主控制操作在等待切片之前通过租约触发同一回调检查，避免当前线程等待自身。见 RuntimeExecutionTests 的 F23AndF24 与 HostAndReentrancyR31Tests 的 C04。

## R4-05 投毒和时钟

曾经只把查询违规记在查询局部。查询返回后，外层若访问逃逸视图再吞掉异常，局部变量无人检查，根会意外提交。现在通过 ICallbackScopeTracker 在同实例同线程的活跃栈登记违规。只读适配器可用 FailProtocol 标记编解码故障。见 EncodedContractTests 的 T02 与 C07。

线性模型通过单调整数二分确定第一个交叉 tick，避免解析解转换为浮点 tick 时与实际积分不一致。自定义求解器必须证明首交，框架核对范围与相邻 tick。目标来自单调时间锚点，已累计的时间按当时倍率计算，暂停不累计。超预算且没有新提交时停止，防止同刻工作超限后空转。见 ClockTests。

## R4-06 可信代码边界

生成器通过 SDK 自带 Roslyn 编译，运行时只处理显式安装的插件。契约树预绑定具体类型并检查构造与写入规则，输入不参与选择 CLR 类型。生成代码与跨程序集委托需要可调用的声明 API，故 PluginBuilder 提供生成器专用注册方法，所有路径使用同一份强制内核参数及输出验证器。诊断负载也使用该 API。没有反射扫描目录、厂商私有工具格式、持久化或不可信代码执行隔离。

## R4.1-01　按受阻代次恢复，替代 R4-05 的版本推断

同一时刻可连续受阻，接纳又可以独立改变版本。每次等待用宿主发布的一次性对象标识，批准追加在切片安全点完成。每时刻总额和次数只随正时间推进重置。取消最后一项到期工作也能解除等待。保留低层受信授额接口用于同步管理，异步控制器一律携带代次。接入队列满时取消改为 `CancelStatus.BudgetExhausted`，处理旧 `Faulted` 的调用方需补充分支。回执非位置属性参与记录相等性，传输时剥离工作引用。参见 [修正指导书](r41_guide.md)。

## R4.1-02　复用提交历史和权限表

只从工作表消失无法证明成功，且根内取消没有独立提交。随父提交保留实际移除的已接纳工作号，拒绝和回滚均不留凭据。原提交历史按条数淘汰，不增加永久结果表。批量排期先按原分派规则校验整批，再构造候选索引。应用预约代次与实例内认证定位凭据分开，凭据不能用于跨实例恢复。旧严格 Schedule 与必达策略不变。

## R4.1-03　装配策略与积分边界

生成时保留省略、显式必达和可消费三种来源。旧生成器产物无法追溯省略标记，采用严格模式前重编插件。手写注册中的必填 bool 视为显式声明。装配检查输入的公开结构与精确结果类型，实际授权仍归内核。业务层隔离模型确认与感知，外部限频和事务幂等分别保护预算和机会。连续积分读取起点，终态约束投影现有内核验证视图。数值精度、社会资源分配和优先级由领域插件负责。
