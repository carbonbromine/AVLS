// ============================================================================
// 模块分层：Domain / Projects（Avls.Life.Projects）
// 文件职责：提供可独立出现、投入、保留和完成的一次性个人项目。只拥有项目状态，不替角色安排顺序。
// ============================================================================

using System.ComponentModel;
using System.Text.Json.Serialization;
using Avls.Framework;
using Avls.Life.Activity;
using Avls.Life.Mind;
using Avls.Life.Participation;

namespace Avls.Life.Projects;

/// <summary>由装配方提供的独立个人项目。每项单独发布，出现时间不保证本人会注意。</summary>
/// <param name="Id">本插件内唯一的目标及感知主题，使用一至二十四位字母、数字、下划线或短横线。</param>
/// <param name="Phrase">本人可辨认的肯定式做法，最多三十二字。</param>
/// <param name="Minutes">需要完整投入的逻辑分钟数，一至二百四十。</param>
/// <param name="AfterSeconds">自首次开始接收项目信息起经过的秒数，零至一天。</param>
/// <param name="Salience">成为可用机会时的感知显著度，一至一百。不能设定本人的决定。</param>
/// <param name="DiscloseTerms">是否向本人说明这是无报酬的个人项目。只影响知情条件，不改变实际结算。</param>
public sealed record ProjectSpec(string Id, string Phrase, int Minutes, int AfterSeconds = 0, int Salience = 55,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool DiscloseTerms = false);

/// <summary>提供者实际验收的项目。每个项目只有一份完成记录。</summary>
/// <param name="Id">已完成的项目。</param>
/// <param name="OperationKey">实际投入的原尝试。</param>
/// <param name="At">完整投入并核实项目仍开放的刻度。</param>
/// <param name="Effort">从全部获配区间累计的有效刻度。</param>
public sealed record ProjectReceipt(string Id, long OperationKey, long At, long Effort);

/// <summary>受信验收视图。没有开放的项目不对本人发布，当前可见项目也可能正在进行。</summary>
/// <param name="Offered">当前仍开放的目标。</param>
/// <param name="Finished">已完成的项目记录。</param>
public sealed record ProjectView(string[] Offered, ProjectReceipt[] Finished);

/// <summary>单角色的个人项目提供者。一至五项独立内容，各用自己的主题、目标和业务会话。</summary>
/// <remarks>装配方决定可出现的项目，本人当下决定是否投入。只能通过 Activity 获得参与和实际尝试键。</remarks>
[Plugin("projects")]
public sealed partial class ProjectPlugin : IAvlsPlugin
{
    private readonly ProjectSpec[] _items;
    private readonly ParticipationClock _clock;
    private readonly StateRef<long> _start = StateRef.Define("start", -1L);
    private readonly StateRef<ProjectView> _book = StateRef.Define<ProjectView>("book", new([], []));

    /// <summary>复制有限的初始项目。相同主题不能覆盖先前的投入。</summary>
    /// <param name="items">每个目标的定义，相同目标或完全相同的做法不能重复。</param>
    /// <exception cref="ArgumentException">清单超界、重复或字段不符合感知契约。</exception>
    public ProjectPlugin(ProjectSpec[] items)
    {
        if (items is null or { Length: < 1 or > 5 } ||
            items.Any(x => x is null || x.Id is not { Length: > 0 and <= 24 } ||
                !x.Id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
                string.IsNullOrWhiteSpace(x.Phrase) || x.Phrase.Length > 32 || x.Phrase != x.Phrase.Trim() ||
                x.Phrase.Any(c => char.IsControl(c) || c is '「' or '」' or '。' or '，' or '；' or '、' or '\u2028' or '\u2029') ||
                x.Minutes is < 1 or > 240 || x.AfterSeconds is < 0 or > 86400 || x.Salience is < 1 or > 100) ||
            items.DistinctBy(x => x.Id).Count() != items.Length || items.DistinctBy(x => x.Phrase).Count() != items.Length)
            throw new ArgumentException("个人项目数量、标识、时长或感知内容不合法。", nameof(items));
        _items = items.OrderBy(x => x.Id, StringComparer.Ordinal).ToArray();
        _clock = new("projects", interruptible: true, resumable: true, capacity: _items.Length);
    }

    /// <summary>每项都是一条独立授权的感知线路。收尾只撤回本主题。</summary>
    /// <value>只提供投入预估，没有账户读写能力。</value>
    public SensePort[] Ports => _items.Select(x => new SensePort("projects", x.Id, 100, ["advance"],
        UntilReplaced: true, AllowsDuration: true) { RetainsSlot = true }).ToArray();

