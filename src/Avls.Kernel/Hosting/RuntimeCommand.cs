// ============================================================================
// 模块分层：Layer 1 - 通用命令契约 (Avls.Kernel.Hosting)
// 文件职责：定义不可变命令输入与结果；身份由 RuntimeClient 绑定，不由载荷提供。
// ============================================================================

using System.Text.Json;

namespace Avls.Kernel.Hosting;

/// <summary>表示发给已绑定模块的不可变命令；时间和载荷不改变调用者身份。</summary>
public sealed class RuntimeCommand
{
    /// <summary>同一模块内稳定的重试标识，非空。</summary>
    public Guid Id { get; }

    /// <summary>模块内按 ordinal 比较的命令名。</summary>
    public string Name { get; }

    /// <summary>可选的运行时全局预期版本；不符时拒绝写入。</summary>
    public long? ExpectedRevision { get; }

    /// <summary>已与源文档解绑的不透明 JSON；无载荷与 JSON null 不同。</summary>
    public JsonElement? Payload { get; }

    /// <summary>原始逻辑发生时刻（UTC）；迟到不回写历史，也不自动推进时钟。</summary>
    public DateTimeOffset? OccurredAt { get; }

    /// <summary>验证信封并克隆不透明载荷。</summary>
    /// <param name="id">同一模块内稳定的非空标识。</param>
    /// <param name="name">非空本地命令名，最长 128 字符，无控制字符及首尾空白。</param>
    /// <param name="expectedRevision">非负期望全局版本；未提供则根据处理时已提交版本执行。</param>
    /// <param name="payload">可选 JSON；传入的文档必须在构造期间有效，不能是 Undefined。</param>
    /// <param name="occurredAt">原始发生逻辑时刻，仅作为元数据。</param>
    /// <exception cref="ArgumentException">标识、名称或 JSON 不合法。</exception>
    /// <exception cref="ArgumentOutOfRangeException">期望版本为负数。</exception>
    public RuntimeCommand(Guid id, string name, long? expectedRevision = null,
        JsonElement? payload = null, DateTimeOffset? occurredAt = null)
    {
        if (id == Guid.Empty)
            throw new ArgumentException("命令标识不能为空。", nameof(id));
        if (expectedRevision < 0)
            throw new ArgumentOutOfRangeException(nameof(expectedRevision));

        Id = id;
        Name = RequireKey(name, nameof(name));
        ExpectedRevision = expectedRevision;
        Payload = payload is { } json ? CloneJson(json, nameof(payload)) : null;
        OccurredAt = occurredAt?.ToUniversalTime();
    }

    internal bool SameRequest(RuntimeCommand other) =>
        Name == other.Name && ExpectedRevision == other.ExpectedRevision && OccurredAt == other.OccurredAt &&
        string.Equals(Payload?.GetRawText(), other.Payload?.GetRawText(), StringComparison.Ordinal);

    internal static string RequireKey(string? value, string parameter)
    {
        if (!IsKey(value))
            throw new ArgumentException("本地标识不能为空、带首尾空白或控制字符，且最长 128 字符。", parameter);
        return value!;
    }

    internal static bool IsKey(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 128 && value == value.Trim() && !value.Any(char.IsControl);

    internal static JsonElement CloneJson(JsonElement element, string parameter) =>
        element.ValueKind != JsonValueKind.Undefined
            ? element.Clone()
            : throw new ArgumentException("JSON 必须已初始化。", parameter);
}

/// <summary>协调器对一次命令的最终裁决；取消由取消异常表示。</summary>
public enum RuntimeCommandStatus
{
    /// <summary>命令已提交，或重放了该命令原先的成功回执。</summary>
    Success,
    /// <summary>处理器缺失、拒绝或写入入口未接纳；不改变状态。</summary>
    Rejected,
    /// <summary>期望版本不符或重用已成功的标识提交不同内容；不改变状态。</summary>
    Conflict,
    /// <summary>处理出错，草稿未提交。</summary>
    Fault
}

/// <summary>命令裁决与对应版本的不可变回执。</summary>
/// <param name="Status">命令结果。</param>
/// <param name="Revision">成功的提交版本或失败时用于裁决的已提交版本。</param>
/// <param name="Code">可选的通用诊断码；成功时为空。</param>
public readonly record struct RuntimeCommandResult(RuntimeCommandStatus Status, long Revision, string? Code = null);
