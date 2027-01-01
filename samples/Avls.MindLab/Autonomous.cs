// ============================================================================
// 模块分层：Sample - MindLab（Avls.MindLab）
// 文件职责：运行带外部排期的自主生活片段，记录并从零重演认知时刻、工具对话、交接与业务结果。
// ============================================================================

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Avls.Life.Agent;
using Avls.Life.Body;
using Avls.Life.Commerce;
using Avls.Life.Conductor;
using Avls.Life.Dm;
using Avls.Life.Messenger;
using Avls.Life.Mind;
using Avls.MindLab.Archive;
using Avls.Life.Projects;
using Avls.Life.World;
using Avls.Life.Transit;

namespace Avls.MindLab;

internal static partial class Program
{
    private const int LifeLimit = 4_000_000;

    // 一个复合机会常要经过建议、另行确认、途中复核和重新接回。扩展总回合上限，不扩张单次模型预算。
    private static int LifeRounds(int protocol) => protocol < 3 ? 12 : protocol < 7 ? 24 : 48;

    // 每段包含一个决定及之后的实际交接，终点可能是另一次思考前，也可能是用户给定的时间上界。
    private sealed record LifePart(LifeRun Run, Dialogue? Agent, WorldView World, Accounts Economy,
        Vitals Body, MessageReceipt Message,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MindMoment? Moment = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PurposeMoment? Purpose = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ValueMoment? Valuation = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PlanRevision? Revision = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ResumptionView? Resumption = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PortfolioView? Portfolio = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProjectView? Projects = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ReflectionView? Reflection = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IdentityView? Identity = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ValueDevelopment? Values = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PersonalJournal? Journal = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] HabitatView? Habitat = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BodyView? Physiology = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TransitView? Transit = null);
    // 离开后可能直到时限仍在睡。这样的尾段只有现实变化，没有决定、对话或新的一轮。
    private sealed record SilentEnd(LifeRun Run, WorldView World, HabitatView Habitat, Vitals Body,
        BodyView Physiology, MessageReceipt Message, Accounts Economy, ProjectView Projects,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TransitView? Transit = null);
    private sealed record Intermission(int After, int Hours);
    private sealed record Conditions(int DryMinutes, int AwakeMinutes, long DeliveryTicks);
    private sealed record LifeEvidence(int Protocol, string Source, int Minutes, int Rounds,
        TimeSpan Start, TimeSpan Delivery, LifePart[] Parts, ServiceUsage Role, ServiceUsage Meaning,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RecordedProfile? Profile = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Intermission? Away = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Job[]? Jobs = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Conditions? Initial = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProjectSpec[]? Projects = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Intermission[]? MoreAway = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MindProfile? Perception = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Thinking = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Persona = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LivingEnvironment? Environment = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SilentEnd? End = null);

    // 同名成员后写覆盖会让原文件与真正生效的倾向不一致。嵌套的需要和关联也要检查。
    private static bool UniqueProfileFields(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array) return value.EnumerateArray().All(UniqueProfileFields);
        if (value.ValueKind != JsonValueKind.Object) return true;
        HashSet<string> names = new(StringComparer.Ordinal);
        return value.EnumerateObject().All(p => names.Add(p.Name) && UniqueProfileFields(p.Value));
    }

    // 只在整段已核验之后给受信运行者显示。把窗口当时的认识和段末实际保留分别标在各自时刻，
    // 避免把忘记说成失去、把预计的顺序说成已经做完。该输出绝不进入角色历史或独立解释请求。
    private static void ShowCompetition(PortfolioView view)
    {
        if (view.Last is not { Ranked.Length: > 0 } frame) return;
        string Phrase(long key) => frame.Ranked.Single(t => t.Work.OperationKey == key).Work.Phrase;
        string Order(TentativeStep[] steps) => steps.Length == 0 ? "无可排入的事项" :
            string.Join(" → ", steps.Select(s => Phrase(s.OperationKey)));
        Console.WriteLine($"  {TimeSpan.FromTicks(frame.At):c}  选择前保留 {frame.Ranked.Length} 项，" +
            $"想起 {frame.Ranked.Count(t => t.Recalled)} 项，看清 {frame.Visible.Length} 项。");
        foreach (var t in frame.Ranked)
        {
            string visibility = frame.Visible.Contains(t.Work.OperationKey) ? "可见" :
                t.Recalled ? "想起但未看清" : t.Dormant ? "未想起" : "未入选";
            string cue = t.Cue switch
            {
                "Schedule" => "组合提醒", "Due" => "到期提醒", "Need" => "需要唤回",
                "Recall" => "主动回顾", "Confirm" => "待确认", _ => ""
            };
            Console.WriteLine($"    {t.Work.Phrase}  记忆 {t.Strength}  牵引 {t.Pressure}  优先分 {t.Priority}  " +
                $"最晚接回 {TimeSpan.FromTicks(t.Work.LatestStart):c}  {visibility}" + (cue == "" ? "" : "  " + cue));
        }
        if (frame.Visible.Length == 0) return;
        Console.WriteLine($"    预计顺序  {Order(frame.Order)}");
        if (frame.Missed.Length != 0) Console.WriteLine("    未排入  " + string.Join("、", frame.Missed.Select(Phrase)));
        if (frame.AfterCurrent is { } later && !later.Select(s => s.OperationKey).SequenceEqual(frame.Order.Select(s => s.OperationKey)))
            Console.WriteLine($"    若先做完手头的事  {Order(later)}");
        if (frame.ReviewAt is { } at) Console.WriteLine($"    预计组合复核  {TimeSpan.FromTicks(at):c}");
    }

    private static async Task<int> RunLife(string[] args)
    {
        // 业务契约不引入档案专用的序列化标记。只在导出时省略未启用的新字段，
        // 原有空字段仍逐项比较，不能以“兼容”为由忽略历史证据。
        var resolver = EvidenceResolver();
        resolver.Modifiers.Add(type =>
        {
            if (type.Type != typeof(ActionPulse) && type.Type != typeof(WatchMoment) &&
                type.Type != typeof(Opportunity) && type.Type != typeof(ActionValue)) return;
            foreach (var field in type.Properties.Where(p => p.Name is "FinishBy" or "SessionVersion" or "Pause" or "Reversals" or "BudgetedDelta" or "Progress"))
                field.ShouldSerialize = (_, value) => value is not null;
            // 第十一版只记录观察和真实参与。旧版分数没有在这条路径上计算，不写占位数字。
            if (type.Type == typeof(WatchMoment))
                foreach (var field in type.Properties.Where(p => p.Name is "Current" or "Best" or "Friction" or "Margin" or "PreferSwitch"))
                    field.ShouldSerialize = (item, _) => ((WatchMoment)item).Progress is null;
        });
        var options = new JsonSerializerOptions(Json)
        {
            TypeInfoResolver = resolver,
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true,
            Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
        };
        bool live = false, thinking = false, baseline = false, motivation = false, planning = false, valuationOnly = false, adaptiveOnly = false;
        bool recorded = false, singleOnly = false, portfolioOnly = false, reflectionOnly = false, identityOnly = false;
        string? projectsFile = null, persona = null, environmentFile = null;
        bool subjectiveOnly = false, habitatOnly = false, marketOnly = false;
        Conditions? initial = null;
        List<Intermission> absences = [];
        int rounds = 10, minutes = 25;
        string? output = null, history = null, profileFile = null, jobsFile = null;
        LifeEvidence? expected = null;
        JsonElement originalDocument = default;
        string? replay = args is ["--replay", var path] ? path : null;
        string? resume = null;
        HashSet<string> supplied = new(StringComparer.Ordinal);
        if (replay is null)
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (!supplied.Add(args[i]) && args[i] != "--away") return Error("自主运行选项不能重复。");
                if (args[i] is "--from-history" or "--record" or "--profile" or "--resume" or "--jobs" or "--projects" or "--persona" or "--environment" &&
                    (i + 1 == args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal)))
                    return Error("自主运行选项缺少文件名。");
                switch (args[i])
                {
                    case "--resume": resume = args[++i]; break;
                    case "--live": live = true; break;
                    case "--thinking": thinking = true; break;
                    case "--market": marketOnly = true; break;
                    case "--habitat": habitatOnly = true; break;
                    case "--subjective": subjectiveOnly = true; break;
                    case "--environment": environmentFile = args[++i]; break;
                    case "--recorded": recorded = true; break;
                    case "--baseline": baseline = true; break;
                    case "--motivation": motivation = true; break;
                    case "--planning": planning = true; break;
                    case "--valuation": valuationOnly = true; break;
                    case "--adaptive": adaptiveOnly = true; break;
                    case "--resumable": singleOnly = true; break;
                    case "--portfolio": portfolioOnly = true; break;
                    case "--reflection": reflectionOnly = true; break;
                    case "--identity": identityOnly = true; break;
                    case "--persona": persona = args[++i]; break;
                    case "--projects": projectsFile = args[++i]; break;
                    case "--start" when i + 3 < args.Length && int.TryParse(args[++i], out int dry) &&
                        int.TryParse(args[++i], out int awake) && int.TryParse(args[++i], out int seconds):
                        initial = new(dry, awake, seconds * TimeSpan.TicksPerSecond);
                        break;
                    case "--jobs": jobsFile = args[++i]; break;
                    case "--away" when i + 2 < args.Length && int.TryParse(args[++i], out int after) &&
                        int.TryParse(args[++i], out int hours): absences.Add(new(after, hours)); break;
                    case "--profile": profileFile = args[++i]; break;
                    case "--from-history" when i + 1 < args.Length: history = args[++i]; break;
                    case "--rounds" when i + 1 < args.Length && int.TryParse(args[++i], out rounds): break;
                    case "--minutes" when i + 1 < args.Length && int.TryParse(args[++i], out minutes): break;
                    case "--record" when i + 1 < args.Length: output = args[++i]; break;
                    default: return Error("使用 --life [--live [--thinking] 或 --from-history 旧档] [--environment 环境表 或 --market 或 --habitat 或 --subjective 或 --recorded 或 --baseline 或 --motivation 或 --planning 或 --valuation 或 --adaptive 或 --resumable 或 --portfolio 或 --reflection 或 --identity] [--persona 初始人设] [--projects 项目表] [--start 口渴分钟 清醒分钟 来信延迟秒] [--profile 配置] [--jobs 职位表] [--away 离开前累计轮数 小时] [--rounds 1..12] [--minutes 1..1440，旧版至多 180] [--record 新文件] 或 --life [--live] --resume 文件 --rounds 新增轮数 --record 新文件，或 --life --replay 文件。");
                }
            }
        }
        if (rounds is < 1 or > 12)
            return Error("自主运行轮数不合法。每次新增一至十二轮。");
        if (resume is not null && (output is null || supplied.Any(s =>
            s is not ("--resume" or "--record" or "--rounds" or "--live" or "--away"))))
            return Error("续跑继承原时间范围、离开安排与角色配置，必须另存新文件。");
        if ((replay ?? resume) is { } file)
        {
            // 回放不接受额外选项。重建期间不安装在线模型，不从文件填充插件状态或直接执行记录中的决定。
            var info = new FileInfo(file);
            if (!info.Exists || info.Length > LifeLimit) return Error("自主运行记录缺失或过大。");
            try
            {
                // 保留原始字段集合。只比较反序列化后的两个对象会掩盖重复字段和丢失的默认值。
                originalDocument = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(file), options);
                if (!UniqueProfileFields(originalDocument)) return Error("自主运行记录包含重复字段。");
                expected = originalDocument.Deserialize<LifeEvidence>(options);
            }
            catch (JsonException ex) { return Error($"自主运行记录的结构无效，位置 {ex.LineNumber + 1} 行。"); }
            if (expected is not { Protocol: >= 1 and <= 15, Source: "Offline" or "DeepSeek" or "Archive", Parts.Length: >= 1 and <= 48 } ||
                expected.Rounds < expected.Parts.Length || expected.Rounds > LifeRounds(expected.Protocol) ||
                (expected.Protocol >= 11) != (expected.Perception?.During is not null) ||
                (expected.Protocol >= 11) != expected.Thinking.HasValue ||
                expected.Thinking == true && expected.Source != "DeepSeek" ||
                expected.Protocol < 11 && expected.Perception is not null ||
                expected.Profile?.During is not null ||
                (expected.Protocol is >= 2 and <= 10) != (expected.Profile is not null) ||
                (expected.Protocol is >= 3 and <= 10) != (expected.Profile?.Planning is not null) ||
                expected.Protocol < 5 && (expected.Protocol == 4) != (expected.Profile?.Criteria is not null) ||
                (expected.Protocol >= 4) != (expected.Jobs is not null) ||
                (expected.Protocol is >= 5 and <= 10) != (expected.Profile?.Engagement is not null) ||
                (expected.Protocol is >= 5 and <= 11) != (expected.Initial is not null) ||
                (expected.Protocol >= 12) != (expected.Environment is not null) ||
                (expected.Protocol >= 13) != (expected.Environment?.Economy is not null) ||
                (expected.Protocol >= 15) != (expected.Jobs?.Any(j => j?.Shift is not null) == true ||
                    expected.Environment?.Links?.Any(l => l?.Service is not null) == true) ||
                expected.End is not null && (expected.Protocol == 15) != (expected.End.Transit is not null) ||
                expected.End is not null && (expected.Protocol < 12 ||
                    (expected.Protocol >= 13) != (expected.End.Economy?.Market is not null) || expected.Rounds <= expected.Parts.Length ||
                    expected.End.Run is not { Stop: LifeStop.Horizon, Turns: 0 } ||
                    (expected.MoreAway?.LastOrDefault() ?? expected.Away)?.After != expected.Parts.Length) ||
                (expected.Protocol is >= 6 and <= 10) != (expected.Profile?.Engagement?.Resumption is not null) ||
                (expected.Protocol is >= 7 and <= 10) != (expected.Profile?.Engagement?.Resumption?.Portfolio is not null) ||
                (expected.Protocol is >= 8 and <= 10) != (expected.Profile?.Reflection is not null) ||
                (expected.Protocol is >= 9 and <= 10) != (expected.Profile?.Identity is not null) ||
                (expected.Protocol == 10) != (expected.Profile?.Formation is not null) ||
                expected.MoreAway is not null && (expected.Protocol < 9 || expected.Away is null ||
                    expected.MoreAway.Length is < 1 or > 46 || expected.MoreAway.Any(g => g is null || g.After >= expected.Parts.Length + (expected.End is null ? 0 : 1))) ||
                expected.Away?.After >= expected.Parts.Length + (expected.End is null ? 0 : 1) ||
                (expected.Protocol >= 7) != (expected.Projects is not null) ||
                expected.Protocol >= 2 && expected.Source == "Archive" ||
                expected.Parts.Any(p => p is null || (p.Agent is not null) != (expected.Source != "Offline") ||
                    (expected.Protocol is >= 7 and <= 10) != (p.Portfolio is not null) ||
                    (expected.Protocol >= 7) != (p.Projects is not null) ||
                    (expected.Protocol is >= 8 and <= 10) != (p.Reflection is not null) ||
                    (expected.Protocol is >= 9 and <= 10) != (p.Identity is not null) ||
                    (expected.Protocol == 10) != (p.Values is not null) ||
                    (expected.Protocol >= 11) != (p.Journal is not null) ||
                    (expected.Protocol >= 15) != (p.Transit is not null) ||
                    (expected.Protocol >= 13) != (p.Economy?.Market is not null) ||
                    (expected.Protocol >= 12) != (p.Habitat is not null) ||
                    (expected.Protocol >= 12) != (p.Physiology is not null) ||
                    expected.Protocol < 5 && ((p.Moment is not null) != (expected.Protocol >= 2) ||
                    (p.Purpose is not null) != (expected.Protocol >= 3) ||
                    (p.Valuation is not null) != (expected.Protocol == 4))))
                return Error("自主运行协议、来源或分段无效。");
            persona = expected.Persona;
            thinking = expected.Thinking == true;
            subjectiveOnly = expected.Protocol == 11;
            recorded = expected.Protocol == 10;
            baseline = expected.Protocol == 1;
            motivation = expected.Protocol == 2;
            planning = expected.Protocol == 3;
            valuationOnly = expected.Protocol == 4;
            adaptiveOnly = expected.Protocol == 5;
            singleOnly = expected.Protocol == 6;
            portfolioOnly = expected.Protocol == 7;
            reflectionOnly = expected.Protocol == 8;
            identityOnly = expected.Protocol == 9;
            initial = expected.Initial;
            // 允许第九版起在已核验的前缀之后安排离开，不得倒改过去。重建前缀时不应用新增的间隔。
            if (absences.Count > 0 && (expected.Protocol < 9 || absences.Any(g => g.After < expected.Parts.Length)))
                return Error("续跑继承原离开安排。第九版起只能追加尚未发生的离开。");
            if (expected.MoreAway is not null) absences.InsertRange(0, expected.MoreAway);
            if (expected.Away is not null) absences.Insert(0, expected.Away);
            if (resume is not null && (expected.Protocol < 3 || expected.Source != (live ? "DeepSeek" : "Offline") ||
                expected.Rounds != expected.Parts.Length || expected.Rounds + rounds > LifeRounds(expected.Protocol) ||
                expected.Parts[^1].Run is not { Stop: LifeStop.TurnLimit, Next.Mode: DriveMode.Mind or DriveMode.Reconsider }))
                return Error("续跑只接收同来源、达到轮数上限的第三至第十五版记录。第七至十五版累计最多四十八轮，旧版最多二十四轮。");
            rounds = expected.Rounds + (resume is null ? 0 : rounds);
            minutes = expected.Minutes;
        }
        if (live && history is not null) return Error("--live 与 --from-history 不能同时使用。");
        bool previous = baseline || motivation || planning || valuationOnly || adaptiveOnly || singleOnly ||
            portfolioOnly || reflectionOnly || identityOnly || history is not null;
        if (recorded && previous) return Error("--recorded 不能与其他历史模式同时使用。");
        bool subjective = !recorded && !previous;
        bool living = subjective && !subjectiveOnly;
        int maxMinutes = living ? 1440 : 180;
        if (minutes < 1 || minutes > maxMinutes)
            return Error($"自主运行时长或轮数不合法。时长可选 1 至 {maxMinutes} 分钟，轮数可选 1 至 12。");
        if (subjectiveOnly && !subjective || environmentFile is not null && !living ||
            (habitatOnly || marketOnly) && (!living || environmentFile is not null) || habitatOnly && marketOnly)
            return Error("--environment 只用于第十二至十五版，--market、--habitat 或 --subjective 不能与其他模式混用。");
        if (living && initial is not null) return Error("第十二版起请用 --environment 配置初始身体和来信，--start 仅用于旧版。");
        LivingEnvironment? environment = living ? expected?.Environment ??
            (habitatOnly ? LivingEnvironment.Default : marketOnly ? LivingEnvironment.MarketTown : LivingEnvironment.District) : null;
        if (environmentFile is not null)
        {
            var info = new FileInfo(environmentFile);
            if (!info.Exists || info.Length > 65_536) return Error("环境表缺失或过大。");
            try
            {
                var document = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(environmentFile), options);
                if (!UniqueProfileFields(document)) return Error("环境表含重复字段。");
                environment = document.Deserialize<LivingEnvironment>(options);
                if (environment is null) return Error("环境表不能为空。");
            }
            catch (JsonException) { return Error("环境表的 JSON 结构或字段无效。"); }
        }
        if (persona is not null && (!subjective || string.IsNullOrWhiteSpace(persona) || persona.Length > 240 ||
            persona.Trim() != persona || persona.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029')))
            return Error("--persona 只用于当前协议，需要不超过 240 字的单行人设。");
        if (motivation && (baseline || history is not null))
            return Error("--motivation 不能与 --baseline 或 --from-history 同时使用。");
        if (planning && (baseline || motivation || history is not null))
            return Error("--planning 不能与其他历史模式同时使用。");
        if (identityOnly && (baseline || motivation || planning || valuationOnly || adaptiveOnly || singleOnly ||
            portfolioOnly || reflectionOnly || history is not null)) return Error("--identity 不能与其他历史模式同时使用。");
        if (reflectionOnly && (baseline || motivation || planning || valuationOnly || adaptiveOnly || singleOnly ||
            portfolioOnly || history is not null)) return Error("--reflection 不能与其他历史模式同时使用。");
        if (portfolioOnly && (baseline || motivation || planning || valuationOnly || adaptiveOnly || singleOnly || history is not null))
            return Error("--portfolio 不能与其他历史模式同时使用。");
        if (singleOnly && (baseline || motivation || planning || valuationOnly || adaptiveOnly || history is not null))
            return Error("--resumable 不能与其他历史模式同时使用。");
        if (adaptiveOnly && (baseline || motivation || planning || valuationOnly || history is not null))
            return Error("--adaptive 不能与其他历史模式同时使用。");
        if (valuationOnly && (baseline || motivation || planning || history is not null))
            return Error("--valuation 不能与其他历史模式同时使用。");
        if (absences.Any(g => baseline || motivation || history is not null || g.After < 1 || g.After >= rounds ||
            g.Hours is < 1 or > 720) || absences.Zip(absences.Skip(1)).Any(p => p.First.After >= p.Second.After))
            return Error("--away 仅用于新版规划，需要在两轮之间依次离开 1 至 720 小时。");
        if (profileFile is not null && (baseline || history is not null))
            return Error("--profile 不能与 --baseline 或 --from-history 同时使用。");
        if (output is not null && (string.IsNullOrWhiteSpace(output) || Path.Exists(output)))
            return Error("新档案路径无效。请指定尚不存在的文件。");
        string? key = live ? Environment.GetEnvironmentVariable("DEEPSEEK_API_KEY") : null;
        if (live && string.IsNullOrWhiteSpace(key)) return Error("缺少进程级 DEEPSEEK_API_KEY，未调用在线模型。");

        // 旧对话只作为输入完全一致时可复用的语言响应。采用原样例的初始来信，不借用旧时刻或业务快照。
        if (thinking && (!subjective || replay is null && !live))
            return Error("原生思考仅用于当前协议的在线角色，解释方始终独立。");
        if (thinking && output is not null && !output.EndsWith(".local.json", StringComparison.Ordinal))
            return Error("私有续接数据只能存到被 Git 忽略的 .local.json 文件。");
        var policy = new HistoryPolicy(new(), thinking, StableTools: true);
        Record? prior = null;
        if (history is not null)
        {
            var info = new FileInfo(history);
            if (!info.Exists || info.Length > LifeLimit) return Error("旧对话记录缺失或过大。");
            prior = JsonSerializer.Deserialize<Record>(await File.ReadAllTextAsync(history), Json);
            if (prior is not { Services: { Protocol: 4, FullReview: false }, Frames.Length: >= 1 and <= 96 } ||
                prior.Services.Policy != policy || prior.Frames.Length < rounds ||
                prior.Frames.Any(f => f is null) || prior.Frames.Take(rounds).Any(f => f.GapHours != 0))
                return Error("只能使用连续、默认历史策略且调用完整的公开第四版记录。");
            CheckAgentUsage(prior);
        }
        bool archive = prior is not null || expected?.Source == "Archive";
        bool agents = live || archive || expected?.Source == "DeepSeek";
        ProjectSpec[]? projects = expected?.Projects;
        if (projectsFile is not null)
        {
            var info = new FileInfo(projectsFile);
            if (!info.Exists || info.Length > 65_536) return Error("个人项目表缺失或过大。");
            try
            {
                var document = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(projectsFile), options);
                if (!UniqueProfileFields(document)) return Error("个人项目表含有重复字段。");
                projects = document.Deserialize<ProjectSpec[]>(options);
                if (projects is null) return Error("个人项目表缺失。");
            }
            catch (JsonException) { return Error("个人项目表的 JSON 结构或字段无效。"); }
        }
        // 新运行只认感知配置。旧政策必须显式使用历史协议，不能因配置文件里多一个字段而切换主体。
        MindProfile? perception = expected?.Perception;
        RecordedProfile? profile = subjective || baseline || archive ? null :
            expected?.Profile ?? (motivation ? LifeAssembly.Disposition :
                planning ? LifeAssembly.PlanningOnly : valuationOnly ? LifeAssembly.Intentional :
                adaptiveOnly ? LifeAssembly.Adaptive : singleOnly ? LifeAssembly.Resumable :
                portfolioOnly ? LifeAssembly.Managing : reflectionOnly ? LifeAssembly.Reflective :
                identityOnly ? LifeAssembly.Evolving : LifeAssembly.Integrating);
        if (profileFile is not null)
        {
            var fileInfo = new FileInfo(profileFile);
            if (!fileInfo.Exists || fileInfo.Length > 65_536) return Error("角色倾向配置缺失或过大。");
            try
            {
                var document = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(profileFile), options);
                if (!UniqueProfileFields(document)) return Error("角色倾向配置包含重复字段。");
                if (subjective) perception = document.Deserialize<MindProfile>(options);
                else profile = document.Deserialize<RecordedProfile>(options);
            }
            catch (JsonException) { return Error("角色倾向配置的 JSON 结构或字段无效。"); }
            if (subjective)
            {
                if (perception is null) return Error("角色倾向配置缺失。");
                perception = perception with { During = perception.During ?? new() };
            }
            else if (profile is null || profile.During is not null) return Error("角色倾向配置缺失或混用协议。");
            if (motivation && profile?.Planning is not null) return Error("--motivation 不接受启用长期规划的配置。");
            if (!motivation && profile is { Planning: null }) profile = profile with { Planning = new() };
        }
        if (planning && profile?.Criteria is not null) return Error("--planning 不接受含计量条件的配置。");
        if ((planning || valuationOnly) && profile?.Engagement is not null ||
            valuationOnly && profile?.Criteria is null) return Error("角色配置与选定的历史模式不一致。");
        bool adaptive = subjective || profile?.Engagement is not null;
        bool resumable = profile?.Engagement?.Resumption is not null;
        bool managing = profile?.Engagement?.Resumption?.Portfolio is not null;
        bool reflecting = profile?.Reflection is not null;
        bool evolving = profile?.Identity is not null;
        bool forming = profile?.Formation is not null;
        if (forming && !evolving) return Error("第十版自主运行需要自我认识配置。");
        if (identityOnly && (!evolving || forming)) return Error("--identity 只接受第九版自我认识配置。");
        if (evolving && !reflecting) return Error("第九版及之后自主运行需要反思配置。");
        if (!subjective && !evolving && absences.Count > 1) return Error("第九版之前的离开选项不能重复。");
        if (reflectionOnly && (!reflecting || evolving)) return Error("--reflection 只接受第八版反思配置。");
        if (reflecting && !managing) return Error("第八版及之后自主运行需要多项未完事务配置。");
        if (portfolioOnly && (!managing || reflecting)) return Error("--portfolio 只接受第七版未完事务配置。");
        if (singleOnly && (!resumable || managing)) return Error("--resumable 只接受第六版单项配置。");
        if (projects is not null && !subjective && !managing) return Error("--projects 仅用于第七版及之后的未完成事务管理。");
        if (managing || subjective)
            projects ??= environment?.Economy is null ? LifeAssembly.DefaultProjects : LifeAssembly.PersonalProjects;
        if (adaptiveOnly && (!adaptive || resumable)) return Error("--adaptive 只接受第五版在办感知配置。");
        if (adaptive && !living) initial ??= new(55, 30, 371234567);
        if (initial is not null && (!adaptive || initial.DryMinutes is < 0 or > 90 ||
            initial.AwakeMinutes is < 0 or >= 240 || initial.DeliveryTicks is < 0 or > 180 * TimeSpan.TicksPerMinute))
            return Error("--start 仅用于在办感知，初始口渴为 0 至 90 分钟，清醒为 0 至 239 分钟，来信为 0 至 10800 秒。");
        bool district = living && expected is null && environmentFile is null && !habitatOnly && !marketOnly;
        Job[]? jobs = !adaptive && profile?.Criteria is null ? null :
            expected?.Jobs ?? (district ? LivingEnvironment.DistrictJobs : LifeAssembly.DefaultJobs);
        if (jobsFile is not null)
        {
            if (jobs is null) return Error("--jobs 仅用于含计量条件或在办感知的自主运行。");
            var info = new FileInfo(jobsFile);
            if (!info.Exists || info.Length > 65_536) return Error("职位表缺失或过大。");
            try
            {
                var document = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(jobsFile), options);
                if (!UniqueProfileFields(document)) return Error("职位表包含重复字段。");
                jobs = document.Deserialize<Job[]>(options);
                if (jobs is null) return Error("职位表缺失。");
            }
            catch (JsonException) { return Error("职位表的 JSON 结构或字段无效。"); }
        }
        if (marketOnly && jobs?.Any(j => j?.Shift is not null) == true)
            return Error("--market 是旧版集市环境，不能装配到岗班次。");
        if (profile is { Needs: not { Length: > 0 } }) return Error("新版自主运行需要至少一项个人需要。");
        Avls.Framework.AvlsApplication application;
        try
        {
            if (subjective) perception ??= environment is null ? LifeAssembly.Person(projects) :
                LifeAssembly.Resident(environment, projects, jobs);
            if (!subjective && projectsFile is not null && profileFile is null) profile = LifeAssembly.ForProjects(projects!) with
                { Reflection = profile?.Reflection, Identity = profile?.Identity, Formation = profile?.Formation };
            // 纠错反馈也属于本版的模型输入。旧档沿用原文，不能放松请求一致性校验来迁移。
            application = LifeAssembly.Build(initial?.DryMinutes ?? 55, initial?.AwakeMinutes ?? 30,
                semantic: agents, profile: perception ?? profile ?? RecordedProfile.Baseline, jobs: jobs, projects: projects,
                prompts: evolving ? MindPrompts.ExplicitPlanFields : null, persona: persona, environment: environment,
                combinedDesk: expected?.Protocol == 13, legacyBodySeparator: true);
        }
        catch (ArgumentException ex) when (ex.ParamName == "items") { return Error("个人项目表参数无效。"); }
        catch (ArgumentException ex) when (ex.ParamName == "jobs") { return Error("职位表参数无效。"); }
        catch (ArgumentException ex) when (ex.ParamName == "profile") { return Error("角色倾向与实际感知端口不匹配或参数无效。"); }
        catch (ArgumentException) when (living) { return Error("环境表中的地点、物品、交通、身体或经济参数无效。"); }
        await using var app = application;
        await app.StartAsync();
        await LifeAssembly.OrientAsync(app);
        var start = app.Now;
        var target = start + TimeSpan.FromMinutes(minutes);
        var delivery = archive ? start : start + (environment is null ? TimeSpan.FromTicks(initial?.DeliveryTicks ?? 371234567)
            : TimeSpan.FromSeconds(environment.DeliverySeconds));
        var inbox = app.Client("inbox");
        var director = app.Client("director");
        string letter = archive ? "下午一起去散步吗？方便时告诉我就好。" : "晚点我想去河边散步。你有空吗？";
        var sent = await inbox.ScheduleAsync("im.deliver", delivery, new { text = letter });
        if (sent.Status != Avls.Framework.CallStatus.Accepted) return Error("未能登记模拟来信。");

        var probe = new Probe();
        var replayClock = expected is null ? null : new ReplayClock();
        var parts = new List<LifePart>();
        SilentEnd? silent = null;
        bool timed = jobs?.Any(j => j.Shift is not null) == true || environment?.Links.Any(l => l.Service is not null) == true;
        int protocol = timed ? 15 : environment?.Economy is not null ? expected?.Protocol ?? 14 : living ? 12 : subjective ? 11 : forming ? 10 : evolving ? 9 : reflecting ? 8 : managing ? 7 : resumable ? 6 : adaptive ? 5 : profile is null ? 1 : profile.Planning is null ? 2 : profile.Criteria is null ? 3 : 4;
        ServiceUsage Count(string channel, int skip = 0) => parts.Skip(skip).SelectMany(x => x.Agent?.Calls ?? [])
            .Where(x => x.Channel == channel).Aggregate(new ServiceUsage(), (sum, x) => sum.Add(x.Meter));
        LifeEvidence RecordLife(int total)
        {
            var occurred = absences.Where(g => g.After < total).ToArray();
            return new(protocol, archive ? "Archive" : agents ? "DeepSeek" : "Offline",
                minutes, total, start, delivery, [.. parts], Count("role"), Count("dm"), profile,
                occurred.FirstOrDefault(), jobs, initial, projects, occurred.Length > 1 ? occurred[1..] : null, perception,
                subjective ? thinking : null, persona, environment, silent);
        }

        // 复原和新增共用调度过程。只更换模型通道，不替换应用、服务时钟、认知历史或离线探针。
        async Task<int> Segment(int limit, bool restore, DeepSeekModel? role = null, DeepSeekModel? dm = null)
        {
            var tape = agents ? new Tape(role, dm, reviewAll: false, policy: policy) : null;
            await using var session = tape?.Open(app, replayClock, keepUnordered: timed) ?? new MindSession(app, probe, serviceClock: replayClock);
            for (int i = parts.Count; i < limit; i++)
            {
                // 历史段不调用外部服务。按一次运行的最大轮数分隔已消费的离线窗口，避免从第 25 轮起
                // 连续回放触发真实分钟限流。切换到新增段以后偏移固定，服务请求仍按单调时钟计量。
                if (restore && i > 0 && i % 12 == 0) replayClock!.EndSegment();
                if (absences.SingleOrDefault(g => g.After == i) is { } gap)
                {
                    // 只在两次独立决定之间离开，禁止用离线推进跳过在办交接或制造某个结果。
                    if (parts[^1].Run is not { Stop: LifeStop.TurnLimit, Next.Mode: Avls.Life.Dm.DriveMode.Mind })
                        return Error("离开前必须已核对在办行动。");
                    var absence = TimeSpan.FromHours(gap.Hours);
                    var resume = app.Now + absence;
                    var moved = await app.AdvanceToAsync(resume);
                    if (moved.Status != Avls.Framework.CallStatus.Succeeded || app.Now != resume)
                        return Error("离开期间未能推进到预定时刻。");
                    target += absence;
                    // 只请求驱动找到可决定的时刻，预算为零，无法触发任何模型调用。
                    if (living)
                    {
                        var ready = await session.RunUntilAsync(target, maxTurns: 0);
                        if (ready is { Stop: LifeStop.Horizon, Turns: 0 })
                        {
                            silent = new(ready, Read<WorldView>(director, "world.inspect"),
                                Read<HabitatView>(director, "world.habitat"), Read<Vitals>(director, "body.check"),
                                Read<BodyView>(director, "body.physiology"),
                                Read<MessageReceipt>(inbox, "im.receipt", new { id = 1L }),
                                Read<Accounts>(director, "commerce.audit"), Read<ProjectView>(director, "projects.audit"),
                                timed ? Read<TransitView>(director, "transit.audit") : null);
                            break;
                        }
                        if (ready.Stop != LifeStop.TurnLimit) return Error("离开后无法确认可思考时刻。");
                    }
                }
                if (restore && i >= expected!.Parts.Length) return Error("缺少后续自主运行记录。");
                tape?.Begin(restore ? expected!.Parts[i].Agent : prior?.Frames[i].Agent);
                var run = await session.RunUntilAsync(target, maxTurns: 1);
                if (run.Stop is not (LifeStop.TurnLimit or LifeStop.Horizon) || run.Turns != 1)
                {
                    if (role is not null) ShowIncomplete(role, dm!, tape);
                    return Error($"自主运行第 {i + 1} 轮停于 {run.Now}，原因 {run.Stop} {run.Detail}。" +
                        (tape?.InputMismatch == true ? "重建的语言请求与原档不一致，不能复用旧回答。" :
                            "没有替换角色、补发或保存不完整记录。"));
                }
                // 业务视图只在运行段结束后用于验收，驱动、扮演者和解释者都不会收到这些数据。
                // 受信诊断只存最近一次真正开窗的快照，不能拿行动结束后的情绪替换当时做决定的心境。
                var opened = run.Events.Single(e => e.Decision is not null);
                bool busy = opened.Cause == "Reconsider";
                var moment = busy || !subjective && profile is null ? null : Read<MindDynamics>(director, "lc.mind.dynamics").Last;
                var purpose = busy || profile?.Planning is null ? null : Read<MindPurpose>(director, "lc.mind.purpose").Last;
                var valuation = busy || profile?.Criteria is null ? null : Read<ValueMoment>(director, "lc.mind.valuation");
                if (busy && (!adaptive || parts.LastOrDefault()?.Run.Events.LastOrDefault()?.Watch is not { } watch ||
                    watch.Turn != opened.Decision!.Turn || watch.At != opened.At.Ticks ||
                    opened.Latest.Stage is not ("Continued" or "Stopped" or "Paused") ||
                    opened.Latest.Stage == "Paused" && (subjective ? watch.Progress?.LatestStart is null : !resumable || watch.Pause is null)))
                    return Error("复核表态没有对应的在办观察。");
                if (!busy && (subjective || profile is not null) && (moment is null || moment.Turn != opened.Decision!.Turn || moment.At != opened.At.Ticks))
                    return Error("本次注意和决定的时刻或轮号不符。");
                if (!busy && profile?.Planning is not null && (purpose is null || purpose.Turn != moment!.Turn || purpose.At != moment.At))
                    return Error("本次目标和决定的时刻或轮号不符。");
                if (valuation is not null && (valuation.Turn != moment!.Turn || valuation.At != moment.At))
                    return Error("本人收益和目标判断没有对应这次开窗。");
                var reflection = reflecting ? Read<ReflectionView>(director, "lc.mind.reflection") : null;
                if (reflecting && (reflection?.Last is not { } used || used.Turn != opened.Decision!.Turn ||
                    used.At != opened.At.Ticks || used.Watching != busy || reflection.At != run.Now.Ticks))
                    return Error("自我判断与本人实际使用的窗口或观察时刻不符。");
                var identity = evolving ? Read<IdentityView>(director, "lc.mind.identity") : null;
                if (evolving && (identity?.Last is not { } belief || belief.Turn != opened.Decision!.Turn ||
                    belief.At != opened.At.Ticks || belief.Watching != busy || identity.At != run.Now.Ticks))
                    return Error("自我认识与本人实际的取舍时刻不符。");
                var values = forming ? ValueDevelopment.Read(director) : null;
                if (forming && (values?.Last is not { } held || held.Turn != opened.Decision!.Turn ||
                    held.At != opened.At.Ticks || held.Watching != busy || values.At != run.Now.Ticks))
                    return Error("形成的原则和权衡没有对应的决定窗口。");
                var revision = !subjective && adaptive && !busy ? Read<PlanRevision>(director, "lc.mind.replanning") : null;
                parts.Add(new(run, tape?.End(), Read<WorldView>(director, "world.inspect"),
                    Read<Accounts>(director, "commerce.audit"), Read<Vitals>(director, "body.check"),
                    Read<MessageReceipt>(inbox, "im.receipt", new { id = 1L }), moment, purpose, valuation,
                    revision?.Turn == moment?.Turn ? revision : null,
                    resumable ? Read<ResumptionView>(director, "lc.mind.resumption") : null,
                    managing ? Read<PortfolioView>(director, "lc.mind.portfolio") : null,
                    managing || subjective ? Read<ProjectView>(director, "projects.audit") : null, reflection, identity, values,
                    subjective ? Read<PersonalJournal>(director, "lc.mind.journal") : null,
                    living ? Read<HabitatView>(director, "world.habitat") : null,
                    living ? Read<BodyView>(director, "body.physiology") : null,
                    timed ? Read<TransitView>(director, "transit.audit") : null));
                if (prior is not null)
                {
                    var original = prior.Frames[i];
                    if (JsonSerializer.Serialize(opened.Decision, Json) != JsonSerializer.Serialize(original.Cycle, Json) ||
                        opened.Latest != original.Submitted ||
                        JsonSerializer.Serialize(parts[^1].Agent, Json) != JsonSerializer.Serialize(original.Agent, Json))
                        return Error($"第 {i + 1} 轮的主观输入、解释、工具或提交证据无法复用。");
                }
                if (run.Stop == LifeStop.Horizon) break;
            }
            if (absences.Any(g => g.After < limit && parts.Count + (silent is null ? 0 : 1) <= g.After)) return Error("时限内没有到达预定离开和恢复的位置。");
            return 0;
        }

        // 必须从空实例重算原文件的每个字段和每笔交接。核对完成以前不建立在线通道。
        if (expected is not null)
        {
            if (await Segment(expected.Rounds, true) != 0) return 1;
            if (!JsonElement.DeepEquals(originalDocument, JsonSerializer.SerializeToElement(RecordLife(expected.Rounds), options)))
                return Error("自主运行的动因、决定、交接、计量或业务终态与记录不同。");
            replayClock!.EndSegment();
        }

        int restored = parts.Count;
        if (replay is null)
        {
            using var role = live ? new DeepSeekModel(key!) : null;
            using var dm = live ? new DeepSeekModel(key!) : null;
            if (await Segment(rounds, false, role, dm) != 0) return 1;
            if (live && (Count("role", restored) != role!.Usage || Count("dm", restored) != dm!.Usage))
                return Error("对话计量不一致。");
        }
        var actual = RecordLife(rounds);
        if (output is not null) await WriteNew(output, actual, options);

        Console.WriteLine($"自主运行 {actual.Source}，起点 {start}，外界来信 {delivery}，目标 {target}。");
        for (int i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            if (absences.SingleOrDefault(g => g.After == i) is { } gap) Console.WriteLine($"  离开 {gap.Hours} 个逻辑小时，重新判断现在的条件。");
            if (part.Habitat is { } habitat && part.Physiology is { } body)
            {
                var p = body.State;
                const long unit = TimeSpan.TicksPerMinute;
                Console.WriteLine($"  段末  {part.World.Here}  随身 {habitat.Grams} 克  水分 {p.Water / unit}  " +
                    $"能量 {p.Energy / unit}  睡眠压力 {p.Pressure / unit}  可用注意力 {body.Capacity.Points}");
            }
            if (part.Transit?.Latest is { } trip && (i == 0 || parts[i - 1].Transit?.Latest != trip))
                Console.WriteLine($"  行程  {trip.Origin} 至 {trip.Destination}  发车 {TimeSpan.FromTicks(trip.Departure):c}  " +
                    $"预计抵达 {TimeSpan.FromTicks(trip.Due):c}  {(trip.ArrivedAt is null ? "尚在车上" : "已到站")}");
            foreach (var row in part.Economy.Roster ?? [])
                if (row.Last is { } duty && (i == 0 || !parts[i - 1].Economy.Roster!.Contains(row)))
                    Console.WriteLine($"  到岗  {duty.Job}  {duty.Result}  有效投入 {TimeSpan.FromTicks(duty.Effective):c}  " +
                        $"截止 {TimeSpan.FromTicks(duty.FinishBy):c}");
            if (part.Economy.Market is { } market)
            {
                Console.WriteLine($"  余额 {part.Economy.Balance} 分  累计支出 {market.Spent} 分");
                if (market.Recent.LastOrDefault() is { } receipt &&
                    (i == 0 || parts[i - 1].Economy.Market!.Recent.LastOrDefault()?.Number != receipt.Number))
                    Console.WriteLine($"  {receipt.Price.Seller}  报价 {receipt.Price.Fen} 分  " +
                        (receipt.Paid ? "已交付并扣款" : "余额不足，未成交"));
            }
            if (part.Moment is { } current)
                Console.WriteLine($"  心境  {current.Voice}  注意 {current.Selected.Length}/{current.Width}");
            if (part.Journal is { } book)
            {
                if (book.Goal.Length > 0) Console.WriteLine($"  本人目标  {book.Goal}  已核销 {book.Done} 步，余 {book.Remaining.Length} 步。");
                if (book.Outlook is { } outlook && outlook.Turn == book.Turn)
                    Console.WriteLine($"  本人看法  {outlook.Text}");
            }
            if (part.Purpose is { } purpose)
                Console.WriteLine($"  目标  {purpose.Voice}  经验 {purpose.Experience.Length} 项");
            if (part.Reflection?.Last is { } thought)
            {
                if (thought.Watching && thought.Voice.Length > 0) Console.WriteLine($"  途中反思  {thought.Voice}");
                Console.WriteLine($"  选择前自评  {thought.Findings.Sum(f => f.Samples)} 条依据，" +
                    $"复盘间隔 {thought.ReviewMinutes} 分钟，时间预留 {thought.Reserve}%，" +
                    $"切换顾虑 {thought.SwitchCaution}，提醒提前 {thought.Earlier}%。");
            }
            if (part.Identity?.Last is { } self)
            {
                if (self.Watching && self.Voice.Length > 0) Console.WriteLine($"  途中自述  {self.Voice}");
                Console.WriteLine($"  选择前取向  {self.Options.Length} 项可比较做法，" +
                    (self.Guarded ? "先照顾当前感受" : string.Join("，", self.Positions.Select(s =>
                        $"{s.Value ?? "尝新"} 长期 {s.Core} 近期 {s.Recent} 采用 {s.Applied}"))));
            }
            if (part.Values is { Last: { } weighting } values)
            {
                Console.WriteLine($"  选择前权衡  {weighting.Conflicts.Length} 组，" +
                    $"已有原则 {weighting.Principles.Count(p => p.Origin is not null)} 项。{weighting.Voice}");
                foreach (var known in values.Principles.Where(p => p.Origin is not null))
                    Console.WriteLine($"  段末原则  {known.Title ?? "尚未命名"}  {known.Left} 与 {known.Right}  " +
                        $"侧重 {known.Priority} 兼顾 {known.Care}，源自尝试 {known.Origin!.Last}。");
            }
            if (part.Portfolio is { } group) ShowCompetition(group);
            else if (part.Resumption is { Stage: "Paused" } hold)
                Console.WriteLine($"  暂时搁下  {hold.Phrase}  已投入 {TimeSpan.FromTicks(hold.Saved):c}  最晚接回 {TimeSpan.FromTicks(hold.LatestStart):c}");
            foreach (var step in part.Run.Events)
                Console.WriteLine(step.Watch is { } watch ? $"  {step.At:c}  {step.Cause}  途中观察  {watch.Voice}" :
                    $"  {step.At:c}  {step.Cause}  {step.Decision?.Intention ?? "核对"}  {step.Latest.Stage}");
            if (part.Reflection is { } changes)
                Console.WriteLine($"  {TimeSpan.FromTicks(changes.At):c}  段末可用反思依据 {changes.Retained} 条。");
            if (part.Portfolio is { } after && (after.Pending.Length > 0 || after.Last?.Ranked.Length > 0))
                Console.WriteLine($"  {TimeSpan.FromTicks(after.At):c}  段末保留 {after.Pending.Length}/{after.Capacity} 项" +
                    (after.Pending.Length == 0 ? "。" : "  " + string.Join("、", after.Pending.Select(t => t.Work.Phrase))));
        }
        var last = parts[^1];
        if (silent is not null)
            Console.WriteLine($"  离开后至时限没有新的决定。剩余睡眠 {TimeSpan.FromTicks(silent.Body.SleepLeft):c}。");
        var ending = silent?.Run ?? last.Run;
        var mail = silent?.Message ?? last.Message;
        Console.WriteLine($"停于 {ending.Now}，{ending.Stop}，共 {parts.Count} 轮，余额 {(silent?.Economy ?? last.Economy).Balance} 分，" +
            $"已读 {mail.Read}，已回复 {mail.Answer.Length > 0}。");
        if (agents)
        {
            if (!live) Console.WriteLine("下列用量来自既有记录，本次没有发起网络请求。");
            if (resume is not null)
            {
                Console.WriteLine($"已核实并复用 {restored} 轮，以下先列本次新增，再列整段记录。");
                ShowMeter("新增角色", Count("role", restored));
                ShowMeter("新增解释", Count("dm", restored));
            }
            ShowMeter("角色", actual.Role);
            ShowMeter("解释", actual.Meaning);
        }
        if (replay is not null) Console.WriteLine("自主运行重演一致，未调用在线模型。");
        return 0;
    }
}
