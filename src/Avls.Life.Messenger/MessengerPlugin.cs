// ============================================================================
// 模块分层：Domain / Messenger（Avls.Life.Messenger）
// 文件职责：隔离外部来信、主观提醒、实际阅读和模拟回信，正文只在投入与版本同时成立后交付。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Activity;
using Avls.Life.Mind;
using Avls.Life.Participation;

namespace Avls.Life.Messenger;

/// <summary>外部会话方可查询的模拟回执，仅含本人消息的已读状态与回复。</summary>
/// <param name="Found">消息是否在当前保留窗口。</param>
/// <param name="Read">是否经过足够阅读投入且版本一致。</param>
/// <param name="Answer">角色实际发出的回复，空串表示尚未回复。</param>
public sealed record MessageReceipt(bool Found, bool Read, string Answer);

/// <summary>一个受信来信主体与角色之间的有界模拟会话。</summary>
/// <remarks>只保留十六封信。容量满时仅回收已回复消息，不访问任何现实通讯服务。</remarks>
[Plugin("im")]
public sealed partial class MessengerPlugin : IAvlsPlugin
{
    private sealed record Letter(long Id, long Version, string Text, bool Read, string Answer);
    private sealed record Mail(long High, long Revision, Letter[] Items);
    private sealed record ReplyInput(string Target, long OperationKey, string Text);
    private readonly StateRef<Mail> _mail = StateRef.Define<Mail>("mail", new(0, 0, []));
    private static readonly TimeSpan ReadingTime = TimeSpan.FromSeconds(5);
    private readonly ParticipationClock _reading = new("im", interruptible: true);

    /// <summary>未读提醒和已读正文独立维护，消息不能自行取得回复权。</summary>
    /// <value>两种机会使用独立主题。</value>
    public static SensePort[] Ports => [new("im", "alert", 85, ["read"], UntilReplaced: true, AllowsDuration: true),
        new("im", "letter", 90, ["reply"], UntilReplaced: true, AllowsDuration: true)];

    /// <summary>在视觉投入下阅读，在原版本会话内回复。</summary>
    /// <value>两个动作均要求清醒、屏幕和可用手。</value>
    public ActionBinding[] Actions =>
    [
        _reading.Bind("read", "im.read", new("visual", 30, 40, Hands.Either, Awake: true, Screen: true)),
        ActionBinding.For<ReplyInput, EffectResult>(new("reply", "im.reply",
            [new("type", 30, 40, Hands.Either, Awake: true, Screen: true)],
            [new("Done", Effect.Done), new("Declined", Effect.Choose)], TargetField: "target"))
    ];

    /// <summary>分别授权会话方投递与查询、Activity 阅读与回复。</summary>
    /// <param name="b">消息提供者的声明表。</param>
    public void Configure(PluginBuilder b)
    {
        b.RequireMind();
        _reading.Register(b);
        // 同一受信外界可预先登记将来的来信或修改。到期时才生成版本、检查已读并投递感知。
        b.Grant("deliver", "inbox", Access.Execute | Access.Schedule);
        b.Grant("edit", "inbox", Access.Execute | Access.Schedule);
        b.Grant("receipt", "inbox", Access.Query);
        b.Grant("read", "lc.activity", Access.Invoke);
        b.Grant("reply", "lc.activity", Access.Invoke);
    }

    private static string Address(Letter letter) => FormattableString.Invariant($"m{letter.Id}v{letter.Version}");
    private static bool Plain(string text) => !string.IsNullOrWhiteSpace(text) && text.Length <= 96 &&
        !text.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029' or '「' or '」');

    [Transaction("deliver", Modes = Access.Execute | Access.Schedule, Description = "向模拟会话送入一条消息"), Export]
    private long Deliver(PluginTransactionContext ctx, [Description("最多九十六字符的单行消息")] string text)
    {
        if (!Plain(text)) return 0;
        var mail = ctx.States.Get(_mail);
        var items = mail.Items.ToList();
        if (items.Count == 16)
        {
            int free = items.FindIndex(l => l.Answer.Length > 0);
            if (free < 0) return 0;
            items.RemoveAt(free);
        }
        long id = checked(mail.High + 1);
        items.Add(new(id, 1, text, false, ""));
        Update(ctx, new(id, checked(mail.Revision + 1), [.. items]), alert: true, body: false);
        return id;
    }

