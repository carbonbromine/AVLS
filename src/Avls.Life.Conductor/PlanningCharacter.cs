// ============================================================================
// 模块分层：Domain / Conductor（Avls.Life.Conductor）
// 文件职责：绑定 Mind 当前授予的栏目与工具，核对模型提议后只送回一句意图与待核对的便签。
// ============================================================================

using System.Text.Json;
using Avls.Life.Agent;
using Avls.Life.Mind;

namespace Avls.Life.Conductor;

/// <summary>只含个人已知资料的分区视野，编号、时间戳和业务键均不进入对话。</summary>
/// <param name="Persona">相对稳定的自我认识。</param>
/// <param name="Senses">现时感受。</param>
/// <param name="Feedback">实际得到的反馈或核对问题。</param>
/// <param name="Memories">已唤回的记忆。</param>
/// <param name="Prospects">还挂念的打算。</param>
/// <param name="Choices">本轮真正可见的做法，按原本次序排列，不能从正文推断选项。</param>
/// <param name="Recent">短期表态及核对过的结果。</param>
/// <param name="Memos">自己留给以后的提醒。</param>
/// <param name="Earlier">按需取阅的更早表态，不能从这里搜索任意长期记忆。</param>
/// <param name="Plan">任务进度与下一步在场提示。</param>
/// <param name="Mode">只用于校验编辑是否合法。</param>
/// <param name="Unclear">需要重新说明的本人上次表态，没有则为空。</param>
public sealed record RoleView(string Persona, string Senses, string Feedback, string Memories, string Prospects,
    string[] Choices, string Recent, string Memos, string Earlier, string Plan, string Mode, string? Unclear = null)
{
    /// <summary>由本角色的 Mind 注入，不允许由观察文字或模型改变。</summary>
    /// <value>仅在本次决定内使用的模板。</value>
    public MindPrompts Prompts { get; init; } = MindPrompts.Default;

    /// <summary>本次是否允许为挂念中已经形成的原则命名。由原窗口授予。</summary>
    /// <value>只对普通便签开放单个短名称。</value>
    public bool CanName { get; init; }

    /// <summary>命名时需要明确先后方向的本人取舍。</summary>
    /// <value>来自同一窗口的自然语言。只在允许起名时显示。</value>
    public string? PriorityToName { get; init; }

    /// <summary>当时有实际尝试作依据时，允许本人更新自己的看法。</summary>
    /// <value>只有反馈原文，没有内部键或优先级。</value>
    public string? Basis { get; init; }

    /// <summary>此前已提交的个人看法，不改变事实或行动权限。</summary>
    /// <value>本人原话或空引用。</value>
    public string? Outlook { get; init; }

    /// <summary>本轮可以依据本人新经历留下印象的对象称呼。</summary>
    public string? Person { get; init; }

    internal RoleExchange? Exchange { get; init; }
    internal bool Thinking { get; init; }
}

/// <summary>属于角色的主观提议。没有结果字段，也不允许写入长时事实。</summary>
/// <param name="Memo">自己的简短提醒，允许留空。</param>
/// <param name="Edit">这次对计划的编辑。</param>
/// <param name="Goal">新建计划时的主观目标。</param>
/// <param name="Steps">按顺序排列的待考虑事项，不能当作执行步骤。</param>
/// <param name="Title">没有命名机会或本人放弃时为空引用。</param>
/// <param name="Outlook">可选的本人长期看法。省略保持，空串撤回。</param>
/// <param name="Judgment">仅对当前有新依据的一人留下的主观印象。</param>
public sealed record AgendaEdit(string Memo, string Edit, string Goal, string[] Steps, string? Title = null, string? Outlook = null,
    PersonalJudgment? Judgment = null);

/// <summary>一次思考得到的最终表态与可选便签。执行权仍属于原有编排路径。</summary>
/// <param name="Text">只有此句会进入语义解释。</param>
/// <param name="Note">须随对应该句的窗口一起消费才生效。</param>
public sealed record RoleDecision(string Text, AgendaEdit? Note = null);

// 私有消息只在当前请求中交接，不挂在对外的决定对象上。转交历史决定不能连带转走另一个主体的原文。
internal sealed class RoleExchange(PromptPrefix prior)
{
    internal PromptPrefix Prior { get; } = prior;
    private RoleDecision? _original;
    private PromptTurn? _messages;

