// ============================================================================
// 模块分层：A2 - 感知注册表与观察 (Avls.Life.Core.Perception)
// 文件职责：维持有界活跃刺激与来源水位，只在明确交付时记录真实观察。
// ============================================================================

using System.Collections.Immutable;
using System.Text.Json;
using Avls.Kernel.Common;
using Avls.Kernel.Hosting;
using Avls.Life.Core.Common;
using static Avls.Life.Core.Perception.PerceptionCommands;

namespace Avls.Life.Core.Perception;

/// <summary>装配于原协调器的感知模块；事实仅是结果通知，不是取回刺激的历史队列。</summary>
public sealed class PerceptionModule
{
    private const string SourceKey = "a2.source";
    private const string ObservationKey = "a2.observations";
    private readonly ImmutableArray<StimulusSourceRegistration> _sources;
    private readonly int _historyCapacity;

    /// <summary>可信感知协调者的命名空间，与每个客观来源隔离。</summary>
    public NamespaceId Owner { get; }
    /// <summary>须由宿主装配到协调器的来源以及真实观察命令。</summary>
    public ImmutableArray<RuntimeCommandRegistration> Commands { get; }

    /// <summary>固定来源、感知协调者和独立观察历史预算；没有隐式订阅客观事实。</summary>
    /// <param name="observer">可信协调者，不能同时是一个公开报告来源。</param>
    /// <param name="sources">按命名空间唯一的预注册来源，最多 64 个。</param>
    /// <param name="historyCapacity">实际观察的历史容量，1..4096。</param>
    /// <exception cref="ArgumentException">角色未隔离、来源重复或超过预算。</exception>
    /// <exception cref="ArgumentNullException">未提供来源集合。</exception>
    /// <exception cref="ArgumentOutOfRangeException">观察历史容量无效。</exception>
    public PerceptionModule(NamespaceId observer, IEnumerable<StimulusSourceRegistration> sources, int historyCapacity = 64)
    {
        ArgumentNullException.ThrowIfNull(sources);
        if (!observer.IsValid || observer.IsKernel) throw new ArgumentException("感知协调者不合法。", nameof(observer));
        if (historyCapacity is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(historyCapacity));
        var sourceArray = sources.ToArray();
        if (sourceArray.Length > 64 || sourceArray.Any(x => x is null || x.Owner == observer) ||
            sourceArray.Select(x => x.Owner).Distinct().Count() != sourceArray.Length)
            throw new ArgumentException("感知来源需唯一、与观察角色隔离且有界。", nameof(sources));
        Owner = observer;
        _sources = [.. sourceArray.OrderBy(x => x.Owner)];
        _historyCapacity = historyCapacity;
        var registrations = ImmutableArray.CreateBuilder<RuntimeCommandRegistration>();
        foreach (var source in _sources)
        {
            var authority = source;
            registrations.Add(new(source.Owner, ReportName, (tx, command) => Report(authority, tx, command)));
            registrations.Add(new(source.Owner, WithdrawName, (tx, command) => Withdraw(authority, tx, command)));
            registrations.Add(new(source.Owner, ExpireName, Expire));
        }
        registrations.Add(new(Owner, ObserveName, Observe));
        registrations.Add(new(Owner, AcknowledgeName, Acknowledge));
        Commands = registrations.ToImmutable();
    }

    /// <summary>读取该版本仍有效的刺激，按稳定 ID 排序；不包含墓碑或历史事件。</summary>
    /// <param name="snapshot">已提交的运行时视图。</param>
    /// <returns>有界且不可变的当前活跃刺激。</returns>
    public ImmutableArray<LiveStimulus> ReadCurrent(RuntimeSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return ReadCurrentAt(snapshot, snapshot.Now);
    }

    /// <summary>查阅真实交付过的有限历史；即使刺激已撤回也可能保留过去记录。</summary>
    /// <param name="snapshot">已提交的运行时视图。</param>
    /// <returns>按实际交付顺序的观察历史；不会补造未注意体验。</returns>
    public ImmutableArray<PerceptionObservation> ReadHistory(RuntimeSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return [.. ObservedAt(snapshot).History.Select(x => x.ToObservation())];
    }

    internal ImmutableArray<LiveStimulus> ReadCurrentAt(RuntimeSnapshot snapshot, DateTimeOffset now)
    {
        var awareness = ObservedAt(snapshot).Live.ToDictionary(x => (x.Id, x.Version));
        return [.. RowsAt(snapshot, now).Select(row => row.ToLive(
                awareness.GetValueOrDefault((row.Id, row.Version))?.State ?? AwarenessStatus.Unnoticed))];
    }

