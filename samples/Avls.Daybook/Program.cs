// ============================================================================
// 模块分层：Sample - 生活实验入口（Avls.Daybook）
// 文件职责：选择离线、交互或 DeepSeek 模式，加载可信的本地场景和存档，打印已提交结果。
// ============================================================================

using System.Text;
using System.Text.Json;
using Avls.Daybook;
using Avls.Decisions;
using Avls.Town;

Console.OutputEncoding = new UTF8Encoding(false);
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
try
{
    var cli = new Options(args);
    if (cli.Has("help"))
    {
        Console.WriteLine(Options.Help);
        return 0;
    }
    if (cli.Has("compare"))
    {
        await Comparison.RunAsync(cli.Number("seed", 0), cli.Number("compare", 1), stop.Token);
        return 0;
    }
    if (cli.Get("export-config") is { } configFile)
    {
        await Options.SaveAsync(configFile, cli.Scene());
        return 0;
    }

    // 重演先校验存档，再决定是否继续。默认路径完全离线，只有显式选择 DeepSeek 才读取凭据。
    var loaded = cli.Get("load") is { } source ? Options.Load<Recording>(source) : null;
    await using var town = loaded is null ? await TownSession.StartAsync(cli.Scene())
        : cli.Has("before") ? await loaded.ReplayBeforeAsync(cli.Number("before", 0), ct: stop.Token)
        : await loaded.ReplayAsync(ct: stop.Token);
    int minutes = cli.Number("minutes", loaded is null ? 180 : 0);
    if (minutes < 0) throw new ArgumentException("时长不能为负。");
    using var deepSeek = cli.Has("deepseek") && minutes > 0
        ? new DeepSeekPolicy(Options.Key(), cli.Number("calls", 12), cli.Get("model") ?? "deepseek-flash", new Planner())
        : null;
    IPolicy policy = deepSeek is not null ? deepSeek : cli.Has("manual") ? new ConsolePolicy() : new Planner();
    bool stopped = false;
    try { await town.RunUntilAsync(town.Now + TimeSpan.FromMinutes(minutes), policy, stop.Token); }
    catch (OperationCanceledException)
    {
        stopped = true;
        Console.Error.WriteLine("已在最近一次提交后停止，按选项保留已完成的进度。");
    }
    // 存档和回放取同一边界。主动停止也能保留已经完成的工作，不重发尚未提交的意图。
    if (cli.Has("save") || cli.Has("html"))
    {
        var recording = town.Record();
        if (cli.Get("save") is { } file) await Options.SaveAsync(file, recording);
        if (cli.Get("html") is { } html) await ReplayPage.SaveAsync(html, town, recording);
    }
    Output.Show(town, cli);
    if (deepSeek is not null)
    {
        Console.WriteLine($"DeepSeek 实际请求 {deepSeek.Calls}，采用 {deepSeek.Accepted}，服务报告 {deepSeek.ReportedTokens} tokens");
        if (deepSeek.Calls > 0 && deepSeek.Accepted == 0) return 3;
    }
    return stopped ? 130 : 0;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("已停止模拟。");
    return 130;
}
catch (Exception ex) when (ex is ArgumentException or JsonException or IOException or InvalidOperationException
    or InvalidDataException or UnauthorizedAccessException)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}