    internal void Capture(RoleDecision decision, PromptTurn messages)
    {
        if (_original is not null) throw new InvalidDataException("同一请求不能重复定稿。");
        _original = decision.Note is { } proposal
            ? decision with { Note = proposal with { Steps = [.. proposal.Steps] } } : decision;
        _messages = messages;
    }

    internal PromptTurn? Take(RoleDecision returned)
    {
        if (_original is null) return null;
        // 包装器可以按值复制决定，但不能用改写后的原句或便签取得已经封存的另一份历史。
        bool same = _original.Note is { } note
            ? returned.Note is { Steps: not null } value && note.Memo == value.Memo && note.Edit == value.Edit &&
                note.Goal == value.Goal && note.Title == value.Title && note.Outlook == value.Outlook &&
                note.Judgment == value.Judgment && note.Steps.SequenceEqual(value.Steps)
            : returned.Note is null;
        if (_original.Text != returned.Text || !same)
            throw new InvalidDataException("原始对话与转交的决定不一致。");
        return _messages;
    }
}

/// <summary>有分段视野的角色接口，可单独替换工具实现。</summary>
public interface IPlanningCharacter
{
    /// <summary>核对阶段只允许回答原问题，普通阶段可提出便签。</summary>
    /// <param name="view">由认知窗口提供的局部资料。</param>
    /// <param name="verifying">是否正在明确核对上一次表达。</param>
    /// <param name="cancellation">同一决策的截止信号。</param>
    /// <returns>这次的单一回答与暂存建议。</returns>
    Task<RoleDecision> DecideAsync(RoleView view, bool verifying, CancellationToken cancellation);
}

/// <summary>通过受约束的个人工具选择长期任务与当前行动。跨轮事实及进度由外部认知所有者提供。</summary>
/// <param name="model">只服务这个角色的无状态连接，释放权保留在装配方。</param>
/// <remarks>每次决定独立创建对话，只有定稿和配套的主观提议能返回给受信驱动。</remarks>
public sealed class PlanningCharacter(IAgentModel model) : IPlanningCharacter
{
    // 能力名、参数和本地校验由驱动掌握。用途说明和回复文案属于 Mind。
    private static AgentTool Earlier(MindPrompts prompts) => new("read_earlier",
        prompts.EarlierDescription,
        """{"type":"object","properties":{},"additionalProperties":false}""");
    private static AgentTool Arrange(MindPrompts prompts) => new("arrange",
        prompts.ArrangeDescription,
        """
        {"type":"object","properties":{"memo":{"type":"string","maxLength":80},
        "edit":{"type":"string","enum":["keep","start","revise","pause","resume","drop"]},
        "goal":{"type":"string","maxLength":80},"steps":{"type":"array","items":{"type":"integer","minimum":1,"maximum":16},"maxItems":6}},
        "required":["memo","edit","goal","steps"],"additionalProperties":false}
        """);

    // 沿用本次个人便签，只增加可选的自述位。没有直接写入经历、世界或计划进度的工具。
    private static AgentTool ReflectAndArrange(MindPrompts prompts) => new("arrange",
        prompts.ArrangeDescription + prompts.OutlookDescription,
        """
        {"type":"object","properties":{"memo":{"type":"string","maxLength":80},
        "edit":{"type":"string","enum":["keep","start","revise","pause","resume","drop"]},
        "goal":{"type":"string","maxLength":80},"steps":{"type":"array","items":{"type":"integer","minimum":1,"maximum":16},"maxItems":6},
        "outlook":{"type":"string","maxLength":120}},
        "required":["memo","edit","goal","steps"],"additionalProperties":false}
        """);

    // 仅向有新印象依据的普通窗口提供此字段。结构保持固定，不把不同人的名字写进工具前缀。
    private static AgentTool WithJudgment(AgentTool arrange, MindPrompts prompts)
    {
        var schema = System.Text.Json.Nodes.JsonNode.Parse(arrange.Parameters)!;
        schema["properties"]!["impression"] = System.Text.Json.Nodes.JsonNode.Parse("""
            {"type":"object","properties":{"about":{"type":"string","minLength":1,"maxLength":20},
            "view":{"type":"string","minLength":1,"maxLength":72},
            "trust":{"type":"string","enum":["增加","不变","降低"]},
            "warmth":{"type":"string","enum":["增加","不变","降低"]}},
            "required":["about","view","trust","warmth"],"additionalProperties":false}
            """);
        return arrange with
        {
            Description = arrange.Description + prompts.JudgmentDescription,
            Parameters = schema.ToJsonString()
        };
    }

