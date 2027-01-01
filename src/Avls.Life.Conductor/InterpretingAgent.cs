// ============================================================================
// 模块分层：Domain / Conductor（Avls.Life.Conductor）
// 文件职责：将独立的解释模型接入有限工具对话，在语义定稿前核对序号、对象唯一性与正文边界。
// ============================================================================

using Avls.Life.Agent;
using Avls.Life.Dm;

namespace Avls.Life.Conductor;

/// <summary>解释者的短期对话。只看本次语义投影与可选的一轮澄清，不共享角色的笔记和工具。</summary>
/// <param name="model">只供解释通道使用的模型连接。</param>
/// <param name="refine">默认允许按需另行核对顺序或回想主题，独立分类评估时可关闭。</param>
/// <param name="reviewAll">默认按风险复核。开启后在每份合规初判后再请求一次最终分类。</param>
/// <param name="prompts">由解释服务单独注入的静态文字。</param>
/// <param name="keepUnordered">只有可选顺序在一次补正后仍重复或缺一项时，保留复合分类，交由本人重新表达。</param>
/// <remarks>初判后始终运行本地条件核对，按歧义与授权风险决定是否由模型复查。顺序和回忆线索另用独立上下文。</remarks>
public sealed class InterpretingAgent(IAgentModel model, bool refine = true, bool reviewAll = false,
    MeaningPrompts? prompts = null, bool keepUnordered = false) : IClarifyingInterpreter
{
    private readonly MeaningPrompts _prompts = prompts ?? MeaningPrompts.Default;
    private AgentTool Check => new("check_reading",
        _prompts.Description,
        """
        {"type":"object","properties":{"kind":{"type":"string","enum":["now","later","wait","recall","negative","ambiguous","multiple","conditional","unsupported"]},
        "pick":{"type":"integer","minimum":0,"maximum":16}},"required":["kind","pick"],"additionalProperties":false}
        """);

    private string CheckSelection(MeaningInput input, Meaning tentative)
    {
        if (tentative.Pick == 0)
            return input.HasWords ? _prompts.WordsOnly :
                _prompts.NoChoice;
        var option = input.Options[tentative.Pick - 1];
        if (input.Options.Count(o => o.Phrase == option.Phrase) != 1)
            return _prompts.Duplicate;
        if (option.NeedsWords != input.HasWords)
            return option.NeedsWords ? _prompts.Missing : _prompts.Surplus;
        if (option.NeedsWords && tentative.Kind == "later") return _prompts.Deferred;
        return new PromptTemplate(_prompts.Selected, 2400).Render(
            new Dictionary<string, string> { ["phrase"] = option.Phrase });
    }

    // 跳过的只是重复询问模型。确定性复核始终运行。单选改写还要经过本人核对，不能借省略请求扩大授权。
    private static bool NeedsReview(MeaningInput input, Meaning reading)
    {
        if (input.Clarifying is not null || input.HasWords || reading.Kind is "ambiguous" or "multiple" ||
            input.Options.Any(o => o.NeedsWords) || input.Options.DistinctBy(o => o.Phrase).Count() != input.Options.Length)
            return true;
        if (reading.Pick == 0 || reading.Kind == "later") return false;
        return input.Utterance.TrimEnd().TrimEnd('。').TrimEnd() == input.Options[reading.Pick - 1].Phrase;
    }

    /// <summary>每次调用都有独立工具历史。最终格式、作用范围和实际授权仍在原有解释与事务中核验。</summary>
    /// <param name="input">没有世界目标、个人备忘或消息正文的输入。</param>
    /// <param name="cancellation">整个解释阶段的共享截止信号。</param>
    /// <returns>不具有执行权的语义建议。</returns>
    /// <exception cref="InvalidDataException">提议不在当轮范围内、协议不符或补正后仍不完整。</exception>
    /// <exception cref="OperationCanceledException">调用方取消或超过整个解释阶段的期限。</exception>
    public Task<Meaning> InterpretAsync(MeaningInput input, CancellationToken cancellation)
    {
        var copy = input with { Options = [.. input.Options] };
        Meaning? primary = null;
        async Task<string> First(string instruction, string data, CancellationToken token)
        {
            var dialogue = new ToolDialog(model, instruction + _prompts.Review, data, Check);
            string? initial = null;
            Meaning? reading = null;
            await dialogue.UseAsync(Check.Name, call =>
            {
                initial = call.Arguments;
                reading = MeaningInterpreter.Parse(initial, copy.Options.Length);
                return CheckSelection(copy, reading);
            }, token).ConfigureAwait(false);
            if (initial is null || reading is null) throw new InvalidDataException("缺少初判。");
            if (!reviewAll && !NeedsReview(copy, reading))
            {
                primary = reading;
                return initial;
            }
            string answer = await dialogue.FinishAsync(true, token).ConfigureAwait(false);
            primary = MeaningInterpreter.Parse(answer, copy.Options.Length);
            return answer;
        }
        async Task<string> Further(string instruction, string data, CancellationToken token)
        {
            // 一次补正只给出格式约束。不能复制错误建议、补造选项、重新要求角色选择，或改变已经确认的首轮类别。
            var agreed = primary ?? throw new InvalidDataException("缺少首轮解释。");
            string answer = await new ToolDialog(model, instruction, data).FinishAsync(true, token).ConfigureAwait(false);
            try { MeaningInterpreter.Refine(agreed, answer, copy.Options.Length); }
            catch (InvalidDataException)
            {
                string correction = agreed.Kind == "multiple"
                    ? _prompts.OrderRepair
                    : _prompts.RecallRepair;
                return await new ToolDialog(model, instruction + "\n" + correction, data)
                    .FinishAsync(true, token).ConfigureAwait(false);
            }
            return answer;
        }
        return new MeaningInterpreter(Further, refine, First, _prompts, keepUnordered).InterpretAsync(copy, cancellation);
    }
}