    [Transaction("edit", Modes = Access.Execute | Access.Schedule, Description = "修改仍未读到的消息"), Export]
    private bool Edit(PluginTransactionContext ctx, [Description("原消息号")] long id,
        [Description("替换正文")] string text)
    {
        var mail = ctx.States.Get(_mail);
        int i = Array.FindIndex(mail.Items, l => l.Id == id && !l.Read);
        if (i < 0 || !Plain(text)) return false;
        var letter = mail.Items[i];
        mail.Items[i] = letter with { Text = text, Version = checked(letter.Version + 1) };
        Update(ctx, mail with { Revision = checked(mail.Revision + 1) }, alert: true, body: false);
        return true;
    }

    [Query("receipt", Description = "核对模拟会话是否已读和回复"), Export]
    private MessageReceipt Receipt(PluginQueryContext ctx, [Description("原消息号")] long id) =>
        ctx.States.Get(_mail).Items.FirstOrDefault(l => l.Id == id) is { } letter
            ? new(true, letter.Read, letter.Answer) : new(false, false, "");

    [Transaction("read", Description = "阅读一条指定版本的未读消息"), Export]
    private EffectResult Read(PluginTransactionContext ctx, [Description("消息与版本")] string target,
        [Description("阅读原键")] long operationKey) =>
        ctx.States.Get(_mail).Items.Any(l => Address(l) == target && !l.Read)
            ? _reading.Begin(ctx, target, operationKey, ReadingTime) : EffectResult.Declined;

    [Transaction("interrupt", Description = "仅由活动控制者按原尝试结束未完成的参与"), Export]
    private bool Interrupt(PluginTransactionContext ctx, [Description("原会话号")] string sessionId,
        [Description("已发放的尝试键")] long operationKey) => _reading.Interrupt(ctx, sessionId, operationKey);

    [Transaction("finish", Modes = Access.Predict)]
    private void Finish(PluginTransactionContext ctx) => _reading.Finish(ctx, target =>
    {
        // 1. 原文被编辑后不能把旧投入记到新正文上。新版本仍保持未读。
        var mail = ctx.States.Get(_mail);
        int i = Array.FindIndex(mail.Items, l => Address(l) == target && !l.Read);
        if (i < 0) return false;
        // 2. 只有完成的这一封变为已读，刷新提醒不能带出其他未读正文。
        mail.Items[i] = mail.Items[i] with { Read = true };
        Update(ctx, mail with { Revision = checked(mail.Revision + 1) }, alert: true, body: true);
        return true;
    });

    [Transaction("reply", Description = "向已读消息写入一条模拟回复"), Export]
    private EffectResult Reply(PluginTransactionContext ctx, [Description("已读原消息版本")] string target,
        [Description("原尝试键")] long operationKey, [Description("明确引用的回复")] string text)
    {
        var mail = ctx.States.Get(_mail);
        int i = Array.FindIndex(mail.Items, l => Address(l) == target && l.Read && l.Answer.Length == 0);
        if (i < 0 || operationKey <= 0 || !Plain(text)) return EffectResult.Declined;
        mail.Items[i] = mail.Items[i] with { Answer = text };
        Update(ctx, mail with { Revision = checked(mail.Revision + 1) }, alert: false, body: true);
        return EffectResult.Done;
    }

    private void Update(PluginTransactionContext ctx, Mail mail, bool alert, bool body)
    {
        ctx.States.Set(_mail, mail);
        const long life = Perception.UntilChanged;
        long v = mail.Revision;
        if (alert)
        {
            var next = mail.Items.FirstOrDefault(l => !l.Read);
            ctx.Convey(next is null ? new("alert", v, "", 0, 0, []) :
                new("alert", v, "手机提示有未读消息，还没有看见内容。", 80, life,
                    [new("read", Address(next), "查看手机消息", Estimate: new(null, ReadingTime.Ticks))]));
        }
        if (body)
        {
            var letter = mail.Items.LastOrDefault(l => l.Read && l.Answer.Length == 0);
            ctx.Convey(letter is null ? new("letter", v, "", 0, 0, []) :
                new("letter", v, $"我已读到对方的消息「{letter.Text}」。", 88, life,
                    [new("reply", Address(letter), "回复这条消息", Estimate: new(null, 0))]));
        }
    }
}
