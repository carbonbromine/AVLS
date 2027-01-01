// ============================================================================
// 模块分层：Domain / Plugin Layer - Activity（Avls.Life.Activity）
// 文件职责：验证受限对象、固定路径和标量绑定，防止输入选择调用目标或伪造保护字段。
// ============================================================================

using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Avls.Framework;

namespace Avls.Life.Activity;

/// <summary>所有解析对象都限于当前帧。业务形状来自装配类型，最终边界仍由 Framework 校验。</summary>
internal static class Arguments
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 16,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    internal static bool Name(string? text) => text is { Length: > 0 and <= 48 } &&
        text.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private static bool Path(string path) => path.Length <= 64 && path.Split('.') is { Length: <= 4 } parts &&
        parts.All(Name);

    /// <summary>提前拒绝含歧义的动作清单，保护目标、金额和尝试键不受绑定影响。</summary>
    internal static void Validate(ActionSpec spec)
    {
        var fields = new[] { spec.KeyField, spec.FeeField, spec.TargetField }.OfType<string>()
            .Concat(spec.Inputs ?? []).ToArray();
        if (!Name(spec.Key) || !spec.Command.Contains('.') || spec.Version.Length is 0 or > 32 ||
            !Path(spec.StatusPath) || spec.IdPath is { } id && !Path(id) ||
            spec.Outputs is not { Length: <= 2 } paths || paths.Any(x => !Path(x)) ||
            paths.Distinct().Count() != paths.Length || !fields.All(Name) || fields.Distinct().Count() != fields.Length ||
            spec.Rules.Length == 0 || spec.Rules.Any(r => !Name(r.Code) || !Enum.IsDefined(r.Effect)) ||
            spec.Rules.Select(x => x.Code).Distinct().Count() != spec.Rules.Length ||
            spec.Rules.Any(r => r.Effect is Effect.Running or Effect.Accepted) && spec.IdPath is null ||
            spec.Modes.Length is < 1 or > 4 || spec.Modes.Select(m => m.Name).Distinct().Count() != spec.Modes.Length ||
            spec.Modes.Any(m => !Name(m.Name) || m.Minimum < 0 || m.Minimum > m.Ideal || !Enum.IsDefined(m.Hands)) ||
            spec.InterruptCommand is { } stop && (!Name(stop) || !spec.Rules.Any(r => r.Effect == Effect.Running)) ||
            spec.CheckQuery is { } query && (!query.Contains('.') ||
                query[..query.LastIndexOf('.')] != spec.Command[..spec.Command.LastIndexOf('.')]))
            throw new ArgumentException("动作清单中的模式、结果、保护字段或能力名不合法。", nameof(spec));
    }

    /// <summary>先递归检查重复名称，再按序重建对象供摘要使用。数组顺序保留。</summary>
    private static JsonNode? Normalize(JsonElement item)
    {
        if (item.ValueKind == JsonValueKind.Array)
        {
            if (item.GetArrayLength() > 128) throw new JsonException();
            return new JsonArray(item.EnumerateArray().Select(Normalize).ToArray());
        }
        if (item.ValueKind == JsonValueKind.String) return JsonValue.Create(item.GetString());
        if (item.ValueKind != JsonValueKind.Object) return JsonNode.Parse(item.GetRawText());
        var result = new JsonObject();
        foreach (var member in item.EnumerateObject().OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            if (result.Count >= 64 || result.ContainsKey(member.Name)) throw new JsonException();
            result.Add(member.Name, Normalize(member.Value));
        }
        return result;
    }

    internal static JsonObject? Parse(string text)
    {
        if (Encoding.UTF8.GetByteCount(text) > 2048) return null;
        try
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 8 });
            return Normalize(doc.RootElement) as JsonObject;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>仅把固定属性路径解析为值，不允许数组索引、脚本或类型转换。</summary>
    internal static JsonNode? Read(JsonNode? root, string path)
    {
        foreach (var part in path.Split('.')) root = (root as JsonObject)?[part];
        return root;
    }

    internal static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>静态选择须与授权完全相同，保护字段即使以空值传入也拒绝。</summary>
    internal static bool Static(JsonObject args, ActionSpec spec, out string? target)
    {
        target = spec.TargetField is null ? null : Text(args[spec.TargetField]);
        return (spec.TargetField is null || Name(target)) && !args.ContainsKey(spec.KeyField) &&
            (spec.FeeField is null || !args.ContainsKey(spec.FeeField)) &&
            !args.Any(x => x.Key is "caller" or "confirmed" or "priority" or "actualPrice" or "actualFeeFen");
    }

    /// <summary>只向白名单字段注入可信值。预检允许未产出的引用使用占位值，执行路径禁止占位。</summary>
    internal static JsonArguments? Compose(ActionBinding action, Planned item, Completed[] done, Choice choice,
        long operationKey, bool preview)
    {
        var args = Parse(item.Step.ArgsJson);
        var spec = action.Spec;
        if (args is null || !Static(args, spec, out var target) || target != choice.Target) return null;
        args.Add(spec.KeyField, operationKey);
        if (spec.FeeField is { } fee) args.Add(fee, choice.MaxFeeFen);
        List<string> unresolved = [];
        foreach (var binding in item.Step.Bindings)
        {
            if (!spec.Inputs!.Contains(binding.Field) || args.ContainsKey(binding.Field)) return null;
            var value = done.FirstOrDefault(s => s.StepId == binding.StepId)?.Values
                .FirstOrDefault(o => o.Path == binding.Path);
            if (value is not null) args.Add(binding.Field, JsonNode.Parse(value.Json));
            else if (!preview) return null;
            else unresolved.Add(binding.Field);
        }
        return action.Contract.Prepare(args, unresolved);
    }

    /// <summary>解析完成后用 Framework 的本地契约预检全部字段，向目标传送原始类型的 JSON。</summary>
    internal static JsonArguments? Prepare<T>(JsonObject args, IReadOnlyList<string> unresolved)
    {
        try
        {
            // 1. 执行帧必须已完成全部绑定，在消费授权之前核对字段约束、精度与可空性。
            if (unresolved.Count == 0)
            {
                var text = args.ToJsonString();
                using var document = JsonDocument.Parse(text);
                _ = document.RootElement.ReadAs<T>();
                return new(text);
            }
            // 2. 提交时尚未产出的引用仅检查接收类型。临时值只用于预检，不入队也不调用业务。
            foreach (var field in unresolved)
            {
                var type = typeof(T).GetProperties().FirstOrDefault(p =>
                    (p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ??
                        JsonNamingPolicy.CamelCase.ConvertName(p.Name)) == field)?.PropertyType;
                if (type is null) return null;
                type = Nullable.GetUnderlyingType(type) ?? type;
                if (type == typeof(string)) args.Add(field, "");
                else if (type == typeof(bool)) args.Add(field, false);
                else if (type == typeof(int) || type == typeof(long) || type == typeof(double) || type == typeof(float))
                    args.Add(field, 0);
                else return null;
            }
            var dto = args.Deserialize<T>(Json);
            return dto is not null && JsonNode.DeepEquals(args, JsonSerializer.SerializeToNode(dto, Json))
                ? new(args.ToJsonString()) : null;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }
}
