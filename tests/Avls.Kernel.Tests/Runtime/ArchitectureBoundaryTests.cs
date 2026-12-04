// ============================================================================
// 模块分层：Test - Layer 1 Architecture Boundary 验收测试（Avls.Kernel.Tests.Runtime）
// 文件职责：验证 src/Avls.Kernel 的严格无环命名空间依赖 DAG（源码与反射双校验）、
//           语义失明禁词清单（零领域概念/墙钟/随机数/IO/网络/告警抑制）、
//           程序集零可变静态字段约束以及 Primitives 目录精确 5 个 .cs 文件不变式。
// ============================================================================

using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Avls.Kernel.Runtime;
using Avls.Kernel.Scheduling;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Tests.Runtime;

/// <summary>
/// 针对 <c>Avls.Kernel</c> 分层依赖 DAG、语义失明边界、静态不可变性与原语目录冻结约束的架构守护测试。
/// </summary>
public sealed partial class ArchitectureBoundaryTests
{
    private static readonly Dictionary<string, HashSet<string>> AllowedDependenciesByLayer = new(StringComparer.Ordinal)
    {
        ["Primitives"] = new(StringComparer.Ordinal),
        ["State"] = new(StringComparer.Ordinal) { "Primitives" },
        ["Transactions"] = new(StringComparer.Ordinal) { "Primitives", "State" },
        ["Messaging"] = new(StringComparer.Ordinal) { "Primitives", "State", "Transactions" },
        ["Scheduling"] = new(StringComparer.Ordinal) { "Primitives", "State", "Transactions" },
        ["Runtime"] = new(StringComparer.Ordinal) { "Primitives", "State", "Transactions", "Messaging", "Scheduling" },
    };

    private static readonly string[] ForbiddenTokens =
    [
        "Avls.Legacy",
        "Avls.Life",
        "DateTime.Now",
        "DateTimeOffset.Now",
        "TimeProvider",
        "System.Random",
        "System.IO",
        "System.Net",
        "#pragma" + " warning disable",
        "Attention",
        "Cognition",
        "Emotion",
        "Maslow",
        "Interoception",
        "Body",
        "LifeCore",
        "ResourcePlan",
        "Thermal",
        "Cooling",
        "DeviceDemo",
        "ISimulationClock",
        "OwnsTopic",
    ];

    private static readonly string[] ExpectedPrimitivesFiles =
    [
        "LogicalInstant.cs",
        "NamespaceId.cs",
        "Revision.cs",
        "SymbolName.cs",
        "SymbolRules.cs",
    ];

    [GeneratedRegex(@"\bAvls\.Kernel\.([A-Za-z_][A-Za-z0-9_]*)\b", RegexOptions.CultureInvariant)]
    private static partial Regex KernelNamespaceRegex();

