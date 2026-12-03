// ============================================================================
// 模块分层：A2 - 感知命令构造 (Avls.Life.Core.Perception)
// 文件职责：局部客观上报与感知协调命令走不同的宿主绑定身份。
// ============================================================================

using System.Text.Json;
using Avls.Kernel.Common;
using Avls.Kernel.Hosting;
using Avls.Life.Core.Common;

namespace Avls.Life.Core.Perception;

/// <summary>构造已装配感知模块的命令，本身不访问状态、不启动认知。</summary>
public static class PerceptionCommands
{
    internal const string ReportName = "a2.stimulus-report";
    internal const string WithdrawName = "a2.stimulus-withdraw";
    internal const string ExpireName = "a2.stimulus-expire";
    internal const string ObserveName = "a2.observe-delivered";
    internal const string AcknowledgeName = "a2.acknowledge-observation";

    /// <summary>取得规范客观刺激标识，并不宣布它已活跃。</summary>
    /// <param name="source">由宿主绑定的来源。</param>
    /// <param name="kind">客观刺激类型。</param>
    /// <param name="reference">来源对象键。</param>
    /// <param name="occurrence">瞬时事件的首个来源版本，其他类型必须留空。</param>
    /// <returns>规范稳定标识。</returns>
    public static StimulusId SignalId(NamespaceId source, StimulusKind kind, string reference, long? occurrence = null)
    {
        if (!source.IsValid || source.IsKernel) throw new ArgumentException("来源标识非法。", nameof(source));
        return new StimulusId(source.Value + ":" + LocalId(kind, reference, occurrence));
    }

    /// <summary>向来源绑定入口上报局部客观信号；无观察、已读或任务副作用。</summary>
    /// <param name="id">稳定命令标识。</param>
    /// <param name="kind">来源已获授权的种类。</param>
    /// <param name="reference">稳定领域对象键；正文不应写在此字段中。</param>
    /// <param name="sourceRevision">该来源全局单调上报序号。</param>
    /// <param name="intensity">受控局部档位。</param>
    /// <param name="modality">领域感知模态键。</param>
    /// <param name="contentReference">可选的感知内容引用，不是原始事实载荷。</param>
    /// <param name="expires">逻辑有效期限；瞬时刺激必填。</param>
    /// <param name="deadline">逻辑时限；义务必填，默认同时是最大可感知期限。</param>
    /// <param name="occurredAt">可选原始逻辑发生时刻；迟到不改写过去。</param>
    /// <returns>只能由可信来源客户端提交的命令。</returns>
    public static RuntimeCommand Report(Guid id, StimulusKind kind, string reference, long sourceRevision,
        StimulusIntensity intensity, string modality, string? contentReference = null, DateTimeOffset? expires = null,
        DateTimeOffset? deadline = null, DateTimeOffset? occurredAt = null) =>
        new(id, ReportName, payload: JsonSerializer.SerializeToElement(new ReportInput(kind, Key(reference, 80),
            sourceRevision, intensity, Key(modality, 64), contentReference, expires, deadline)), occurredAt: occurredAt);

    /// <summary>撤回来源所属的刺激，推进防旧版本复活水位。</summary>
    /// <param name="id">稳定命令标识。</param>
    /// <param name="kind">来源已授权的种类。</param>
    /// <param name="reference">稳定领域对象键。</param>
    /// <param name="sourceRevision">比最后接受版本更高的源序号。</param>
    /// <param name="occurrence">只用于指向瞬时事件的首个源序号。</param>
    /// <returns>只能由来源绑定入口提交的撤回命令。</returns>
    public static RuntimeCommand Withdraw(Guid id, StimulusKind kind, string reference, long sourceRevision,
        long? occurrence = null) => Command(id, WithdrawName, new WithdrawInput(kind, Key(reference, 80), sourceRevision, occurrence));

    /// <summary>明确报告该刺激已真实交付到注意；仅感知协调者能提交，不等于认知已成功。</summary>
    /// <param name="id">稳定命令标识。</param>
    /// <param name="stimulus">交付时实际活跃的信号。</param>
    /// <param name="sourceRevision">交付所见的内容修订。</param>
    /// <param name="revision">可选预期全局版本。</param>
    /// <returns>感知协调者的已交付观察命令。</returns>
    public static RuntimeCommand ObserveDelivered(Guid id, StimulusId stimulus, long sourceRevision, long? revision = null) =>
        Command(id, ObserveName, new ObservationInput(Key(stimulus.Value, 160), sourceRevision), revision);

    /// <summary>确认已交付观察；不改变业务侧未读或是否采取行为。</summary>
    /// <param name="id">命令标识。</param>
    /// <param name="stimulus">确实已经进入注意的信号。</param>
    /// <param name="sourceRevision">被确认的内容版本。</param>
    /// <returns>感知协调者的确认命令。</returns>
    public static RuntimeCommand Acknowledge(Guid id, StimulusId stimulus, long sourceRevision) =>
        Command(id, AcknowledgeName, new ObservationInput(Key(stimulus.Value, 160), sourceRevision));

    internal static RuntimeCommand Command<T>(Guid id, string name, T input, long? revision = null) =>
        new(id, name, revision, JsonSerializer.SerializeToElement(input));
    internal static string LocalId(StimulusKind kind, string reference, long? occurrence)
    {
        if (!Enum.IsDefined(kind) || (kind == StimulusKind.Transient) != occurrence.HasValue || occurrence < 0)
            throw new ArgumentException("瞬时刺激必须绑定发生版本，其他刺激仅用稳定引用。", nameof(occurrence));
        var prefix = ((int)kind).ToString(System.Globalization.CultureInfo.InvariantCulture) + ":";
        return prefix + (occurrence is { } value ? value.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" : "") + Key(reference, 80);
    }

    internal static string Key(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maxLength || value != value.Trim() || value.Any(char.IsControl))
            throw new ArgumentException("感知标识不能为空、超长或包含控制字符。", nameof(value));
        return value;
    }

    internal sealed record ReportInput(StimulusKind Kind, string Reference, long Version, StimulusIntensity Intensity,
        string Modality, string? Content, DateTimeOffset? Expires, DateTimeOffset? Deadline);
    internal sealed record WithdrawInput(StimulusKind Kind, string Reference, long Version, long? Occurrence);
    internal sealed record ExpiryInput(string LocalId, long Version);
    internal sealed record ObservationInput(string Id, long Version);
}
