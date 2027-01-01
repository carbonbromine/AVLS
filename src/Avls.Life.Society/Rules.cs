// ============================================================================
// 模块分层：Domain / Society（Avls.Life.Society）
// 文件职责：把公开称呼、可转让物名和双人委托冻结成纯配置，隔离具体职业、物品和角色人设。
// ============================================================================

using System.Globalization;

namespace Avls.Life.Society;

/// <summary>在场先看到外观，当事人自我介绍才把公开称呼告诉对方。</summary>
/// <param name="Member">受信宿主绑定的个人作用域。</param>
/// <param name="Appearance">陌生时的可辨外观。</param>
/// <param name="Name">本人选择用来介绍自己的名字。</param>
public sealed record Face(string Member, string Appearance, string Name);

/// <summary>公开的双人分工委托。两份工作可以先后进行，离场或逾期作废。</summary>
/// <param name="Id">委托类型。</param>
/// <param name="Name">工作内容的自然名称。</param>
/// <param name="Site">交付地。</param>
/// <param name="Seconds">双方各自需要投入的有效秒数。</param>
/// <param name="RewardFen">每单的总酬金，双方自行商定如何分配。</param>
/// <param name="Count">有限订单份数，初始委托金等于份数乘单价。</param>
public sealed record JointOrder(string Id, string Name, string Site, int Seconds, int RewardFen, int Count = 1);

/// <summary>可选的社会环境。无需指定任何行为、对白、关系或交易价格。</summary>
/// <param name="Faces">居民的可见身份设置。</param>
/// <param name="Orders">按交付地发布的双人委托，可为空。</param>
/// <param name="OfferSeconds">每版提案有效秒数。</param>
/// <param name="WorkSeconds">接单起双方完成合作的期限秒数。</param>
public sealed record SocietySettings(Face[] Faces, JointOrder[] Orders, int OfferSeconds = 300, int WorkSeconds = 1200);

/// <summary>受信装配方允许转让的实物种类。是否持有由个人世界提供者判断。</summary>
/// <param name="Id">原始物品批次。</param>
/// <param name="Name">可用于明确指称的名称。</param>
public sealed record Article(string Id, string Name);

/// <summary>单一世界共用的静态约束，公共服务和个人提供者使用同一份只读约定。</summary>
public sealed class SocietyRules
{
    internal Face[] People { get; }
    internal JointOrder[] Orders { get; }
    internal Article[] Items { get; }
    internal int OfferSeconds { get; }
    internal int WorkSeconds { get; }

    /// <summary>在装配时拒绝歧义称呼、不存在的成员、空委托和无法完成的时间条件。</summary>
    /// <param name="settings">互动配置。</param>
    /// <param name="members">实际安装的居民作用域。</param>
    /// <param name="sites">真实地点。</param>
    /// <param name="articles">可合法转手的物品种类。</param>
    public SocietyRules(SocietySettings settings, string[] members, string[] sites, Article[] articles)
    {
        static bool Label(string? text, int n) => text is { Length: > 0 } && text.Length <= n &&
            text.All(char.IsLetterOrDigit);
        static bool Key(string? id) => id is { Length: > 0 and <= 32 } && id.All(char.IsAsciiLetterOrDigit);
        if (settings is not { Faces.Length: >= 2 and <= 8, Orders.Length: <= 6,
                OfferSeconds: >= 30 and <= 86400, WorkSeconds: >= 30 and <= 86400 } ||
            members is null || sites is null || members.Length != settings.Faces.Length ||
            members.Any(m => string.IsNullOrWhiteSpace(m) || m == "encounters" || m.Contains('.')) ||
            members.Distinct().Count() != members.Length ||
            settings.Faces.Any(f => f is null || !members.Contains(f.Member) || !Label(f.Name, 6) || !Label(f.Appearance, 12)) ||
            settings.Faces.DistinctBy(f => f.Member).Count() != members.Length ||
            settings.Faces.SelectMany(f => new[] { f.Name, f.Appearance }).Distinct().Count() != 2 * members.Length)
            throw new ArgumentException("每位居民需要可区分的外观、称呼和实际作用域。", nameof(settings));
        if (settings.Orders.Any(o => o is null || !Key(o.Id) || !Label(o.Name, 12) || !sites.Contains(o.Site) ||
                o.Seconds < 1 || o.Seconds >= settings.WorkSeconds || o.RewardFen is < 2 or > 10000000 ||
                o.Count is < 1 or > 10000) ||
            settings.Orders.DistinctBy(o => o.Id).Count() != settings.Orders.Length ||
            settings.Orders.DistinctBy(o => o.Name).Count() != settings.Orders.Length)
            throw new ArgumentException("委托地点、工时、报酬、件数或名称无效。", nameof(settings));
        if (articles is not { Length: <= 12 } || articles.Any(a => a is null || !Key(a.Id) ||
                string.IsNullOrWhiteSpace(a.Name) || a.Name.Length > 20 || a.Name.Trim() != a.Name ||
                a.Name.Any(c => char.IsControl(c) || "「」“”，；。：:\u2028\u2029".Contains(c))) ||
            articles.DistinctBy(a => a.Id).Count() != articles.Length ||
            articles.DistinctBy(a => a.Name).Count() != articles.Length)
            throw new ArgumentException("个人实物名称或编号无法明确指称。", nameof(articles));
        People = settings.Faces.OrderBy(x => x.Member, StringComparer.Ordinal).ToArray();
        Orders = settings.Orders.OrderBy(x => x.Id, StringComparer.Ordinal).ToArray();
        Items = articles.OrderBy(x => x.Id, StringComparer.Ordinal).ToArray();
        OfferSeconds = settings.OfferSeconds;
        WorkSeconds = settings.WorkSeconds;
    }

    internal Face FaceOf(string member) => People.Single(p => p.Member == member);
    internal JointOrder Job(string id) => Orders.Single(j => j.Id == id);
    internal string Goods(string id) => Items.Single(g => g.Id == id).Name;
    internal static string Amount(int fen) => (fen / 100m).ToString("0.00", CultureInfo.InvariantCulture) + "元";
    internal static long Deadline(long now, int seconds) => checked(now + seconds * TimeSpan.TicksPerSecond);

    // 在剩余时间刚好容得下完整投入之前留一次重新考虑的机会，不自动履约。
    internal long Reminder(Terms job)
    {
        int duration = Job(job.Asset).Seconds;
        long margin = Math.Min(60 * TimeSpan.TicksPerSecond,
            (WorkSeconds - duration) * TimeSpan.TicksPerSecond / 3);
        return job.Until - duration * TimeSpan.TicksPerSecond - margin;
    }
}