    /// <summary>
    /// 验证 <c>src/Avls.Kernel/**/*.cs</c> 源码（剥离注释与字符串字面量后）严格遵守无环命名空间依赖 DAG：
    /// <c>Primitives</c> 零依赖；<c>State</c> 仅依赖 <c>Primitives</c>；<c>Transactions</c> 仅依赖 <c>Primitives/State</c>；
    /// <c>Messaging</c> 与 <c>Scheduling</c> 互不依赖且均不依赖 <c>Runtime</c>。
    /// </summary>
    [Fact]
    public void SourceFiles_FollowStrictAcyclicNamespaceDependencyDag()
    {
        var kernelRoot = LocateKernelSourceRoot();
        var violations = new List<string>();

        foreach (var file in EnumerateProductionSourceFiles(kernelRoot))
        {
            var relative = Path.GetRelativePath(kernelRoot, file);
            var segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (segments.Length < 2 || string.Equals(segments[0], "Properties", StringComparison.Ordinal))
            {
                continue;
            }

            var layer = segments[0];
            if (!AllowedDependenciesByLayer.TryGetValue(layer, out var allowed))
            {
                violations.Add($"Unexpected top-level kernel directory '{layer}' in '{relative}'.");
                continue;
            }

            var rawText = File.ReadAllText(file);
            var codeOnly = StripCommentsAndStrings(rawText);

            foreach (Match match in KernelNamespaceRegex().Matches(codeOnly))
            {
                var referencedLayer = match.Groups[1].Value;
                if (string.Equals(referencedLayer, layer, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!allowed.Contains(referencedLayer))
                {
                    violations.Add($"'{relative}' (layer '{layer}') illegally references 'Avls.Kernel.{referencedLayer}'.");
                }
            }
        }

        var isClean = violations.Count == 0;
        Assert.True(isClean, string.Join(Environment.NewLine, violations));
    }

    /// <summary>
    /// 通过反射交叉验证 <c>Avls.Kernel</c> 已编译程序集中所有类型的签名（基类、接口、字段、属性、方法参数与返回值）
    /// 同样严格遵守无环命名空间依赖 DAG。
    /// </summary>
    [Fact]
    public void CompiledAssemblyTypes_FollowStrictAcyclicNamespaceDependencyDag()
    {
        var assembly = typeof(KernelRuntime).Assembly;
        var violations = new List<string>();
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        foreach (var type in assembly.GetTypes())
        {
            if (type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false))
            {
                continue;
            }

            var layer = ExtractLayer(type.Namespace);
            if (layer is null || !AllowedDependenciesByLayer.TryGetValue(layer, out var allowed))
            {
                continue;
            }

            void InspectType(Type? referenced, string origin)
            {
                if (referenced is null)
                {
                    return;
                }

                if (referenced.HasElementType)
                {
                    InspectType(referenced.GetElementType(), origin);
                    return;
                }

                if (referenced.IsGenericType)
                {
                    foreach (var arg in referenced.GetGenericArguments())
                    {
                        InspectType(arg, origin);
                    }
                }

                if (referenced.Assembly != assembly)
                {
                    return;
                }

                var refLayer = ExtractLayer(referenced.Namespace);
                if (refLayer is not null
                    && !string.Equals(refLayer, layer, StringComparison.Ordinal)
                    && !allowed.Contains(refLayer))
                {
                    violations.Add($"{origin} (layer '{layer}') references '{referenced.FullName}' (layer '{refLayer}').");
                }
            }

            InspectType(type.BaseType, $"{type.FullName}:base");
            foreach (var iface in type.GetInterfaces())
            {
                InspectType(iface, $"{type.FullName}:interface");
            }

            foreach (var field in type.GetFields(flags))
            {
                InspectType(field.FieldType, $"{type.FullName}.{field.Name}");
            }

            foreach (var ctor in type.GetConstructors(flags))
            {
                foreach (var param in ctor.GetParameters())
                {
                    InspectType(param.ParameterType, $"{type.FullName}.ctor({param.Name})");
                }
            }

            foreach (var method in type.GetMethods(flags))
            {
                InspectType(method.ReturnType, $"{type.FullName}.{method.Name}:return");
                foreach (var param in method.GetParameters())
                {
                    InspectType(param.ParameterType, $"{type.FullName}.{method.Name}({param.Name})");
                }
            }
        }

        var isClean = violations.Count == 0;
        Assert.True(isClean, string.Join(Environment.NewLine, violations));
    }

    /// <summary>
    /// 验证 <c>src/Avls.Kernel/**/*.cs</c> 保持严格语义失明：不含任何禁用的领域概念、墙钟、随机数、IO、网络或告警抑制标记。
    /// </summary>
    [Fact]
    public void ProductionKernelSources_ContainZeroForbiddenSemanticOrImpureTokens()
    {
        var kernelRoot = LocateKernelSourceRoot();
        var files = EnumerateProductionSourceFiles(kernelRoot).ToArray();
        Assert.NotEmpty(files);

        var hits = new List<string>();
        foreach (var file in files)
        {
            var relative = Path.GetRelativePath(kernelRoot, file);
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                foreach (var token in ForbiddenTokens)
                {
                    if (line.Contains(token, StringComparison.Ordinal))
                    {
                        hits.Add($"{relative}:{i + 1} contains forbidden token '{token}': {line.Trim()}");
                    }
                }
            }
        }