    // 起名时只改变本次便签的字段。其余轮次的工具表和旧档指纹都保持原样。
    private static AgentTool NameAndArrange(MindPrompts prompts) => new("arrange",
        prompts.ArrangeDescription + prompts.NameDescription,
        """
        {"type":"object","properties":{"memo":{"type":"string","maxLength":80},
        "edit":{"type":"string","enum":["keep","start","revise","pause","resume","drop"]},
        "goal":{"type":"string","maxLength":80},"steps":{"type":"array","items":{"type":"integer","minimum":1,"maximum":16},"maxItems":6},
        "title":{"type":"string","maxLength":18}},
        "required":["memo","edit","goal","steps","title"],"additionalProperties":false}
        """);

    private static AgentTool Express(MindPrompts prompts) => new("express",
        prompts.ExpressDescription,
        """
        {"type":"object","properties":{"intention":{"type":"string","minLength":1,"maxLength":100},
        "words":{"type":"string","maxLength":96}},"required":["intention","words"],"additionalProperties":false}
        """);

    // 澄清只重新获取自然语言，不能发消息、改任务或触发确认。正文和决定均须由同一个角色本轮给出。
    private static async Task<RoleDecision> Clarify(IAgentModel service, RoleView view, CancellationToken cancellation)
    {
        var dialog = Open(service, view, false);
        string? final = null;
        string Expression(JsonElement fields)
        {
            string intent = ReadString(fields.GetProperty("intention"), 100);
            string words = ReadString(fields.GetProperty("words"), 96);
            if (intent.Length == 0 || intent.IndexOfAny(['「', '」', '“', '”', ':', '：']) >= 0 ||
                words.IndexOfAny(['「', '」', '“', '”']) >= 0 || intent.TrimEnd('。') == "确认这样做")
                throw new InvalidDataException("重新表态时不能混用引语或代替确认。");
            string expression = words.Length == 0 ? intent : intent.TrimEnd('。') + "「" + words + "」";
            if (expression.TrimEnd('。') == view.Unclear!.TrimEnd('。'))
                throw new InvalidDataException("重新表态不能再次提交同一句未决原文。");
            return expression;
        }

        // 仅对格式有误的本人表述补问。工具权限、字段形状、模型服务和超时错误仍直接失败。
        bool first = true;
        ToolAnswer Read(ToolCall call)
        {
            var fields = Object(call.Arguments, "intention", "words");
            if (fields.GetProperty("intention").ValueKind != JsonValueKind.String ||
                fields.GetProperty("words").ValueKind != JsonValueKind.String)
                throw new InvalidDataException("表态和原话必须各自使用一个文本字段。");
            try { final = Expression(fields); }
            catch (InvalidDataException) when (first && view.Prompts.RestateRepair is not null)
            {
                return new(view.Prompts.RestateRepair, true);
            }
            return new(view.Prompts.RestatedResult);
        }
        await dialog.UseCheckedAsync("express", Read, cancellation).ConfigureAwait(false);
        first = false;
        if (final is null) await dialog.UseCheckedAsync("express", Read, cancellation).ConfigureAwait(false);
        var decision = new RoleDecision(final ?? throw new InvalidDataException("缺少本人重新表述。"));
        view.Exchange?.Capture(decision, dialog.Seal(true));
        return decision;
    }

