// ============================================================================
// 模块分层：Framework - Contracts（Avls.Framework）
// 文件职责：将已知数据成员编译为闭合的约束树，统一 JSON Schema、纯验证与定型对象重建。
// ============================================================================

using System.Collections;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Avls.Kernel.Foundation.Primitives;

namespace Avls.Framework;

/// <summary>冻结后只读的属性节点，包含一个线上类型和对应的已批准 CLR 构造路径。</summary>
internal sealed class ContractNode
{
    private readonly Type _type;
    private readonly bool _nullable;
    private readonly string? _description;
    private readonly string? _unit;
    private readonly string _kind;
    private readonly long _integerMin;
    private readonly long _integerMax;
    private readonly double _numberMin;
    private readonly double _numberMax;
    private readonly int _minimumLength;
    private readonly int _maximumLength;
    private readonly string[]? _names;
    private readonly ContractNode? _element;
    private readonly ConstructorInfo? _listConstructor;
    private readonly DtoBinding? _dto;

    // 除限制深度外还要限制总节点数，避免装配时一个分支很宽的重复 DTO 图膨胀为指数大小。
    private sealed class BuildScope
    {
        internal HashSet<Type> Active { get; } = [];
        internal NullabilityInfoContext Nullability { get; } = new();
        internal int Nodes;
    }

    internal static ContractNode Build(
        Type type, bool nullable, string? description, double? min, double? max, string? collectionNullability)
        => new(new BuildScope(), type, nullable, description, min, max, collectionNullability);