    /// <summary>投入任一项目均需要清醒和持续的认知资源。</summary>
    /// <value>进入、结算与中断共用同一真实业务目标。</value>
    public ActionBinding Action => _clock.Bind("project", "projects.advance",
        new("attend", 45, 60, Hands.Either, Awake: true));

    /// <summary>注册分时出现、实际投入和受信验收，角色本人无业务调用入口。</summary>
    /// <param name="builder">本插件的声明作用域。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.RequireMind();
        _clock.Register(builder);
        builder.Grant("orient", "director", Access.Execute);
        builder.Grant("audit", "director", Access.Query);
        builder.Grant("advance", "lc.activity", Access.Invoke);
        builder.Predict(NextOffer);
    }

    [Query("audit", Description = "核对已开放的个人项目和真正完成的投入"), Export]
    private ProjectView Audit(PluginQueryContext ctx) => ctx.States.Get(_book);

    [Transaction("orient", Modes = Access.Execute, Description = "从此刻起接收个人项目的真实可用线索"), Export]
    private void Orient(PluginTransactionContext ctx)
    {
        if (ctx.States.Get(_start) >= 0) return;
        ctx.States.Set(_start, ctx.Now.Ticks);
        PublishAvailable(ctx);
    }

    private IEnumerable<Prediction> NextOffer(PluginReadContext ctx, TimeSpan horizon)
    {
        long start = ctx.States.Get(_start);
        if (start < 0) yield break;
        long due = _items.Select(x => x.AfterSeconds * TimeSpan.TicksPerSecond)
            .Where(t => t > ctx.Now.Ticks - start && t <= horizon.Ticks - start).DefaultIfEmpty(-1).Min();
        if (due >= 0) yield return new(TimeSpan.FromTicks(start + due), "publish");
    }

    [Transaction("publish", Modes = Access.Predict)]
    private void Publish(PluginTransactionContext ctx) => PublishAvailable(ctx);

    private void PublishAvailable(PluginTransactionContext ctx)
    {
        long age = ctx.Now.Ticks - ctx.States.Get(_start);
        var book = ctx.States.Get(_book);
        foreach (var item in _items)
        {
            if (age < item.AfterSeconds * TimeSpan.TicksPerSecond || book.Offered.Contains(item.Id) ||
                book.Finished.Any(x => x.Id == item.Id)) continue;
            book = book with { Offered = [.. book.Offered, item.Id] };
            string terms = item.DiscloseTerms ? "这是我自己的事，没有报酬" : "手边有个项目可以做";
            ctx.Convey(new(item.Id, 1, $"{terms}，{item.Phrase}，估计要投入{item.Minutes}分钟。",
                item.Salience, Perception.UntilChanged, [new("advance", item.Id, item.Phrase,
                    Estimate: new(null, item.Minutes * TimeSpan.TicksPerMinute))]));
        }
        ctx.States.Set(_book, book);
    }

    [Transaction("advance", Description = "按原项目的真实可用状态开始投入"), Export]
    private EffectResult Advance(PluginTransactionContext ctx, [Description("选中的原项目")] string target,
        [Description("活动签发的原尝试")] long operationKey) =>
        ctx.States.Get(_book).Offered.Contains(target) && _items.SingleOrDefault(x => x.Id == target) is { } item
            ? _clock.Begin(ctx, target, operationKey, TimeSpan.FromMinutes(item.Minutes))
            : EffectResult.Declined;

    [Transaction("interrupt", Description = "按原项目和会话终止这次未完成的投入"), Export]
    private bool Interrupt(PluginTransactionContext ctx, [Description("原会话")] string sessionId,
        [Description("原尝试")] long operationKey) => _clock.Interrupt(ctx, sessionId, operationKey);

    [Transaction("finish", Modes = Access.Predict)]
    private void Finish(PluginTransactionContext ctx) => _clock.Finish(ctx, (id, key, effort) =>
    {
        var book = ctx.States.Get(_book);
        if (!book.Offered.Contains(id) || book.Finished.Any(r => r.Id == id || r.OperationKey == key)) return false;
        ctx.States.Set(_book, new(book.Offered.Where(x => x != id).ToArray(),
            [.. book.Finished, new(id, key, ctx.Now.Ticks, effort)]));
        ctx.Convey(new(id, 2, "", 0, 0, []));
        return true;
    });
}
