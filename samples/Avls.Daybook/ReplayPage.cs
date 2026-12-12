// ============================================================================
// 模块分层：Sample - 本地实验回放（Avls.Daybook）
// 文件职责：分开导出每轮实际交给人物的投影、提交证据和终态，页面离线使用，不包含网络凭证或服务原始响应。
// ============================================================================

using System.Text.Json;
using Avls.Decisions;
using Avls.Town;

namespace Avls.Daybook;

internal static class ReplayPage
{
    // 首轮组装的两段消息与命令行 --prompt 同源。离线策略没有调用模型，页面仅以此预览它可知的材料。
    private static object FrameData(TownSession town, Frame frame, int index)
    {
        var view = frame.View;
        var answer = frame.Proposal;
        ChatPrompt? prompt = null;
        try { prompt = PromptComposer.Compose(view); }
        catch (ArgumentOutOfRangeException) { } // 超额时明确标注，仍可检查真实行动及审计记录。
        var choice = Array.FindIndex(view.Offers, o => o.Act == answer.Intent.Act);
        return new
        {
            frame.EntryId, Number = index + 1, Choice = choice + 1, view.Turn,
            answer.By, answer.Note, answer.Intent.Belief, view.Reason,
            Place = view.Scene.Map.Single(p => p.Id == view.Scene.Place).Name,
            view.Cash, view.Self.Stress, view.Self.Trust, view.Self.WaterHabit,
            Feelings = view.Needs.Select(n => n.Text),
            Recent = view.Observations.Select(o => new { o.At, o.Text }),
            Recall = view.Memories.Select(m => new
            {
                m.Id, m.At, m.Text, m.Kind, m.Sources,
                // 仅在审计页面投影证据编号。反思指向多段原始亲历，信念只能指向说出它的时刻。
                Origins = (m.Sources.Length > 0 ? m.Sources : [m.Id])
                    .Select(id => town.MemoryOrigin(view.Actor, id)).OfType<long>()
            }),
            Prompt = prompt?.User
        };
    }

    private static string Resource(string name)
    {
        var assembly = typeof(ReplayPage).Assembly;
        using var stream = assembly.GetManifestResourceStream($"Avls.Daybook.Replay.{name}")
            ?? throw new InvalidOperationException($"缺少内置的回放资源 {name}。");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    internal static async Task SaveAsync(string file, TownSession town, Recording recording)
    {
        // 1. 一次读取各自副本。审计视角可以跨人追因，人物的记忆和提示词始终对应当时的单个观察。
        var config = recording.Scenario;
        var frames = town.Frames;
        var world = town.World();
        var ledger = town.Accounts();
        var data = new
        {
            config.Seed, Start = config.StartMinute * TimeSpan.TicksPerMinute, recording.Until, recording.Digest, recording.Version,
            People = config.People.Select(p => new
            {
                p.Id, p.Self.Card.Name, p.Self.Card.Goal,
                Location = world.People.Single(l => l.Actor == p.Id),
                Cash = ledger.Accounts.Single(a => a.Name == p.Id).Cents,
                Job = town.Job(p.Id), Book = town.Notebook(p.Id), Album = town.Album(p.Id), Activity = town.Status(p.Id)
            }),
            Ledger = ledger, world.Items, world.Resolved,
            Names = config.District.Catalog.ToDictionary(t => t.Kind, t => t.Name),
            Events = town.Events.Select(e => new { e.Id, e.At, e.Source, e.Fact.Actor, e.Fact.Kind, e.Fact.Detail, e.Fact.Parents, e.MemoryId }),
            Frames = frames.Select((frame, index) => FrameData(town, frame, index)),
            System = frames.Count > 0 ? PromptComposer.Compose(frames[0].View, int.MaxValue).System : ""
        };

        // 2. 只把编码后的 JSON 放进只读数据区，保留 HTML 敏感字符转义。脚本按文本节点显示人物输入。
        var options = Recording.Json();
        options.WriteIndented = false;
        string json = JsonSerializer.Serialize(data, options);
        if (json.Contains('<')) throw new InvalidDataException("未能安全编码回放文本。");
        string html = Resource("index.html").Replace("/* STYLE */", Resource("style.css"))
            .Replace("/* SCRIPT */", Resource("viewer.js")).Replace("<!-- DATA -->", json);
        await Options.WriteAsync(file, html);
        Console.WriteLine($"回放已生成 · {Path.GetFullPath(file)}");
    }
}