    private ContractNode(
        BuildScope scope, Type type, bool nullable, string? description = null,
        double? min = null, double? max = null, string? collectionNullability = null,
        PropertyInfo? property = null, NullabilityInfo? nullability = null)
    {
        var underlying = Nullable.GetUnderlyingType(type);
        _type = underlying ?? type;
        if (++scope.Nodes > 2048 || scope.Active.Count >= ContractJson.MaxDepth || !scope.Active.Add(_type))
            throw new InvalidOperationException("DTO 递归、过深或属性总量超出限制。");
        if (_type.GetCustomAttribute<JsonConverterAttribute>() is not null ||
            _type.GetCustomAttribute<JsonPolymorphicAttribute>() is not null ||
            _type.GetCustomAttributes<JsonDerivedTypeAttribute>().Any())
            throw new InvalidOperationException("禁止自定义 JSON 转换器及多态类型。");

        // 1. 依据 CLR 的可表达范围确定可空性。显式约束不能让 int 变量接收 null。
        //    消费端手写集合标注时也要逐层检查，避免把多出的位或拼错的字符静默解释成不可空。
        if (collectionNullability is { Length: > 0 } &&
            (!ContractJson.IsCollection(_type) || collectionNullability[0] is not ('0' or '1')))
            throw new InvalidOperationException("集合元素可空性只能按真实层数依次声明 0 或 1。");
        if (nullable && type.IsValueType && underlying is null && type != typeof(VoidResult))
            throw new InvalidOperationException("不可空值类型须改用 Nullable<T> 才能声明允许空值。");
        _nullable = underlying is not null || nullable;
        _description = property?.GetCustomAttribute<DescriptionAttribute>()?.Description ??
            description ?? _type.GetCustomAttribute<DescriptionAttribute>()?.Description;
        _unit = property?.GetCustomAttribute<UnitAttribute>()?.Symbol;
        if (_description?.Length > 512 || _unit?.Length > 64)
            throw new InvalidOperationException("契约描述或单位过长。");

        var range = property?.GetCustomAttribute<RangeAttribute>();
        if (range is not null)
        {
            if (range.MinimumIsExclusive || range.MaximumIsExclusive ||
                range.OperandType != typeof(int) && range.OperandType != typeof(double))
                throw new InvalidOperationException("V1 仅支持 int 或 double 的闭区间。");
            min = Convert.ToDouble(range.Minimum, CultureInfo.InvariantCulture);
            max = Convert.ToDouble(range.Maximum, CultureInfo.InvariantCulture);
        }

        // 2. 校验和 Schema 共享相同上下界。整数使用精确的 long 比较，避免大于 2^53 后相邻整数合并。
        if (min is double lower && !double.IsFinite(lower) || max is double upper && !double.IsFinite(upper) || min > max)
            throw new InvalidOperationException("数值边界无效。");
        if (_type == typeof(int) || _type == typeof(long))
        {
            _kind = "integer";
            long left = _type == typeof(int) ? int.MinValue : long.MinValue;
            long right = _type == typeof(int) ? int.MaxValue : long.MaxValue;
            _integerMin = min.HasValue ? Math.Max(left, checked((long)Math.Ceiling(min.Value))) : left;
            _integerMax = max.HasValue ? Math.Min(right, checked((long)Math.Floor(max.Value))) : right;
            if (_integerMin > _integerMax) throw new InvalidOperationException("没有整数满足该区间。");
        }
        else if (_type == typeof(float) || _type == typeof(double))
        {
            _kind = "number";
            // Utf8JsonWriter 对 Single 输出最短往返十进制。其极值写作 3.4028235E+38，
            // 略大于将 Single.MaxValue 直接提升到 Double 的值；否则自身编码出的合法极值会被误拒。
            double bound = _type == typeof(float)
                ? double.Parse(float.MaxValue.ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)
                : double.MaxValue;
            _numberMin = Math.Max(min ?? -bound, -bound);
            _numberMax = Math.Min(max ?? bound, bound);
            if (_numberMin > _numberMax) throw new InvalidOperationException("没有浮点数满足该区间。");
        }
        else if (_type == typeof(bool)) _kind = "boolean";
        else if (_type == typeof(VoidResult)) _kind = "null";
        else if (_type == typeof(string)) _kind = "string";
        else if (_type.IsEnum)
        {
            _kind = "string";
            _names = Enum.GetNames(_type);
            if (_names.Length is 0 or > 64 ||
                Enum.GetValues(_type).Cast<object>().Distinct().Count() != _names.Length)
                throw new InvalidOperationException("枚举须由一至六十四个不重值的名称组成。");
        }
        else if (ContractJson.IsCollection(_type))
        {
            _kind = "array";
            var item = _type.IsArray ? _type.GetElementType()! : _type.GetGenericArguments()[0];
            var info = _type.IsArray ? nullability?.ElementType : nullability?.GenericTypeArguments[0];
            _element = new ContractNode(scope, item,
                info?.ReadState == NullabilityState.Nullable || collectionNullability?.StartsWith('1') == true,
                nullability: info, collectionNullability: collectionNullability is { Length: > 0 }
                    ? collectionNullability[1..] : null);
            if (!_type.IsArray) _listConstructor = _type.GetConstructor([typeof(int)]);
        }
        else
        {
            _kind = "object";
            _dto = new DtoBinding(scope, _type);
        }

        if (_kind is not ("integer" or "number") && (min.HasValue || max.HasValue))
            throw new InvalidOperationException("数值范围只能用于数值字段。");
        var size = property?.GetCustomAttribute<StringLengthAttribute>();
        var minLength = property?.GetCustomAttribute<MinLengthAttribute>();
        var maxLength = property?.GetCustomAttribute<MaxLengthAttribute>();
        if (size is not null && _type != typeof(string) ||
            (minLength is not null || maxLength is not null) && _type != typeof(string) && _element is null)
            throw new InvalidOperationException("长度限制仅用于字符串或集合。");
        _minimumLength = Math.Max(size?.MinimumLength ?? 0, minLength?.Length ?? 0);
        _maximumLength = Math.Min(_element is null ? ContractJson.MaxLength : ContractJson.MaxElements,
            Math.Min(maxLength?.Length ?? int.MaxValue, size?.MaximumLength ?? int.MaxValue));
        if (_minimumLength > _maximumLength) throw new InvalidOperationException("长度限制无交集。");
        scope.Active.Remove(_type);
    }

