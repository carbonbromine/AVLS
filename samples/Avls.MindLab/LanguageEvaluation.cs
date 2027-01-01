// ============================================================================
// 模块分层：Sample - MindLab（Avls.MindLab）
// 文件职责：单独检验解释通道，先固定输入与预期，再逐条请求真实服务。没有角色或业务执行权。
// ============================================================================

using System.Text.Json;
using Avls.Life.Agent;
using Avls.Life.Conductor;
using Avls.Life.Dm;

namespace Avls.MindLab;

internal static partial class Program
{
    // 标签和预期只保留在评估器端。输入与正式语义通道共用同一份投影协议和输出验证。
    private sealed record Example(string Id, MeaningInput Input, Meaning Expected);
    private sealed record Judgment(Example Example, Meaning Actual, Meaning? Initial, AgentCall[]? Calls);
    private sealed record Evaluation(string Source, int Calls, long Tokens, Judgment[] Results, ServiceUsage Meter,
        bool WithTools, bool FullReview = true, bool PrimaryOnly = true);
    private sealed record Pair(long Turn, string ClassicChoice, Meaning? ClassicReading);
    private sealed record Comparison(string Source, int Calls, long Tokens, ServiceUsage ClassicRole, ServiceUsage ClassicDm,
        ServiceUsage AgentRole, ServiceUsage AgentDm, Pair[] Results);

    // 在全部模拟帧重新验算通过之后，用同一观察和同一解释问题测量兼容通道。绝不把新回答送入业务。
    // 两种机制使用各自的提示和调用数。这是整条通道的用量对照，不能单独证明某一段的因果作用。
    private static async Task<int> CompareClassic(string key, List<Frame> frames, string output)
    {
        using var roleModel = new DeepSeekModel(key);
        using var dmModel = new DeepSeekModel(key);
        var actor = new Character(roleModel);
        var dm = new MeaningInterpreter(dmModel.CompleteJsonAsync);
        var calls = frames.SelectMany(f => f.Agent!.Calls).ToArray();
        ServiceUsage Measured(string channel) => calls.Where(c => c.Channel == channel)
            .Aggregate(new ServiceUsage(), (sum, call) => sum.Add(call.Meter));
        List<Pair> pairs = [];
        foreach (var frame in frames)
        {
            var c = frame.Cycle;
            if (c.Turn == 0) continue;
            string choice = c.Verifying ? await actor.ReviewAsync(c.Experience, default) :
                await actor.DecideAsync(c.Experience, default);
            // 即使角色这次说了另一句话，解释对照仍必须使用已归档的原句，不能混用新回答。
            var answer = c.Interpretation is { } prior
                ? await dm.InterpretAsync(prior.Input with { Clarifying = null }, default) : null;
            pairs.Add(new(c.Turn, choice, answer));
        }
        var control = roleModel.Usage.Add(dmModel.Usage);
        var test = Measured("role").Add(Measured("dm"));
        await WriteNew(output, new Comparison("DeepSeek", control.Calls, control.Total, roleModel.Usage, dmModel.Usage,
            Measured("role"), Measured("dm"), [.. pairs]));
        ShowMeter("原有角色", roleModel.Usage);
        ShowMeter("原有解释", dmModel.Usage);
        ShowMeter("对照实测合计", control);
        ShowMeter("原工具记录合计", test);
        return 0;
    }

