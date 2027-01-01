// ============================================================================
// 模块分层：Sample - MindLab（Avls.MindLab）
// 文件职责：逐轮重建原始请求和工具结果，分离公开计量、私有续接数据和业务结果。
// ============================================================================

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avls.Life.Agent;
using Avls.Life.Conductor;

namespace Avls.MindLab;

internal static partial class Program
{
    private sealed record FunctionInput(string Name, string Arguments);
    private sealed record AgentCall(string Channel, string Choice, string InputHash, FunctionInput[] Tools,
        string Text, ServiceUsage Meter,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Continuation? Wire = null);

    // 第四版只存一次新返回的字段。输入和工具结果由代码重建，已存在的前缀绝不再写一遍。
    private sealed record HistoryPolicy(HistoryBudget? Budget, bool Thinking, bool StableTools = false);
    private sealed record WindowSize(int Turns, int Bytes, int Dropped);
    private sealed record Continuation(string[] Ids, string? EmptyBody, WindowSize? Prior, string ReplyHash,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Native = null)
    {
        /// <summary>诊断只能报告形状，不能意外打印思考字段。</summary>
        /// <returns>工具数与历史轮数。</returns>
        public override string ToString() => $"Continuation({Ids.Length}, {Prior?.Turns})";
    }
    private sealed record WorkingView(string Plan, string Mode, string Recent, string Memos, bool CanLookBack,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Basis = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Outlook = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Person = null);
    private sealed record Dialogue(WorkingView? View, AgentCall[] Calls);

    // 只适用于包含虚构来信和角色的受检样例。真实部署不能把个人便签作为公开日志。
    private sealed class Tape
    {
        private readonly List<AgentCall> _calls = [];
        private Queue<AgentCall>? _recorded;
        private WorkingView? _view;
        private StringBuilder? _preview;
        private readonly DeepSeekModel? _role;
        private readonly DeepSeekModel? _meaning;
        private readonly bool _reviewAll;
        private readonly HistoryPolicy? _policy;
        private readonly List<ControlInput>? _control;
        private string? _incomplete;
        private int _visibleChoices;
        internal bool InputMismatch { get; private set; }

        internal Tape(DeepSeekModel? role = null, DeepSeekModel? meaning = null, bool reviewAll = true,
            HistoryPolicy? policy = null, List<ControlInput>? control = null)
        {
            _role = role;
            _meaning = meaning;
            _reviewAll = reviewAll;
            _policy = policy;
            _control = control;
        }

        internal MindSession Open(Avls.Framework.AvlsApplication app, TimeProvider? serviceClock = null,
            bool keepUnordered = false, Avls.Framework.PluginScope? scope = null)
        {
            var character = new PlanningCharacter(new Channel(this, "role", _role));
            return new MindSession(app, new Speaker(this, character),
                new InterpretingAgent(new Channel(this, "dm", _meaning), reviewAll: _reviewAll, keepUnordered: keepUnordered),
                _policy?.Budget, _policy?.Thinking == true, _policy?.Budget is not null, serviceClock, scope);
        }

        internal IAgentModel EvaluationModel() => new Channel(this, "dm", _meaning);

        internal void Begin(Dialogue? original, StringBuilder? preview = null)
        {
            if ((_role is null) != (original is not null) || original is { Calls: null or { Length: > 7 } })
                throw new InvalidDataException("缺少本轮对话或调用数超限。");
            _recorded = original is null ? null : new(original.Calls);
            _preview = preview;
            _calls.Clear();
            _view = null;
            _incomplete = null;
            InputMismatch = false;
            _visibleChoices = 0;
        }

        // 只面向显式选择的离线模拟帧。系统说明和用户资料仅展示一次，后续只展示真实追加的工具结果。
        // 不从档案读取预制提示，也不打印服务端的配对身份、网络请求头或响应原包。
        private void Describe(string channel, AgentPrompt prompt)
        {
            if (_preview is not { } output) return;
            string label = channel == "role" ? "角色" : "DM";
            if (prompt.History.Length == 0)
            {
                if (prompt.Prior is { } prefix)
                    output.AppendLine($"[{label} 历史] {prefix.Count} 轮，{prefix.Bytes} 字节，累计移出 {prefix.Dropped} 轮。");
                output.AppendLine($"[{label} 系统说明]").AppendLine(prompt.Instruction)
                    .AppendLine($"[{label} 本轮资料]").AppendLine(prompt.Content);
                if (prompt.Tools.Length > 0)
                    output.AppendLine($"[{label} 工具表] " + string.Join("、", prompt.Tools.Select(t => t.Name)));
            }
            else
            {
                var last = prompt.History[^1];
                for (int i = 0; i < last.Calls.Length; i++)
                    output.AppendLine($"[{label} 工具结果 {last.Calls[i].Name}]").AppendLine(last.Answers[i]);
            }
            output.AppendLine($"[{label} 请求] {prompt.Choice}");
        }

