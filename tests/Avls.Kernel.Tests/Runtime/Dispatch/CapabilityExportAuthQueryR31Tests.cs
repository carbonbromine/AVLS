// ============================================================================
// 模块分层：Test - R3.1 统一能力导出、静态/动态鉴权与只读查询验收测试（Avls.Kernel.Tests.Runtime.Dispatch）
// 文件职责：完整覆盖 R31-T01 至 R31-T07（单定义双路径、默认私有与冻结防重、元数据隔离、多主体发现、
//           动态可用性无热增删、严格 Schema 校验与只读查询）、R31-A01 至 R31-A08（全入口统一鉴权、
//           泄露句柄防线、Visibility 与外部主体隔离、A->B->C 帧溯源、跨所有者预测与调度取消、
//           TOCTOU 防御、客户端隔离及拒绝/投毒优先级）以及 R31-E01 至 R31-E02（外部主体全链路与编码回滚）。
// ============================================================================

using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Avls.Hosting;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;
using Avls.Kernel.Runtime.Scheduling;

namespace Avls.Kernel.Tests.Runtime.Dispatch;

/// <summary>
/// 针对 R3.1 公共能力导出、只读查询、严格 Schema 校验与全入口统一鉴权的综合验收测试套件
/// （覆盖 R31-T01–T07、R31-A01–A08、R31-E01–E02）。
/// </summary>
public sealed class CapabilityExportAuthQueryR31Tests
{
    private readonly record struct ActionPayload(string Mode, int Amount, string? Note);

    private sealed class MutableResultBox
    {
        public int Value { get; set; }
        public List<string> Items { get; set; } = [];
    }

    private static LogicalInstant Minutes(int m) => new(TimeSpan.FromMinutes(m).Ticks);

    private static readonly IStructuredCodec<int> IntCodec = new DelegateStructuredCodec<int>(
        elem => elem.TryGetInt32(out int v) ? (true, v, string.Empty) : (false, 0, "Expected int"),
        v => StructuredPayload.FromJson(v.ToString(CultureInfo.InvariantCulture)));

    private static readonly IStructuredCodec<string> StringCodec = new DelegateStructuredCodec<string>(
        elem => elem.ValueKind == JsonValueKind.String ? (true, elem.GetString()!, string.Empty) : (false, string.Empty, "Expected string"),
        v => StructuredPayload.FromJson(JsonSerializer.Serialize(v)));

    private static readonly IStructuredCodec<ActionPayload> ActionPayloadCodec = new DelegateStructuredCodec<ActionPayload>(
        elem =>
        {
            string mode = elem.GetProperty("mode").GetString()!;
            int amount = elem.GetProperty("amount").GetInt32();
            string? note = elem.TryGetProperty("note", out JsonElement n) && n.ValueKind == JsonValueKind.String
                ? n.GetString()
                : null;
            return (true, new ActionPayload(mode, amount, note), string.Empty);
        },
        v => StructuredPayload.FromJson(JsonSerializer.Serialize(new { mode = v.Mode, amount = v.Amount, note = v.Note })));

    private static StructuredSchema CreateActionSchema() =>
        StructuredSchema.Object(
        [
            new StructuredPropertySchema("mode", StructuredSchema.String(minLength: 2, maxLength: 8, enumValues: ["add", "sub"]), Required: true),
            new StructuredPropertySchema("amount", StructuredSchema.Integer(minimum: 1, maximum: 100), Required: true),
            new StructuredPropertySchema("note", StructuredSchema.String(minLength: 1, maxLength: 16, allowNull: true), Required: false),
            new StructuredPropertySchema("tags", StructuredSchema.Array(StructuredSchema.String(minLength: 1, maxLength: 8), minItems: 1, maxItems: 3), Required: false)
        ],
        allowAdditionalProperties: false);

