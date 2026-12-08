// ============================================================================
// 模块分层：Sample - R31-L02（Case B）职业迁移、动态写作与调度失效场景（Avls.LifeCorePrototype）
// 文件职责：构造围绕职业状态机（Unemployed / Writer / Programmer）动态切换写作与编程
//           能力的 R3.1 领域场景，验证目录动态显隐、稳定 ExportId、同事务前后步联动与回滚、
//           已调度工作在执行时刻复核 Current 消费拒绝、过期认知请求不复活及授权与可用性正交性。
// ============================================================================

using System.Text.Json;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;

namespace Avls.LifeCorePrototype;

/// <summary>
/// 表示 Case B 主体当前所处的职业状态。
/// </summary>
public enum WorkProfession
{
    /// <summary>待业状态，不开放写作或编程职业能力。</summary>
    Unemployed = 0,

    /// <summary>作家职业，动态开放 <c>work.write_novel</c> 与 <c>work.submit_manuscript</c>。</summary>
    Writer = 1,

    /// <summary>程序员职业，动态开放 <c>work.write_code</c> 且隐藏作家写作能力。</summary>
    Programmer = 2
}

/// <summary>
/// 表示 Case B 中与职业阶段关联的认知请求记录（用于验证重新成为作家后已过期请求绝不复活）。
/// </summary>
/// <param name="RequestId">请求递增编号。</param>
/// <param name="Profession">创建该请求时所处的职业。</param>
/// <param name="CreatedAt">请求创建的逻辑时刻。</param>
/// <param name="ExpiresAt">请求自动过期的逻辑时刻。</param>
/// <param name="IsExpired">指示该请求是否已过期或因辞职作废。</param>
public sealed record WorkCognitiveRequest(
    int RequestId,
    WorkProfession Profession,
    LogicalInstant CreatedAt,
    LogicalInstant ExpiresAt,
    bool IsExpired);

/// <summary>
/// 表示 Case B 职业与任务聚合的权威状态（经 <see cref="JsonValueCodec{T}"/> 隔离）。
/// </summary>
public sealed class CaseBWorkState
{
    /// <summary>获取或设置当前职业（初始为 <see cref="WorkProfession.Unemployed"/>）。</summary>
    public WorkProfession Profession { get; set; } = WorkProfession.Unemployed;

    /// <summary>获取或设置职业迁移代次（每次入职或辞职递增）。</summary>
    public int ProfessionGeneration { get; set; } = 1;

    /// <summary>获取或设置累计求职搜索次数。</summary>
    public int JobSearchCount { get; set; }

    /// <summary>获取或设置已成功完成的小说章节写作次数。</summary>
    public int NovelsWritten { get; set; }

    /// <summary>获取或设置已提交手稿次数。</summary>
    public int ManuscriptsSubmitted { get; set; }

    /// <summary>获取或设置已完成的编程提交次数。</summary>
    public int CodeCommits { get; set; }

    /// <summary>获取或设置当前待办职业任务列表。</summary>
    public List<string> PendingTasks { get; set; } = [];

    /// <summary>获取或设置关联的认知请求记录列表。</summary>
    public List<WorkCognitiveRequest> CognitiveRequests { get; set; } = [];
}

/// <summary>
/// 表示公共命令 <c>work.accept_job</c> 的结构化输入参数。
/// </summary>
/// <param name="TargetProfession">目标入职职业（必须为 <see cref="WorkProfession.Writer"/> 或 <see cref="WorkProfession.Programmer"/>）。</param>
public readonly record struct AcceptJobArgs(WorkProfession TargetProfession);

/// <summary>
/// 表示公共命令 <c>work.write_novel</c> 的结构化输入参数。
/// </summary>
/// <param name="ChapterTitle">本次撰写的小说章节标题。</param>
public readonly record struct WriteNovelArgs(string ChapterTitle);

/// <summary>
/// 表示公共命令 <c>work.write_code</c> 的结构化输入参数。
/// </summary>
/// <param name="ModuleName">本次编写代码的模块名称。</param>
public readonly record struct WriteCodeArgs(string ModuleName);