        internal Dialogue End()
        {
            if (_recorded is { Count: > 0 }) throw new InvalidDataException("仍有未消费的模型记录。");
            return new(_view, [.. _calls]);
        }

        // 失败诊断只显示已知工具的字段形状。无论输入是否符合协议，均不回显正文、模型原包或未知字段名。
        internal void Diagnose()
        {
            if (_incomplete is { } stage) Console.Error.WriteLine($"未得到符合阶段的完整响应，调用 {stage}。");
            Console.Error.WriteLine($"当前可见候选 {_visibleChoices} 项。");
            if (_calls.LastOrDefault() is not { } call) return;
            Console.Error.WriteLine($"最近一次有效响应来自 {call.Channel}，工具数 {call.Tools.Length}，正文长度 {call.Text.Length}。");
            if (call.Channel == "dm" && call.Tools.Length == 0)
            {
                // 诊断只报告协议形状。失败的正文、第三方字段和值均不写入输出。
                string kind = "非预期结构";
                try
                {
                    using var doc = JsonDocument.Parse(call.Text, new JsonDocumentOptions { MaxDepth = 2 });
                    var obj = doc.RootElement;
                    if (obj.ValueKind == JsonValueKind.Object)
                    {
                        if (obj.TryGetProperty("first", out var a) && obj.TryGetProperty("then", out var b) &&
                            a.ValueKind == JsonValueKind.Number && b.ValueKind == JsonValueKind.Number &&
                            a.TryGetInt32(out int first) && b.TryGetInt32(out int then))
                            kind = first < 0 || then < 0 || first > _visibleChoices || then > _visibleChoices
                                ? "顺序越界" : first == then && first != 0 ? "顺序重复" :
                                (first == 0) != (then == 0) ? "顺序缺项" : "顺序对";
                        else if (obj.TryGetProperty("kind", out _)) kind = "分类对象";
                        else if (obj.TryGetProperty("cue", out _)) kind = "回忆对象";
                    }
                }
                catch (JsonException) { kind = "不完整对象"; }
                Console.Error.WriteLine($"解释响应形状为{kind}。");
            }
            foreach (var tool in call.Tools)
            {
                if (tool.Name is not ("arrange" or "read_earlier" or "express" or "check_reading")) continue;
                try
                {
                    using var doc = JsonDocument.Parse(tool.Arguments);
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) continue;
                    var shape = root.EnumerateObject().Select(p =>
                    {
                        string name = p.Name is "memo" or "edit" or "goal" or "steps" or "title" or "outlook" or "intention" or "words" or
                            "kind" or "pick" or "impression" ? p.Name : "?";
                        var v = p.Value;
                        if (name == "edit" && v.ValueKind == JsonValueKind.String &&
                            v.GetString() is "keep" or "start" or "revise" or "pause" or "resume" or "drop")
                            return name + "=" + v.GetString();
                        return name + "=" + (v.ValueKind switch
                        {
                            JsonValueKind.String => $"文本({v.GetString()?.Length})",
                            JsonValueKind.Array => string.Join(",", v.EnumerateArray().Select(e =>
                                name == "steps" && e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out int n) ?
                                n >= 1 && n <= _visibleChoices ? "可见序号" : "越界序号" : e.ValueKind.ToString()).Take(7)),
                            _ => v.ValueKind.ToString()
                        });
                    });
                    Console.Error.WriteLine(tool.Name + "  " + string.Join("  ", shape));
                    if (tool.Name == "express" && root.TryGetProperty("words", out var body) &&
                        body.ValueKind == JsonValueKind.String && body.GetString() is { } words &&
                        words.IndexOfAny(['「', '」', '“', '”']) >= 0)
                        Console.Error.WriteLine("独立原文字段包含引号。");
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException)
                {
                    Console.Error.WriteLine("无法解析工具参数。");
                }
            }
        }

        private sealed class Speaker(Tape tape, PlanningCharacter character) : IPlanningCharacter
        {
            /// <summary>保留可审计的分区文字，不导出较早的工作记录。</summary>
            /// <param name="view">本次主观资料。</param>
            /// <param name="verifying">原窗口实际核对标志。</param>
            /// <param name="cancellation">决策截止信号。</param>
            /// <returns>由相同角色逻辑计算的决定。</returns>
            public Task<RoleDecision> DecideAsync(RoleView view, bool verifying, CancellationToken cancellation)
            {
                tape._view = new(view.Plan, view.Mode, view.Recent, view.Memos, view.Earlier.Length > 0,
                    view.Basis, view.Outlook, view.Person);
                tape._visibleChoices = view.Choices.Length;
                return character.DecideAsync(view, verifying, cancellation);
            }
        }

        // 旧档案和独立 DM 不依赖原始配对号。跨轮角色须连同原编号和空正文表示一起核对。
        // 摘要仅用于发现输入不一致，不能证明一份档案来自服务商。
        internal static string Fingerprint(AgentPrompt prompt, bool exact)
        {
            int n = 0;
            var history = exact ? prompt.History : prompt.History.Select(h => h with
            {
                Calls = h.Calls.Select(c => c with { Id = "local_" + ++n }).ToArray()
            }).ToArray();
            var body = DeepSeekModel.BuildPayload(prompt with { History = history });
            return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(body)));
        }

        private static Continuation Capture(AgentReply reply, WindowSize? size)
        {
            var raw = new { reply.Text, reply.Calls, reply.AssistantContent, reply.ReasoningContent };
            string stamp = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(raw)));
            return new(reply.Calls.Select(c => c.Id).ToArray(), reply.AssistantContent, size, stamp, reply.ReasoningContent);
        }

        private static ServiceUsage Delta(ServiceUsage after, ServiceUsage before) =>
            new(after.Calls - before.Calls, after.Total - before.Total, after.Prompt - before.Prompt,
                after.Completion - before.Completion, after.Hit - before.Hit, after.Miss - before.Miss, after.Reported - before.Reported);

        private sealed class Channel(Tape tape, string name, DeepSeekModel? model) : IAgentModel
        {
            /// <summary>在线时记录实际用量。离线时先核对完整请求摘要，随后仅重用模型当时的文字和函数提议。</summary>
            /// <param name="prompt">程序重新生成的输入。</param>
            /// <param name="cancellation">整个决策的取消信号。</param>
            /// <returns>原始提议仍须交给相同的本地检查和业务事务。</returns>
            public async Task<AgentReply> RespondAsync(AgentPrompt prompt, CancellationToken cancellation)
            {
                bool exact = tape._policy is not null && name == "role";
                if (exact) prompt = prompt with { StableTools = tape._policy!.StableTools };
                WindowSize? size = prompt.Prior is { } prior ? new(prior.Count, prior.Bytes, prior.Dropped) : null;
                if ((!exact && (prompt.Thinking || size is not null)) ||
                    exact && (prompt.Thinking != tape._policy!.Thinking || (size is null) != (tape._policy.Budget is null)))
                    throw new InvalidDataException("通道历史与指定策略不符。");
                string stamp = Fingerprint(prompt, exact);
                if (model is not null)
                {
                    var before = model.Usage;
                    tape._incomplete = name + "/" + prompt.Choice;
                    var reply = await model.RespondAsync(prompt, cancellation);
                    tape._incomplete = null;
                    // 旧版只保存规范正文，并按空引用重放工具消息。第四版角色同时保留空串和外围空白。
                    if (!exact) reply = reply with { AssistantContent = null, Text = reply.Text.Trim() };
                    tape._calls.Add(new(name, prompt.Choice, stamp,
                        reply.Calls.Select(c => new FunctionInput(c.Name, c.Arguments)).ToArray(), reply.Text,
                        Delta(model.Usage, before), exact ? Capture(reply, size) : null));
                    return reply;
                }
                if (tape._recorded is null || !tape._recorded.TryDequeue(out var original) || original is null ||
                    original.Channel != name || original.Choice != prompt.Choice)
                    throw new InvalidDataException("没有相同通道和调用阶段的记录。");
                if (original.InputHash != stamp)
                {
                    tape.InputMismatch = true;
                    throw new InvalidDataException("重建的语言请求与原档不一致。");
                }
                if (original.Tools is null or { Length: > 2 } || original.Tools.Any(c => c is null) || original.Text is null ||
                    exact != (original.Wire is not null) ||
                    original.Meter is not { Calls: 1, Reported: 0 or 1, Total: >= 0, Prompt: >= 0, Completion: >= 0,
                        Hit: >= 0, Miss: >= 0 } meter || meter.Total > int.MaxValue || meter.Prompt > int.MaxValue ||
                    meter.Completion > int.MaxValue || meter.Hit > meter.Prompt || meter.Miss > meter.Prompt ||
                    (meter.Reported == 1 ? meter.Hit + meter.Miss != meter.Prompt : meter.Hit + meter.Miss != 0))
                    throw new InvalidDataException("对话、计量、工具回传或认知前缀与记录不一致。");
                var wire = original.Wire;
                if (wire is not null && (wire.Ids is null || wire.Ids.Length != original.Tools.Length ||
                    wire.Prior != size || prompt.Thinking != (wire.Native is not null) ||
                    original.Tools.Length == 0 && wire.EmptyBody is not null))
                    throw new InvalidDataException("原始工具身份、历史预算或思考模式不一致。");
                var rebuilt = new AgentReply(original.Text, original.Tools.Select((item, index) =>
                    new ToolCall(wire is null ? $"reply_{tape._calls.Count + 1}_{index}" : wire.Ids[index],
                        item.Name, item.Arguments)).ToArray())
                    { AssistantContent = wire?.EmptyBody, ReasoningContent = wire?.Native };
                if (wire is not null && wire.ReplyHash != Capture(rebuilt, size).ReplyHash)
                    throw new InvalidDataException("原始回答与存档不一致。");
                if (name == "role" && size is { Turns: > 0 })
                    tape._control?.Add(new(prompt with { Prior = null }, original, size));
                tape._calls.Add(original);
                tape.Describe(name, prompt);
                return rebuilt;
            }
        }
    }

    private static void CheckAgentUsage(Record record)
    {
        if ((record.Services?.Protocol == 4) != (record.Services?.Policy is not null))
            throw new InvalidDataException("工具协议与历史策略不符。");
        if (record.Services is not { Protocol: 3 or 4 } usage)
        {
            if (record.Frames.Any(f => f.Agent is not null)) throw new InvalidDataException("旧版档案不能混入工具记录。");
            return;
        }
        if (usage.Policy?.Budget is { } budget && (budget.MaxTurns is < 1 or > 96 ||
            budget.MaxBytes is < 1 or > 262_144 || budget.Lifetime != 6 * TimeSpan.TicksPerHour))
            throw new InvalidDataException("历史预算超出样例范围。");
        if (usage.Restored < 0 || usage.Restored >= record.Frames.Length || record.Frames.Length - usage.Restored > 12 ||
            record.Source != "DeepSeek" || record.Frames.Any(f => f.Agent?.Calls is null))
            throw new InvalidDataException("工具记录缺失或续跑长度无效。");
        var calls = record.Frames.Skip(usage.Restored).SelectMany(f => f.Agent!.Calls).ToArray();
        if (calls.Any(c => c?.Meter is null)) throw new InvalidDataException("调用计量缺失。");
        ServiceUsage Count(string channel) => calls.Where(c => c.Channel == channel)
            .Aggregate(new ServiceUsage(), (total, c) => total.Add(c.Meter));
        var actor = Count("role");
        var dm = Count("dm");
        if (actor != usage.RoleMeter || dm != usage.MeaningMeter || actor.Calls != usage.RoleCalls ||
            dm.Calls != usage.MeaningCalls || actor.Total != usage.RoleTokens || dm.Total != usage.MeaningTokens ||
            record.Calls != calls.Length || record.Tokens != actor.Total + dm.Total)
            throw new InvalidDataException("角色或解释通道的计量与本次使用记录不一致。");
    }

    // 不把拒收的响应并入成功调用，也不输出任何网络原文。两种入口共用相同的诊断与计量。
    private static void ShowIncomplete(DeepSeekModel role, DeepSeekModel meaning, Tape? tape)
    {
        ShowMeter("角色", role.Usage);
        ShowMeter("解释", meaning.Usage);
        var discarded = role.Discarded.Add(meaning.Discarded);
        if (discarded.Calls > 0)
        {
            ShowMeter("另计未接纳", discarded);
            Console.Error.WriteLine(role.DiscardedShape ?? meaning.DiscardedShape);
        }
        tape?.Diagnose();
    }

    private static void ShowMeter(string name, ServiceUsage count)
    {
        long measured = count.Hit + count.Miss;
        string share = measured > 0 ? FormattableString.Invariant($"{100.0 * count.Hit / measured:F1}%") : "无数据";
        Console.WriteLine($"{name} 输入 {count.Prompt}，输出 {count.Completion}，缓存命中 {count.Hit}，未命中 {count.Miss}，" +
            $"命中率 {share}，有明细 {count.Reported}/{count.Calls} 次。");
    }
}