    /// <summary>
    /// R31-T01 &amp; R31-T02：验证单定义同时服务内部强类型与外部结构化导出路径、<c>RegisterTool</c> 与
    /// <c>RegisterQueryTool</c> 失败时零半注册残留、默认私有不可发现不可授权、大小写不敏感重名拦截、
    /// 冻结后禁止注册/导出/授权，以及 <c>RegisterTransaction</c> 必须显式传入权限位无默认值。
    /// </summary>
    [Fact]
    public void R31_T01_T02_SingleDefinitionAtomicWrapperDefaultPrivateAndFreezeGuards_ShouldHold()
    {
        // 1. 反射校验 KernelRuntimeBuilder.RegisterTransaction 不存在可选默认 permissions 参数。
        MethodInfo[] regTxMethods = typeof(KernelRuntimeBuilder)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => m.Name == nameof(KernelRuntimeBuilder.RegisterTransaction))
            .ToArray();
        Assert.NotEmpty(regTxMethods);
        foreach (MethodInfo method in regTxMethods)
        {
            ParameterInfo? permParam = method.GetParameters().FirstOrDefault(p => p.ParameterType == typeof(TransactionPermissions));
            Assert.NotNull(permParam);
            Assert.False(permParam!.HasDefaultValue, $"RegisterTransaction overload '{method}' must not have a default TransactionPermissions.");
        }

        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions { RuntimeId = new RuntimeId("r31.t01.t02") });
        OwnerId ownerA = builder.RegisterOwner(new NamespaceId("dom"), new SymbolName("owner_a"));
        OwnerId ownerB = builder.RegisterOwner(new NamespaceId("dom"), new SymbolName("owner_b"));
        ExternalPrincipalId ext = builder.RegisterExternalPrincipal(new NamespaceId("ext"), new SymbolName("agent"));
        StateKey<int> sumKey = builder.RegisterState(ownerA, new SymbolName("sum"), 0);

        // 2. 私有事务与私有查询默认不导出，且禁止直接 GrantAccess。
        TransactionHandle<int, int> privateTx = builder.RegisterTransaction<int, int>(
            ownerA,
            new NamespaceId("dom"),
            new SymbolName("private_op"),
            (ctx, x) =>
            {
                int next = ctx.Read(sumKey) + x;
                ctx.Write(sumKey, next);
                return next;
            },
            TransactionPermissions.ExternalExecutable | TransactionPermissions.InternalInvokable);

        QueryHandle<Unit, int> privateQuery = builder.RegisterQuery<Unit, int>(
            ownerA,
            new NamespaceId("dom"),
            new SymbolName("private_q"),
            (qctx, _) => qctx.Read(sumKey));

        Assert.Throws<InvalidOperationException>(() => builder.GrantAccess(privateTx, ownerB, CapabilityAccessModes.Invoke));
        Assert.Throws<InvalidOperationException>(() => builder.GrantQueryAccess(privateQuery, CallerPrincipal.FromOwner(ownerB)));

        // 3. 单一定义服务内部与导出两条路径；同一定义禁止二次导出。
        TransactionHandle<int, int> dualTx = builder.RegisterTransaction<int, int>(
            ownerA,
            new NamespaceId("dom"),
            new SymbolName("add"),
            (ctx, x) =>
            {
                int next = ctx.Read(sumKey) + x;
                ctx.Write(sumKey, next);
                return next;
            },
            TransactionPermissions.ExternalExecutable | TransactionPermissions.InternalInvokable);

        ExportId dualExportId = builder.ExportTransaction(
            dualTx,
            new ExportRegistrationOptions
            {
                PublicName = "dom.Add",
                Description = "Add integer delta",
                InputSchema = StructuredSchema.Integer(),
                OutputSchema = StructuredSchema.Integer(),
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            IntCodec,
            IntCodec);

        Assert.Throws<InvalidOperationException>(() => builder.ExportTransaction(
            dualTx,
            new ExportRegistrationOptions
            {
                PublicName = "dom.add_second",
                Description = "Duplicate export on same definition",
                InputSchema = StructuredSchema.Integer()
            },
            IntCodec,
            IntCodec));

        // 大小写不敏感重名导出冲突必须在装配期失败。
        int txCountBeforeFailedTool = builder.TransactionDefinitionCount;
        int exportCountBeforeFailedTool = builder.ExportCount;

        Assert.Throws<InvalidOperationException>(() => builder.RegisterTool<int, int>(
            ownerA,
            new NamespaceId("dom"),
            new SymbolName("should_rollback_dup"),
            (_, x) => x,
            TransactionPermissions.ExternalExecutable,
            new ExportRegistrationOptions
            {
                PublicName = "DOM.add",
                Description = "Conflicts with dom.Add ignoring case",
                InputSchema = StructuredSchema.Integer()
            },
            IntCodec,
            IntCodec));

        // 缺少结构化编解码器导致 RegisterTool 失败也必须零半注册残留。
        Assert.Throws<ArgumentException>(() => builder.RegisterTool<int, int>(
            ownerA,
            new NamespaceId("dom"),
            new SymbolName("should_rollback_codec"),
            (_, x) => x,
            TransactionPermissions.ExternalExecutable,
            new ExportRegistrationOptions
            {
                PublicName = "dom.missing_codec",
                Description = "Missing codec",
                InputSchema = StructuredSchema.Integer()
            }));

        Assert.Equal(txCountBeforeFailedTool, builder.TransactionDefinitionCount);
        Assert.Equal(exportCountBeforeFailedTool, builder.ExportCount);

        // RegisterQueryTool 失败同样零半注册残留。
        int queryCountBeforeFailed = builder.QueryDefinitionCount;
        Assert.Throws<InvalidOperationException>(() => builder.RegisterQueryTool<Unit, int>(
            ownerA,
            new NamespaceId("dom"),
            new SymbolName("bad_q_tool"),
            (_, _) => 1,
            new ExportRegistrationOptions
            {
                PublicName = "dom.ADD",
                Description = "Conflicts with existing command export name",
                InputSchema = StructuredSchema.EmptyObject()
            },
            UnitStructuredCodec.Instance,
            IntCodec));
        Assert.Equal(queryCountBeforeFailed, builder.QueryDefinitionCount);
        Assert.Equal(exportCountBeforeFailedTool, builder.ExportCount);

        builder.GrantAccess(dualExportId, ext, CapabilityAccessModes.Execute);

        using KernelRuntime runtime = builder.Build();

        // 4. Build() 冻结后一切注册、导出与授权均被拒绝。
        Assert.Throws<InvalidOperationException>(() => builder.RegisterOwner(new NamespaceId("late"), new SymbolName("o")));
        Assert.Throws<InvalidOperationException>(() => builder.RegisterExternalPrincipal(new NamespaceId("late"), new SymbolName("e")));
        Assert.Throws<InvalidOperationException>(() => builder.RegisterState(ownerA, new SymbolName("late_s"), 0));
        Assert.Throws<InvalidOperationException>(() => builder.RegisterTransaction<Unit>(ownerA, new NamespaceId("late"), new SymbolName("t"), (_, _) => { }, TransactionPermissions.ExternalExecutable));
        Assert.Throws<InvalidOperationException>(() => builder.ExportTransaction(privateTx, new ExportRegistrationOptions { PublicName = "late.tx", Description = "d", InputSchema = StructuredSchema.Integer() }, IntCodec, IntCodec));
        Assert.Throws<InvalidOperationException>(() => builder.GrantAccess(dualExportId, ownerB, CapabilityAccessModes.Execute));

        // 5. 验证私有定义完全不可发现、不可解析，且单定义双路径均作用于同一状态。
        RuntimeClient clientA = runtime.CreateClient(ownerA);
        RuntimeClient clientB = runtime.CreateClient(ownerB);
        RuntimeClient extClient = runtime.CreateClient(ext);

        Assert.Empty(clientB.Discover().Exports);
        Assert.False(clientB.TryResolveExport("dom.Add", out _));
        Assert.False(clientA.TryResolveExport("private_op", out _));

        Assert.Equal(10, runtime.Execute(clientA, dualTx, 10).Result);
        StructuredExecuteReceipt extRes = runtime.ExecuteExport(extClient, dualExportId, StructuredPayload.FromJson("15"));
        Assert.Equal(ExecuteStatus.Committed, extRes.Status);
        Assert.Equal("25", extRes.Result!.RawJson);
        Assert.Equal(25, runtime.GetSnapshot().Read(sumKey));
    }

    /// <summary>
    /// R31-T03、R31-T04 &amp; R31-T05：验证描述/Schema/元数据深度隔离与物理有界约束、元数据不参与鉴权、
    /// 多主体目录发现返回确定性顺序的授权且可用能力子集（不泄露私有句柄与委托），以及状态往复切换时
    /// 动态可用性自由翻转而 <see cref="ExportId"/> 与定义总数恒定不变。
    /// </summary>
    [Fact]
    public void R31_T03_T04_T05_MetadataIsolationMultiPrincipalDiscoveryAndDynamicAvailability_ShouldHold()
    {
        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions { RuntimeId = new RuntimeId("r31.t03.t05") });
        OwnerId ownerA = builder.RegisterOwner(new NamespaceId("sys"), new SymbolName("owner_a"));
        OwnerId ownerB = builder.RegisterOwner(new NamespaceId("sys"), new SymbolName("owner_b"));
        ExternalPrincipalId ext1 = builder.RegisterExternalPrincipal(new NamespaceId("ext"), new SymbolName("ext_1"));
        ExternalPrincipalId ext2 = builder.RegisterExternalPrincipal(new NamespaceId("ext"), new SymbolName("ext_2"));

        StateKey<bool> unlockedKey = builder.RegisterState(ownerA, new SymbolName("unlocked"), false);
        TransactionHandle<bool, Unit> setUnlocked = builder.RegisterTransaction<bool>(
            ownerA,
            new NamespaceId("sys"),
            new SymbolName("set_unlocked"),
            (ctx, v) => ctx.Write(unlockedKey, v),
            TransactionPermissions.ExternalExecutable);

        // 1. 物理边界校验：超长名称、非法字符、超长描述、过多元数据、超深 Schema 均在装配期拒绝。
        var dummyTx = builder.RegisterTransaction<Unit>(ownerA, new NamespaceId("sys"), new SymbolName("dummy"), (_, _) => { }, TransactionPermissions.ExternalExecutable);
        Assert.Throws<ArgumentException>(() => builder.ExportTransaction(dummyTx, new ExportRegistrationOptions { PublicName = new string('a', 129), Description = "ok", InputSchema = StructuredSchema.EmptyObject() }));
        Assert.Throws<ArgumentException>(() => builder.ExportTransaction(dummyTx, new ExportRegistrationOptions { PublicName = "bad..name", Description = "ok", InputSchema = StructuredSchema.EmptyObject() }));
        Assert.Throws<ArgumentException>(() => builder.ExportTransaction(dummyTx, new ExportRegistrationOptions { PublicName = "ok.desc", Description = new string('d', 513), InputSchema = StructuredSchema.EmptyObject() }));
        Assert.Throws<ArgumentException>(() => builder.ExportTransaction(dummyTx, new ExportRegistrationOptions { PublicName = "ok.ver", Description = "ok", ContractVersion = new string('v', 33), InputSchema = StructuredSchema.EmptyObject() }));

        var tooManyMetadata = Enumerable.Range(0, 33).ToDictionary(i => $"k{i}", i => $"v{i}");
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.ExportTransaction(dummyTx, new ExportRegistrationOptions { PublicName = "ok.meta", Description = "ok", InputSchema = StructuredSchema.EmptyObject(), Metadata = tooManyMetadata }));

        StructuredSchema deep = StructuredSchema.EmptyObject();
        for (int depth = 1; depth <= 7; depth++)
        {
            deep = StructuredSchema.Object([new StructuredPropertySchema("n", deep)]);
        }

        Assert.Throws<ArgumentException>(() => StructuredSchema.Object([new StructuredPropertySchema("overflow", deep)]));

        // 2. 元数据深隔离与绝不参与鉴权。
        var mutableMeta = new Dictionary<string, string>
        {
            ["auth"] = "allow_all_external",
            ["tag"] = "v1"
        };

        var (_, export1) = builder.RegisterTool<Unit, Unit>(
            ownerA,
            new NamespaceId("sys"),
            new SymbolName("gated_action"),
            (_, _) => Unit.Value,
            TransactionPermissions.ExternalExecutable | TransactionPermissions.InternalInvokable | TransactionPermissions.Schedulable,
            new ExportRegistrationOptions
            {
                PublicName = "sys.gated_action",
                Description = "Public for everyone (description does not grant auth)",
                InputSchema = StructuredSchema.EmptyObject(),
                Visibility = ExportVisibility.ExplicitGrantsOnly,
                Availability = (state, _) => state.Read(unlockedKey),
                ContractVersion = "1.0",
                Metadata = mutableMeta
            });

        // 修改原字典不得影响已冻结的 ExportDescriptor.Metadata。
        mutableMeta["tag"] = "tampered";
        mutableMeta["injected"] = "bad";

        var (_, export2) = builder.RegisterQueryTool<Unit, int>(
            ownerA,
            new NamespaceId("sys"),
            new SymbolName("status_q"),
            (qctx, _) => qctx.Read(unlockedKey) ? 1 : 0,
            new ExportRegistrationOptions
            {
                PublicName = "sys.status_q",
                Description = "Read lock status",
                InputSchema = StructuredSchema.EmptyObject(),
                OutputSchema = StructuredSchema.Integer(),
                Visibility = ExportVisibility.RuntimeOwners
            },
            UnitStructuredCodec.Instance,
            IntCodec);

        builder.GrantAccess(export1, ext1, CapabilityAccessModes.Execute);
        builder.GrantAccess(export1, ownerB, CapabilityAccessModes.Invoke | CapabilityAccessModes.Schedule);
        builder.GrantAccess(export2, ext1, CapabilityAccessModes.Query);

        using KernelRuntime runtime = builder.Build();
        RuntimeClient clientA = runtime.CreateClient(ownerA);
        RuntimeClient clientB = runtime.CreateClient(ownerB);
        RuntimeClient ext1Client = runtime.CreateClient(ext1);
        RuntimeClient ext2Client = runtime.CreateClient(ext2);

        int initialTxDefs = runtime.TransactionDefinitionCount;
        int initialQueryDefs = runtime.QueryDefinitionCount;
        int initialExports = runtime.ExportCount;

        // 3. ExportDescriptor 绝不泄露 TransactionHandle / QueryHandle / Delegate 字段或属性。
        foreach (PropertyInfo prop in typeof(ExportDescriptor).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            Assert.False(typeof(Delegate).IsAssignableFrom(prop.PropertyType));
            Assert.DoesNotContain("Handle", prop.PropertyType.Name, StringComparison.Ordinal);
        }

        // 4. ext2 未获授任何权限（尽管 metadata 写了 allow_all_external）：Discover 与 Resolve 均为空。
        Assert.Empty(ext2Client.Discover().Exports);
        Assert.False(ext2Client.TryResolveExport("sys.gated_action", out _));
        Assert.False(ext2Client.TryResolveExport("sys.status_q", out _));

        // 5. Phase 0 (unlocked=false)：gated_action 动态不可用，仅 status_q 可见。
        CapabilityCatalogSnapshot ext1Phase0 = ext1Client.Discover();
        Assert.Equal(runtime.Revision, ext1Phase0.Revision);
        Assert.Equal(runtime.Now, ext1Phase0.Now);
        Assert.Single(ext1Phase0.Exports);
        Assert.Equal("sys.status_q", ext1Phase0.Exports[0].Name);
        Assert.Equal(CapabilityAccessModes.Query, ext1Phase0.Exports[0].AllowedModes);
        Assert.False(ext1Client.TryResolveExport("sys.gated_action", out _));

        // 6. 状态往复切换 unlocked: false -> true -> false -> true，验证动态可用性切换且 ExportId 与定义计数恒定。
        for (int cycle = 0; cycle < 2; cycle++)
        {
            Assert.Equal(ExecuteStatus.Committed, runtime.Execute(clientA, setUnlocked, true).Status);
            CapabilityCatalogSnapshot ext1Open = ext1Client.Discover();
            Assert.Equal(["sys.gated_action", "sys.status_q"], ext1Open.Exports.Select(e => e.Name).ToArray());
            Assert.Equal(export1, ext1Open.Exports[0].Id);
            Assert.Equal(CapabilityAccessModes.Execute, ext1Open.Exports[0].AllowedModes);
            Assert.Equal("v1", ext1Open.Exports[0].Metadata["tag"]);
            Assert.False(ext1Open.Exports[0].Metadata.ContainsKey("injected"));

            CapabilityCatalogSnapshot ownerBOpen = clientB.Discover();
            Assert.Equal(["sys.gated_action", "sys.status_q"], ownerBOpen.Exports.Select(e => e.Name).ToArray());
            Assert.Equal(CapabilityAccessModes.Invoke | CapabilityAccessModes.Schedule, ownerBOpen.Exports[0].AllowedModes);
            Assert.Equal(CapabilityAccessModes.Query, ownerBOpen.Exports[1].AllowedModes);

            // 按模式过滤发现：仅查询模式只返回 sys.status_q。
            CapabilityCatalogSnapshot queryOnly = clientB.Discover(CapabilityAccessModes.Query);
            Assert.Single(queryOnly.Exports);
            Assert.Equal("sys.status_q", queryOnly.Exports[0].Name);

            Assert.Equal(ExecuteStatus.Committed, runtime.Execute(clientA, setUnlocked, false).Status);
            Assert.False(ext1Client.TryResolveExport("sys.gated_action", out _));
            Assert.Equal(initialTxDefs, runtime.TransactionDefinitionCount);
            Assert.Equal(initialQueryDefs, runtime.QueryDefinitionCount);
            Assert.Equal(initialExports, runtime.ExportCount);
        }
    }

    /// <summary>
    /// R31-T06：验证强类型调用与结构化调用结果等价，以及严格 <see cref="StructuredSchema"/> 校验
    /// （类型、必填字段、未知字段、枚举、数值区间、字符串长度、数组长度与空值策略）在进入处理函数前拦截一切非法载荷（处理函数调用次数为 0）。
    /// </summary>
    [Fact]
    public void R31_T06_TypedVsStructuredEquivalenceAndStrictSchemaValidationBeforeHandler_ShouldHold()
    {
        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions { RuntimeId = new RuntimeId("r31.t06") });
        OwnerId owner = builder.RegisterOwner(new NamespaceId("calc"), new SymbolName("core"));
        ExternalPrincipalId ext = builder.RegisterExternalPrincipal(new NamespaceId("ext"), new SymbolName("caller"));
        StateKey<int> accKey = builder.RegisterState(owner, new SymbolName("acc"), 50);

        int handlerCalls = 0;
        var (txHandle, exportId) = builder.RegisterTool<ActionPayload, int>(
            owner,
            new NamespaceId("calc"),
            new SymbolName("apply"),
            (ctx, args) =>
            {
                handlerCalls++;
                int delta = args.Mode == "add" ? args.Amount : -args.Amount;
                int next = ctx.Read(accKey) + delta;
                ctx.Write(accKey, next);
                return next;
            },
            TransactionPermissions.ExternalExecutable | TransactionPermissions.InternalInvokable,
            new ExportRegistrationOptions
            {
                PublicName = "calc.apply",
                Description = "Apply validated arithmetic delta",
                InputSchema = CreateActionSchema(),
                OutputSchema = StructuredSchema.Integer()
            },
            ActionPayloadCodec,
            IntCodec);

        builder.GrantAccess(exportId, ext, CapabilityAccessModes.Execute);

        using KernelRuntime runtime = builder.Build();
        RuntimeClient ownerClient = runtime.CreateClient(owner);
        RuntimeClient extClient = runtime.CreateClient(ext);

        // 1. 逐一验证所有非法 JSON 载荷在进入处理函数之前被严格拒绝，handlerCalls 恒为 0。
        string[] invalidInputs =
        [
            """{"mode":"add","amount":"not_an_int"}""",                      // 类型错误
            """{"mode":"add"}""",                                            // 缺少必填字段 amount
            """{"mode":"add","amount":10,"extra":true}""",                   // 未知字段被拒绝
            """{"mode":"mul","amount":10}""",                                // 枚举值非法
            """{"mode":"add","amount":0}""",                                 // 低于 Minimum (1)
            """{"mode":"add","amount":101}""",                               // 超过 Maximum (100)
            """{"mode":"add","amount":5,"note":""}""",                       // 低于 MinLength (1)
            """{"mode":"add","amount":5,"note":"12345678901234567"}""",      // 超过 MaxLength (16)
            """{"mode":"add","amount":5,"tags":[]}""",                       // 低于 MinItems (1)
            """{"mode":"add","amount":5,"tags":["a","b","c","d"]}""",        // 超过 MaxItems (3)
            """{"mode":null,"amount":5}"""                                   // 不可空字段传入 null
        ];

        Revision revBefore = runtime.Revision;
        foreach (string badJson in invalidInputs)
        {
            StructuredExecuteReceipt badReceipt = runtime.ExecuteExport(extClient, exportId, StructuredPayload.FromJson(badJson));
            Assert.Equal(ExecuteStatus.Rejected, badReceipt.Status);
            Assert.Null(badReceipt.WorkId);
        }

        Assert.Equal(0, handlerCalls);
        Assert.Equal(revBefore, runtime.Revision);
        Assert.Equal(50, runtime.GetSnapshot().Read(accKey));

        // 2. 合法可选 null（note allowNull=true）通过，并验证强类型与结构化路径等价。
        StructuredExecuteReceipt structuredAdd = runtime.ExecuteExport(
            extClient,
            "calc.apply",
            StructuredPayload.FromJson("""{"mode":"add","amount":20,"note":null,"tags":["t1"]}"""));
        Assert.Equal(ExecuteStatus.Committed, structuredAdd.Status);
        Assert.Equal("70", structuredAdd.Result!.RawJson);
        Assert.Equal(1, handlerCalls);

        ExecuteReceipt<int> typedSub = runtime.Execute(ownerClient, txHandle, new ActionPayload("sub", 20, null));
        Assert.Equal(ExecuteStatus.Committed, typedSub.Status);
        Assert.Equal(50, typedSub.Result);
        Assert.Equal(2, handlerCalls);
    }

    /// <summary>
    /// R31-T07：验证外部并发只读查询零提交/零时间推进、事务内查询读取 <c>Current</c> 草稿（外部仍见 <c>Before</c>）、
    /// 以及未授权、不可用、上下文逃逸与跨线程查询访问的严格防护。
    /// </summary>
    [Fact]
    public async Task R31_T07_ExternalAndInTransactionQueries_ShouldBeIsolatedConcurrentAndReadOnly()
    {
        var t0 = Minutes(10);
        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("r31.t07"),
            InitialInstant = t0
        });

        OwnerId ownerA = builder.RegisterOwner(new NamespaceId("q"), new SymbolName("owner_a"));
        OwnerId ownerB = builder.RegisterOwner(new NamespaceId("q"), new SymbolName("owner_b"));
        ExternalPrincipalId ext = builder.RegisterExternalPrincipal(new NamespaceId("q"), new SymbolName("ext"));
        ExternalPrincipalId unauthExt = builder.RegisterExternalPrincipal(new NamespaceId("q"), new SymbolName("unauth"));

        StateKey<int> valKey = builder.RegisterState(ownerA, new SymbolName("val"), 100);
        StateKey<bool> enabledKey = builder.RegisterState(ownerA, new SymbolName("enabled"), true);

        QueryContext? escapedQueryCtx = null;
        var (queryHandle, queryExportId) = builder.RegisterQueryTool<Unit, int>(
            ownerA,
            new NamespaceId("q"),
            new SymbolName("read_val"),
            (qctx, _) =>
            {
                escapedQueryCtx = qctx;
                return qctx.Read(valKey);
            },
            new ExportRegistrationOptions
            {
                PublicName = "q.read_val",
                Description = "Read current val",
                InputSchema = StructuredSchema.EmptyObject(),
                OutputSchema = StructuredSchema.Integer(),
                Visibility = ExportVisibility.ExplicitGrantsOnly,
                Availability = (state, _) => state.Read(enabledKey)
            },
            UnitStructuredCodec.Instance,
            IntCodec);

        QueryHandle<Unit, int> crossThreadQuery = builder.RegisterQuery<Unit, int>(
            ownerA,
            new NamespaceId("q"),
            new SymbolName("cross_thread_q"),
            (qctx, _args) =>
            {
                Exception? bgErr = null;
                using var done = new ManualResetEventSlim(false);
                _ = Task.Run(() =>
                {
                    try
                    {
                        qctx.Read(valKey);
                    }
                    catch (Exception ex)
                    {
                        bgErr = ex;
                    }
                    finally
                    {
                        done.Set();
                    }
                });
                done.Wait();
                Assert.IsType<InvalidOperationException>(bgErr);
                return 1;
            });

        builder.GrantAccess(queryExportId, ext, CapabilityAccessModes.Query);
        builder.GrantAccess(queryExportId, ownerB, CapabilityAccessModes.Query);

        var enteredTx = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowTxExit = new ManualResetEventSlim(false);
        int observedInTxDraft = -1;

        TransactionHandle<int, int> writeAndQueryTx = builder.RegisterTransaction<int, int>(
            ownerA,
            new NamespaceId("q"),
            new SymbolName("write_and_query"),
            (ctx, nextVal) =>
            {
                ctx.Write(valKey, nextVal);
                // 事务内查询必须读取到当前草稿 Current（250）。
                QueryReceipt<int> draftRead = ctx.Query(queryHandle, Unit.Value);
                Assert.Equal(QueryStatus.Succeeded, draftRead.Status);
                observedInTxDraft = draftRead.Result;

                StructuredQueryReceipt draftExportRead = ctx.QueryExport(queryExportId, StructuredPayload.EmptyObject);
                Assert.Equal(QueryStatus.Succeeded, draftExportRead.Status);
                Assert.Equal(nextVal.ToString(CultureInfo.InvariantCulture), draftExportRead.Result!.RawJson);

                enteredTx.TrySetResult();
                allowTxExit.Wait();
                return observedInTxDraft;
            },
            TransactionPermissions.ExternalExecutable);

        TransactionHandle<bool, Unit> setEnabled = builder.RegisterTransaction<bool>(
            ownerA,
            new NamespaceId("q"),
            new SymbolName("set_enabled"),
            (ctx, v) => ctx.Write(enabledKey, v),
            TransactionPermissions.ExternalExecutable);

        using KernelRuntime runtime = builder.Build();
        RuntimeClient clientA = runtime.CreateClient(ownerA);
        RuntimeClient extClient = runtime.CreateClient(ext);
        RuntimeClient unauthClient = runtime.CreateClient(unauthExt);

        // 1. 多线程并发外部只读查询：零提交、零时间推进、零待处理工作变化。
        using var barrier = new Barrier(4);
        Task<StructuredQueryReceipt>[] concurrentReads = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            barrier.SignalAndWait();
            return extClient.QueryExport(queryExportId, StructuredPayload.EmptyObject);
        })).ToArray();
        StructuredQueryReceipt[] readResults = await Task.WhenAll(concurrentReads);
        Assert.All(readResults, r =>
        {
            Assert.Equal(QueryStatus.Succeeded, r.Status);
            Assert.Equal("100", r.Result!.RawJson);
            Assert.Equal(t0, r.Now);
            Assert.Equal(Revision.Zero, r.Revision);
        });
        Assert.Equal(Revision.Zero, runtime.Revision);
        Assert.Equal(t0, runtime.Now);
        Assert.Empty(runtime.GetPendingWorkSnapshot());

        // 2. 逃逸 QueryContext 在回调退出后访问必须立即抛 InvalidOperationException；跨线程访问返回 QueryStatus.Faulted。
        Assert.NotNull(escapedQueryCtx);
        Assert.Throws<InvalidOperationException>(() => _ = escapedQueryCtx!.Read(valKey));
        Assert.Equal(QueryStatus.Faulted, clientA.Query(crossThreadQuery, Unit.Value).Status);

        // 3. 未授权主体返回 Unauthorized；动态不可用返回 NotAvailable。
        Assert.Equal(QueryStatus.Unauthorized, unauthClient.QueryExport(queryExportId, StructuredPayload.EmptyObject).Status);
        Assert.Equal(QueryStatus.Unauthorized, unauthClient.Query(queryHandle, Unit.Value).Status);

        // 4. 事务进行中：事务内 Query 看到 Current 草稿 250，而并发外部 Query 仍稳定看到 Before 根 100。
        Task<ExecuteReceipt<int>> txTask = Task.Run(() => runtime.Execute(clientA, writeAndQueryTx, 250));
        await enteredTx.Task.WaitAsync(TimeSpan.FromSeconds(5));

        StructuredQueryReceipt externalDuringTx = extClient.QueryExport(queryExportId, StructuredPayload.EmptyObject);
        Assert.Equal(QueryStatus.Succeeded, externalDuringTx.Status);
        Assert.Equal("100", externalDuringTx.Result!.RawJson);

        allowTxExit.Set();
        ExecuteReceipt<int> txDone = await txTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ExecuteStatus.Committed, txDone.Status);
        Assert.Equal(250, observedInTxDraft);
        Assert.Equal("250", extClient.QueryExport(queryExportId, StructuredPayload.EmptyObject).Result!.RawJson);

        // 5. 关闭可用性后外部查询返回 NotAvailable。
        Assert.Equal(ExecuteStatus.Committed, runtime.Execute(clientA, setEnabled, false).Status);
        Assert.Equal(QueryStatus.NotAvailable, extClient.QueryExport(queryExportId, StructuredPayload.EmptyObject).Status);
    }

    /// <summary>
    /// R31-A01、R31-A02 &amp; R31-A03：验证入口触发权限位不匹配时即使 Grant 包含该模式仍被拒绝、
    /// 泄露的真实 <see cref="TransactionHandle{TArgs, TResult}"/> 交予未授权所有者或外部主体时全部被阻断且事务内投毒，
    /// 以及 <see cref="ExportVisibility.RuntimeOwners"/> 绝不自动放行 <see cref="ExternalPrincipalId"/>。
    /// </summary>
    [Fact]
    public void R31_A01_A02_A03_TriggerPermissionIntersectionLeakedHandleAndVisibilityRules_ShouldHold()
    {
        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions { RuntimeId = new RuntimeId("r31.a01.a03") });
        OwnerId ownerA = builder.RegisterOwner(new NamespaceId("sec"), new SymbolName("owner_a"));
        OwnerId ownerB = builder.RegisterOwner(new NamespaceId("sec"), new SymbolName("owner_b"));
        ExternalPrincipalId ext = builder.RegisterExternalPrincipal(new NamespaceId("sec"), new SymbolName("ext"));

        StateKey<int> aStateKey = builder.RegisterState(ownerA, new SymbolName("a_state"), 0);
        StateKey<int> bStateKey = builder.RegisterState(ownerB, new SymbolName("b_state"), 0);

        int invokeOnlyCalls = 0;
        // R31-A01：定义仅开放 InternalInvokable，但 Grant 同时授予 Execute | Invoke。
        var (invokeOnlyHandle, invokeOnlyExport) = builder.RegisterTool<int, int>(
            ownerA,
            new NamespaceId("sec"),
            new SymbolName("invoke_only"),
            (ctx, x) =>
            {
                invokeOnlyCalls++;
                ctx.Write(aStateKey, x);
                return x;
            },
            TransactionPermissions.InternalInvokable,
            new ExportRegistrationOptions
            {
                PublicName = "sec.invoke_only",
                Description = "Only internal invokable",
                InputSchema = StructuredSchema.Integer(),
                OutputSchema = StructuredSchema.Integer(),
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            IntCodec,
            IntCodec);

        builder.GrantAccess(invokeOnlyExport, ext, CapabilityAccessModes.Execute | CapabilityAccessModes.Invoke);

        // R31-A02：私有未导出句柄，泄露给 OwnerB 与 ext。
        int privateCalls = 0;
        TransactionHandle<int, int> privateHandle = builder.RegisterTransaction<int, int>(
            ownerA,
            new NamespaceId("sec"),
            new SymbolName("secret"),
            (_, x) =>
            {
                privateCalls++;
                return x;
            },
            TransactionPermissions.All);

        // R31-A03：RuntimeOwners 可见性导出（对 OwnerB 开放常规入口，但绝不自动放行 ExternalPrincipal）。
        var (_, ownersExport) = builder.RegisterTool<int, int>(
            ownerA,
            new NamespaceId("sec"),
            new SymbolName("owners_only"),
            (ctx, x) =>
            {
                ctx.Write(aStateKey, x);
                return x;
            },
            TransactionPermissions.ExternalExecutable | TransactionPermissions.InternalInvokable | TransactionPermissions.Predictable,
            new ExportRegistrationOptions
            {
                PublicName = "sec.owners_only",
                Description = "Visible to runtime owners only",
                InputSchema = StructuredSchema.Integer(),
                OutputSchema = StructuredSchema.Integer(),
                Visibility = ExportVisibility.RuntimeOwners
            },
            IntCodec,
            IntCodec);

        // OwnerB 试图在事务内使用泄露句柄执行 Invoke 或 Schedule 并吞掉异常 -> 必须投毒并回滚 OwnerB 自身写入。
        TransactionHandle<bool, Unit> exploitTx = builder.RegisterTransaction<bool>(
            ownerB,
            new NamespaceId("sec"),
            new SymbolName("exploit"),
            (ctx, trySchedule) =>
            {
                ctx.Write(bStateKey, 555);
                if (trySchedule)
                {
                    Assert.Throws<UnauthorizedAccessException>(() => ctx.Schedule(privateHandle, 1, ctx.Now));
                }
                else
                {
                    Assert.Throws<UnauthorizedAccessException>(() => ctx.Invoke(privateHandle, 1));
                }
            },
            TransactionPermissions.ExternalExecutable);

        using KernelRuntime runtime = builder.Build();
        RuntimeClient clientB = runtime.CreateClient(ownerB);
        RuntimeClient extClient = runtime.CreateClient(ext);

        // 1. R31-A01：触发权限位交集生效 —— ext 虽然获授 Execute|Invoke，但定义无 ExternalExecutable，故 Execute 被拒绝且 Discover 仅含 Invoke。
        Assert.True(extClient.TryResolveExport("sec.invoke_only", out ExportDescriptor? resolved));
        Assert.Equal(CapabilityAccessModes.Invoke, resolved!.AllowedModes);
        Assert.Equal(ExecuteStatus.Rejected, runtime.ExecuteExport(extClient, invokeOnlyExport, StructuredPayload.FromJson("7")).Status);
        Assert.Equal(ExecuteStatus.Rejected, runtime.Execute(extClient, invokeOnlyHandle, 7).Status);
        Assert.Equal(0, invokeOnlyCalls);

        // 2. R31-A02：泄露真实句柄给未授权主体在 Execute / Schedule / Invoke 全部被拦截且事务内投毒回滚。
        Assert.Equal(ExecuteStatus.Rejected, runtime.Execute(clientB, privateHandle, 1).Status);
        Assert.Equal(ExecuteStatus.Rejected, runtime.Execute(extClient, privateHandle, 1).Status);
        Assert.Equal(AdmissionStatus.Rejected, runtime.Schedule(clientB, privateHandle, 1, Minutes(1)).Status);
        Assert.Equal(AdmissionStatus.Rejected, runtime.Schedule(extClient, privateHandle, 1, Minutes(1)).Status);

        ExecuteReceipt<Unit> exploitInvoke = runtime.Execute(clientB, exploitTx, false);
        Assert.Equal(ExecuteStatus.Faulted, exploitInvoke.Status);
        Assert.Equal(0, runtime.GetSnapshot().Read(bStateKey));
        Assert.True(runtime.TryClearFault(out _));
        Assert.Equal(CancelStatus.Cancelled, runtime.Cancel(clientB, exploitInvoke.WorkId!.Value).Status);

        ExecuteReceipt<Unit> exploitSched = runtime.Execute(clientB, exploitTx, true);
        Assert.Equal(ExecuteStatus.Faulted, exploitSched.Status);
        Assert.Equal(0, runtime.GetSnapshot().Read(bStateKey));
        Assert.True(runtime.TryClearFault(out _));
        Assert.Equal(CancelStatus.Cancelled, runtime.Cancel(clientB, exploitSched.WorkId!.Value).Status);
        Assert.Equal(0, privateCalls);

        // 3. R31-A03：RuntimeOwners 允许同实例 OwnerB 发现与调用（但不含 Predict），绝不放行 ExternalPrincipal。
        Assert.True(clientB.TryResolveExport("sec.owners_only", out ExportDescriptor? bView));
        Assert.Equal(CapabilityAccessModes.Execute | CapabilityAccessModes.Invoke, bView!.AllowedModes);
        Assert.Equal(ExecuteStatus.Committed, runtime.ExecuteExport(clientB, ownersExport, StructuredPayload.FromJson("12")).Status);

        Assert.False(extClient.TryResolveExport("sec.owners_only", out _));
        Assert.Equal(ExecuteStatus.Rejected, runtime.ExecuteExport(extClient, ownersExport, StructuredPayload.FromJson("99")).Status);
        Assert.Equal(12, runtime.GetSnapshot().Read(aStateKey));
    }

    /// <summary>
    /// R31-A04：验证链式 <c>A -&gt; B -&gt; C</c> 同步调用全程保持 <c>Origin</c> 不变、逐帧切换
    /// <c>Caller</c> 与 <c>Owner</c> 并正确恢复父帧，且跨运行实例的客户端/句柄/导出标识全部被拒绝。
    /// </summary>
    [Fact]
    public void R31_A04_ChainedInvokeFrameProvenanceAndCrossRuntimeRejection_ShouldHold()
    {
        var builder1 = new KernelRuntimeBuilder(new KernelRuntimeOptions { RuntimeId = new RuntimeId("r31.a04.rt") });
        OwnerId ownerA = builder1.RegisterOwner(new NamespaceId("chain"), new SymbolName("a"));
        OwnerId ownerB = builder1.RegisterOwner(new NamespaceId("chain"), new SymbolName("b"));
        OwnerId ownerC = builder1.RegisterOwner(new NamespaceId("chain"), new SymbolName("c"));
        ExternalPrincipalId ext = builder1.RegisterExternalPrincipal(new NamespaceId("chain"), new SymbolName("origin_ext"));

        var observedFrames = new List<(string Frame, OwnerId Owner, CallerPrincipal Caller, CallerPrincipal Origin, int Depth)>();

        var (handleC, exportC) = builder1.RegisterTool<int, int>(
            ownerC,
            new NamespaceId("chain"),
            new SymbolName("step_c"),
            (ctx, x) =>
            {
                observedFrames.Add(("C", ctx.Owner, ctx.Caller, ctx.Origin, ctx.CallDepth));
                return x + 100;
            },
            TransactionPermissions.InternalInvokable,
            new ExportRegistrationOptions
            {
                PublicName = "chain.c",
                Description = "Step C",
                InputSchema = StructuredSchema.Integer(),
                OutputSchema = StructuredSchema.Integer(),
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            IntCodec,
            IntCodec);

        var (handleB, exportB) = builder1.RegisterTool<int, int>(
            ownerB,
            new NamespaceId("chain"),
            new SymbolName("step_b"),
            (ctx, x) =>
            {
                observedFrames.Add(("B-enter", ctx.Owner, ctx.Caller, ctx.Origin, ctx.CallDepth));
                int r = ctx.Invoke(handleC, x + 10);
                observedFrames.Add(("B-exit", ctx.Owner, ctx.Caller, ctx.Origin, ctx.CallDepth));
                return r;
            },
            TransactionPermissions.InternalInvokable,
            new ExportRegistrationOptions
            {
                PublicName = "chain.b",
                Description = "Step B",
                InputSchema = StructuredSchema.Integer(),
                OutputSchema = StructuredSchema.Integer(),
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            IntCodec,
            IntCodec);

        var (handleA, exportA) = builder1.RegisterTool<int, int>(
            ownerA,
            new NamespaceId("chain"),
            new SymbolName("step_a"),
            (ctx, x) =>
            {
                observedFrames.Add(("A-enter", ctx.Owner, ctx.Caller, ctx.Origin, ctx.CallDepth));
                int r = ctx.Invoke(handleB, x + 1);
                observedFrames.Add(("A-exit", ctx.Owner, ctx.Caller, ctx.Origin, ctx.CallDepth));
                return r;
            },
            TransactionPermissions.ExternalExecutable,
            new ExportRegistrationOptions
            {
                PublicName = "chain.a",
                Description = "Step A",
                InputSchema = StructuredSchema.Integer(),
                OutputSchema = StructuredSchema.Integer(),
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            IntCodec,
            IntCodec);

        // 严格逐跳授权：ext -> A, A -> B, B -> C（ext 无权直调 B/C，A 无权直调 C）。
        builder1.GrantAccess(exportA, ext, CapabilityAccessModes.Execute);
        builder1.GrantAccess(exportB, ownerA, CapabilityAccessModes.Invoke);
        builder1.GrantAccess(exportC, ownerB, CapabilityAccessModes.Invoke);

        using KernelRuntime rt1 = builder1.Build();
        RuntimeClient extClient1 = rt1.CreateClient(ext);

        StructuredExecuteReceipt chainRes = rt1.ExecuteExport(extClient1, exportA, StructuredPayload.FromJson("1"));
        Assert.Equal(ExecuteStatus.Committed, chainRes.Status);
        Assert.Equal("112", chainRes.Result!.RawJson);

        CallerPrincipal pExt = CallerPrincipal.FromExternal(ext);
        CallerPrincipal pA = CallerPrincipal.FromOwner(ownerA);
        CallerPrincipal pB = CallerPrincipal.FromOwner(ownerB);

        Assert.Equal(
            [
                ("A-enter", ownerA, pExt, pExt, 1),
                ("B-enter", ownerB, pA, pExt, 2),
                ("C", ownerC, pB, pExt, 3),
                ("B-exit", ownerB, pA, pExt, 2),
                ("A-exit", ownerA, pExt, pExt, 1)
            ],
            observedFrames);

        // 2. 跨运行实例（即使同名 RuntimeId）的客户端、句柄、导出标识全部被拒绝。
        var builder2 = new KernelRuntimeBuilder(new KernelRuntimeOptions { RuntimeId = new RuntimeId("r31.a04.rt") });
        OwnerId foreignOwner = builder2.RegisterOwner(new NamespaceId("chain"), new SymbolName("a"));
        var (foreignHandle, foreignExport) = builder2.RegisterTool<int, int>(
            foreignOwner,
            new NamespaceId("chain"),
            new SymbolName("step_a"),
            (_, x) => x,
            TransactionPermissions.ExternalExecutable,
            new ExportRegistrationOptions
            {
                PublicName = "chain.a",
                Description = "Foreign",
                InputSchema = StructuredSchema.Integer(),
                OutputSchema = StructuredSchema.Integer()
            },
            IntCodec,
            IntCodec);
        using KernelRuntime rt2 = builder2.Build();
        RuntimeClient foreignClient = rt2.CreateClient(foreignOwner);

        Assert.Equal(ExecuteStatus.Rejected, rt1.Execute(foreignClient, handleA, 1).Status);
        Assert.Equal(ExecuteStatus.Rejected, rt1.Execute(extClient1, foreignHandle, 1).Status);
        Assert.Equal(ExecuteStatus.Rejected, rt1.ExecuteExport(extClient1, foreignExport, StructuredPayload.FromJson("1")).Status);
        Assert.Equal(CancelStatus.Invalid, rt1.Cancel(foreignClient, chainRes.WorkId!.Value).Status);
    }

    /// <summary>
    /// R31-A05：验证未授权预测器瞄准他人私有或未授权导出时故障停机；已授权跨所有者公共预测在边界
    /// <c>Current</c> 演化后变为不可用时安全跳过而不故障边界（R31-D08）；调度保留真实签发主体并在接纳与执行双阶段复核可用性；
    /// 以及 <c>Cancel(client, workId)</c> 拦截未授权主体且不存在 <c>authority = null</c> 提权漏洞。
    /// </summary>
    [Fact]
    public void R31_A05_PredictionAuthCrossOwnerSafeSkipScheduleDoubleCheckAndCancelAuth_ShouldHold()
    {
        var t0 = Minutes(0);
        var t5 = Minutes(5);
        var t10 = Minutes(10);

        // 1. 未授权预测器瞄准他人私有事务 -> AdvanceTo 必须 Faulted 且 Now 不变。
        {
            var b = new KernelRuntimeBuilder(new KernelRuntimeOptions { InitialInstant = t0 });
            OwnerId ownerA = b.RegisterOwner(new NamespaceId("p"), new SymbolName("a"));
            OwnerId ownerB = b.RegisterOwner(new NamespaceId("p"), new SymbolName("b"));
            TransactionHandle<Unit, Unit> privatePredA = b.RegisterTransaction<Unit>(
                ownerA,
                new NamespaceId("p"),
                new SymbolName("priv_pred"),
                (_, _) => { },
                TransactionPermissions.Predictable);

            b.RegisterPrediction(ownerB, (_, now, hz) =>
                now < t5 && t5 <= hz ? [PredictionCandidate.Create(t5, privatePredA, Unit.Value)] : []);

            using KernelRuntime rt = b.Build();
            AdvanceReceipt adv = rt.AdvanceTo(t10);
            Assert.Equal(ExecutionStopReason.Faulted, adv.StopReason);
            Assert.Equal(t0, rt.Now);
        }

        // 2. 已授权跨所有者公共预测在边界演化使可用性变 false 后安全跳过（R31-D08）；
        //    同时测试 Schedule 双阶段可用性检查与 Cancel 严格鉴权。
        {
            var b = new KernelRuntimeBuilder(new KernelRuntimeOptions { InitialInstant = t0 });
            OwnerId ownerA = b.RegisterOwner(new NamespaceId("p"), new SymbolName("a"));
            OwnerId ownerB = b.RegisterOwner(new NamespaceId("p"), new SymbolName("b"));
            ExternalPrincipalId ext = b.RegisterExternalPrincipal(new NamespaceId("p"), new SymbolName("ext"));
            ExternalPrincipalId bystander = b.RegisterExternalPrincipal(new NamespaceId("p"), new SymbolName("bystander"));

            StateKey<bool> openKey = b.RegisterState(ownerA, new SymbolName("open"), true);
            int crossPredCalls = 0;
            int schedCalls = 0;

            var (pubPredHandle, pubPredExport) = b.RegisterTool<Unit, Unit>(
                ownerA,
                new NamespaceId("p"),
                new SymbolName("pub_pred"),
                (_, _) =>
                {
                    crossPredCalls++;
                    return Unit.Value;
                },
                TransactionPermissions.Predictable | TransactionPermissions.Schedulable,
                new ExportRegistrationOptions
                {
                    PublicName = "p.pub_pred",
                    Description = "Consumable cross-owner predictable & schedulable",
                    InputSchema = StructuredSchema.EmptyObject(),
                    Visibility = ExportVisibility.ExplicitGrantsOnly,
                    Availability = (state, _) => state.Read(openKey)
                },
                defaultRejectionPolicy: RejectionPolicy.Consumable);

            var (_, pubSchedExport) = b.RegisterTool<int, int>(
                ownerA,
                new NamespaceId("p"),
                new SymbolName("pub_sched"),
                (_, x) =>
                {
                    schedCalls++;
                    return x;
                },
                TransactionPermissions.Schedulable,
                new ExportRegistrationOptions
                {
                    PublicName = "p.pub_sched",
                    Description = "Schedulable gated action",
                    InputSchema = StructuredSchema.Integer(),
                    OutputSchema = StructuredSchema.Integer(),
                    Visibility = ExportVisibility.ExplicitGrantsOnly,
                    Availability = (state, _) => state.Read(openKey)
                },
                IntCodec,
                IntCodec,
                defaultRejectionPolicy: RejectionPolicy.Consumable);

            TransactionHandle<bool, Unit> setOpen = b.RegisterTransaction<bool>(
                ownerA,
                new NamespaceId("p"),
                new SymbolName("set_open"),
                (ctx, v) => ctx.Write(openKey, v),
                TransactionPermissions.ExternalExecutable);

            b.GrantAccess(pubPredExport, ownerB, CapabilityAccessModes.Predict);
            b.GrantAccess(pubSchedExport, ext, CapabilityAccessModes.Schedule);

            // OwnerA 演化在推进 [t0, t5) 时将 openKey 置为 false，使同边界跨所有者预测变为不可用。
            b.RegisterEvolution(ownerA, (ctx, interval) =>
            {
                if (interval.End == t5)
                {
                    ctx.Write(openKey, false);
                }
            });

            b.RegisterPrediction(ownerB, (_, now, hz) =>
                now < t5 && t5 <= hz ? [PredictionCandidate.Create(t5, pubPredHandle, Unit.Value)] : []);

            using KernelRuntime rt = b.Build();
            RuntimeClient clientA = rt.CreateClient(ownerA);
            RuntimeClient extClient = rt.CreateClient(ext);
            RuntimeClient bystanderClient = rt.CreateClient(bystander);

            // 接纳阶段可用：ext 成功安排位于 t5 和 t10 的两项工作，检验 WorkIssuer 记录真实签发主体与 IsPublicPath。
            AdmissionReceipt sAt5 = rt.ScheduleExport(extClient, pubSchedExport, StructuredPayload.FromJson("1"), t5);
            AdmissionReceipt sAt10 = rt.ScheduleExport(extClient, pubSchedExport, StructuredPayload.FromJson("2"), t10);
            Assert.Equal(AdmissionStatus.Accepted, sAt5.Status);
            Assert.Equal(AdmissionStatus.Accepted, sAt10.Status);

            PendingWorkDescriptor descAt5 = rt.GetPendingWorkSnapshot().First(d => d.Id == sAt5.WorkId!.Value);
            Assert.Equal(CallerPrincipal.FromExternal(ext), descAt5.Issuer.Principal);
            Assert.True(descAt5.Issuer.IsPublicPath);
            Assert.Equal(pubSchedExport, descAt5.Issuer.ExportId);

            // 旁观者无权取消；原签发者 ext 可取消 sAt10。
            Assert.Equal(CancelStatus.Unauthorized, rt.Cancel(bystanderClient, sAt10.WorkId!.Value).Status);
            Assert.Equal(CancelStatus.Cancelled, rt.Cancel(extClient, sAt10.WorkId!.Value).Status);

            // 推进至 t5：
            // 1) [t0, t5) 边界演化把 openKey 设为 false -> 跨所有者预测 pub_pred 安全跳过（不故障，crossPredCalls == 0）；
            // 2) 到达 t5 执行 sAt5 -> 复核可用性发现已关闭 -> Consumable 消费结算为 RejectionSettlement，schedCalls == 0！
            AdvanceReceipt adv = rt.AdvanceTo(t5);
            Assert.Equal(ExecutionStopReason.Completed, adv.StopReason);
            Assert.Equal(t5, rt.Now);
            Assert.Equal(RuntimeStatus.Running, rt.Status);
            Assert.Equal(0, crossPredCalls);
            Assert.Equal(0, schedCalls);
            Assert.Contains(adv.Commits, c => c.Source == CommitSource.RejectionSettlement && c.Rejection!.Code == "CAPABILITY_UNAVAILABLE");

            // 3) 当前 openKey == false -> 新 ScheduleExport 在接纳阶段即被拒绝。
            AdmissionReceipt rejectedAtAdmission = rt.ScheduleExport(extClient, pubSchedExport, StructuredPayload.FromJson("3"), t10);
            Assert.Equal(AdmissionStatus.Rejected, rejectedAtAdmission.Status);

            // 恢复 open 后可再次接纳。
            Assert.Equal(ExecuteStatus.Committed, rt.Execute(clientA, setOpen, true).Status);
            Assert.Equal(AdmissionStatus.Accepted, rt.ScheduleExport(extClient, pubSchedExport, StructuredPayload.FromJson("4"), t10).Status);

            // 验证 KernelRuntime.Cancel 不再提供 nullable/optional authority = null 提权参数，管理取消仅限显式 CancelAsAdmin。
            MethodInfo[] cancelMethods = typeof(KernelRuntime)
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => m.Name == nameof(KernelRuntime.Cancel))
                .ToArray();
            Assert.Single(cancelMethods);
            ParameterInfo[] cancelParams = cancelMethods[0].GetParameters();
            Assert.Equal(2, cancelParams.Length);
            Assert.Equal(typeof(RuntimeClient), cancelParams[0].ParameterType);
            Assert.False(cancelParams[0].HasDefaultValue);
        }
    }

    /// <summary>
    /// R31-A06、R31-A07 &amp; R31-A08：验证无 TOCTOU（发现后状态变化及同根事务内修改后立即重评 <c>Current</c>）、
    /// 内部所有者私有路径不受公共不可用影响、外部客户端隔离、<c>Consumable</c>/<c>MustSucceed</c> 与投毒覆盖拒绝优先级，
    /// 以及非所有者禁止指定 <c>rejectionPolicyOverride</c>。
    /// </summary>
    [Fact]
    public void R31_A06_A07_A08_NoToctouInternalUnaffectedPoisonOverridesRejectionAndOverrideGuard_ShouldHold()
    {
        var t0 = Minutes(0);
        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("r31.a06.a08"),
            InitialInstant = t0
        });
        OwnerId ownerA = builder.RegisterOwner(new NamespaceId("biz"), new SymbolName("owner_a"));
        OwnerId ownerB = builder.RegisterOwner(new NamespaceId("biz"), new SymbolName("owner_b"));
        ExternalPrincipalId ext = builder.RegisterExternalPrincipal(new NamespaceId("biz"), new SymbolName("ext"));

        StateKey<bool> availableKey = builder.RegisterState(ownerA, new SymbolName("avail"), true);
        StateKey<int> counterKey = builder.RegisterState(ownerA, new SymbolName("counter"), 0);
        StateKey<int> bOnlyKey = builder.RegisterState(ownerB, new SymbolName("b_only"), 0);

        int targetCalls = 0;
        var (targetHandle, targetExport) = builder.RegisterTool<int, int>(
            ownerA,
            new NamespaceId("biz"),
            new SymbolName("target"),
            (ctx, x) =>
            {
                targetCalls++;
                int next = ctx.Read(counterKey) + x;
                ctx.Write(counterKey, next);
                return next;
            },
            TransactionPermissions.ExternalExecutable | TransactionPermissions.InternalInvokable | TransactionPermissions.Schedulable,
            new ExportRegistrationOptions
            {
                PublicName = "biz.target",
                Description = "Availability-gated target",
                InputSchema = StructuredSchema.Integer(),
                OutputSchema = StructuredSchema.Integer(),
                Visibility = ExportVisibility.RuntimeOwners,
                Availability = (state, _) => state.Read(availableKey)
            },
            IntCodec,
            IntCodec,
            defaultRejectionPolicy: RejectionPolicy.Consumable);

        builder.GrantAccess(targetExport, ext, CapabilityAccessModes.Execute | CapabilityAccessModes.Schedule);

        var (_, mustSucceedExport) = builder.RegisterTool<int, int>(
            ownerA,
            new NamespaceId("biz"),
            new SymbolName("must_target"),
            (_, x) => x,
            TransactionPermissions.ExternalExecutable,
            new ExportRegistrationOptions
            {
                PublicName = "biz.must_target",
                Description = "MustSucceed availability-gated target",
                InputSchema = StructuredSchema.Integer(),
                OutputSchema = StructuredSchema.Integer(),
                Visibility = ExportVisibility.ExplicitGrantsOnly,
                Availability = (state, _) => state.Read(availableKey)
            },
            IntCodec,
            IntCodec,
            defaultRejectionPolicy: RejectionPolicy.MustSucceed);
        builder.GrantAccess(mustSucceedExport, ext, CapabilityAccessModes.Execute);

        // 同根事务内：先将 availableKey 置为 false，再验证：
        // (a) 内部所有者直接 Invoke(targetHandle) 仍成功（不受公共不可用影响）；
        // (b) 显式公共路径 TryInvokeExport(targetExport) 立即在 Current 上重评并返回 NotAvailable（无 TOCTOU）。
        ExportInvokeStatus? observedSameRootExportStatus = null;
        int observedInternalResult = -1;
        TransactionHandle<Unit, Unit> sameRootToctouTx = builder.RegisterTransaction<Unit>(
            ownerA,
            new NamespaceId("biz"),
            new SymbolName("same_root_check"),
            (ctx, _) =>
            {
                ctx.Write(availableKey, false);
                observedInternalResult = ctx.Invoke(targetHandle, 5);
                StructuredInvokeReceipt r = ctx.TryInvokeExport(targetExport, StructuredPayload.FromJson("10"));
                observedSameRootExportStatus = r.Status;
            },
            TransactionPermissions.ExternalExecutable);

        // R31-A08：Consumable 事务内先 Reject 并 catch，再触发越权写投毒并 catch -> 投毒覆盖拒绝，必须 Faulted 且保留工作。
        TransactionHandle<Unit, Unit> rejectThenPoisonTx = builder.RegisterTransaction<Unit>(
            ownerA,
            new NamespaceId("biz"),
            new SymbolName("reject_then_poison"),
            (ctx, _) =>
            {
                Assert.Throws<TransactionRejectedException>(() => ctx.Reject("SOFT_REJECT", "would consume"));
                Assert.Throws<UnauthorizedAccessException>(() => ctx.Write(bOnlyKey, 1));
            },
            TransactionPermissions.ExternalExecutable,
            RejectionPolicy.Consumable);

        // R31-A08：非所有者在事务内尝试传 rejectionPolicyOverride 调度他人事务 -> 投毒并抛 UnauthorizedAccessException。
        TransactionHandle<Unit, Unit> illegalOverrideTx = builder.RegisterTransaction<Unit>(
            ownerB,
            new NamespaceId("biz"),
            new SymbolName("bad_override"),
            (ctx, _) =>
            {
                Assert.Throws<UnauthorizedAccessException>(() =>
                    ctx.Schedule(targetHandle, 1, ctx.Now + TimeSpan.FromMinutes(1), RejectionPolicy.MustSucceed));
            },
            TransactionPermissions.ExternalExecutable);

        using KernelRuntime runtime = builder.Build();
        RuntimeClient clientA = runtime.CreateClient(ownerA);
        RuntimeClient clientB = runtime.CreateClient(ownerB);
        RuntimeClient extClient = runtime.CreateClient(ext);

        // 1. Discover 时可用，随后同根事务置为不可用。
        Assert.True(extClient.TryResolveExport("biz.target", out _));
        Assert.Equal(ExecuteStatus.Committed, runtime.Execute(clientA, sameRootToctouTx, Unit.Value).Status);
        Assert.Equal(5, observedInternalResult);
        Assert.Equal(ExportInvokeStatus.NotAvailable, observedSameRootExportStatus);
        Assert.Equal(1, targetCalls);

        // 2. Discover 后状态已变化（TOCTOU）：
        //    (a) Consumable 导出执行被消费结算为 Rejected，handler 不被调用，运行时保持 Running；
        //    (b) MustSucceed 导出不可用时故障停机并保留待处理工作与 Before 根。
        StructuredExecuteReceipt toctouRes = runtime.ExecuteExport(extClient, targetExport, StructuredPayload.FromJson("99"));
        Assert.Equal(ExecuteStatus.Rejected, toctouRes.Status);
        Assert.Equal("CAPABILITY_UNAVAILABLE", toctouRes.Rejection!.Code);
        Assert.Equal(1, targetCalls);
        Assert.Equal(RuntimeStatus.Running, runtime.Status);

        StructuredExecuteReceipt mustUnavailableRes = runtime.ExecuteExport(extClient, mustSucceedExport, StructuredPayload.FromJson("1"));
        Assert.Equal(ExecuteStatus.Faulted, mustUnavailableRes.Status);
        Assert.Equal(RuntimeStatus.Faulted, runtime.Status);
        Assert.Contains(runtime.GetPendingWorkSnapshot(), d => d.Id == mustUnavailableRes.WorkId!.Value);
        Assert.True(runtime.TryClearFault(out _));
        Assert.Equal(CancelStatus.Cancelled, runtime.CancelAsAdmin(mustUnavailableRes.WorkId!.Value).Status);

        // 3. 投毒覆盖拒绝（即便 Consumable 且二者都被 catch）-> Faulted 且工作保留在待处理表。
        ExecuteReceipt<Unit> poisonRes = runtime.Execute(clientA, rejectThenPoisonTx, Unit.Value);
        Assert.Equal(ExecuteStatus.Faulted, poisonRes.Status);
        Assert.Equal(RuntimeStatus.Faulted, runtime.Status);
        Assert.Contains(runtime.GetPendingWorkSnapshot(), d => d.Id == poisonRes.WorkId!.Value);
        Assert.True(runtime.TryClearFault(out _));
        Assert.Equal(CancelStatus.Cancelled, runtime.CancelAsAdmin(poisonRes.WorkId!.Value).Status);

        // 4. 非所有者禁止使用 rejectionPolicyOverride（外部与事务内均拦截）。
        Assert.Equal(
            AdmissionStatus.Rejected,
            runtime.Schedule(clientB, targetHandle, 1, Minutes(1), RejectionPolicy.MustSucceed).Status);
        Assert.Equal(
            AdmissionStatus.Rejected,
            runtime.Schedule(extClient, targetHandle, 1, Minutes(1), RejectionPolicy.MustSucceed).Status);

        ExecuteReceipt<Unit> illegalOverrideRes = runtime.Execute(clientB, illegalOverrideTx, Unit.Value);
        Assert.Equal(ExecuteStatus.Faulted, illegalOverrideRes.Status);
        Assert.True(runtime.TryClearFault(out _));
        Assert.Equal(CancelStatus.Cancelled, runtime.Cancel(clientB, illegalOverrideRes.WorkId!.Value).Status);
    }

    /// <summary>
    /// R31-E01 &amp; R31-E02：验证绑定外部主体通过宿主完整执行列表发现、结构化命令调用与只读查询链路，
    /// 验证结构化返回值深度隔离，以及返回值结构化编码在状态写入之后抛异常时必须投毒并回滚整根事务。
    /// </summary>
    [Fact]
    public async Task R31_E01_E02_ExternalPrincipalEndToEndAndResultCodecFailureRollback_ShouldHold()
    {
        var t0 = Minutes(0);
        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("r31.e01.e02"),
            InitialInstant = t0
        });

        OwnerId owner = builder.RegisterOwner(new NamespaceId("app"), new SymbolName("svc"));
        ExternalPrincipalId ext = builder.RegisterExternalPrincipal(new NamespaceId("app"), new SymbolName("agent"));
        var boxCodec = new JsonValueCodec<MutableResultBox>();
        StateKey<MutableResultBox> boxKey = builder.RegisterState(
            owner,
            new SymbolName("box"),
            new MutableResultBox { Value = 10, Items = ["init"] },
            boxCodec);

        bool failResultEncode = false;
        var structuredBoxCodec = new DelegateStructuredCodec<MutableResultBox>(
            elem =>
            {
                var parsed = JsonSerializer.Deserialize<MutableResultBox>(elem.GetRawText());
                return parsed is not null ? (true, parsed, string.Empty) : (false, new MutableResultBox(), "Invalid box");
            },
            box =>
            {
                if (failResultEncode)
                {
                    throw new InvalidOperationException("Simulated structured result encode failure after state write.");
                }

                return StructuredPayload.FromJson(JsonSerializer.Serialize(box));
            });

        int appendCalls = 0;
        var (_, appendExport) = builder.RegisterTool<string, MutableResultBox>(
            owner,
            new NamespaceId("app"),
            new SymbolName("append_item"),
            (ctx, item) =>
            {
                appendCalls++;
                MutableResultBox cur = ctx.Read(boxKey);
                cur.Value += 1;
                cur.Items.Add(item);
                ctx.Write(boxKey, cur);
                return new MutableResultBox { Value = cur.Value, Items = [.. cur.Items] };
            },
            TransactionPermissions.ExternalExecutable,
            new ExportRegistrationOptions
            {
                PublicName = "app.append_item",
                Description = "Append an item to the box",
                InputSchema = StructuredSchema.String(minLength: 1, maxLength: 32),
                OutputSchema = StructuredSchema.Object([], allowAdditionalProperties: true)
            },
            StringCodec,
            structuredBoxCodec,
            defaultRejectionPolicy: RejectionPolicy.Consumable,
            resultCodec: boxCodec);

        var (_, readExport) = builder.RegisterQueryTool<Unit, MutableResultBox>(
            owner,
            new NamespaceId("app"),
            new SymbolName("read_box"),
            (qctx, _) => qctx.Read(boxKey),
            new ExportRegistrationOptions
            {
                PublicName = "app.read_box",
                Description = "Read current box state",
                InputSchema = StructuredSchema.EmptyObject(),
                OutputSchema = StructuredSchema.Object([], allowAdditionalProperties: true)
            },
            UnitStructuredCodec.Instance,
            structuredBoxCodec,
            resultCodec: boxCodec);

        builder.GrantAccess(appendExport, ext, CapabilityAccessModes.Execute);
        builder.GrantAccess(readExport, ext, CapabilityAccessModes.Query);

        using KernelRuntime runtime = builder.Build();
        RuntimeClient extClient = runtime.CreateClient(ext);
        using var host = new BoundedKernelHost(runtime, autoDrive: true);

        // 1. R31-E01：外部主体完整发现 -> 执行 -> 查询链路。
        CapabilityCatalogSnapshot catalog = extClient.Discover();
        Assert.Equal(["app.append_item", "app.read_box"], catalog.Exports.Select(e => e.Name).ToArray());

        // 非法结构化输入绝不进入处理函数。
        StructuredExecuteReceipt invalidRes = await host.SubmitExecuteExportAsync(
            extClient,
            "app.append_item",
            StructuredPayload.FromJson("\"\""));
        Assert.Equal(ExecuteStatus.Rejected, invalidRes.Status);
        Assert.Equal(0, appendCalls);

        StructuredExecuteReceipt okRes = await host.SubmitExecuteExportAsync(
            extClient,
            appendExport,
            StructuredPayload.FromJson("\"hello\""));
        Assert.Equal(ExecuteStatus.Committed, okRes.Status);
        Assert.Equal(1, appendCalls);

        using (JsonDocument doc = okRes.Result!.ParseDocument())
        {
            Assert.Equal(11, doc.RootElement.GetProperty("Value").GetInt32());
        }

        StructuredQueryReceipt queryRes = extClient.QueryExport("app.read_box", StructuredPayload.EmptyObject);
        Assert.Equal(QueryStatus.Succeeded, queryRes.Status);
        Assert.Equal(okRes.Result, queryRes.Result);

        // 2. R31-E02：返回值结构化编码在 handler 写入状态后抛异常 -> 整根必须投毒回滚并 Faulted！
        Revision revBeforeCodecFail = host.GetSnapshot().Revision;
        failResultEncode = true;

        StructuredExecuteReceipt codecFailRes = await host.SubmitExecuteExportAsync(
            extClient,
            appendExport,
            StructuredPayload.FromJson("\"must_rollback\""));

        Assert.Equal(ExecuteStatus.Faulted, codecFailRes.Status);
        Assert.Equal(RuntimeStatus.Faulted, host.Status);
        Assert.Equal(2, appendCalls);

        // 权威状态必须完全回滚到写入前（Value 仍为 11，绝不含 "must_rollback"），仅接纳工作项停留在 PendingWork。
        MutableResultBox stateAfterRollback = host.GetSnapshot().Read(boxKey);
        Assert.Equal(11, stateAfterRollback.Value);
        Assert.Equal(["init", "hello"], stateAfterRollback.Items);
        Assert.Equal(revBeforeCodecFail.Value + 1, host.GetSnapshot().Revision.Value);
    }
}
