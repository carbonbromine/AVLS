// ============================================================================
// 模块分层：Test / Mind 结果发布（全局命名空间）
// 文件职责：在全部验收成功后汇合两组实测数据，保持 Markdown、独立 HTML 和原始记录的关联。
// ============================================================================

using System.Text;
using System.Text.Json;

internal static partial class Program
{
    // 发布只消费已封存的执行数据。禁止基于模板内容倒推运行结论。
    private static void Publish(string dir, string template, DayResult[] days,
        Measurement[] measures, object host, IReadOnlyList<CheckResult> checks)
    {
        string FileAt(string name) => Path.Combine(dir, name);
        // 1. 先检查集成记录是否存在、断言是否通过、编号是否冲突。
        var real = JsonSerializer.Deserialize<CheckResult[]>(File.ReadAllText(FileAt("integration.json")))
            ?? throw new InvalidDataException("集成结果为空，不能发布报告。");
        var all = checks.Concat(real).ToArray();
        if (!real.Any() || all.Any(c => !c.Passed) || all.DistinctBy(c => c.Id).Count() != all.Length)
            throw new InvalidOperationException("检查未完成或编号不唯一。");
        var info = new { checks = all, days, measures, host };
        // 2. 嵌入脚本时保留默认转义，避免诊断文本意外闭合脚本标签。
        var payload = JsonSerializer.Serialize(info, new JsonSerializerOptions { IncludeFields = true });
        var html = File.ReadAllText(template).Replace("/*DATA*/null", payload);
        File.WriteAllText(FileAt("index.html"), html);
        // 3. 用同一批断言和计时结果生成文字版，避免另跑一次造成数据偏差。
        var md = new StringBuilder();
        void Line(string text = "") => md.AppendLine(text);
        Line("# LC Mind · 虚拟测试报告");
        Line();
        Line($"**通过 {all.Length}/{all.Length} 项检查**，含 {checks.Count} 项独立运行时检查与 {real.Length} 项 Framework 集成检查。288 组参数比对合计为 A13 一项。");
        Line();
        // A01、A02 分别是全量规划和按需规划，统计应取本轮轨迹对应的日汇总。
        var control = days[0].Totals;
        var demand = days[1].Totals;
        int saved = control.Starts - demand.Starts;
        Line($"默认日有 {demand.Raw} 条外部读数，合并交付 {demand.Delivered} 条，普通评分 {demand.Scored} 次。"
            + $"控制组与按需组分别启动 {control.Starts} 次和 {demand.Starts} 次完整思考，"
            + FormattableString.Invariant($"减少 {saved} 次（{100.0 * saved / control.Starts:F1}%）。")
            + $"默认组包含 {demand.External} 次外界触发、{demand.Due} 次条件到期、{demand.Autonomous} 次自由提问，另有 {demand.Protected} 次独立保护。");
        Line();
        Line("## 一、如何复跑");
        Line();
        Line("使用本项目的 `run-tests.ps1`。先以 Release 编译，再运行 Integration 和 Simulation。前者装配真实 Framework、手动时钟和 Activity，后者使用单线程离线宿主，复用输入带、接纳、排期与能力规划代码。功能包、时延、感知源、授权主体和业务提供方均为测试替身。");
        Line();
        Line("用 `dotnet test LC-Mind.slnx -c Release -m:1 --logger \"console;verbosity=normal\"` 可以按编号查看同一套断言。本文仅统计行为检查，另行执行的工程规范检查不计入本文的通过数。");
        Line();
        Line("24 小时从零时开始，背景声由 07:00 至 23:00 共 96 段组成。每段先合并相同读数，另保留脚步、敲门等事件。角色只在有变化或到期时执行。独立标注只在事后核对。真实 Framework 重放使用同一份合并后输入，内部条件在装配时提供。O01、O02 单独验证启动后的线索变更。");
        Line();
        Line("## 二、整日对照");
        Line();
        Line("| 情境 | 原始 | 交付 | 评分 | 外界触发 | 到期 | 自主新题 | 总启动 | 保护 | 漏提 |");
        Line("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var day in days)
        {
            var s = day.Totals;
            Line($"| {day.Config.Name} | {s.Raw} | {s.Delivered} | {s.Scored} | {s.External} | {s.Due} | {s.Autonomous} | {s.Starts} | {s.Protected} | {s.Missed}/{s.Marked} |");
        }
        Line();
        Line("默认五项标注为风扇明确停止、敲门、饥饿、未回复核对和约定复核。门槛 75 漏掉停转，90 又漏掉敲门。失联时没有明确停转，分母减一。安静日没有等待回复。关掉回顾不会让漏提上升，却会失去两次自主提问。建议将 60 保留为此数据集的起点，真实场景另作校准。");
        Line();
        Line("## 三、重伤、授权与包协作");
        Line();
        Line("F07–F09 验证已经开工的场景。无效许可被拒绝，有效许可只启动一次工作。工作五秒时注入重伤，容量所有者在同一事务内要求 Activity 重算投入，再向 Mind 投递保护信号。投入从 80 降到 0，阶段进入 Waiting。继续推进十秒，累计工作仍为五秒。此处未发显式 Pause，未模拟恢复治疗。");
        Line();
        Line("F10 使用独立场景，重伤发生在许可发出之前。Mind 作废待审意图，后续对原意图的审批返回 Stale，未向 Activity 交付活动。");
        Line();
        Line("R01–R32 中 W 为窗口，P 为预测，B 为路段基准，L 为本地估算，J0 与 J1 分别代表初次比较及带偏好复核，H 为偏好来源。P 在 300 模拟毫秒整返回算超时。能改道就复用窗口，剩余预算不足则停在未决。");
        Line();
        Line("## 四、离线耗时与分配");
        Line();
        Line("单线程预热每种情境 24 天，轮换顺序测 15 批，每批 80 天。列出每批平均每模拟日的耗时中位数、最大值与分配量中位数。包含角色创建、来源重复读数归并、调度、普通筛选与固定同步能力。排除装配、输入带生成、日志写盘、真实框架推进与远程请求。");
        Line();
        Line("| 情境 | 中位耗时（毫秒） | 最慢批均值（毫秒） | 分配量（KiB） |");
        Line("|---|---:|---:|---:|");
        foreach (var group in measures.GroupBy(x => x.Name))
        {
            var ms = group.Select(x => x.MillisecondsPerDay).Order().ToArray();
            var bytes = group.Select(x => x.BytesPerDay).Order().ToArray();
            Line(FormattableString.Invariant($"| {group.Key} | {ms[ms.Length/2]:F4} | {ms[^1]:F4} | {bytes[bytes.Length/2]/1024.0:F1} |"));
        }
        Line();
        Line("计时来自 Stopwatch，分配量来自 GC.GetAllocatedBytesForCurrentThread。分配量并非常驻内存。这组小样例每题调用一个同步包。性能数字不能推算多角色规模、整机节省比例或模型费用。T10 只运行了名额分配器。");
        Line();
        Line("## 五、检查逐项记录");
        Line();
        Line("| 编号 | 结果 | 过程与观测 |");
        Line("|---|---|---|");
        foreach (var c in all) Line($"| {c.Id} | 通过 | {c.Detail.Replace("|", "／")} |");
        Line();
        Line("[交互报告](index.html) · [整日轨迹](days.json) · [离线断言](checks.json) · [集成断言](integration.json) · [计时原始数据](bench.json) · [项目接入与已知限制](../README.md)");
        File.WriteAllText(FileAt("测试报告.md"), md.ToString());
        Console.WriteLine($"All {all.Length} checks passed");
    }
}
