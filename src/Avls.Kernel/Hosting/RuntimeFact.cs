// ============================================================================
// 模块分层：Layer 1 - 通用事实信封 (Avls.Kernel.Hosting)
// 文件职责：只携带来源、顺序和不透明事实载荷，不携带领域策略或命令动作。
// ============================================================================

using System.Text.Json;
using Avls.Kernel.Common;

namespace Avls.Kernel.Hosting;

/// <summary>在成功提交之后交付的事实；当前运行时内 (Revision, Sequence) 是稳定身份。</summary>
public sealed class RuntimeFact
{
    internal RuntimeFact(NamespaceId source, string topic, DateTimeOffset at, long revision,
        int sequence, int schemaVersion, JsonElement? payload, Guid? causationId, Guid? correlationId)
    {
        Source = source;
        Topic = topic;
        At = at;
        Revision = revision;
        Sequence = sequence;
        SchemaVersion = schemaVersion;
        Payload = payload;
        CausationId = causationId;
        CorrelationId = correlationId;
    }

    /// <summary>宿主绑定的事实产生模块。</summary>
    public NamespaceId Source { get; }

    /// <summary>归属该模块的事实主题。</summary>
    public string Topic { get; }

    /// <summary>事实所在的已提交逻辑边界（UTC）。</summary>
    public DateTimeOffset At { get; }

    /// <summary>提交此事实的快照版本。</summary>
    public long Revision { get; }

    /// <summary>同一事务内从 0 开始的稳定事实序号。</summary>
    public int Sequence { get; }

    /// <summary>载荷的正整数 schema 版本；内核不解释它的含义。</summary>
    public int SchemaVersion { get; }

    /// <summary>深不可变不透明 JSON；与创建它的 JsonDocument 生命周期无关。</summary>
    public JsonElement? Payload { get; }

    /// <summary>可选的直接上游命令标识；区间事实可为空。</summary>
    public Guid? CausationId { get; }

    /// <summary>调用模块可选的关联标识，不用来决定权限或调度顺序。</summary>
    public Guid? CorrelationId { get; }
}
