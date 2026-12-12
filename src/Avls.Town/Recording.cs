// ============================================================================
// 模块分层：Application - 存档与因果复核（Avls.Town）
// 文件职责：仅以初态和已提交的外部选择重建会话，比对重演证据和关键终态，无需访问模型或序列化内核凭据。
// ============================================================================

using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using Avls.Decisions;
using Avls.LifeModel;

namespace Avls.Town;

/// <summary>可重演的外部输入，不包括私有内核标识、远端请求或模型密钥。</summary>
/// <param name="At">接受选择时的绝对刻度。</param>
/// <param name="Actor">角色主体。</param>
/// <param name="Turn">回答的轮次。</param>
/// <param name="Proposal">模型、离线或人工选择。</param>
public sealed record Input(long At, string Actor, long Turn, Proposal Proposal);

/// <summary>可信本地实验存档。摘要用于检测不一致，不能代替签名或授权。</summary>
/// <remarks>重放总是通过同一组身份与能力重新执行。外部插件必须由受信宿主重新提供。</remarks>
/// <param name="Version">重演规则版本。</param>
/// <param name="Scenario">包含未公开初态的完整配置，禁止作为人物视角。</param>
/// <param name="Inputs">按原接收次序排列的选择。</param>
/// <param name="Until">包含在途活动的结束时刻。</param>
/// <param name="Digest">实际时间线、观察和关键终态摘要。</param>
/// <param name="Extensions">可选的活动名称、版本和权限清单。内置街区省略此项。</param>
public sealed record Recording(int Version, Scenario Scenario, Input[] Inputs, long Until, string Digest,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Extensions = null)
{
    /// <summary>新存档的版本。第二版将个人记忆出处和图册也纳入核验。</summary>
    public const int CurrentVersion = 2;

    /// <summary>生成独立的中文 JSON 序列化选项，同样可用于编辑初始配置。</summary>
    /// <returns>枚举以名称表示，禁止未识别字段。</returns>
    public static JsonSerializerOptions Json() => new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    /// <summary>通过真实权限、时钟与事务逐项重演；可在成功后继续运行。</summary>
    /// <param name="modules">与原录制相同的活动工厂，默认只安装内置插件。</param>
    /// <param name="ct">可在两个已提交的边界之间停止。</param>
    /// <returns>已经核验、由调用方异步关闭的运行实例。</returns>
    /// <exception cref="InvalidDataException">版本、时间、选择或结果与保存值不符。</exception>
    public async Task<TownSession> ReplayAsync(ActivityModule[]? modules = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (Version is not (1 or CurrentVersion) || Inputs is null || Scenario is null || string.IsNullOrWhiteSpace(Digest))
            throw new InvalidDataException("不支持的实验存档。");
        var installed = modules?.ToArray() ?? [];
        if (Composition.Signature(installed) != Extensions)
            throw new InvalidDataException("重放需要与原记录相同的活动扩展、版本和权限。");
        return await RestoreAsync(Inputs.Length, Until, installed, ct).ConfigureAwait(false);
    }

    /// <summary>先完整校验母本，再独立重建到指定选择前。保留同刻已经接纳的其他选择，不拷贝未来结果。</summary>
    /// <param name="number">按接收顺序从一开始的决定序号，与命令行的提示词序号一致。</param>
    /// <param name="modules">与原录制相同的活动工厂。母本和分叉分别构建新实例。</param>
    /// <param name="ct">在每次重建边界检查是否停止。</param>
    /// <returns>恰好处于该轮提问时刻的独立实例，由调用方关闭。</returns>
    /// <exception cref="ArgumentOutOfRangeException">该决定不存在。</exception>
    /// <exception cref="InvalidDataException">母本重演未通过完整校验。</exception>
    public async Task<TownSession> ReplayBeforeAsync(int number, ActivityModule[]? modules = null, CancellationToken ct = default)
    {
        if (Inputs is null || number < 1 || number > Inputs.Length)
            throw new ArgumentOutOfRangeException(nameof(number), "该决定不在存档内。");
        var installed = modules?.ToArray() ?? [];
        await using var verified = await ReplayAsync(installed, ct).ConfigureAwait(false);
        var original = verified.Record();
        return await original.RestoreAsync(number - 1, original.Inputs[number - 1].At, installed, ct).ConfigureAwait(false);
    }

