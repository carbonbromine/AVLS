// ============================================================================
// 模块分层：A1 - 活动命令构造 (Avls.Life.Core.Activities)
// 文件职责：将领域输入转换为不带可覆盖身份的通用命令信封。
// ============================================================================

using System.Text.Json;
using Avls.Kernel.Hosting;
using Avls.Life.Core.Common;

namespace Avls.Life.Core.Activities;

/// <summary>提供 A1 活动模块的显式命令；宿主使用已绑定的 RuntimeClient 提交。</summary>
public static partial class LifeActivityCommands
{
    internal const string InitializeName = "a1.initialize";
    internal const string OpenContextName = "a1.open-context";
    internal const string EndContextName = "a1.end-context";
    internal const string StartName = "a1.start";
    internal const string CompleteName = "a1.complete";

    /// <summary>显式初始化地点以及 Life Core 管理的资源，不自动创造任何活动。</summary>
    /// <param name="id">命令标识。</param>
    /// <param name="place">合法起始地点。</param>
    /// <param name="revision">可选预期版本。</param>
    /// <returns>绑定模块后提交的命令。</returns>
    public static RuntimeCommand Initialize(Guid id, string place, long? revision = null) => Make(id, InitializeName,
        new KeyInput(ActivityDefinition.RequireLocalKey(place, nameof(place))), revision);

    /// <summary>开启客观情境，自当前逻辑时刻生效；可安排独立的截止边界。</summary>
    /// <param name="id">命令标识。</param>
    /// <param name="context">尚未存在的稳定情境键。</param>
    /// <param name="kind">情境类型。</param>
    /// <param name="due">预定结束时刻，空表示显式结束。</param>
    /// <param name="place">情境对应的地点，空表示无地点限制。</param>
    /// <param name="revision">可选预期版本。</param>
    /// <returns>绑定模块后提交的命令。</returns>
    public static RuntimeCommand OpenContext(Guid id, ContextId context, string kind, DateTimeOffset? due = null,
        string? place = null, long? revision = null) => Make(id, OpenContextName,
        new ContextInput(Key(context), ActivityDefinition.RequireLocalKey(kind, nameof(kind)), due,
            place is null ? null : ActivityDefinition.RequireLocalKey(place, nameof(place))), revision);

    /// <summary>显式结束一个活跃情境；只关闭依赖它的活动。</summary>
    /// <param name="id">命令标识。</param>
    /// <param name="context">需要结束的情境标识。</param>
    /// <param name="revision">可选预期版本。</param>
    /// <returns>绑定模块后提交的命令。</returns>
    public static RuntimeCommand EndContext(Guid id, ContextId context, long? revision = null) =>
        Make(id, EndContextName, new KeyInput(Key(context)), revision);

    /// <summary>选择注册活动的指定模式并尝试启动；资源不足时不改变其他活动。</summary>
    /// <param name="id">命令标识。</param>
    /// <param name="activity">不曾使用过的领域活动标识。</param>
    /// <param name="definition">装配时已登记的活动类型。</param>
    /// <param name="mode">明确请求的运行模式。</param>
    /// <param name="context">可选关联的有效情境。</param>
    /// <param name="revision">可选预期版本。</param>
    /// <returns>绑定模块后提交的命令。</returns>
    public static RuntimeCommand Start(Guid id, ActivityId activity, string definition, ExecutionMode mode,
        ContextId? context = null, long? revision = null) => Make(id, StartName,
        new StartInput(Key(activity), ActivityDefinition.RequireLocalKey(definition, nameof(definition)), mode,
            context is { } value ? Key(value) : null), revision);

    /// <summary>获权上层明确确认活动结束，内核仍验证生命周期和完成阈值。</summary>
    /// <param name="id">命令标识。</param>
    /// <param name="activity">实际正在执行的活动。</param>
    /// <param name="revision">可选预期版本。</param>
    /// <returns>绑定模块后提交的命令。</returns>
    public static RuntimeCommand Complete(Guid id, ActivityId activity, long? revision = null) =>
        Make(id, CompleteName, new KeyInput(Key(activity)), revision);

    internal static RuntimeCommand Make<T>(Guid id, string name, T input, long? revision) =>
        new(id, name, revision, JsonSerializer.SerializeToElement(input));
    internal static string Key(ContextId value) => ActivityDefinition.RequireLocalKey(value.Value, nameof(value));
    internal static string Key(ActivityId value) => ActivityDefinition.RequireLocalKey(value.Value, nameof(value));
    internal static string Key(IntentionId value) => ActivityDefinition.RequireLocalKey(value.Value, nameof(value));
    internal sealed record KeyInput(string Key);
    internal sealed record ContextInput(string Key, string Kind, DateTimeOffset? Due, string? Place);
    internal sealed record StartInput(string Key, string Definition, ExecutionMode Mode, string? Context);
}