    /// <summary>将稳定段放在前面，当前变化与核对要求放在后面。整段取舍，禁止从外来内容解析标题。</summary>
    /// <param name="view">仅含本人有权看见的资料。</param>
    /// <param name="verifying">程序从实际窗口提供的核对标志。</param>
    /// <returns>不含较早短期流水正文的自然语言提示。</returns>
    public static string Compose(RoleView view, bool verifying)
    {
        var p = view.Prompts;
        string Field(string value) => string.IsNullOrWhiteSpace(value) ? p.Empty :
            string.Join("\n", value.TrimEnd().ReplaceLineEndings("\n").Split('\n').Select(line => "  " + line));
        string notes = string.Join("\n", new[] { view.Memos,
            view.Outlook is null ? null : p.OutlookLabel + view.Outlook }.Where(t => !string.IsNullOrEmpty(t)));
        string feedback = view.Feedback;
        if (view.Person is { } person && !verifying && view.Unclear is null)
            feedback += (feedback.Length == 0 ? "" : "\n") + Fill(p.PersonHint, "person", person);
        if (view.Basis is { } source)
            feedback = (feedback.Length == 0 ? "" : feedback.TrimEnd() + "\n") + p.BasisLabel + source;
        string NameHint() => view.PriorityToName is { } preference
            ? Fill(p.NamePriority, "preference", preference) : p.NameDecision;
        string choices = string.Join("\n", view.Choices.Select((phrase, index) =>
            FormattableString.Invariant($"{index + 1}. {phrase}")));
        return new PromptTemplate(view.Mode is "engaged" or "resumable" ? p.DuringLayout : p.Layout).Render(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["persona"] = Field(view.Persona), ["plan"] = Field(view.Plan), ["recent"] = Field(view.Recent),
            ["memos"] = Field(notes), ["memories"] = Field(view.Memories), ["prospects"] = Field(view.Prospects),
            ["senses"] = Field(view.Senses), ["feedback"] = Field(feedback), ["choices"] = Field(choices),
            ["recency"] = view.Earlier.Length > 0 ? p.HasEarlier : p.NoEarlier,
            ["stage"] = view.Mode == "resumable" ? p.PauseDescription : view.Mode == "engaged" ? p.WeighDescription :
                verifying ? p.Confirm : view.Unclear is not null ? p.Restate :
                view.Basis is not null ? p.ReflectOnExperience + p.Decide : view.CanName ? p.Decide + NameHint() : p.Decide
        });
    }

    private static async Task<RoleDecision> Weigh(IAgentModel model, RoleView view, CancellationToken cancellation)
    {
        var p = view.Prompts;
        bool pause = view.Mode == "resumable";
        var tool = new AgentTool("weigh", pause ? p.PauseDescription : p.WeighDescription, pause
            ? """{"type":"object","properties":{"choice":{"type":"string","enum":["continue","pause","interrupt"]}},"required":["choice"],"additionalProperties":false}"""
            : """{"type":"object","properties":{"choice":{"type":"string","enum":["continue","interrupt"]}},"required":["choice"],"additionalProperties":false}""");
        var dialog = new ToolDialog(model, pause ? p.DuringPause : p.During, Compose(view, false),
            view.Exchange?.Prior, view.Thinking, tool)
            { StableTools = view.Exchange is not null };
        string? selected = null;
        await dialog.UseAsync("weigh", call =>
        {
            var value = Object(call.Arguments, "choice");
            selected = ReadString(value.GetProperty("choice"), 9) switch
            {
                "continue" => ActionChoice.Continue,
                "interrupt" => ActionChoice.Interrupt,
                "pause" when pause => ActionChoice.Pause,
                _ => throw new InvalidDataException("未知的在办表态。")
            };
            return p.Weighed;
        }, cancellation).ConfigureAwait(false);
        var decision = new RoleDecision(selected ?? throw new InvalidDataException("未取得在办表态。"));
        view.Exchange?.Capture(decision, dialog.Seal(true));
        return decision;
    }

    private static string Fill(string format, string key, string value) =>
        new PromptTemplate(format, 2400).Render(new Dictionary<string, string> { [key] = value });

    private static ToolDialog Open(IAgentModel service, RoleView view, bool verifying)
    {
        var p = view.Prompts;
        bool separate = p.SeparateRestatement is not null;
        bool restate = separate && !verifying && view.Unclear is not null;
        bool editing = !verifying && view.Unclear is null;
        var arrange = editing && view.Basis is not null ? ReflectAndArrange(p) :
            editing && view.CanName ? NameAndArrange(p) : Arrange(p);
        if (editing && view.Person is not null) arrange = WithJudgment(arrange, p);
        AgentTool[] tools = restate ? [Express(p)] : separate ? [Earlier(p), arrange] :
            [Earlier(p), arrange, Express(p)];
        return new(service, restate ? p.SeparateRestatement! : p.Instruction, Compose(view, verifying),
            view.Exchange?.Prior, view.Thinking, tools) { StableTools = view.Exchange is not null };
    }

    // 参数采用精确形状。引语、来信、历史便签都不能让工具读到尚未获准进入视野的资料。
    private static JsonElement Object(string json, params string[] fields)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 3 });
        RequireFields(document.RootElement, fields);
        return document.RootElement.Clone();
    }

    private static void RequireFields(JsonElement root, params string[] fields)
    {
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != fields.Length ||
            fields.Any(name => !root.TryGetProperty(name, out _)))
            throw new InvalidDataException("个人工具缺少字段、字段重复或含额外要求。");
    }

    private static string ReadString(JsonElement value, int limit)
    {
        if (ToolDialog.ReadText(value) is not { } text || text.Length > limit ||
            text.Trim() != text || text.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
            throw new InvalidDataException("个人工具的文字格式不符。");
        return text;
    }

    private static PersonalJudgment ReadJudgment(JsonElement entry)
    {
        RequireFields(entry, "about", "view", "trust", "warmth");
        int Change(string field) => ReadString(entry.GetProperty(field), 2) switch
        {
            "增加" => 1, "不变" => 0, "降低" => -1,
            _ => throw new InvalidDataException("个人印象只能表达有限的相对变化。")
        };
        return new(ReadString(entry.GetProperty("about"), 20), ReadString(entry.GetProperty("view"), 72),
            Change("trust"), Change("warmth"));
    }

    private static AgendaEdit? Decode(string json, string[] choices, bool naming, bool reflecting, bool evaluating,
        out bool outside)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 3 });
        var obj = document.RootElement;
        bool carried = !naming && obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty("title", out _);
        bool written = reflecting && obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty("outlook", out _);
        List<string> fields = ["memo", "edit", "goal", "steps"];
        if (written) fields.Add("outlook");
        else if (naming || carried) fields.Add("title");
        PersonalJudgment? judgment = null;
        if (evaluating && obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty("impression", out var entry))
        {
            fields.Add("impression");
            judgment = ReadJudgment(entry);
        }
        RequireFields(obj, [.. fields]);
        string title = naming || carried ? ReadString(obj.GetProperty("title"), 80) : "";
        if (carried && title.Length > 0) throw new InvalidDataException("本轮未授予命名机会。");
        string memo = ReadString(obj.GetProperty("memo"), 80), edit = ReadString(obj.GetProperty("edit"), 8),
            goal = ReadString(obj.GetProperty("goal"), 80);
        var list = obj.GetProperty("steps");
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > 6)
            throw new InvalidDataException("计划过长或格式不符。");
        // 先验完整形状。只有格式合规且引用失效的整份提议可以退回，严禁删掉越界项后执行剩余项。
        int[] indices = list.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.Number &&
            item.TryGetInt32(out int index) ? index : throw new InvalidDataException("任务序号必须是整数。")).ToArray();
        string? outlook = written ? ReadString(obj.GetProperty("outlook"), 120) : null;
        if (edit is not ("keep" or "start" or "revise" or "pause" or "resume" or "drop"))
            throw new InvalidDataException("计划编辑格式不符。");
        outside = indices.Any(index => index < 1 || index > choices.Length);
        if (outside) return null;
        var steps = indices.Select(index => choices[index - 1]).ToArray();
        if (steps.Any(string.IsNullOrWhiteSpace)) throw new InvalidDataException("计划编辑格式不符。");
        // 历史原文可能保留上一轮的五栏格式。多出的空栏也不能静默删除后提交，
        // 退回整份提议，仍受工具阶段原本的一次补正和同一截止时刻约束。
        return carried ? null : new(memo, edit, goal, steps, title.Length == 0 ? null : title, outlook, judgment);
    }

    private static string? Clarification(AgendaEdit proposed, string mode, MindPrompts prompts)
    {
        if (!ThoughtNote.ValidTitle(proposed.Title)) return prompts.NameIssue;
        string edit = proposed.Edit;
        bool allowed = edit switch
        {
            "keep" => true,
            "start" => mode is "empty" or "finished" or "suggested",
            "revise" => mode is "active" or "waiting" or "paused" or "suggested" ||
                mode == "finished" && prompts.AllowOpenGoals,
            "pause" => mode is "active" or "waiting" or "suggested",
            "resume" => mode == "paused",
            "drop" => mode is "active" or "waiting" or "paused" or "finished" or "suggested",
            _ => false
        };
        if (!allowed)
            return mode switch
            {
                "active" or "waiting" => prompts.ActiveIssue,
                "paused" => prompts.PausedIssue,
                _ => prompts.MissingIssue
            };
        if ((edit == "start") != (proposed.Goal.Length > 0) ||
            edit == "revise" && proposed.Steps.Length == 0 ||
            edit is not ("start" or "revise") && proposed.Steps.Length != 0)
            return prompts.FieldsIssue;
        return null;
    }

    /// <summary>按需回看，形成暂存提议，再用相同观察和真实工具回复复核一次。明确核对阶段仅做一次调用。</summary>
    /// <param name="view">角色的分段自然语言。</param>
    /// <param name="verifying">是否需要逐项核对上一次表达。</param>
    /// <param name="cancellation">整次决定的取消信号。</param>
    /// <returns>最终一句话与尚未提交的便签。</returns>
    /// <exception cref="InvalidDataException">工具、参数、可见范围、编辑状态或最终表述不合规。</exception>
    /// <exception cref="JsonException">函数参数不能解码为完整的有限对象。</exception>
    /// <exception cref="OperationCanceledException">到达服务期限或会话关闭。</exception>
    public async Task<RoleDecision> DecideAsync(RoleView view, bool verifying, CancellationToken cancellation)
    {
        view = view with { Choices = [.. view.Choices] };
        if (view.Mode is "engaged" or "resumable")
        {
            if (verifying || view.Choices.Length != 0 || view.Unclear is not null)
                throw new InvalidDataException("在办表态不能混入新行动或澄清。");
            return await Weigh(model, view, cancellation).ConfigureAwait(false);
        }
        if (!verifying && view.Unclear is not null) return await Clarify(model, view, cancellation).ConfigureAwait(false);
        var prompts = view.Prompts;
        var dialog = Open(model, view, verifying);
        AgendaEdit? note = null;
        bool firstPass = true;
        ToolAnswer Read(ToolCall call)
        {
            if (call.Name == "read_earlier")
            {
                Object(call.Arguments);
                return new(view.Earlier.Length > 0 ? Fill(prompts.EarlierResult, "records", view.Earlier) : prompts.NoEarlier);
            }
            if (call.Name != "arrange") throw new InvalidDataException("本阶段不接受重新表态工具。");
            var proposed = Decode(call.Arguments, view.Choices, view.CanName, view.Basis is not null,
                view.Person is not null, out bool outside);
            if (outside)
            {
                if (!firstPass || prompts.ChoiceIssue is null)
                    throw new InvalidDataException("任务序号不在本次视野中。");
                var count = view.Choices.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return new(Fill(prompts.Retry, "issue", Fill(prompts.ChoiceIssue, "count", count)), true);
            }
            string? issue = proposed is null ? prompts.ExpiredName : Clarification(proposed, view.Mode, prompts);
            if (proposed?.Judgment is { } j && (j.About != view.Person || j.View.Length == 0))
                issue = Fill(prompts.PersonHint, "person", view.Person!);
            if (proposed is null || issue is not null)
            {
                if (!firstPass) throw new InvalidDataException("不能在这个阶段改写任务。");
                return new(Fill(prompts.Retry, "issue", issue ?? prompts.ExpiredName), true);
            }
            if (firstPass && !prompts.AllowOpenGoals && proposed is { Edit: "start", Steps.Length: 0 } && view.Choices.Length > 0)
                return new(prompts.NoSteps, true);
            note = proposed;
            string next = note.Steps.FirstOrDefault() is { } first ? Fill(prompts.FirstStep, "first", first) : "";
            return new(Fill(prompts.StagedResult, "next", next));
        }

        if (!verifying)
        {
            await dialog.UseCheckedAsync(view.Earlier.Length == 0 ? "arrange" : "required", Read, cancellation).ConfigureAwait(false);
            firstPass = false;
            if (note is null) await dialog.UseCheckedAsync("arrange", Read, cancellation).ConfigureAwait(false);
        }
        var answer = await dialog.FinishAsync(false, cancellation).ConfigureAwait(false);
        if (answer.Length > 200 || answer.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
            throw new InvalidDataException("最终意图不合规。");
        var decision = new RoleDecision(answer, note);
        view.Exchange?.Capture(decision, dialog.Seal());
        return decision;
    }
}