/// <summary>
/// 表示只读查询 <c>work.get_pending_tasks</c> 返回的职业任务摘要 DTO。
/// </summary>
/// <param name="Profession">当前职业。</param>
/// <param name="ProfessionGeneration">当前职业代次。</param>
/// <param name="PendingTasks">当前待办任务列表副本。</param>
/// <param name="NovelsWritten">累计小说章节完成数。</param>
/// <param name="ManuscriptsSubmitted">累计提交手稿数。</param>
/// <param name="CodeCommits">累计代码提交数。</param>
/// <param name="ActiveCognitiveRequests">当前未过期的认知请求数量。</param>
/// <param name="ExpiredCognitiveRequests">当前已过期的认知请求数量。</param>
public sealed record WorkPendingTasksView(
    WorkProfession Profession,
    int ProfessionGeneration,
    List<string> PendingTasks,
    int NovelsWritten,
    int ManuscriptsSubmitted,
    int CodeCommits,
    int ActiveCognitiveRequests,
    int ExpiredCognitiveRequests);

/// <summary>
/// 封装 R31-L02（Case B）职业迁移与动态写作能力场景的全部运行对象、受限客户端与稳定导出标识。
/// </summary>
public sealed class CaseBWorkScenario : IDisposable
{
    internal CaseBWorkScenario(
        KernelRuntime runtime,
        RuntimeClient workOwnerClient,
        RuntimeClient plannerClient,
        RuntimeClient modelClient,
        RuntimeClient readOnlyObserverClient,
        StateKey<CaseBWorkState> workKey,
        TransactionHandle<Unit, Unit> acceptWriterThenWriteNovelTx,
        TransactionHandle<Unit, Unit> resignThenWriteNovelTx,
        TransactionHandle<TimeSpan, int> createCognitiveRequestTx,
        ExportId findJobExportId,
        ExportId acceptJobExportId,
        ExportId resignExportId,
        ExportId writeNovelExportId,
        ExportId submitManuscriptExportId,
        ExportId writeCodeExportId,
        ExportId getPendingTasksExportId)
    {
        Runtime = runtime;
        WorkOwnerClient = workOwnerClient;
        PlannerClient = plannerClient;
        ModelClient = modelClient;
        ReadOnlyObserverClient = readOnlyObserverClient;
        WorkKey = workKey;
        AcceptWriterThenWriteNovelTx = acceptWriterThenWriteNovelTx;
        ResignThenWriteNovelTx = resignThenWriteNovelTx;
        CreateCognitiveRequestTx = createCognitiveRequestTx;
        FindJobExportId = findJobExportId;
        AcceptJobExportId = acceptJobExportId;
        ResignExportId = resignExportId;
        WriteNovelExportId = writeNovelExportId;
        SubmitManuscriptExportId = submitManuscriptExportId;
        WriteCodeExportId = writeCodeExportId;
        GetPendingTasksExportId = getPendingTasksExportId;
    }

    /// <summary>获取内核运行实例。</summary>
    public KernelRuntime Runtime { get; }

    /// <summary>获取 Work 所有者绑定客户端。</summary>
    public RuntimeClient WorkOwnerClient { get; }

    /// <summary>获取已授权外部规划器客户端（具备 Execute / Schedule / Query 权限）。</summary>
    public RuntimeClient PlannerClient { get; }

    /// <summary>获取已授权外部模型客户端（具备 Execute / Query 权限，无 Schedule 权限）。</summary>
    public RuntimeClient ModelClient { get; }

    /// <summary>获取仅获授只读 Query 权限的外部观测者客户端（用于验证授权与可用性独立性）。</summary>
    public RuntimeClient ReadOnlyObserverClient { get; }

    /// <summary>获取职业与任务权威状态键。</summary>
    public StateKey<CaseBWorkState> WorkKey { get; }

    /// <summary>获取同根正向联动句柄：同事务内先 AcceptJob(Writer) 再 InvokeExport(work.write_novel)。</summary>
    public TransactionHandle<Unit, Unit> AcceptWriterThenWriteNovelTx { get; }

