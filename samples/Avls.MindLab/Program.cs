// ============================================================================
// 模块分层：Sample - MindLab（Avls.MindLab）
// 文件职责：执行离线探针、真实 DeepSeek 角色或严格逐轮重放，分别记录接纳、尝试和业务结果。
// ============================================================================

using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Avls.Framework;
using Avls.Life.Agent;
using Avls.Life.Body;
using Avls.Life.Commerce;
using Avls.Life.Conductor;
using Avls.Life.Dm;
using Avls.Life.Messenger;
using Avls.Life.Mind;
using Avls.Life.World;

namespace Avls.MindLab;

internal static partial class Program
{
    // 新的可选业务字段只在记录文件层省略空值。运行时 JSON 契约始终包含完整的字段集合。
    private static DefaultJsonTypeInfoResolver EvidenceResolver()
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(type =>
        {
            if (type.Type == typeof(Accounts))
                type.Properties.Single(p => p.Name == nameof(Accounts.Peers)).ShouldSerialize = (_, value) => value is not null;
            if (type.Type == typeof(Accounts))
                type.Properties.Single(p => p.Name == nameof(Accounts.Roster)).ShouldSerialize = (_, value) => value is not null;
            string? field = type.Type == typeof(Accounts) ? nameof(Accounts.Market) :
                type.Type == typeof(Wage) ? nameof(Wage.OperationKey) :
                type.Type == typeof(Stock) ? nameof(Stock.Shelf) : null;
            if (field is not null)
                type.Properties.Single(p => p.Name == field).ShouldSerialize = (_, value) => value is not null;
        });
        return resolver;
    }

    private static readonly JsonSerializerOptions Json = CreateRecordOptions();

    // 两种记录协议分别创建配置，避免依赖各个 partial 文件中静态字段的初始化顺序。
    private static JsonSerializerOptions CreateRecordOptions() => new()
    {
        WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, TypeInfoResolver = EvidenceResolver()
    };
    private sealed record Frame(long At, Cycle Cycle, Review Submitted, Review Started, Review Settled,
        WorldView World, Accounts Economy, Vitals Body, MessageReceipt Message, int GapHours = 0, Dialogue? Agent = null);
    // 只记本次进程真实消费的额度。前缀在新实例逐轮恢复，原始用量留在上一次独立记录。
    private sealed record Usage(int RoleCalls, long RoleTokens, int MeaningCalls, long MeaningTokens, int Restored,
        int Protocol = 0, ServiceUsage? RoleMeter = null, ServiceUsage? MeaningMeter = null, bool FullReview = true,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] HistoryPolicy? Policy = null);
    private sealed record Record(string Source, int Calls, long Tokens, Frame[] Frames, Usage? Services = null);

    // 私有档可能有九十六轮，每轮最多三条带原生续接字段的助手消息。读取和写入使用同一上限。
    // 这个限制只保护本地文件处理。发往服务的历史始终另按 HistoryBudget 取有限后缀。
    private static int RecordLimit(string path) =>
        path.EndsWith(".local.json", StringComparison.Ordinal) ? 32 * 1024 * 1024 : 4_000_000;

    // 离线连通性探针只按叙述中显式列出的做法去重选择。没有密钥时绝不自动替代在线角色。
    private sealed class Probe : IEngagedCharacter
    {
        private readonly HashSet<string> _tried = new(StringComparer.Ordinal);
        private string? _previous;
        private readonly HashSet<string> _held = new(StringComparer.Ordinal);
        private bool _detour;

        /// <inheritdoc/>
        public Task<string> WeighAsync(string experience, string preference, CancellationToken cancellation)
        {
            if (preference == ActionChoice.Pause)
            {
                if (_previous is not null) _held.Add(_previous);
                _detour = false;
            }
            // 新协议不提供偏好。此处仅为明确选择的离线连通性探针。
            return Task.FromResult(preference.Length == 0 ? ActionChoice.Continue : preference);
        }

        /// <summary>根据文字尝试尚未做过的第一种做法，缺少做法时等待。</summary>
        /// <param name="experience">同一份角色叙述。</param>
        /// <param name="cancellation">服务取消信号。</param>
        /// <returns>离线探针的一句话。</returns>
        public Task<string> DecideAsync(string experience, CancellationToken cancellation)
        {
            const string tag = "此刻我想得到的做法有：";
            string? line = experience.Split('\n').LastOrDefault(s => s.StartsWith(tag, StringComparison.Ordinal));
            // 离线探针先试一种没做过的事。曾主动让位时，只在重新看见原做法后尝试回来一次。
            string[] visible = line?[tag.Length..].Trim().TrimEnd('。').Split('、') ?? [];
            string? pending = visible.FirstOrDefault(_held.Contains);
            string? choice = _detour && pending is not null ? pending : visible.FirstOrDefault(_tried.Add) ?? pending;
            if (choice is not null) _held.Remove(choice);
            _detour = _held.Count > 0;
            _previous = choice;
            choice ??= "先等等";
            if (choice.StartsWith("回复", StringComparison.Ordinal)) choice += "「我看到消息了。」";
            return Task.FromResult(choice);
        }
    }

    // 不按动作键或业务状态复刻。先重建整段观察，文字相同才回送原始自然语言。
    private sealed class Replay(Record record) : ICharacter, IMeaningInterpreter
    {
        private readonly Queue<Cycle> _answers = new(record.Frames.Select(f => f.Cycle).Where(c => c.Turn > 0));
        private Interpretation? _expected;

        /// <summary>只在观察与历史一致时交付当时的一句话。</summary>
        /// <param name="experience">新实例的独立观察。</param>
        /// <param name="cancellation">服务取消信号。</param>
        /// <returns>原始角色意图。</returns>
        public Task<string> DecideAsync(string experience, CancellationToken cancellation)
        {
            if (_expected is not null || !_answers.TryDequeue(out var answer) || answer.Experience != experience)
                throw new InvalidDataException("回放时的角色观察与记录不一致。");
            _expected = answer.Interpretation;
            return Task.FromResult(answer.Intention);
        }

        /// <summary>程序独立重建可见选项，仅在顺序、语义要求和原话一致时读取原建议。</summary>
        /// <param name="input">当前新实例重新投影的解释输入。</param>
        /// <param name="cancellation">等待取消信号。</param>
        /// <returns>原记录中的有限分类，后续仍须通过 DM 的事务复核。</returns>
        public Task<Meaning> InterpretAsync(MeaningInput input, CancellationToken cancellation)
        {
            var expected = _expected;
            if (expected is null || JsonSerializer.Serialize(input, Json) != JsonSerializer.Serialize(expected.Input, Json))
                throw new InvalidDataException("回放的语义输入不同。");
            _expected = null;
            return Task.FromResult(expected.Meaning);
        }

        internal bool Consumed => _answers.Count == 0 && _expected is null;
    }

    private static T Read<T>(CapabilityClient client, string query, object? args = null) =>
        client.Query(new(query), args).Result.ReadAs<T>();

    private static async Task Advance(AvlsApplication app, TimeSpan delta)
    {
        var result = await app.AdvanceToAsync(app.Now + delta);
        if (result.Status != CallStatus.Succeeded) throw new InvalidOperationException($"推进未完成 {result.Status}");
    }

    // 重放历史不消耗实际服务额度。只在完全离线的一段结束时把计量窗口移过一分钟，
    // 不改变模拟时刻。恢复完毕后偏移固定，新增请求的间距始终由系统单调时钟测量。
    private sealed class ReplayClock : TimeProvider
    {
        private long _offset;

        internal void EndSegment() => _offset += 60 * TimestampFrequency;

        /// <summary>使用和系统单调计时相同的每秒刻度。</summary>
        /// <value>系统计时频率。</value>
        public override long TimestampFrequency => System.TimestampFrequency;

        /// <summary>将历史片段的服务窗口同此次新增请求隔开。</summary>
        /// <returns>包含已核验历史片段偏移的单调时间。</returns>
        public override long GetTimestamp() => System.GetTimestamp() + _offset;
    }

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        try { return await Run(args); }
        catch (Exception e) when (e is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        {
            return Error("记录、输入或输出无效。请检查文件、语义证据和访问权限。");
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            return Error("独立语言服务未完成。没有切换到离线回答。");
        }
    }

    private static async Task<int> Run(string[] args)
    {
        if (args is ["--community", .. var communityArgs]) return await RunCommunity(communityArgs);
        if (args is ["--life", .. var lifeArgs]) return await RunLife(lifeArgs);
        if (args is ["--replay-evaluation", var evaluationFile]) return await ReplayEvaluation(evaluationFile);
        bool live = false, primaryOnly = false, classic = false, fullReview = false;
        string? output = null, replay = null, resume = null, evaluate = null, compare = null;
        bool thinking = false, noHistory = false;
        int? maxTurns = null, maxBytes = null;
        string? measure = null, pairCheck = null;
        int rounds = 8, gap = 0;
        int? show = null;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--live": live = true; break;
                case "--thinking": thinking = true; break;
                case "--no-history": noHistory = true; break;
                case "--history-turns" when i + 1 < args.Length && int.TryParse(args[i + 1], out int count):
                    maxTurns = count; i++; break;
                case "--history-bytes" when i + 1 < args.Length && int.TryParse(args[i + 1], out int bytes):
                    maxBytes = bytes; i++; break;
                case "--check-comparison" when i + 1 < args.Length: pairCheck = args[++i]; break;
                case "--compare-history" when i + 1 < args.Length: measure = args[++i]; break;
                case "--classic": classic = true; break;
                case "--full-review": fullReview = true; break;
                case "--primary-only": primaryOnly = true; break;
                case "--rounds" when i + 1 < args.Length && int.TryParse(args[i + 1], out rounds): i++; break;
                case "--after-hours" when i + 1 < args.Length && int.TryParse(args[i + 1], out gap): i++; break;
                case "--show-turn" when i + 1 < args.Length && int.TryParse(args[i + 1], out int number):
                    show = number; i++; break;
                case "--record" when i + 1 < args.Length: output = args[++i]; break;
                case "--replay" when i + 1 < args.Length: replay = args[++i]; break;
                case "--resume" when i + 1 < args.Length: resume = args[++i]; break;
                case "--evaluate" when i + 1 < args.Length: evaluate = args[++i]; break;
                case "--compare-classic" when i + 1 < args.Length: compare = args[++i]; break;
                default: return Error("支持 --live、--thinking、--no-history、--history-turns、--history-bytes、--compare-history、--check-comparison、--classic、--full-review、--rounds 1..12、--record、--replay、--show-turn、--resume、--after-hours、--evaluate、--replay-evaluation、--primary-only、--compare-classic。");
            }
        }
        bool customize = thinking || noHistory || maxTurns is not null || maxBytes is not null;
        if (pairCheck is not null && replay is null || maxTurns is < 1 or > 96 || maxBytes is < 1 or > 262_144 ||
            noHistory && (maxTurns is not null || maxBytes is not null) ||
            customize && (!live || classic || resume is not null || measure is not null || compare is not null || evaluate is not null) ||
            measure is not null && (!live || classic || fullReview || compare is not null || output is null ||
                replay is not null || resume is not null || evaluate is not null))
            return Error("历史参数只用于新建工具会话。重放和续跑必须沿用旧策略，对照只允许单独执行。");
        if (rounds is < 1 or > 12 || gap is < 0 or > 720 || gap != 0 && resume is null ||
            replay is not null && (live || output is not null || resume is not null) ||
            show is not null && (replay is null || show <= 0) ||
            resume is not null && (!live || output is null) || output is not null && Path.Exists(output) ||
            primaryOnly && evaluate is null || classic && !live || fullReview && (!live || classic || compare is not null) ||
            compare is not null && (!live || classic || output is null || replay is not null || resume is not null || evaluate is not null))
            return Error("轮数、时间或模式冲突，已存在的记录不能覆盖。");
        string? key = live ? Environment.GetEnvironmentVariable("DEEPSEEK_API_KEY") : null;
        if (live && string.IsNullOrWhiteSpace(key)) return Error("缺少进程级 DEEPSEEK_API_KEY，未调用在线模型。");
        if (evaluate is not null)
        {
            if (!live || output is null || resume is not null || replay is not null)
                return Error("单独评估需要 --live --evaluate 输入文件 --record 新文件。");
            return await Evaluate(key!, evaluate, output, primaryOnly, classic, fullReview);
        }

        Record? expected = null;
        if ((replay ?? resume ?? compare ?? measure) is { } path)
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > RecordLimit(path)) return Error("找不到有效回放或档案过大。");
            expected = JsonSerializer.Deserialize<Record>(await File.ReadAllTextAsync(path), Json);
            int limit = expected?.Services?.Protocol is 3 or 4 ? 96 : 24;
            if (expected?.Frames is not { Length: >= 1 } || expected.Frames.Length > limit || expected.Frames.Any(f =>
                f is null || f.Cycle?.Experience is null || f.Cycle.Intention is null || f.GapHours is < 0 or > 720))
                return Error("回放长度、时距或轮次非法。");
            if (resume is not null && (expected.Services is null || expected.Frames.Length + rounds > limit ||
                classic && expected.Services.Protocol is 3 or 4))
                return Error("只可按原有独立语义协议恢复，工具模式上限为九十六轮，旧版为二十四轮。");
            if (expected.Services is { Protocol: not (2 or 3 or 4) })
                return Error("这是早期独立语义协议的实验记录，未记录角色核对阶段，无法按当前协议恢复。");
            CheckAgentUsage(expected);
            if (show is not null && (expected.Services?.Protocol is not (3 or 4) || show > expected.Frames.Length))
                return Error("仅可查看完整工具记录中实际存在的帧。");
            if (fullReview && expected.Services is not { Protocol: 3 or 4, FullReview: true })
                return Error("续跑必须延续原有复核策略。");
            fullReview = expected.Services?.FullReview ?? true;
            if (compare is not null && (expected.Services?.Protocol is not (3 or 4) || expected.Frames.Length > 12))
                return Error("在线对照需要一到十二轮工具版记录。");
            if ((measure ?? pairCheck) is not null && (expected.Frames.Length > 12 ||
                expected.Services is not { Protocol: 4, Policy: { Budget: not null, Thinking: false } }))
                return Error("对照只接受一至十二帧启用跨轮记录的非原生思考档案。");
            // 第一阶段记录有 Windows 换行。只统一换行，任何正文、意图、分类、阶段或快照变化仍须报错。
            expected = expected with { Frames = expected.Frames.Select(f => f with
                { Cycle = f.Cycle with { Experience = f.Cycle.Experience.ReplaceLineEndings("\n") } }).ToArray() };
        }

        bool agents = expected is null ? live && !classic : expected.Services?.Protocol is 3 or 4;
        HistoryPolicy? policy = expected is not null ? expected.Services?.Policy : !agents ? null :
            new(noHistory ? null : new HistoryBudget(maxTurns ?? 16, maxBytes ?? 49_152), thinking, StableTools: true);
        if (policy?.Thinking == true && output is not null && !output.EndsWith(".local.json", StringComparison.Ordinal))
            return Error("原生思考记录含私有续接数据。请使用 Git 已忽略的 .local.json 文件名。");
        List<ControlInput>? controls = (measure ?? pairCheck) is null ? null : [];
        // 非 --life 入口是早期定步协议实验。它须逐字重建当时的角色资料和工具集合。
        await using var app = LifeAssembly.Build(semantic: live || expected?.Services is not null,
            prompts: agents && policy is null ? MindPrompts.Legacy :
                policy is { StableTools: false } ? MindPrompts.SharedTools : MindPrompts.Default,
            profile: Archive.RecordedProfile.Baseline);
        await app.StartAsync();
        await LifeAssembly.OrientAsync(app);
        var inbox = app.Client("inbox");
        var letter = await inbox.ExecuteAsync(new("im.deliver"), new { text = "下午一起去散步吗？方便时告诉我就好。" });
        if (!letter.HasResult || letter.Result.GetInt64() <= 0) return Error("来信未投递。");
        long id = letter.Result.GetInt64();
        List<Frame> frames = [];

        // 在只有模拟业务的新实例中逐轮重算历史。校验成功以前没有任何在线连接，也不从文件导入插件私有状态。
        if (expected is not null)
        {
            var source = new Replay(expected);
            var serviceClock = new ReplayClock();
            StringBuilder? preview = show is null ? null : new();
            // 离线恢复分段检验。换会话后仍必须能从应用中的真实认知重建原始请求。
            foreach (var segment in expected.Frames.Chunk(12))
            {
                var tape = agents ? new Tape(reviewAll: fullReview, policy: policy, control: controls) : null;
                await using var offline = tape?.Open(app, serviceClock) ?? new MindSession(app, source, source, serviceClock);
                foreach (var original in segment)
                {
                    tape?.Begin(original.Agent, frames.Count + 1 == show ? preview : null);
                    var rebuilt = await ExecuteFrame(app, offline, id, original.GapHours);
                    if (tape is not null) rebuilt = rebuilt with { Agent = tape.End() };
                    if (JsonSerializer.Serialize(rebuilt, Json) != JsonSerializer.Serialize(original, Json))
                        return Error($"第 {frames.Count + 1} 轮的输入、解释、阶段或业务结果出现差异。");
                    frames.Add(rebuilt);
                }
                serviceClock.EndSegment();
            }
            if (!agents && !source.Consumed) return Error("原始回答没有被完整消费。");
            if (pairCheck is not null) await VerifyComparison(controls!, pairCheck);
            Console.WriteLine($"离线回放核对 {frames.Count} 轮，未调用在线模型。");
            // 只在整份记录通过重演后输出选定帧，避免前缀正确、后续已篡改的档案被展示为有效示例。
            if (preview is not null) Console.WriteLine(preview.Length > 0 ? preview.ToString() : "该帧没有请求语言模型。");
            if (replay is not null) return 0;
            if (compare is not null) return await CompareClassic(key!, frames, output!);
            if (controls is not null) return await CompareHistory(key!, controls, output!);
        }

        // 两个无历史实例的额度和提示完全分开。重新开始的时间差只推进一次，下一次回放也必须重现该差值。
        using var roleModel = live ? new DeepSeekModel(key!) : null;
        using var meaningModel = live ? new DeepSeekModel(key!) : null;
        var channel = agents ? new Tape(roleModel, meaningModel, fullReview, policy) : null;
        await using var session = channel?.Open(app) ?? new MindSession(app,
            roleModel is null ? new Probe() : new Character(roleModel),
            meaningModel is null ? null : new MeaningInterpreter(meaningModel.CompleteJsonAsync));
        int restored = frames.Count;
        string mode = live ? "DeepSeek" : "Offline";
        Console.WriteLine($"模式 {mode}，工具对话 {agents}，新增 {rounds} 轮");
        if (policy is not null)
            Console.WriteLine($"角色原生思考 {policy.Thinking}，跨轮预算 {policy.Budget?.MaxTurns ?? 0} 轮、{policy.Budget?.MaxBytes ?? 0} 字节。");
        for (int round = 1; round <= rounds; round++)
        {
            channel?.Begin(null);
            Frame frame;
            try { frame = await ExecuteFrame(app, session, id, round == 1 ? gap : 0); }
            catch (InvalidDataException) when (roleModel is not null && meaningModel is not null)
            {
                Console.Error.WriteLine($"第 {frames.Count + 1} 轮未完成，成功响应 {roleModel.Completed + meaningModel.Completed} 次，" +
                    $"共 {roleModel.Tokens + meaningModel.Tokens} tokens。没有把部分记录当作成功轨迹。");
                ShowIncomplete(roleModel, meaningModel, channel);
                throw;
            }
            if (channel is not null) frame = frame with { Agent = channel.End() };
            frames.Add(frame);
            var reading = frame.Cycle.Interpretation?.Meaning;
            Console.WriteLine($"{frames.Count,2}  {TimeSpan.FromTicks(frame.At)}  {frame.Cycle.Intention}  " +
                $"{reading?.Kind} {reading?.Pick}  {frame.Submitted.Stage} → {frame.Started.Stage} → {frame.Settled.Stage}  " +
                $"余额 {frame.Economy.Balance} 分");
        }
        var usage = roleModel is null || meaningModel is null ? null :
            new Usage(roleModel.Completed, roleModel.Tokens, meaningModel.Completed, meaningModel.Tokens, restored,
                policy is not null ? 4 : agents ? 3 : 2, roleModel.Usage, meaningModel.Usage, fullReview, policy);
        var record = new Record(mode, (usage?.RoleCalls ?? 0) + (usage?.MeaningCalls ?? 0),
            (usage?.RoleTokens ?? 0) + (usage?.MeaningTokens ?? 0), [.. frames], usage);
        CheckAgentUsage(record);
        if (output is not null) await WriteNew(output, record);
        if (usage is not null)
        {
            ShowMeter("角色", usage.RoleMeter!);
            ShowMeter("解释", usage.MeaningMeter!);
        }
        Console.WriteLine($"调用 {record.Calls} 次，其中 DM {usage?.MeaningCalls ?? 0} 次，共 {record.Tokens} tokens。");
        return 0;
    }

    private static async Task<Frame> ExecuteFrame(AvlsApplication app, MindSession session, long id, int gap)
    {
        // 1. 先推进缺席的逻辑时间，再让角色观察。只有仍有效的个人记录可参与后续判断。
        if (gap > 0) await Advance(app, TimeSpan.FromHours(gap));
        long at = app.Now.Ticks;
        var cycle = await session.ThinkAsync();
        if (cycle.Status is not ("Committed" or "Idle"))
        {
            Console.Error.WriteLine($"未提交，服务状态 {cycle.Status}。未替换角色或补发。");
            throw new InvalidDataException("角色或解释未完成。");
        }
        var director = app.Client("director");
        var submitted = Read<Review>(director, "lc.dm.inspect");
        await Advance(app, TimeSpan.Zero);
        var started = await session.ReconcileAsync();

        // 2. 短动作尽快核对，长动作逐步放宽观察间隔，真实结算仍由预测器精确切段。
        var settled = started;
        if (started.Stage is "Running" or "Accepted" or "Waiting")
        {
            for (int watch = 0; watch < 16 && settled.Stage is "Running" or "Accepted" or "Waiting"; watch++)
            {
                await Advance(app, TimeSpan.FromSeconds(Math.Min(60, 5 << watch)));
                settled = await session.ReconcileAsync();
            }
        }
        else
        {
            await Advance(app, cycle.Status == "Idle" || submitted.Stage == "Wait" ?
                TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(15));
            settled = await session.ReconcileAsync();
        }
        return new(at, cycle, submitted, started, settled,
            Read<WorldView>(director, "world.inspect"), Read<Accounts>(director, "commerce.audit"),
            Read<Vitals>(director, "body.check"), Read<MessageReceipt>(app.Client("inbox"), "im.receipt", new { id }), gap);
    }

    private static async Task WriteNew<T>(string output, T record, JsonSerializerOptions? options = null)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(record, options ?? Json);
        if (record is Record && bytes.Length > RecordLimit(output) || record is LifeEvidence && bytes.Length > LifeLimit ||
            record is GroupEvidence && bytes.Length > CommunityLimit)
            throw new InvalidDataException("记录超过离线回放允许的档案大小。");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        await using var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await file.WriteAsync(bytes);
    }

    private static int Error(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }
}