        var isClean = hits.Count == 0;
        Assert.True(isClean, string.Join(Environment.NewLine, hits));
    }

    /// <summary>
    /// 验证 <c>Avls.Kernel</c> 程序集中不存在任何可变静态字段；
    /// 所有非编译器生成类型上的静态字段必须为 <c>const</c>（<see cref="FieldAttributes.Literal"/>）
    /// 或指向白名单不可变类型的 <c>static readonly</c>（<see cref="FieldAttributes.InitOnly"/>）。
    /// </summary>
    [Fact]
    public void KernelAssembly_HasZeroMutableStaticFields()
    {
        var assembly = typeof(KernelRuntime).Assembly;
        const BindingFlags staticFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var violations = new List<string>();

        foreach (var type in assembly.GetTypes())
        {
            if (type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false))
            {
                continue;
            }

            foreach (var field in type.GetFields(staticFlags))
            {
                if (field.IsLiteral)
                {
                    continue;
                }

                if (!field.IsInitOnly)
                {
                    violations.Add($"Mutable static field detected: {type.FullName}.{field.Name} ({field.FieldType.FullName}).");
                    continue;
                }

                if (!IsAllowedImmutableStaticFieldType(field.FieldType))
                {
                    violations.Add($"Static readonly field uses non-whitelisted type: {type.FullName}.{field.Name} ({field.FieldType.FullName}).");
                }
            }
        }

        var isClean = violations.Count == 0;
        Assert.True(isClean, string.Join(Environment.NewLine, violations));
    }

    /// <summary>
    /// 验证 <c>src/Avls.Kernel/Primitives/</c> 目录精确保留冻结的 5 个 <c>.cs</c> 文件，未被上层概念污染。
    /// </summary>
    [Fact]
    public void PrimitivesDirectory_ContainsExactFiveFrozenCSharpFiles()
    {
        var kernelRoot = LocateKernelSourceRoot();
        var primitivesDir = Path.Combine(kernelRoot, "Primitives");
        Assert.True(Directory.Exists(primitivesDir), $"Primitives directory not found at '{primitivesDir}'.");

        var actualFiles = Directory
            .GetFiles(primitivesDir, "*.cs", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(primitivesDir, f))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(ExpectedPrimitivesFiles, actualFiles);
    }

    private static bool IsAllowedImmutableStaticFieldType(Type fieldType)
    {
        if (fieldType.IsPrimitive
            || fieldType.IsEnum
            || fieldType == typeof(string)
            || fieldType == typeof(decimal)
            || fieldType == typeof(Guid)
            || fieldType == typeof(TimeSpan)
            || fieldType == typeof(Int128)
            || fieldType == typeof(UInt128)
            || fieldType == typeof(PendingWorkIndex)
            || fieldType == typeof(BoundaryPlanner)
            || fieldType == typeof(BoundaryTrigger)
            || fieldType == typeof(AdvanceOptions))
        {
            return true;
        }

        if (fieldType.IsGenericType)
        {
            var def = fieldType.GetGenericTypeDefinition();
            if (def == typeof(ImmutableHashSet<>) || def == typeof(ImmutableArray<>))
            {
                return true;
            }
        }

        return false;
    }

    private static string? ExtractLayer(string? ns)
    {
        const string prefix = "Avls.Kernel.";
        if (ns is null || !ns.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var rest = ns[prefix.Length..];
        var dot = rest.IndexOf('.');
        return dot < 0 ? rest : rest[..dot];
    }

    private static string LocateKernelSourceRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                var candidate = Path.Combine(dir.FullName, "src", "Avls.Kernel");
                if (File.Exists(Path.Combine(candidate, "Avls.Kernel.csproj")))
                {
                    return candidate;
                }

                dir = dir.Parent;
            }
        }

        throw new DirectoryNotFoundException("Could not locate 'src/Avls.Kernel/Avls.Kernel.csproj' by walking upward from test output directory.");
    }

    private static IEnumerable<string> EnumerateProductionSourceFiles(string kernelRoot)
    {
        return Directory
            .EnumerateFiles(kernelRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path =>
            {
                var rel = Path.GetRelativePath(kernelRoot, path);
                var parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return !Array.Exists(parts, static p => string.Equals(p, "bin", StringComparison.OrdinalIgnoreCase))
                    && !Array.Exists(parts, static p => string.Equals(p, "obj", StringComparison.OrdinalIgnoreCase));
            })
            .OrderBy(path => path, StringComparer.Ordinal);
    }

    /// <summary>
    /// 剥离 C# 源码中的行注释、块注释、字符字面量及常规/逐字字符串字面量，仅保留真实代码词法片段。
    /// </summary>
    private static string StripCommentsAndStrings(string source)
    {
        var sb = new StringBuilder(source.Length);
        var i = 0;
        var n = source.Length;

        while (i < n)
        {
            var c = source[i];
            var next = i + 1 < n ? source[i + 1] : '\0';

            // 行注释（含 XML /// 注释）。
            if (c == '/' && next == '/')
            {
                i += 2;
                while (i < n && source[i] != '\n')
                {
                    i++;
                }

                sb.Append('\n');
                continue;
            }

            // 块注释。
            if (c == '/' && next == '*')
            {
                i += 2;
                while (i + 1 < n && !(source[i] == '*' && source[i + 1] == '/'))
                {
                    i++;
                }

                i = Math.Min(i + 2, n);
                sb.Append(' ');
                continue;
            }

            // 逐字字符串 @"..."（跳过 "" 转义）。
            if (c == '@' && next == '"')
            {
                i += 2;
                while (i < n)
                {
                    if (source[i] == '"')
                    {
                        if (i + 1 < n && source[i + 1] == '"')
                        {
                            i += 2;
                            continue;
                        }

                        i++;
                        break;
                    }

                    i++;
                }

                sb.Append(' ');
                continue;
            }

            // 常规字符串 "..."（跳过反斜杠转义）。
            if (c == '"')
            {
                i++;
                while (i < n)
                {
                    if (source[i] == '\\')
                    {
                        i += 2;
                        continue;
                    }

                    if (source[i] == '"')
                    {
                        i++;
                        break;
                    }

                    i++;
                }

                sb.Append(' ');
                continue;
            }

            // 字符字面量 '...'（跳过反斜杠转义）。
            if (c == '\'')
            {
                i++;
                while (i < n)
                {
                    if (source[i] == '\\')
                    {
                        i += 2;
                        continue;
                    }

                    if (source[i] == '\'')
                    {
                        i++;
                        break;
                    }

                    i++;
                }

                sb.Append(' ');
                continue;
            }

            sb.Append(c);
            i++;
        }

        return sb.ToString();
    }
}