    private async Task<TownSession> RestoreAsync(int count, long until, ActivityModule[] modules, CancellationToken ct)
    {
        var town = await TownSession.StartAsync(Scenario, modules).ConfigureAwait(false);
        try
        {
            // 1. 没有模型等待或墙钟延迟。每条选择都通过人物入口重新取得机会，不直接恢复状态字段。
            foreach (var item in Inputs.Take(count))
            {
                ct.ThrowIfCancellationRequested();
                if (item is null || item.At < town.Now.Ticks || item.At > until || item.Proposal?.Intent is null ||
                    string.IsNullOrWhiteSpace(item.Proposal.By) || item.Proposal.Note is null ||
                    !Scenario.People.Any(p => p.Id == item.Actor))
                    throw new InvalidDataException("存档的时间顺序或主体无效。");
                await town.RunUntilAsync(TimeSpan.FromTicks(item.At), ct: ct).ConfigureAwait(false);
                await town.ReenactAsync(item).ConfigureAwait(false);
            }

            // 2. 即使所有指令都接受，算法或存档修改也可能改变结果，必须另行核对终态与完整日志。
            if (until < town.Now.Ticks) throw new InvalidDataException("无效的存档终点。");
            await town.RunUntilAsync(TimeSpan.FromTicks(until), ct: ct).ConfigureAwait(false);
            if (count == Inputs.Length && town.Fingerprint(Version) != Digest)
                throw new InvalidDataException("重演结果与原记录不符。");
            return town;
        }
        catch
        {
            await town.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}

public sealed partial class TownSession
{
    internal async Task ReenactAsync(Input input)
    {
        if (Observe(input.Actor) is not { } view || view.Turn != input.Turn ||
            !await SubmitAsync(view, input.Proposal).ConfigureAwait(false))
            throw new InvalidDataException("重演时没有相同的决策机会。");
    }

    /// <summary>在两次驱动之间创建可持久化的记录，按输入重建而非导出内核对象。</summary>
    /// <returns>初态、选择及摘要的独立副本。</returns>
    /// <exception cref="InvalidOperationException">驱动者还未退出当前操作或审计查询失败。</exception>
    public Recording Record()
    {
        Enter();
        try
        {
            var choices = _frames.Select(f => new Input(f.View.At, f.View.Actor, f.View.Turn, f.Proposal)).ToArray();
            return new(Recording.CurrentVersion, _config.Freeze(), choices, Now.Ticks,
                Fingerprint(Recording.CurrentVersion), _extensions);
        }
        finally { Volatile.Write(ref _driving, 0); }
    }

    internal string Fingerprint(int version)
    {
        // 第一版实测母本没有记忆索引。只在读旧记录时按当时的字段顺序验证，重新保存使用当前版本。
        object events = version == 1 ? _events.Select(e => new { e.Id, e.At, e.Source, e.Fact }) : _events;
        var end = new
        {
            _config, Now.Ticks, Events = events, Frames = _frames, World = World(), Ledger = Accounts(), Pending,
            People = _config.People.Select(p => new
            {
                Job = Job(p.Id), Notebook = Notebook(p.Id), Course = Course(p.Id), Memory = Memories(p.Id),
                Personality = Personality(p.Id), Status = Status(p.Id), View = Observe(p.Id)
            })
        };
        object timeline = _extensions is null ? end : new { _extensions, end };
        object snapshot = version == 1 ? timeline :
            new { version, timeline, Albums = _config.People.Select(p => Album(p.Id)) };

        // 按流计算，避免为长时间模拟再分配一整份 UTF-8 历史。
        using var sha = SHA256.Create();
        using var output = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write);
        JsonSerializer.Serialize(output, snapshot);
        output.FlushFinalBlock();
        return Convert.ToHexString(sha.Hash ?? throw new InvalidOperationException("无法完成重演摘要。"));
    }

    /// <summary>沿明确的父节点追溯一个已提交事件，不以时间接近代替因果。</summary>
    /// <param name="id">本次运行中已存在的审计编号。</param>
    /// <returns>按已发布顺序排列的全部直接与间接证据，包含目标本身。</returns>
    /// <exception cref="ArgumentOutOfRangeException">事件编号超出当前记录。</exception>
    public Entry[] Explain(long id)
    {
        if (id < 1 || id > _events.Count) throw new ArgumentOutOfRangeException(nameof(id));
        HashSet<long> seen = [];
        Stack<long> pending = new();
        pending.Push(id);
        while (pending.TryPop(out long n))
        {
            if (!seen.Add(n)) continue;
            foreach (long parent in _events[(int)n - 1].Fact.Parents) pending.Push(parent);
        }
        return seen.Order().Select(n => Copy(_events[(int)n - 1])).ToArray();
    }
}