    /// <summary>获取同根回滚反例句柄：同事务内先 Resign 再 InvokeExport(work.write_novel)，必须拒绝并回滚 Resign。</summary>
    public TransactionHandle<Unit, Unit> ResignThenWriteNovelTx { get; }

    /// <summary>获取创建定时过期职业认知请求的事务句柄（由 Work 所有者自身调用）。</summary>
    public TransactionHandle<TimeSpan, int> CreateCognitiveRequestTx { get; }

    /// <summary>获取 <c>work.find_job</c> 稳定导出标识。</summary>
    public ExportId FindJobExportId { get; }

    /// <summary>获取 <c>work.accept_job</c> 稳定导出标识。</summary>
    public ExportId AcceptJobExportId { get; }

    /// <summary>获取 <c>work.resign</c> 稳定导出标识。</summary>
    public ExportId ResignExportId { get; }

    /// <summary>获取 <c>work.write_novel</c> 稳定导出标识。</summary>
    public ExportId WriteNovelExportId { get; }

    /// <summary>获取 <c>work.submit_manuscript</c> 稳定导出标识。</summary>
    public ExportId SubmitManuscriptExportId { get; }

    /// <summary>获取 <c>work.write_code</c> 稳定导出标识。</summary>
    public ExportId WriteCodeExportId { get; }

    /// <summary>获取 <c>work.get_pending_tasks</c> 稳定查询导出标识。</summary>
    public ExportId GetPendingTasksExportId { get; }

    /// <summary>释放底层运行实例资源。</summary>
    public void Dispose() => Runtime.Dispose();
}

/// <summary>
/// 构造 R31-L02（Case B）场景的静态装配工厂。
/// </summary>
public static class CaseBWorkScenarioFactory
{
    private static readonly IStructuredCodec<AcceptJobArgs> AcceptJobCodec =
        new DelegateStructuredCodec<AcceptJobArgs>(
            element =>
            {
                if (element.ValueKind != JsonValueKind.Object ||
                    !element.TryGetProperty("targetProfession", out var prop) ||
                    prop.ValueKind != JsonValueKind.String ||
                    !Enum.TryParse<WorkProfession>(prop.GetString(), ignoreCase: false, out var prof) ||
                    prof == WorkProfession.Unemployed)
                {
                    return (false, default, "Expected 'targetProfession' to be 'Writer' or 'Programmer'.");
                }

                return (true, new AcceptJobArgs(prof), string.Empty);
            },
            value => StructuredPayload.FromJson(
                $"{{\"targetProfession\":{JsonSerializer.Serialize(value.TargetProfession.ToString())}}}"));

    private static readonly IStructuredCodec<WriteNovelArgs> WriteNovelCodec =
        new DelegateStructuredCodec<WriteNovelArgs>(
            element =>
            {
                if (element.ValueKind != JsonValueKind.Object ||
                    !element.TryGetProperty("chapterTitle", out var prop) ||
                    prop.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(prop.GetString()))
                {
                    return (false, default, "Expected non-empty string property 'chapterTitle'.");
                }

                return (true, new WriteNovelArgs(prop.GetString() ?? string.Empty), string.Empty);
            },
            value => StructuredPayload.FromJson(
                $"{{\"chapterTitle\":{JsonSerializer.Serialize(value.ChapterTitle)}}}"));

    private static readonly IStructuredCodec<WriteCodeArgs> WriteCodeCodec =
        new DelegateStructuredCodec<WriteCodeArgs>(
            element =>
            {
                if (element.ValueKind != JsonValueKind.Object ||
                    !element.TryGetProperty("moduleName", out var prop) ||
                    prop.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(prop.GetString()))
                {
                    return (false, default, "Expected non-empty string property 'moduleName'.");
                }

                return (true, new WriteCodeArgs(prop.GetString() ?? string.Empty), string.Empty);
            },
            value => StructuredPayload.FromJson(
                $"{{\"moduleName\":{JsonSerializer.Serialize(value.ModuleName)}}}"));

