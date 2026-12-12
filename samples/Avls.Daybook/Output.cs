// ============================================================================
// 模块分层：Sample - 角色与审计视图（Avls.Daybook）
// 文件职责：分别展示选择、观察、追因和模型提示。人工决策时只显示本轮角色自己的资料。
// ============================================================================

using Avls.Decisions;
using Avls.LifeModel;
using Avls.Town;

namespace Avls.Daybook;

internal static class Output
{
    internal static string Time(long ticks)
    {
        var t = TimeSpan.FromTicks(ticks);
        return $"D{t.Days + 1} {t.Hours:D2}:{t.Minutes:D2}:{t.Seconds:D2}";
    }

    internal static void Show(TownSession town, Options cli)
    {
        var frames = town.Frames;
        if (cli.Has("prompt"))
        {
            int index = cli.Number("prompt", 1) - 1;
            if (index < 0 || index >= frames.Count) throw new ArgumentException("该轮没有外部决定。");
            var prompt = PromptComposer.Compose(frames[index].View);
            Console.WriteLine(prompt.System);
            Console.WriteLine(prompt.User);
        }
        if (!cli.Has("summary"))
        {
            var chosen = frames.ToDictionary(f => f.EntryId, f => f.Proposal);
            bool all = cli.Has("trace") || cli.Has("why");
            var rows = cli.Has("why") ? town.Explain(cli.Number("why", 0)) : town.Events;
            foreach (var e in rows)
            {
                var fact = e.Fact;
                if (!all && fact.Kind is not ("decision" or "perceived" or "belief" or "habit" or "interrupt")) continue;
                string source = chosen.TryGetValue(e.Id, out var proposal)
                    ? $"{proposal.By} {proposal.Note}" : $"{e.Source}.{fact.Kind}";
                string parents = all && fact.Parents.Length > 0 ? $" ← {string.Join(',', fact.Parents)}" : "";
                string memory = all && e.MemoryId > 0 ? $" · M{e.MemoryId}" : "";
                Console.WriteLine($"#{e.Id,-4} {Time(e.At)} {fact.Actor} [{source}] {fact.Detail}{memory}{parents}");
            }
        }
        var ledger = town.Accounts();
        Console.WriteLine($"{Time(town.Now.Ticks)} · {town.Events.Count} 条证据 · {frames.Count} 次外部选择 · {ledger.Count} 笔交易");
        foreach (var p in town.World().People)
        {
            var job = town.Job(p.Actor);
            var book = town.Notebook(p.Actor);
            long cash = ledger.Accounts.Single(a => a.Name == p.Actor).Cents;
            string place = p.Place == "road" ? $"前往 {p.Destination} 途中" : p.Place;
            Console.WriteLine($"{p.Actor} @ {place} · 核对 {job.Checked}/{job.Entered} · 错误 {job.Errors}，检出 {job.Detected} · 余额 {cash / 100m:F2} 元");
            if (book.LastVisit < 0) continue;
            var album = town.Album(p.Actor);
            string draft = book.Source > 0 ? $" · 尚未整理{book.Draft}素材" : "";
            string drawing = album.Page == 0 ? "" : $" · {album.Subject}{(album.Outline > 0 ? "待上色" : "待勾线")}";
            Console.WriteLine($"  手记 {book.Pages} 页 · 收录 {book.Species.Length} 种 · 图卡 {album.Cards} 张{draft}{drawing}");
        }
    }
}

internal sealed class ConsolePolicy : IPolicy
{
    /// <summary>询问本轮选择，只投影人物可见信息。输入 q 或关闭输入流会停止会话。</summary>
    /// <param name="view">人物自己的当前视角。</param>
    /// <param name="cancellationToken">在读取下一行前检查停止信号。</param>
    /// <returns>已绑定本轮机会的人工提案。</returns>
    public ValueTask<Proposal> ChooseAsync(Perspective view, CancellationToken cancellationToken = default)
    {
        var scene = view.Scene;
        Console.WriteLine($"{Output.Time(view.At)} {view.Self.Card.Name} · {scene.Map.Single(p => p.Id == scene.Place).Name} · 余额 {view.Cash / 100m:F2} 元 · {view.Reason}");
        if (scene.Peers.Length > 0) Console.WriteLine($"  在场 · {string.Join('、', scene.Peers)}");
        foreach (var item in scene.Items) Console.WriteLine($"  可见 · {item.Name}（{item.Container}，归属 {item.Owner}）");
        foreach (var need in view.Needs) Console.WriteLine($"  感受 · {need.Text}");
        foreach (var memory in view.Memories) Console.WriteLine($"  {memory.Kind} · {memory.Text}");
        foreach (var (o, i) in view.Offers.Select((o, i) => (o, i + 1)))
            Console.WriteLine($"  {i,2}. {o.Title}（{o.Minutes} 分钟，{o.Cents / 100m:F2} 元）");
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Console.Write("输入编号，可在空格后附一句角色想法。输入 q 退出 > ");
            var line = Console.ReadLine()?.Trim();
            if (line is null or "q") throw new OperationCanceledException();
            var fields = line.Split(' ', 2);
            string text = fields.Length == 1 ? "" : fields[1];
            if (int.TryParse(fields[0], out int index) && index > 0 && index <= view.Offers.Length
                && text.Length <= 96 && !text.Any(char.IsControl))
                return ValueTask.FromResult(new Proposal(new(view.Offers[index - 1].Act, text)));
        }
    }
}
