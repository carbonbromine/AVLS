// ============================================================================
// 模块分层：Sample - MindLab（Avls.MindLab）
// 文件职责：按同一时间线核对多人的独立对话和共享资源。续跑必须先从空应用重演完整前缀。
// ============================================================================

using System.Text.Json;
using System.Text.Json.Serialization;
using Avls.Framework;
using Avls.Life.Agent;
using Avls.Life.Body;
using Avls.Life.Commerce;
using Avls.Life.Conductor;
using Avls.Life.Mind;
using Avls.Life.Projects;
using Avls.Life.Transit;
using Avls.Life.World;
using Avls.Life.Society;

namespace Avls.MindLab;

internal static partial class Program
{
    private const int CommunityLimit = 24 * 1024 * 1024;
    private sealed record PrivateResult(string Member, Dialogue Agent, Accounts Wallet, WorldView World,
        HabitatView Habitat, BodyView Body, Vitals Vitals, PersonalJournal Journal, TransitView Transit, ProjectView? Projects,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Contact[]? Contacts = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Opinion[]? Opinions = null);
    private sealed record GroupPart(CommunityRun Run, CommonsView Commons, EmployerView Employer, PrivateResult[] People,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] EncounterView? Encounters = null);
    private sealed record GroupEvidence(int Protocol, string Source, Community Settings, int Minutes, GroupPart[] Parts,
        ServiceUsage Role, ServiceUsage Meaning);

    private static readonly JsonSerializerOptions GroupJson = CreateGroupOptions();

    private static JsonSerializerOptions CreateGroupOptions()
    {
        var options = CreateRecordOptions();
        options.RespectNullableAnnotations = true;
        options.RespectRequiredConstructorParameters = true;
        options.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false));
        return options;
    }

    private static async Task<JsonElement> Document(string file, int limit)
    {
        var info = new FileInfo(file);
        if (!info.Exists || info.Length > limit) throw new InvalidDataException("记录缺失或过大。");
        var raw = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(file), GroupJson);
        if (!UniqueProfileFields(raw)) throw new InvalidDataException("记录中有重复字段。");
        return raw;
    }

    // 每位居民的角色与语义服务各自持有计量和暂存的原话。并发时不能从同一个累计计数相减。
    private sealed class ResidentChannel : IAsyncDisposable
    {
        internal string Name { get; }
        internal MindSession Session { get; }
        internal Tape Tape { get; }
        private readonly CapabilityClient _director;
        internal DeepSeekModel? Role { get; }
        internal DeepSeekModel? Dm { get; }

        internal ResidentChannel(AvlsApplication app, PluginScope scope, ReplayClock clock, string? token)
        {
            Name = scope.Name;
            _director = app.Client(scope.Member("director"));
            if (token is not null)
            {
                Role = new DeepSeekModel(token);
                Dm = new DeepSeekModel(token);
            }
            Tape = new(Role, Dm, reviewAll: false, policy: new(new(), false, true));
            Session = Tape.Open(app, clock, keepUnordered: true, scope: scope);
        }

        internal PrivateResult Snapshot()
        {
            T Select<T>(string query) => Read<T>(_director, query);
            var project = _director.Discover(Access.Query).Any(c => c.Name == "projects.audit")
                ? Select<ProjectView>("projects.audit") : null;
            bool social = _director.Discover(Access.Query).Any(c => c.Name == "social.contacts");
            return new(Name, Tape.End(), Select<Accounts>("commerce.audit"), Select<WorldView>("world.inspect"),
                Select<HabitatView>("world.habitat"), Select<BodyView>("body.physiology"), Select<Vitals>("body.check"),
                Select<PersonalJournal>("lc.mind.journal"), Select<TransitView>("transit.audit"), project,
                social ? Select<Contact[]>("social.contacts") : null,
                social ? Select<Opinion[]>("lc.mind.opinions") : null);
        }

        /// <summary>先停止会话，再关闭与它一一对应的服务。</summary>
        public async ValueTask DisposeAsync()
        {
            try { await Session.DisposeAsync(); }
            finally { Role?.Dispose(); Dm?.Dispose(); }
        }
    }

    private static ServiceUsage GroupUsage(IEnumerable<GroupPart> parts, string channel, string? member = null) =>
        parts.SelectMany(p => p.People).Where(m => member is null || m.Member == member)
            .SelectMany(m => m.Agent.Calls).Where(c => c.Channel == channel)
            .Aggregate(new ServiceUsage(), (sum, c) => sum.Add(c.Meter));


    private static async Task<int> RunCommunity(string[] args)
    {
        const string usage = "使用 --community --replay 档案 [--reverse]，或 --community --live --record 新文件 " +
            "[--batches 1..12] [--settings 配置 --minutes 1..1440 或 --resume 档案]。";
        string? replay = null, resume = null, setup = null, output = null;
        int batches = 6, minutes = 180;
        bool live = false, reverse = false;
        var flags = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i++)
        {
            if (!flags.Add(args[i])) return Error(usage);
            bool value = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal);
            switch (args[i])
            {
                case "--replay" when value: replay = args[++i]; break;
                case "--reverse": reverse = true; break;
                case "--resume" when value: resume = args[++i]; break;
                case "--settings" when value: setup = args[++i]; break;
                case "--record" when value: output = args[++i]; break;
                case "--live": live = true; break;
                case "--batches" when value && int.TryParse(args[++i], out batches): break;
                case "--minutes" when value && int.TryParse(args[++i], out minutes): break;
                default: return Error(usage);
            }
        }
        if (replay is not null ? flags.Any(f => f is not ("--replay" or "--reverse")) :
            !live || reverse || output is null || File.Exists(output) || Directory.Exists(output) ||
            resume is not null && (setup is not null || flags.Contains("--minutes")) ||
            minutes is < 1 or > 1440 || batches is < 1 or > 12) return Error(usage);

        JsonElement document = default;
        GroupEvidence? original = null;
        Community settings;
        if ((resume ?? replay) is { } file)
        {
            document = await Document(file, CommunityLimit);
            original = document.Deserialize<GroupEvidence>(GroupJson);
            if (original is not { Protocol: 16 or 17 or 18, Source: "DeepSeek", Minutes: >= 1 and <= 1440,
                Settings.People.Length: >= 2 and <= 8, Parts.Length: >= 1 and <= 96 } ||
                (original.Protocol == 18) != (original.Settings.Society is not null) ||
                original.Parts.Any(p => p is null || p.Run is null || p.People is null ||
                    p.People.Any(q => q?.Agent?.Calls is null || q.Agent.Calls.Any(c => c?.Meter is null))) ||
                live && (original.Parts.Length + batches > 96 || original.Parts[^1].Run.Stop == LifeStop.Horizon))
                return Error("共同运行的记录或接续范围不合法。");
            settings = original.Settings;
            minutes = original.Minutes;
        }
        else if (setup is not null)
        {
            settings = (await Document(setup, 256 * 1024)).Deserialize<Community>(GroupJson) ??
                throw new InvalidDataException("缺少环境。");
        }
        else
        {
            using var stream = typeof(Program).Assembly.GetManifestResourceStream("commons.json") ??
                throw new InvalidDataException("缺少内置环境。");
            settings = JsonSerializer.Deserialize<Community>(stream, GroupJson) ?? throw new InvalidDataException("配置为空。");
        }

        AvlsApplication application;
        // 新实验保留数字中间的冒号。重演和接续沿用原来的拆句约定，不能在中途换掉解释者输入。
        int protocol = original?.Protocol ?? (settings.Society is null ? 17 : 18);
        try { application = LifeAssembly.BuildCommunity(settings, reverse: reverse, legacyBodySeparator: protocol == 16); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or OverflowException)
        {
            return Error("共享世界的装配、初始条件或授权不合规。");
        }
        await using var app = application;
        await app.StartAsync();
        await LifeAssembly.OrientCommunityAsync(app);
        var target = app.Now + TimeSpan.FromMinutes(minutes);
        var observer = app.Client("observer");
        var clock = new ReplayClock();
        List<GroupPart> parts = [];
        GroupEvidence RecordGroup() => new(protocol, "DeepSeek", settings, minutes, [.. parts],
            GroupUsage(parts, "role"), GroupUsage(parts, "dm"));

        async Task<int> Segment(int count, string? token)
        {
            int begin = parts.Count;
            var channels = new List<ResidentChannel>();
            try
            {
                foreach (var scope in app.ModelScopes) channels.Add(new(app, scope, clock, token));
                var names = channels.Select(c => c.Name).ToArray();
                for (int i = begin; i < begin + count; i++)
                {
                    if (token is null && i > 0 && i % 12 == 0) clock.EndSegment();
                    var expected = token is null ? original!.Parts[i] : null;
                    if (expected is not null && !names.SequenceEqual(expected.People.Select(r => r.Member)))
                        return Error("记录中的居民不符。");
                    for (int j = 0; j < channels.Count; j++) channels[j].Tape.Begin(expected?.People[j].Agent);
                    var run = await MindSession.RunTogetherAsync(channels.Select(c => c.Session), target, 1);
                    if (run.Stop is not (LifeStop.TurnLimit or LifeStop.Horizon) || run.Batches != 1)
                    {
                        Console.Error.WriteLine($"第 {i + 1} 批未完成，停止于 {run.Now}，原因 {run.Stop} {run.Detail}。");
                        if (token is not null)
                        {
                            foreach (var c in channels)
                            {
                                Console.Error.WriteLine($"居民 {c.Name} 本段实际用量");
                                ShowIncomplete(c.Role!, c.Dm!, c.Tape);
                            }
                            // 同批已经提交的个人决定不会被伪装成整批成功。只另存之前的完整前缀。
                            if (parts.Count > begin)
                            {
                                await WriteNew(output! + ".prefix.json", RecordGroup(), GroupJson);
                                Console.Error.WriteLine($"另存至第 {parts.Count} 个完整批次。");
                            }
                        }
                        return 1;
                    }
                    var part = new GroupPart(run, Read<CommonsView>(observer, "commons.audit"),
                        Read<EmployerView>(observer, "employer.audit"), channels.Select(c => c.Snapshot()).ToArray(),
                        settings.Society is null ? null : Read<EncounterView>(observer, "encounters.audit"));
                    if (expected is not null && !JsonElement.DeepEquals(document.GetProperty("Parts")[i],
                        JsonSerializer.SerializeToElement(part, GroupJson)))
                        return Error($"第 {i + 1} 批的表态、核对或状态发生变化，不能复用。");
                    parts.Add(part);
                    if (token is not null)
                    {
                        Console.WriteLine($"第 {i + 1} 批至 {run.Now:c}，决定 {run.Turns}，雇主余额 {part.Employer.Cash} 分。");
                        foreach (var x in run.Events.Where(e => e.Event.Decision is not null))
                            Console.WriteLine($"  {x.Member} 于 {x.Event.At:c} 表态，受理阶段 {x.Event.Latest.Stage}。");
                    }
                    if (run.Stop == LifeStop.Horizon) break;
                }
                if (token is not null && channels.Any(c => GroupUsage(parts.Skip(begin), "role", c.Name) != c.Role!.Usage ||
                    GroupUsage(parts.Skip(begin), "dm", c.Name) != c.Dm!.Usage))
                    return Error("角色或解释通道计量不一致。");
                return 0;
            }
            finally
            {
                foreach (var c in channels) await c.DisposeAsync();
            }
        }

        if (original is not null)
        {
            if (await Segment(original.Parts.Length, null) != 0 ||
                !JsonElement.DeepEquals(document, JsonSerializer.SerializeToElement(RecordGroup(), GroupJson)))
                return Error("多人的输入、原话、交接、计量或公共快照与原档不符。");
            clock.EndSegment();
            Console.WriteLine($"完整核对前缀 {parts.Count} 批。");
        }
        if (live)
        {
            string? token = Environment.GetEnvironmentVariable("DEEPSEEK_API_KEY");
            if (string.IsNullOrWhiteSpace(token) || token.Any(char.IsWhiteSpace))
                return Error("未设置有效的进程级 DEEPSEEK_API_KEY。");
            if (await Segment(batches, token) != 0) return 1;
            await WriteNew(output!, RecordGroup(), GroupJson);
        }
        var total = RecordGroup();
        Console.WriteLine($"共同世界 {settings.People.Length} 人，{parts.Count} 批，共 {parts.Sum(x => x.Run.Turns)} 次决定。");
        ShowMeter("角色", total.Role);
        ShowMeter("解释", total.Meaning);
        return 0;
    }
}
