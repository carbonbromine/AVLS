// ============================================================================
// 模块分层：Sample - MindLab（Avls.MindLab）
// 文件职责：在整段档案离线核对后单独移除跨轮原文，测量同一批角色请求的实际输入成本。
// ============================================================================

using System.Text.Json;
using Avls.Life.Agent;

namespace Avls.MindLab;

internal static partial class Program
{
    private sealed record ControlInput(AgentPrompt Without, AgentCall Original, WindowSize Window);
    private sealed record MeasuredPair(string Choice, WindowSize Window, string OriginalHash, string ControlHash,
        ServiceUsage WithHistory, ServiceUsage WithoutHistory, bool ControlEnvelopeValid = true);
    private sealed record HistoryComparison(ServiceUsage WithHistory, ServiceUsage WithoutHistory, MeasuredPair[] Pairs);

    // 逐条重算原请求和仅移除前缀后的请求。用量只检查自洽，不把本地摘要当成服务商签名。
    private static async Task VerifyComparison(List<ControlInput> inputs, string path)
    {
        if (new FileInfo(path) is not { Exists: true, Length: <= 200_000 })
            throw new InvalidDataException("没有有效的对照记录。");
        var report = JsonSerializer.Deserialize<HistoryComparison>(await File.ReadAllTextAsync(path), Json);
        if (report?.Pairs is not { Length: > 0 and <= 36 } pairs || pairs.Length != inputs.Count)
            throw new InvalidDataException("对照记录与原始请求数量不同。");
        ServiceUsage original = new(), control = new();
        for (int i = 0; i < inputs.Count; i++)
        {
            var input = inputs[i];
            if (pairs[i] is not { } pair || pair.OriginalHash != input.Original.InputHash ||
                pair.ControlHash != Tape.Fingerprint(input.Without, true) || pair.OriginalHash == pair.ControlHash ||
                pair.Choice != input.Original.Choice || pair.Window != input.Window ||
                pair.WithHistory != input.Original.Meter ||
                pair.WithoutHistory is not { Calls: 1, Reported: 1, Hit: >= 0, Miss: >= 0, Prompt: > 0,
                    Completion: >= 0, Total: > 0 and <= int.MaxValue } other ||
                other.Hit > other.Prompt || other.Miss > other.Prompt || other.Prompt > other.Total ||
                other.Hit + other.Miss != other.Prompt || other.Completion != other.Total - other.Prompt)
                throw new InvalidDataException("对照输入、顺序或计量不符。");
            original = original.Add(pair.WithHistory);
            control = control.Add(other);
        }
        if (report.WithHistory != original || report.WithoutHistory != control)
            throw new InvalidDataException("对照汇总与逐请求计量不符。");
        Console.WriteLine($"离线核对相同本轮资料的 {inputs.Count} 对输入，差异仅为跨轮前缀。");
    }

    // 只处理最多十二帧的合成资料。所有对照回复立即弃置，不调用工具、不写角色历史、不重新选择世界轨迹。
    // 同批次的用户资料、工具调用及结果保持逐字相同。聚合时以实测输入量为分母，不能平均各轮百分比。
    private static async Task<int> CompareHistory(string key, List<ControlInput> inputs, string output)
    {
        if (inputs.Count is < 1 or > 36) return Error("缺少可做对照的请求，或超过三十六次对照上限。");
        using var model = new DeepSeekModel(key);
        List<MeasuredPair> pairs = [];
        ServiceUsage original = new(), control = new();
        foreach (var item in inputs)
        {
            var prompt = item.Without;
            string hash = Tape.Fingerprint(prompt, true);
            if (prompt.Prior is not null || prompt.Thinking || hash == item.Original.InputHash)
                throw new InvalidDataException("无法隔离跨轮历史。");
            var (meter, valid) = await model.MeasureAsync(prompt, CancellationToken.None);
            control = control.Add(meter);
            pairs.Add(new(prompt.Choice, item.Window, item.Original.InputHash, hash,
                item.Original.Meter, meter, valid));
            original = original.Add(item.Original.Meter);
        }
        await WriteNew(output, new HistoryComparison(original, control, [.. pairs]));
        Console.WriteLine($"已完成 {pairs.Count} 对角色输入测量，{pairs.Count(p => !p.ControlEnvelopeValid)} 次对照信封与原阶段不同。没有执行任何对照回复。");
        ShowMeter("原始跨轮", original);
        ShowMeter("去除跨轮", control);
        return 0;
    }
}