    private static bool Report(StimulusSourceRegistration scope, RuntimeTransaction tx, RuntimeCommand command)
    {
        var input = Input<ReportInput>(command);
        var state = SourceAt(tx);
        if (!scope.Kinds.Contains(input.Kind) || input.Version <= state.Watermark || !Enum.IsDefined(input.Intensity) ||
            (input.Kind == StimulusKind.Transient && input.Expires is null) ||
            (input.Kind == StimulusKind.Obligation && input.Deadline is null)) return false;
        var reference = Key(input.Reference, 80);
        var modality = Key(input.Modality, 64);
        var content = input.Content is null ? null : Key(input.Content, 256);
        var local = LocalId(input.Kind, reference, input.Kind == StimulusKind.Transient ? input.Version : null);
        var previous = state.Active.SingleOrDefault(x => x.Local == local);
        var remaining = state.Active.RemoveAll(x => x.Local == local);
        var expires = input.Expires?.ToUniversalTime();
        if (input.Kind == StimulusKind.Obligation && input.Deadline is { } due && (expires is null || expires > due))
            expires = due.ToUniversalTime();
        var alreadyExpired = expires <= tx.Now;
        if (!alreadyExpired && remaining.Length == scope.MaxActive) return false;
        tx.CancelTimer(Timer(local));
        if (!alreadyExpired)
        {
            var row = new StimulusRow(local, tx.Owner.Value + ":" + local, tx.Owner.Value, input.Kind, reference, input.Version,
                previous?.Created ?? tx.Now, tx.Now, expires, input.Deadline?.ToUniversalTime(), input.Intensity, modality, content,
                command.OccurredAt?.ToUniversalTime());
            if (expires is { } expiry && !tx.TryScheduleTimer(Timer(local), expiry, ExpireName,
                    JsonSerializer.SerializeToElement(new ExpiryInput(local, input.Version)))) return false;
            remaining = remaining.Add(row);
            Fact(tx, previous is null ? "stimulus.registered" : "stimulus.updated", row.Id, input.Version);
        }
        else if (previous is not null)
            Fact(tx, input.Kind == StimulusKind.Obligation && input.Deadline <= tx.Now
                ? "stimulus.deadline-reached" : "stimulus.expired", previous.Id, input.Version);
        // 即使本报告因到期而不可见，也必须推进水位并淘汰它覆盖的旧状态。
        SetSource(tx, new(input.Version, remaining));
        return true;
    }

    private static bool Withdraw(StimulusSourceRegistration scope, RuntimeTransaction tx, RuntimeCommand command)
    {
        var input = Input<WithdrawInput>(command);
        var state = SourceAt(tx);
        if (!scope.Kinds.Contains(input.Kind) || input.Version <= state.Watermark ||
            input.Occurrence >= input.Version) return false;
        var local = LocalId(input.Kind, input.Reference, input.Occurrence);
        var active = state.Active.SingleOrDefault(x => x.Local == local);
        if (active is not null)
        {
            tx.CancelTimer(Timer(local));
            Fact(tx, "stimulus.withdrawn", active.Id, input.Version);
        }
        SetSource(tx, new(input.Version, state.Active.RemoveAll(x => x.Local == local)));
        return true;
    }

    private static bool Expire(RuntimeTransaction tx, RuntimeCommand command)
    {
        var input = Input<ExpiryInput>(command);
        var state = SourceAt(tx);
        var row = state.Active.SingleOrDefault(x => x.Local == input.LocalId);
        if (row is null || row.Version != input.Version || row.Expires is null || row.Expires > tx.Now) return false;
        tx.CancelTimer(Timer(row.Local));
        SetSource(tx, state with { Active = state.Active.Remove(row) });
        Fact(tx, row.Kind == StimulusKind.Obligation && row.Deadline <= tx.Now
            ? "stimulus.deadline-reached" : "stimulus.expired", row.Id, row.Version);
        return true;
    }

    private bool Observe(RuntimeTransaction tx, RuntimeCommand command)
    {
        var input = Input<ObservationInput>(command);
        return TryObserve(tx, new StimulusId(input.Id), input.Version, out _);
    }

    internal bool TryObserve(RuntimeTransaction tx, StimulusId stimulus, long version, out PerceptionObservation? observation)
    {
        observation = null;
        if (tx.Owner != Owner) return false;
        var live = RowsAt(tx.BaseSnapshot, tx.Now).ToArray();
        var row = live.SingleOrDefault(x => x.Id == stimulus.Value && x.Version == version);
        if (row is null) return false;
        var state = ObservedAt(tx);
        if (state.Live.Any(x => x.Id == row.Id && x.Version == row.Version)) return false;
        var activeKeys = live.Select(x => (x.Id, x.Version)).ToHashSet();
        var awareness = state.Live.RemoveAll(x => !activeKeys.Contains((x.Id, x.Version)))
            .Add(new(row.Id, row.Version, AwarenessStatus.Noticed));
        var recorded = new ObservationRow(row.Id, row.Version, tx.Now, row.Modality, row.Content, false);
        var history = state.History.Add(recorded);
        if (history.Length > _historyCapacity) history = history.RemoveAt(0);
        tx.SetState(ObservationKey, JsonSerializer.SerializeToElement(new Observed(awareness, history)));
        Fact(tx, "observation.delivered", row.Id, row.Version);
        observation = recorded.ToObservation();
        return true;
    }

