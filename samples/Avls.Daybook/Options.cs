// ============================================================================
// 模块分层：Sample - 实验选项（Avls.Daybook）
// 文件职责：解析命令行、设置对照组并从非回显输入读取可选的模型凭证。
// ============================================================================

using System.Text;
using System.Text.Json;
using Avls.Town;
using Avls.WorldCore;

namespace Avls.Daybook;

internal sealed class Options
{
    internal const string Help = """
        AVLS · 生活实验
        --case office|pair|healthy|empty|stocked|broke|no-meter|no-water
        --seed 整数     --minutes 模拟分钟数（默认 180，加载时默认 0）
        --compare 组数         连续种子固定工作 54 分钟，只改变病程，可配 --seed
        --export-config 文件   导出可编辑初态并退出
        --config 文件          从 JSON 初态启动
        --manual               逐轮人工选择
        --deepseek             使用 DEEPSEEK_API_KEY 或隐藏输入，失败后明确切到离线
        --calls 次数           联网请求上限，含重试，默认 12
        --model 模型名         默认 deepseek-flash
        --trace                显示全部客观证据和直接父节点
        --why 事件编号         只显示该事件及其前因
        --prompt 轮序          显示第几次决定的真实输入投影，从 1 起
        --html 文件            导出包含主观观察、因果与终态的独立回放页
        --save 文件            保存可重演 JSON
        --load 文件            无模型重演并校验，可用 --minutes 追加运行
        --before 轮序          校验 --load 的母本，从该次决定前分叉，配合 --minutes 指定后续时长
        --summary              只打印汇总
        """;

    private readonly Dictionary<string, string> _values = [];
    internal Options(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException("选项须以 -- 开头。");
            string name = args[i][2..];
            string value = name switch
            {
                "deepseek" or "manual" or "help" or "trace" or "summary" => "",
                "case" or "config" or "export-config" or "seed" or "minutes" or "calls" or "model" or "why"
                    or "prompt" or "save" or "load" or "before" or "compare" or "html"
                    when i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) => args[++i],
                _ => throw new ArgumentException("未知选项或缺少参数，请查看 --help。")
            };
            if (!_values.TryAdd(name, value)) throw new ArgumentException("同一选项不能重复传入。");
        }
        if (Has("deepseek") && Has("manual")) throw new ArgumentException("一次只能使用一种决策方式。");
        if (Number("calls", 12) <= 0) throw new ArgumentException("--calls 必须是正整数。");
        if (Has("before") && !Has("load")) throw new ArgumentException("分叉需要用 --load 提供母本。");
        if (Has("before") && Get("save") is { } output && Get("load") is { } input &&
            Path.GetFullPath(input).Equals(Path.GetFullPath(output), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("分叉请保存到另一个路径，以便对照母本。");
        if (Get("config") is { } config && Get("save") is { } recording &&
            Path.GetFullPath(config).Equals(Path.GetFullPath(recording), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("存档和初态需要使用不同的文件。");
        if (Get("html") is { } html && new[] { "config", "save", "load" }.Select(Get).OfType<string>()
            .Any(path => Path.GetFullPath(path).Equals(Path.GetFullPath(html), StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("回放页面不能覆盖初态或存档文件。");
        if (Has("compare") && _values.Keys.Any(k => k is not ("compare" or "seed")))
            throw new ArgumentException("离线对照只支持 --compare 和 --seed。");
        if (Has("load") && (Has("case") || Has("config") || Has("seed") || Has("export-config")) ||
            Has("config") && (Has("case") || Has("seed"))) throw new ArgumentException("只允许一种初态来源。");
    }
    internal bool Has(string name) => _values.ContainsKey(name);
    internal string? Get(string name) => _values.GetValueOrDefault(name);
    internal int Number(string name, int fallback) => !Has(name) ? fallback : int.TryParse(Get(name), out int n)
        ? n : throw new ArgumentException($"--{name} 需要整数。");

    internal Scenario Scene()
    {
        if (Get("config") is { } path) return Load<Scenario>(path);
        var seed = Number("seed", 9);
        var scene = Scenario.Office(seed);
        var lin = scene.People[0];
        var district = scene.District;
        var which = Get("case") ?? "office";
        return which switch
        {
            "office" => scene,
            "pair" => Scenario.Colleagues(seed),
            "healthy" => scene with { People = [lin with { Growth = 0 }] },
            "empty" or "stocked" or "broke" => scene with
            {
                People = [lin with { Cash = which == "broke" ? 100 : lin.Cash }],
                District = district with { Visibility = 10000, Catalog = district.Catalog.Select(t =>
                    t.Use == Use.Measure ? t with { CabinetChance = which == "stocked" ? 10000 : 0 } : t).ToArray() }
            },
            "no-meter" => scene with { District = district with { Catalog = district.Catalog.Where(t => t.Use != Use.Measure).ToArray() } },
            "no-water" => scene with { District = district with { OfficeWater = false } },
            _ => throw new ArgumentException("未知场景，请查看 --help。")
        };
    }

    internal static T Load<T>(string path) => JsonSerializer.Deserialize<T>(File.ReadAllText(path), Recording.Json())
        ?? throw new InvalidDataException("文件内容为空。");

    internal static Task SaveAsync<T>(string path, T value) =>
        WriteAsync(path, JsonSerializer.Serialize(value, Recording.Json()));

    // 同目录写完并关闭后才替换旧文件。存档续跑或较大回放写入失败时，原有的完整副本仍可使用。
    internal static async Task WriteAsync(string path, string text)
    {
        var file = new FileInfo(path);
        var directory = file.Directory ?? throw new ArgumentException("需要指定输出文件名。");
        directory.Create();
        string temporary = Path.Combine(directory.FullName, Path.GetRandomFileName());
        bool created = false;
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                8192, useAsync: true))
            {
                created = true;
                await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
                await writer.WriteAsync(text);
            }
            File.Move(temporary, file.FullName, overwrite: true);
            created = false;
        }
        finally
        {
            if (created) File.Delete(temporary);
        }
    }

    internal static string Key()
    {
        if (Environment.GetEnvironmentVariable("DEEPSEEK_API_KEY") is { Length: > 0 } key) return key;
        if (Console.IsInputRedirected) throw new ArgumentException("非交互终端请提供 DEEPSEEK_API_KEY。");
        Console.Write("DeepSeek API 密钥（输入不回显） ");
        var secret = new StringBuilder();
        while (true)
        {
            var input = Console.ReadKey(intercept: true);
            if (input.Key == ConsoleKey.Enter) break;
            if (input.Key == ConsoleKey.Escape) throw new OperationCanceledException();
            if (input.Key == ConsoleKey.Backspace && secret.Length > 0) secret.Length--;
            else if (!char.IsControl(input.KeyChar)) secret.Append(input.KeyChar);
        }
        Console.WriteLine();
        return secret.ToString();
    }
}