    private static readonly IStructuredCodec<WorkPendingTasksView> PendingTasksViewCodec =
        R31StructuredCodecs.CreateClassJsonCodec(() => new WorkPendingTasksView(
            WorkProfession.Unemployed, 0, [], 0, 0, 0, 0, 0));

    /// <summary>
    /// 装配并构建 R31-L02（Case B）职业迁移与动态能力运行实例。
    /// </summary>
    /// <param name="initialInstant">初始逻辑时刻（默认为 09:00）。</param>
    /// <returns>构建完成的 <see cref="CaseBWorkScenario"/>。</returns>
    public static CaseBWorkScenario Create(LogicalInstant? initialInstant = null)
    {
        var startInstant = initialInstant ?? new LogicalInstant(TimeSpan.FromHours(9).Ticks);
        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("r31.case_b.work"),
            InitialInstant = startInstant
        });

        // 1. 注册 Work 权威所有者及三个不同权限层级的外部主体。
        var workOwner = builder.RegisterOwner(new NamespaceId("case_b"), new SymbolName("work"));
        var plannerPrincipal = builder.RegisterExternalPrincipal(new NamespaceId("case_b.ext"), new SymbolName("planner"));
        var modelPrincipal = builder.RegisterExternalPrincipal(new NamespaceId("case_b.ext"), new SymbolName("model"));
        var observerPrincipal = builder.RegisterExternalPrincipal(new NamespaceId("case_b.ext"), new SymbolName("observer"));

        var workKey = builder.RegisterState(
            workOwner,
            new SymbolName("state"),
            new CaseBWorkState(),
            new JsonValueCodec<CaseBWorkState>());

        // 2. 注册私有认知请求超时到期回调（永不导出）。
        var expireCognitiveRequestPrivateTx = builder.RegisterTransaction<int>(
            workOwner,
            new NamespaceId("case_b.work.private"),
            new SymbolName("expire-cognitive-request"),
            (ctx, requestId) =>
            {
                var state = ctx.Read(workKey);
                var idx = state.CognitiveRequests.FindIndex(r => r.RequestId == requestId);
                if (idx >= 0 && !state.CognitiveRequests[idx].IsExpired)
                {
                    state.CognitiveRequests[idx] = state.CognitiveRequests[idx] with { IsExpired = true };
                    ctx.Write(workKey, state);
                }
            },
            TransactionPermissions.Schedulable);

        var createCognitiveRequestTx = builder.RegisterTransaction<TimeSpan, int>(
            workOwner,
            new NamespaceId("case_b.work.internal"),
            new SymbolName("create-cognitive-request"),
            (ctx, ttl) =>
            {
                var state = ctx.Read(workKey);
                var nextId = state.CognitiveRequests.Count + 1;
                var expiresAt = ctx.Now + ttl;
                state.CognitiveRequests.Add(new WorkCognitiveRequest(
                    nextId,
                    state.Profession,
                    ctx.Now,
                    expiresAt,
                    IsExpired: false));
                ctx.Write(workKey, state);
                ctx.Schedule(expireCognitiveRequestPrivateTx, nextId, expiresAt);
                return nextId;
            },
            TransactionPermissions.ExternalExecutable | TransactionPermissions.InternalInvokable);

        // 3. 注册并导出全部职业公共命令与查询。
        var (_, findJobExportId) = builder.RegisterTool<Unit, Unit>(
            workOwner,
            new NamespaceId("case_b.work.public"),
            new SymbolName("find-job"),
            (ctx, _) =>
            {
                var state = ctx.Read(workKey);
                state.JobSearchCount++;
                ctx.Write(workKey, state);
                return Unit.Value;
            },
            TransactionPermissions.InternalInvokable | TransactionPermissions.ExternalExecutable,
            new ExportRegistrationOptions
            {
                PublicName = "work.find_job",
                Description = "寻找可选职业岗位。",
                InputSchema = StructuredSchema.EmptyObject("无参数"),
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            UnitStructuredCodec.Instance,
            UnitStructuredCodec.Instance,
            RejectionPolicy.Consumable);

        var (_, acceptJobExportId) = builder.RegisterTool<AcceptJobArgs, Unit>(
            workOwner,
            new NamespaceId("case_b.work.public"),
            new SymbolName("accept-job"),
            (ctx, args) =>
            {
                var state = ctx.Read(workKey);
                state.Profession = args.TargetProfession;
                state.ProfessionGeneration++;
                state.PendingTasks.Clear();
                state.PendingTasks.Add(args.TargetProfession == WorkProfession.Writer
                    ? "draft-chapter-1"
                    : "implement-core-module");
                // 注意：重新入职绝不修改或复活已过期的历史认知请求！
                ctx.Write(workKey, state);
                return Unit.Value;
            },
            TransactionPermissions.InternalInvokable | TransactionPermissions.ExternalExecutable,
            new ExportRegistrationOptions
            {
                PublicName = "work.accept_job",
                Description = "接受指定职业岗位（Writer 或 Programmer）并切换对应职业工具可用性。",
                InputSchema = StructuredSchema.Object(
                    [
                        new StructuredPropertySchema(
                            "targetProfession",
                            StructuredSchema.String(enumValues: ["Writer", "Programmer"], description: "目标职业名称"),
                            Required: true)
                    ]),
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            AcceptJobCodec,
            UnitStructuredCodec.Instance,
            RejectionPolicy.Consumable);

        var (_, resignExportId) = builder.RegisterTool<Unit, Unit>(
            workOwner,
            new NamespaceId("case_b.work.public"),
            new SymbolName("resign"),
            (ctx, _) =>
            {
                var state = ctx.Read(workKey);
                if (state.Profession == WorkProfession.Unemployed)
                {
                    ctx.Reject("ALREADY_UNEMPLOYED", "Cannot resign while already unemployed.");
                }

                state.Profession = WorkProfession.Unemployed;
                state.ProfessionGeneration++;
                state.PendingTasks.Clear();

                // 辞职后当前职业待决认知请求全部作废为 Expired。
                for (var i = 0; i < state.CognitiveRequests.Count; i++)
                {
                    if (!state.CognitiveRequests[i].IsExpired)
                    {
                        state.CognitiveRequests[i] = state.CognitiveRequests[i] with { IsExpired = true };
                    }
                }

                ctx.Write(workKey, state);
                return Unit.Value;
            },
            TransactionPermissions.InternalInvokable | TransactionPermissions.ExternalExecutable,
            new ExportRegistrationOptions
            {
                PublicName = "work.resign",
                Description = "辞去当前职业并回到待业状态，同时隐藏职业专属命令并使原职业未决请求作废。",
                InputSchema = StructuredSchema.EmptyObject("无参数"),
                Visibility = ExportVisibility.ExplicitGrantsOnly,
                Availability = (state, _) => state.Read(workKey).Profession != WorkProfession.Unemployed
            },
            UnitStructuredCodec.Instance,
            UnitStructuredCodec.Instance,
            RejectionPolicy.Consumable);

        var (_, writeNovelExportId) = builder.RegisterTool<WriteNovelArgs, Unit>(
            workOwner,
            new NamespaceId("case_b.work.public"),
            new SymbolName("write-novel"),
            (ctx, args) =>
            {
                var state = ctx.Read(workKey);
                if (state.Profession != WorkProfession.Writer)
                {
                    ctx.Reject("NOT_A_WRITER", "WriteNovel requires Writer profession.");
                }

                state.NovelsWritten++;
                state.PendingTasks.Add($"written:{args.ChapterTitle}");
                ctx.Write(workKey, state);
                return Unit.Value;
            },
            TransactionPermissions.InternalInvokable | TransactionPermissions.ExternalExecutable | TransactionPermissions.Schedulable,
            new ExportRegistrationOptions
            {
                PublicName = "work.write_novel",
                Description = "撰写小说章节（仅当当前职业为 Writer 时动态开放）。",
                InputSchema = StructuredSchema.Object(
                    [
                        new StructuredPropertySchema(
                            "chapterTitle",
                            StructuredSchema.String(minLength: 1, maxLength: 128, description: "章节标题"),
                            Required: true)
                    ]),
                Visibility = ExportVisibility.ExplicitGrantsOnly,
                Availability = (state, _) => state.Read(workKey).Profession == WorkProfession.Writer
            },
            WriteNovelCodec,
            UnitStructuredCodec.Instance,
            RejectionPolicy.Consumable);

        var (_, submitManuscriptExportId) = builder.RegisterTool<Unit, Unit>(
            workOwner,
            new NamespaceId("case_b.work.public"),
            new SymbolName("submit-manuscript"),
            (ctx, _) =>
            {
                var state = ctx.Read(workKey);
                if (state.Profession != WorkProfession.Writer)
                {
                    ctx.Reject("NOT_A_WRITER", "SubmitManuscript requires Writer profession.");
                }

                state.ManuscriptsSubmitted++;
                ctx.Write(workKey, state);
                return Unit.Value;
            },
            TransactionPermissions.InternalInvokable | TransactionPermissions.ExternalExecutable,
            new ExportRegistrationOptions
            {
                PublicName = "work.submit_manuscript",
                Description = "提交已完成小说手稿（仅当当前职业为 Writer 时动态开放）。",
                InputSchema = StructuredSchema.EmptyObject("无参数"),
                Visibility = ExportVisibility.ExplicitGrantsOnly,
                Availability = (state, _) => state.Read(workKey).Profession == WorkProfession.Writer
            },
            UnitStructuredCodec.Instance,
            UnitStructuredCodec.Instance,
            RejectionPolicy.Consumable);

        var (_, writeCodeExportId) = builder.RegisterTool<WriteCodeArgs, Unit>(
            workOwner,
            new NamespaceId("case_b.work.public"),
            new SymbolName("write-code"),
            (ctx, args) =>
            {
                var state = ctx.Read(workKey);
                if (state.Profession != WorkProfession.Programmer)
                {
                    ctx.Reject("NOT_A_PROGRAMMER", "WriteCode requires Programmer profession.");
                }

                state.CodeCommits++;
                state.PendingTasks.Add($"coded:{args.ModuleName}");
                ctx.Write(workKey, state);
                return Unit.Value;
            },
            TransactionPermissions.InternalInvokable | TransactionPermissions.ExternalExecutable,
            new ExportRegistrationOptions
            {
                PublicName = "work.write_code",
                Description = "编写程序代码模块（仅当当前职业为 Programmer 时动态开放）。",
                InputSchema = StructuredSchema.Object(
                    [
                        new StructuredPropertySchema(
                            "moduleName",
                            StructuredSchema.String(minLength: 1, maxLength: 128, description: "代码模块名"),
                            Required: true)
                    ]),
                Visibility = ExportVisibility.ExplicitGrantsOnly,
                Availability = (state, _) => state.Read(workKey).Profession == WorkProfession.Programmer
            },
            WriteCodeCodec,
            UnitStructuredCodec.Instance,
            RejectionPolicy.Consumable);

        var (_, getPendingTasksExportId) = builder.RegisterQueryTool<Unit, WorkPendingTasksView>(
            workOwner,
            new NamespaceId("case_b.work.public"),
            new SymbolName("get-pending-tasks"),
            (ctx, _) =>
            {
                var state = ctx.Read(workKey);
                return new WorkPendingTasksView(
                    state.Profession,
                    state.ProfessionGeneration,
                    [.. state.PendingTasks],
                    state.NovelsWritten,
                    state.ManuscriptsSubmitted,
                    state.CodeCommits,
                    ActiveCognitiveRequests: state.CognitiveRequests.Count(r => !r.IsExpired),
                    ExpiredCognitiveRequests: state.CognitiveRequests.Count(r => r.IsExpired));
            },
            new ExportRegistrationOptions
            {
                PublicName = "work.get_pending_tasks",
                Description = "只读查询当前职业、待办任务与认知请求状态，不推进时间或版本。",
                InputSchema = StructuredSchema.EmptyObject("无参数"),
                Visibility = ExportVisibility.ExplicitGrantsOnly
            },
            UnitStructuredCodec.Instance,
            PendingTasksViewCodec,
            resultCodec: new JsonValueCodec<WorkPendingTasksView>());

        // 4. 装配期精确授权：Planner 获授 Execute+Schedule+Query；Model 获授 Execute+Query；Observer 仅获授 Query。
        builder.GrantAccess(findJobExportId, plannerPrincipal, CapabilityAccessModes.Execute);
        builder.GrantAccess(acceptJobExportId, plannerPrincipal, CapabilityAccessModes.Execute);
        builder.GrantAccess(resignExportId, plannerPrincipal, CapabilityAccessModes.Execute);
        builder.GrantAccess(writeNovelExportId, plannerPrincipal, CapabilityAccessModes.Execute | CapabilityAccessModes.Schedule);
        builder.GrantAccess(submitManuscriptExportId, plannerPrincipal, CapabilityAccessModes.Execute);
        builder.GrantAccess(writeCodeExportId, plannerPrincipal, CapabilityAccessModes.Execute);
        builder.GrantAccess(getPendingTasksExportId, plannerPrincipal, CapabilityAccessModes.Query);

        builder.GrantAccess(findJobExportId, modelPrincipal, CapabilityAccessModes.Execute);
        builder.GrantAccess(acceptJobExportId, modelPrincipal, CapabilityAccessModes.Execute);
        builder.GrantAccess(resignExportId, modelPrincipal, CapabilityAccessModes.Execute);
        builder.GrantAccess(writeNovelExportId, modelPrincipal, CapabilityAccessModes.Execute);
        builder.GrantAccess(submitManuscriptExportId, modelPrincipal, CapabilityAccessModes.Execute);
        builder.GrantAccess(writeCodeExportId, modelPrincipal, CapabilityAccessModes.Execute);
        builder.GrantAccess(getPendingTasksExportId, modelPrincipal, CapabilityAccessModes.Query);

        builder.GrantAccess(getPendingTasksExportId, observerPrincipal, CapabilityAccessModes.Query);

        // 5. 注册同根事务联动测试句柄（正向：AcceptJob+WriteNovel；反向：Resign->WriteNovel 拒绝并回滚）。
        var acceptWriterThenWriteNovelTx = builder.RegisterTransaction<Unit>(
            workOwner,
            new NamespaceId("case_b.work.test"),
            new SymbolName("accept-writer-then-write"),
            (ctx, _) =>
            {
                ctx.InvokeExport(acceptJobExportId, StructuredPayload.FromJson("{\"targetProfession\":\"Writer\"}"));
                ctx.InvokeExport(writeNovelExportId, StructuredPayload.FromJson("{\"chapterTitle\":\"Chapter-Atomic-1\"}"));
            },
            TransactionPermissions.ExternalExecutable,
            RejectionPolicy.Consumable);

        var resignThenWriteNovelTx = builder.RegisterTransaction<Unit>(
            workOwner,
            new NamespaceId("case_b.work.test"),
            new SymbolName("resign-then-write"),
            (ctx, _) =>
            {
                // 第 1 步在 Current 草稿中辞职（Profession=Unemployed）。
                ctx.InvokeExport(resignExportId, StructuredPayload.EmptyObject);
                // 第 2 步立即调用 work.write_novel，必须在 Current 上判定不可用并拒绝整根事务，回滚第 1 步！
                ctx.InvokeExport(writeNovelExportId, StructuredPayload.FromJson("{\"chapterTitle\":\"Chapter-Should-Rollback\"}"));
            },
            TransactionPermissions.ExternalExecutable,
            RejectionPolicy.Consumable);

        var runtime = builder.Build();
        return new CaseBWorkScenario(
            runtime,
            runtime.CreateClient(workOwner),
            runtime.CreateClient(plannerPrincipal),
            runtime.CreateClient(modelPrincipal),
            runtime.CreateClient(observerPrincipal),
            workKey,
            acceptWriterThenWriteNovelTx,
            resignThenWriteNovelTx,
            createCognitiveRequestTx,
            findJobExportId,
            acceptJobExportId,
            resignExportId,
            writeNovelExportId,
            submitManuscriptExportId,
            writeCodeExportId,
            getPendingTasksExportId);
    }
}