    // 初次归档的测评只运行了首轮分类和全量语义复核。读取那一份记录时保留原策略，不推测未来结果。
    private static async Task<int> ReplayEvaluation(string file)
    {
        if (new FileInfo(file) is not { Exists: true, Length: <= 2_000_000 }) return Error("找不到有效评估。");
        var data = JsonSerializer.Deserialize<Evaluation>(await File.ReadAllTextAsync(file), Json);
        if (data is not { Source: "DeepSeek", WithTools: true, Results.Length: >= 1 and <= 32 })
            return Error("只接受含逐次工具调用的评估。");
        var tape = new Tape();
        var dm = new InterpretingAgent(tape.EvaluationModel(), refine: !data.PrimaryOnly, reviewAll: data.FullReview);
        var usage = new ServiceUsage();
        foreach (var row in data.Results)
        {
            if (row?.Example?.Input is not { Utterance: not null, Options: not null } input ||
                input.Options.Any(o => o?.Phrase is null) || row.Calls is not { Length: >= 1 and <= 4 })
                return Error("评估输入或调用缺失。");
            tape.Begin(new(null, row.Calls));
            var actual = await dm.InterpretAsync(input, default);
            var calls = tape.End().Calls;
            var initial = MeaningInterpreter.Parse(calls[0].Tools.Single().Arguments, input.Options.Length);
            if (actual != row.Actual || initial != row.Initial) return Error("评估结论不一致。");
            foreach (var call in calls) usage = usage.Add(call.Meter);
        }
        if (usage != data.Meter || data.Calls != usage.Calls || data.Tokens != usage.Total)
            return Error("评估用量不一致。");
        Console.WriteLine($"离线核对 {data.Results.Length} 条解释和 {usage.Calls} 次调用，未访问语言服务。");
        return 0;
    }

    private static async Task<int> Evaluate(string key, string file, string output, bool primaryOnly, bool classic, bool fullReview)
    {
        if (new FileInfo(file) is not { Exists: true, Length: <= 200_000 }) return Error("没有合法的语义评估文件。");
        var examples = JsonSerializer.Deserialize<Example[]>(await File.ReadAllTextAsync(file), Json);
        if (examples is not { Length: >= 1 and <= 32 } || examples.Any(e => e is null ||
            string.IsNullOrWhiteSpace(e.Id) || e.Expected is null || e.Input?.Options is null ||
            string.IsNullOrWhiteSpace(e.Input.Utterance) || e.Input.Utterance.Length > 200 ||
            e.Input.Options.Any(o => o is null || string.IsNullOrWhiteSpace(o.Phrase) || o.Phrase.Length > 40) ||
            !e.Expected.Fits(e.Input.Options.Length)) || examples.DistinctBy(e => e.Id).Count() != examples.Length)
            return Error("语义评估需要一到三十二条有唯一编号和合法预期的样本。");

        using var model = new DeepSeekModel(key);
        var tape = classic ? null : new Tape(model, model);
        IMeaningInterpreter interpreter = tape is null ? new MeaningInterpreter(model.CompleteJsonAsync, refine: !primaryOnly)
            : new InterpretingAgent(tape.EvaluationModel(), refine: !primaryOnly, reviewAll: fullReview);
        List<Judgment> results = [];
        foreach (var example in examples)
        {
            tape?.Begin(null);
            Meaning actual;
            try { actual = await interpreter.InterpretAsync(example.Input, CancellationToken.None); }
            catch (Exception e) when (e is InvalidDataException or JsonException or HttpRequestException)
            {
                ShowMeter("中断前解释", model.Usage);
                tape?.Diagnose();
                throw;
            }
            var trace = tape?.End().Calls;
            var initial = trace is null ? null :
                MeaningInterpreter.Parse(trace[0].Tools.Single().Arguments, example.Input.Options.Length);
            results.Add(new(example, actual, initial, trace));
            Console.WriteLine($"{example.Id}  {actual.Kind} {actual.Pick}  {(actual == example.Expected ? "一致" : "有差异")}");
        }

        // 分类错误也原样保存。检查下游是否会执行需要另一个拥有真正业务插件的集成实验。
        await WriteNew(output, new Evaluation("DeepSeek", model.Completed, model.Tokens, [.. results], model.Usage,
            !classic, fullReview, primaryOnly));
        ShowMeter("解释", model.Usage);
        int matched = results.Count(r => r.Example.Expected == r.Actual);
        Console.WriteLine($"完整分类一致 {matched}/{results.Count}，调用 {model.Completed} 次，共 {model.Tokens} tokens。");
        return 0;
    }
}