    internal bool IsActiveAt(RuntimeSnapshot snapshot, DateTimeOffset now, StimulusId stimulus, long version) =>
        RowsAt(snapshot, now).Any(x => x.Id == stimulus.Value && x.Version == version);

    internal PerceptionObservation? FindObservation(RuntimeTransaction tx, StimulusId stimulus, long version) =>
        ObservedAt(tx).History.LastOrDefault(x => x.Id == stimulus.Value && x.Version == version)?.ToObservation();

    internal bool TryAcknowledge(RuntimeTransaction tx, StimulusId stimulus, long version)
    {
        if (tx.Owner != Owner) return false;
        var state = ObservedAt(tx);
        var entry = state.Live.SingleOrDefault(x => x.Id == stimulus.Value && x.Version == version);
        var historical = state.History.SingleOrDefault(x => x.Id == stimulus.Value && x.Version == version);
        if ((entry is null && historical is null) || entry?.State == AwarenessStatus.Acknowledged || historical?.Ack == true)
            return false;
        var awareness = entry is null ? state.Live : state.Live.Replace(entry, entry with { State = AwarenessStatus.Acknowledged });
        var history = historical is null ? state.History : state.History.Replace(historical, historical with { Ack = true });
        tx.SetState(ObservationKey, JsonSerializer.SerializeToElement(new Observed(awareness, history)));
        Fact(tx, "observation.acknowledged", stimulus.Value, version);
        return true;
    }

    private bool Acknowledge(RuntimeTransaction tx, RuntimeCommand command)
    {
        var input = Input<ObservationInput>(command);
        return TryAcknowledge(tx, new StimulusId(input.Id), input.Version);
    }

    private IEnumerable<StimulusRow> RowsAt(RuntimeSnapshot snapshot, DateTimeOffset now) => _sources
        .SelectMany(source => snapshot.TryReadState(source.Owner, SourceKey, out var value)
            ? Decode<SourceState>(value!.Value).Active : [])
        .Where(row => row.Expires is null || row.Expires > now).OrderBy(x => x.Id, StringComparer.Ordinal);

    private static SourceState SourceAt(RuntimeTransaction tx) => tx.ReadState(SourceKey) is { } value
        ? Decode<SourceState>(value.Value) : SourceState.Empty;
    private static void SetSource(RuntimeTransaction tx, SourceState state) =>
        tx.SetState(SourceKey, JsonSerializer.SerializeToElement(state));
    private Observed ObservedAt(RuntimeSnapshot snapshot) => snapshot.TryReadState(Owner, ObservationKey, out var value)
        ? Decode<Observed>(value!.Value) : Observed.Empty;
    private static Observed ObservedAt(RuntimeTransaction tx) => tx.ReadState(ObservationKey) is { } value
        ? Decode<Observed>(value.Value) : Observed.Empty;
    private static T Input<T>(RuntimeCommand command) where T : class =>
        Decode<T>(command.Payload ?? throw new ArgumentException("缺少感知命令载荷。"));
    private static T Decode<T>(JsonElement element) where T : class =>
        element.Deserialize<T>() ?? throw new ArgumentException("感知数据无法反序列化。");
    private static string Timer(string local) => "a2-expire:" + local;
    private static void Fact(RuntimeTransaction tx, string topic, string id, long sourceRevision) =>
        tx.PublishFact(tx.Owner.Value + "." + topic, payload: JsonSerializer.SerializeToElement(new { id, sourceRevision }));

    private sealed record SourceState(long Watermark, ImmutableArray<StimulusRow> Active)
    {
        internal static SourceState Empty { get; } = new(-1, []);
    }

    private sealed record StimulusRow(string Local, string Id, string Source, StimulusKind Kind, string Reference, long Version,
        DateTimeOffset Created, DateTimeOffset Updated, DateTimeOffset? Expires, DateTimeOffset? Deadline,
        StimulusIntensity Intensity, string Modality, string? Content, DateTimeOffset? OccurredAt)
    {
        internal LiveStimulus ToLive(AwarenessStatus awareness) => new(new StimulusRecord(new StimulusId(Id), Source, Kind,
            Reference, Version, Created, Updated, new StimulusDescriptor(Modality, Content), Expires, awareness: awareness),
            Intensity, Deadline, OccurredAt);
    }

    private sealed record Observed(ImmutableArray<AwarenessRow> Live, ImmutableArray<ObservationRow> History)
    {
        internal static Observed Empty { get; } = new([], []);
    }

    private sealed record AwarenessRow(string Id, long Version, AwarenessStatus State);

    private sealed record ObservationRow(string Id, long Version, DateTimeOffset At, string Modality, string? Content, bool Ack)
    {
        internal PerceptionObservation ToObservation() => new(new StimulusId(Id), Version, At, new StimulusDescriptor(Modality, Content), Ack);
    }
}