    internal bool Accept(JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Null) return _nullable || _kind == "null";
        switch (_kind)
        {
            case "boolean": return value.ValueKind is JsonValueKind.True or JsonValueKind.False;
            case "integer":
                return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long integer)
                    && integer >= _integerMin && integer <= _integerMax;
            case "number":
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out double number) ||
                    !double.IsFinite(number) || number < _numberMin || number > _numberMax) return false;
                if (_type == typeof(double)) return true;
                return value.TryGetSingle(out float single) && float.IsFinite(single) &&
                    single >= _numberMin && single <= _numberMax;
            case "string":
                if (value.ValueKind != JsonValueKind.String) return false;
                string text = value.GetString()!;
                int length = text.EnumerateRunes().Count();
                return length >= _minimumLength && length <= _maximumLength &&
                    (_names is null || _names.Contains(text, StringComparer.Ordinal));
            case "array":
                if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() < _minimumLength ||
                    value.GetArrayLength() > _maximumLength) return false;
                foreach (var item in value.EnumerateArray())
                {
                    if (!_element!.Accept(item)) return false;
                }
                return true;
            case "object": return _dto!.Accept(value);
            default: return false;
        }
    }

    internal object? Read(JsonElement value)
    {
        if (_kind == "null") return default(VoidResult);
        if (value.ValueKind == JsonValueKind.Null) return null;
        if (_type == typeof(bool)) return value.GetBoolean();
        if (_type == typeof(int)) return value.GetInt32();
        if (_type == typeof(long)) return value.GetInt64();
        if (_type == typeof(float)) return value.GetSingle();
        if (_type == typeof(double)) return value.GetDouble();
        if (_type == typeof(string)) return value.GetString();
        if (_type.IsEnum) return Enum.Parse(_type, value.GetString()!, ignoreCase: false);
        if (_element is null) return _dto!.Read(value);

        // 每次解码都分配新容器，即使上一次调用的返回对象仍由插件持有也不会发生别名写入。
        int length = value.GetArrayLength();
        if (_type.IsArray)
        {
            var array = Array.CreateInstance(_type.GetElementType()!, length);
            int index = 0;
            foreach (var element in value.EnumerateArray()) array.SetValue(_element.Read(element), index++);
            return array;
        }
        var list = (IList)_listConstructor!.Invoke([length]);
        foreach (var element in value.EnumerateArray()) list.Add(_element.Read(element));
        return list;
    }

    internal JsonObject Schema(bool forBinding = false)
    {
        var schema = new JsonObject
        {
            ["type"] = _nullable && _kind != "null" ? new JsonArray(_kind, "null") : JsonValue.Create(_kind)
        };
        if (!forBinding && !string.IsNullOrWhiteSpace(_description)) schema["description"] = _description;
        // 区间相同的 int 与 long 仍是不同的输入契约。数值宽度仅供受信装配检查，不改变公开 Schema。
        if (forBinding && _kind is "integer" or "number") schema["x-number-type"] = _type.Name;
        if (_unit is not null) schema["x-unit"] = _unit;
        switch (_kind)
        {
            case "integer":
                schema["minimum"] = _integerMin;
                schema["maximum"] = _integerMax;
                break;
            case "number":
                schema["minimum"] = _numberMin;
                schema["maximum"] = _numberMax;
                break;
            case "string":
                schema["minLength"] = _minimumLength;
                schema["maxLength"] = _maximumLength;
                if (_names is not null)
                {
                    var options = new JsonArray();
                    IEnumerable<string> names = forBinding ? _names.Order(StringComparer.Ordinal) : _names;
                    foreach (string name in names) options.Add(name);
                    if (_nullable) options.Add(null);
                    schema["enum"] = options;
                }
                break;
            case "array":
                schema["minItems"] = _minimumLength;
                schema["maxItems"] = _maximumLength;
                schema["items"] = _element!.Schema(forBinding);
                break;
            case "object":
                _dto!.AppendSchema(schema, forBinding);
                break;
        }
        return schema;
    }

    // 构造路径只在装配期从声明类型选择一次；JSON 中没有任何字符串能改变要创建的类型或要调用的方法。
    private sealed class DtoBinding
    {
        private sealed record Field(PropertyInfo Property, ContractNode Node, int Index);
        private readonly Dictionary<string, Field> _fields = new(StringComparer.Ordinal);
        private readonly Func<object?[], object> _construct;

        internal DtoBinding(BuildScope scope, Type type)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public;
            if (type.IsAbstract || type.IsGenericType || type.IsPointer || type.IsByRefLike ||
                type.BaseType != typeof(object) && type.BaseType != typeof(ValueType) ||
                type.Assembly == typeof(object).Assembly || type.Assembly == typeof(EncodedValue).Assembly ||
                type.Assembly == typeof(ContractJson).Assembly || typeof(IEnumerable).IsAssignableFrom(type) ||
                type.GetFields(flags).Length != 0)
                throw new InvalidOperationException($"不支持的 DTO 类型 {type}。");

            // 1. 建立强制字段表。未知或重复字段都拒绝，名字匹配区分大小写，nullable 仅允许显式 null。
            foreach (var property in type.GetProperties(flags))
            {
                if (property.GetIndexParameters().Length != 0 || property.GetMethod?.IsPublic != true ||
                    property.CustomAttributes.Any(a =>
                        a.AttributeType.Namespace == typeof(JsonPropertyNameAttribute).Namespace &&
                        a.AttributeType != typeof(JsonPropertyNameAttribute)))
                    throw new InvalidOperationException("DTO 属性不可读或附带了不支持的 JSON 配置。");
                var info = scope.Nullability.Create(property);
                var node = new ContractNode(scope, property.PropertyType, info.ReadState == NullabilityState.Nullable,
                    property: property, nullability: info);
                if (_fields.Count >= ContractJson.MaxProperties ||
                    !_fields.TryAdd(ContractJson.Name(property), new Field(property, node, _fields.Count)))
                    throw new InvalidOperationException("DTO 属性过多或 JSON 名称重复。");
            }
            if (_fields.Count == 0 && type.GetFields(BindingFlags.Instance | BindingFlags.NonPublic).Length != 0)
                throw new InvalidOperationException("DTO 没有可往返的公开属性，不能将隐藏状态编码成空对象。");

            // 2. 优先按构造参数与同名、同型属性一一匹配。只读结构体不允许默默走零初始化而丢掉值。
            var constructors = type.GetConstructors();
            var marked = constructors.Where(c => c.IsDefined(typeof(JsonConstructorAttribute))).ToArray();
            if (marked.Length > 1 || marked.Length == 0 && constructors.Length > 1)
                throw new InvalidOperationException("DTO 含多个公开构造函数，须用 JsonConstructor 明确选择。");
            var constructor = marked.SingleOrDefault() ?? constructors.SingleOrDefault();
            if (constructor is null && !type.IsValueType)
                throw new InvalidOperationException("DTO 缺少公开构造函数。");
            var positions = new HashSet<int>();
            var values = Expression.Parameter(typeof(object[]), "values");
            Expression ValueFor(Field field) => Expression.Convert(
                Expression.ArrayIndex(values, Expression.Constant(field.Index)), field.Property.PropertyType);
            var arguments = (constructor?.GetParameters() ?? []).Select(parameter =>
            {
                var field = _fields.Values.SingleOrDefault(f => f.Property.PropertyType == parameter.ParameterType &&
                    string.Equals(f.Property.Name, parameter.Name, StringComparison.OrdinalIgnoreCase));
                if (field is null || !positions.Add(field.Index))
                    throw new InvalidOperationException("DTO 构造参数必须对应唯一同名同型属性。");
                return ValueFor(field);
            }).ToArray();
            var assignments = _fields.Values.Where(f => !positions.Contains(f.Index)).ToArray();
            if (assignments.Any(f => f.Property.SetMethod?.IsPublic != true))
                throw new InvalidOperationException("只读属性须由构造函数初始化。");

            // 3. 只对装配时的已知类型编译 new T(...) { ... }，避免根据线上值查找构造器或跳过初始化。
            var create = constructor is null ? Expression.New(type) : Expression.New(constructor, arguments);
            var initialize = Expression.MemberInit(create,
                assignments.Select(f => Expression.Bind(f.Property, ValueFor(f))));
            _construct = Expression.Lambda<Func<object?[], object>>(
                Expression.Convert(initialize, typeof(object)), values).Compile();
        }

        internal bool Accept(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.Object) return false;
            // 64 字段上限允许用一字位图判重。按解码后的名称比较，可识别 Unicode 转义拼出的重复名。
            ulong seen = 0;
            int count = 0;
            foreach (var item in value.EnumerateObject())
            {
                if (!_fields.TryGetValue(item.Name, out var field)) return false;
                var bit = 1UL << field.Index;
                if ((seen & bit) != 0 || !field.Node.Accept(item.Value)) return false;
                seen |= bit;
                count++;
            }
            return count == _fields.Count;
        }

        internal object Read(JsonElement value)
        {
            var values = new object?[_fields.Count];
            foreach (var item in value.EnumerateObject())
            {
                var field = _fields[item.Name];
                values[field.Index] = field.Node.Read(item.Value);
            }
            return _construct(values);
        }

        internal void AppendSchema(JsonObject schema, bool forBinding)
        {
            var properties = new JsonObject();
            var required = new JsonArray();
            // required 数组无语义顺序。仅装配比较时排序，正常发现仍按声明顺序显示。
            IEnumerable<string> names = forBinding ? _fields.Keys.Order(StringComparer.Ordinal) : _fields.Keys;
            foreach (var name in names)
            {
                properties[name] = _fields[name].Node.Schema(forBinding);
                required.Add(name);
            }
            schema["properties"] = properties;
            schema["required"] = required;
            schema["additionalProperties"] = false;
        }
    }
}
