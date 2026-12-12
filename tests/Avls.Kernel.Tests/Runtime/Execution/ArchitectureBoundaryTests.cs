// ============================================================================
// 模块分层：Test - K1 Runtime.Execution 架构与依赖门禁测试（Avls.Kernel.Tests.Runtime.Execution）
// 文件职责：通过剥离注释后的源码扫描与编译期程序集反射双重手段，强制校验 R4 六模块无环依赖 DAG、
//           零可变静态字段、单程序集零外部/业务依赖、彻底语义失明及零时间墙钟/禁用模式红线。
// ============================================================================

using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Avls.Hosting;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Scheduling;
using Avls.Kernel.Runtime.Execution;

namespace Avls.Kernel.Tests.Runtime.Execution;

/// <summary>
/// 验证 <c>Avls.Kernel</c> 两层六职责无环依赖、零可变静态字段与语义失明红线的架构守护测试套件。
/// </summary>
public sealed class ArchitectureBoundaryTests
{
    /// <summary>验证编译后的工作、预测、查询与执行槽位均由同一不可变值承载，真实句柄和入口不携带业务泛型。</summary>
    [Fact]
    public void Z01_CompiledPayloadsAndPluginReferencesRespectR4Boundaries()
    {
        Type[] addresses = [typeof(TransactionHandle), typeof(QueryHandle), typeof(StateHandle)];
        Assert.All(addresses, type => Assert.False(type.IsGenericType));
        Type[] facades = [typeof(KernelRuntimeBuilder), typeof(KernelRuntime), typeof(RuntimeClient),
            typeof(KernelDriverLease), typeof(BoundedKernelHost), typeof(TransactionContext), typeof(QueryContext)];
        foreach (var type in facades)
        {
            Assert.DoesNotContain(type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly),
                method => method.IsGenericMethod || method.GetParameters().Any(p => p.ParameterType == typeof(object)));
        }

        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
        Type[] carriers = [typeof(DriverStepResult), typeof(ExecuteReceipt), typeof(QueryReceipt), typeof(InvokeReceipt),
            typeof(PreparedWorkRequest), typeof(PendingWorkEntry), typeof(PredictionCandidate)];
        foreach (var carrier in carriers)
        {
            var slots = carrier.GetFields(flags);
            Assert.Single(slots, slot => slot.FieldType == typeof(EncodedValue));
            Assert.DoesNotContain(slots, slot => slot.FieldType == typeof(object) || slot.FieldType == typeof(byte[]));
        }

        // 项目传递引用会使底层 DLL 出现在输出目录。只依据程序集真实引用关系判断绕层使用。
        string[] plugins = ["Avls.Life.Attention", "Avls.Life.Health", "Avls.Life.Work",
            "Avls.Life.Perception", "Avls.LifeCorePrototype"];
        foreach (string name in plugins)
        {
            var refs = Assembly.Load(name).GetReferencedAssemblies();
            Assert.Contains(refs, item => item.Name == "Avls.Framework");
            Assert.DoesNotContain(refs, item => item.Name is "Avls.Kernel" or "Avls.Hosting" or "Avls.Framework.Generators"
                || item.Name?.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal) == true);
        }
        var sdk = Assembly.Load("Avls.Framework").GetReferencedAssemblies();
        Assert.DoesNotContain(sdk, item => item.Name == "Avls.Framework.Generators" ||
            item.Name?.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal) == true);
    }

    private static readonly IReadOnlyDictionary<string, string[]> AllowedDependenciesByLayer =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["Avls.Kernel.Foundation.Primitives"] = [],
            ["Avls.Kernel.Foundation.State"] =
            [
                "Avls.Kernel.Foundation.Primitives"
            ],
            ["Avls.Kernel.Foundation.Transactions"] =
            [
                "Avls.Kernel.Foundation.Primitives",
                "Avls.Kernel.Foundation.State"
            ],
            ["Avls.Kernel.Runtime.Dispatch"] =
            [
                "Avls.Kernel.Foundation.Primitives",
                "Avls.Kernel.Foundation.State",
                "Avls.Kernel.Foundation.Transactions"
            ],
            ["Avls.Kernel.Runtime.Scheduling"] =
            [
                "Avls.Kernel.Foundation.Primitives",
                "Avls.Kernel.Foundation.State",
                "Avls.Kernel.Foundation.Transactions",
                "Avls.Kernel.Runtime.Dispatch"
            ],
            ["Avls.Kernel.Runtime.Execution"] =
            [
                "Avls.Kernel.Foundation.Primitives",
                "Avls.Kernel.Foundation.State",
                "Avls.Kernel.Foundation.Transactions",
                "Avls.Kernel.Runtime.Dispatch",
                "Avls.Kernel.Runtime.Scheduling"
            ]
        };

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Avls.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing Avls.sln.");
    }

    private static string StripComments(string source, bool alsoStripStringLiterals)
    {
        var sb = new StringBuilder(source.Length);
        var i = 0;
        while (i < source.Length)
        {
            char c = source[i];
            char next = i + 1 < source.Length ? source[i + 1] : '\0';

            // 1. 单行注释 // ...
            if (c == '/' && next == '/')
            {
                while (i < source.Length && source[i] != '\n')
                {
                    i++;
                }

                continue;
            }

            // 2. 多行注释 /* ... */
            if (c == '/' && next == '*')
            {
                i += 2;
                while (i + 1 < source.Length && !(source[i] == '*' && source[i + 1] == '/'))
                {
                    if (source[i] == '\n')
                    {
                        sb.Append('\n');
                    }

                    i++;
                }

                i += 2;
                continue;
            }

            // 3. 逐字字符串 @"..."
            if (c == '@' && next == '"')
            {
                if (!alsoStripStringLiterals)
                {
                    sb.Append(c).Append(next);
                }
                else
                {
                    sb.Append("\"\"");
                }

                i += 2;
                while (i < source.Length)
                {
                    char sc = source[i];
                    if (!alsoStripStringLiterals)
                    {
                        sb.Append(sc);
                    }

                    if (sc == '"')
                    {
                        if (i + 1 < source.Length && source[i + 1] == '"')
                        {
                            if (!alsoStripStringLiterals)
                            {
                                sb.Append('"');
                            }

                            i += 2;
                            continue;
                        }

                        i++;
                        break;
                    }

                    i++;
                }

                continue;
            }

            // 4. 普通字符串 "..."
            if (c == '"')
            {
                if (!alsoStripStringLiterals)
                {
                    sb.Append(c);
                }
                else
                {
                    sb.Append("\"\"");
                }

                i++;
                while (i < source.Length)
                {
                    char sc = source[i];
                    if (!alsoStripStringLiterals)
                    {
                        sb.Append(sc);
                    }

                    if (sc == '\\')
                    {
                        if (i + 1 < source.Length)
                        {
                            if (!alsoStripStringLiterals)
                            {
                                sb.Append(source[i + 1]);
                            }

                            i += 2;
                            continue;
                        }
                    }
                    else if (sc == '"')
                    {
                        i++;
                        break;
                    }

                    i++;
                }

                continue;
            }

            sb.Append(c);
            i++;
        }

        return sb.ToString();
    }

    private static string? ResolveLayerFromFilePath(string kernelSrcRoot, string filePath)
    {
        string relative = Path.GetRelativePath(kernelSrcRoot, filePath).Replace('\\', '/');
        if (relative.StartsWith("Properties/", StringComparison.Ordinal))
        {
            return null;
        }

        string[] parts = relative.Split('/');
        if (parts.Length < 3)
        {
            throw new InvalidOperationException($"Unexpected file placement outside K0/K1 six-layer tree: {relative}");
        }

        string layerNamespace = $"Avls.Kernel.{parts[0]}.{parts[1]}";
        Assert.True(AllowedDependenciesByLayer.ContainsKey(layerNamespace), $"Unknown kernel layer namespace: {layerNamespace}");
        return layerNamespace;
    }

    /// <summary>
    /// 通过剥离注释与字符串的 C# 源码扫描，校验六模块严格遵守单向无环依赖 DAG 且不存在旧层级残留文件。
    /// </summary>
    [Fact]
    public void SourceFiles_StrictSixLayerAcyclicDag_ShouldBeRespected()
    {
        string repoRoot = FindRepoRoot();
        string kernelSrcRoot = Path.Combine(repoRoot, "src", "Avls.Kernel");
        string hostingSrcRoot = Path.Combine(repoRoot, "src", "Avls.Hosting");

        string[] kernelCsFiles = Directory
            .GetFiles(kernelSrcRoot, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                        !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToArray();

        string[] hostingCsFiles = Directory
            .GetFiles(hostingSrcRoot, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                        !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToArray();

        // R31-F01：Avls.Kernel 源码绝不得引用 Avls.Hosting；Avls.Hosting 源码须声明 Avls.Hosting 命名空间。
        foreach (string file in kernelCsFiles)
        {
            string codeOnly = StripComments(File.ReadAllText(file), alsoStripStringLiterals: true);
            Assert.DoesNotContain("Avls.Hosting", codeOnly, StringComparison.Ordinal);
        }

        Assert.NotEmpty(hostingCsFiles);
        var hostingNsRegex = new Regex(@"(?m)^\s*namespace\s+Avls\.Hosting\s*;", RegexOptions.Compiled);
        foreach (string file in hostingCsFiles)
        {
            string codeOnly = StripComments(File.ReadAllText(file), alsoStripStringLiterals: true);
            Assert.True(hostingNsRegex.IsMatch(codeOnly), $"Hosting file '{file}' must declare 'namespace Avls.Hosting;'.");
        }

        Assert.NotEmpty(kernelCsFiles);

        var kernelNsRegex = new Regex(@"\bAvls\.Kernel(?:\.[A-Za-z_][A-Za-z0-9_]*)+", RegexOptions.Compiled);
        var fileNamespaceRegex = new Regex(@"(?m)^\s*namespace\s+(Avls\.Kernel\.[A-Za-z0-9_.]+)\s*;", RegexOptions.Compiled);

        foreach (string file in kernelCsFiles)
        {
            string? currentLayer = ResolveLayerFromFilePath(kernelSrcRoot, file);
            if (currentLayer is null)
            {
                continue;
            }

            string raw = File.ReadAllText(file);
            string codeOnly = StripComments(raw, alsoStripStringLiterals: true);

            Match nsMatch = fileNamespaceRegex.Match(codeOnly);
            Assert.True(nsMatch.Success, $"File '{file}' must declare a file-scoped namespace.");
            Assert.Equal(currentLayer, nsMatch.Groups[1].Value);

            string[] allowedDeps = AllowedDependenciesByLayer[currentLayer];
            foreach (Match match in kernelNsRegex.Matches(codeOnly))
            {
                string referenced = match.Value;
                if (referenced == currentLayer || referenced.StartsWith(currentLayer + ".", StringComparison.Ordinal))
                {
                    continue;
                }

                // 匹配的可能是 Avls.Kernel.Layer.TypeName，裁剪到三段/四段命名空间前缀比对。
                bool isAllowed = allowedDeps.Any(allowed =>
                    referenced == allowed || referenced.StartsWith(allowed + ".", StringComparison.Ordinal));

                Assert.True(
                    isAllowed,
                    $"Layer '{currentLayer}' in '{Path.GetRelativePath(repoRoot, file)}' has forbidden dependency on '{referenced}'.");
            }
        }
    }

    /// <summary>
    /// 通过编译后程序集反射检查所有类型签名、字段、属性与方法局部变量的跨层引用方向，
    /// 并校验 <c>Avls.Kernel</c> 仅引用 BCL 程序集、零 <c>ProjectReference</c> 与零 <c>PackageReference</c>。
    /// </summary>
    [Fact]
    public void CompiledAssembly_LayerDagAndBclOnlyDependencies_ShouldBeEnforced()
    {
        string repoRoot = FindRepoRoot();
        string csprojPath = Path.Combine(repoRoot, "src", "Avls.Kernel", "Avls.Kernel.csproj");
        XDocument csproj = XDocument.Load(csprojPath);

        Assert.Empty(csproj.Descendants("ProjectReference"));
        Assert.Empty(csproj.Descendants("PackageReference"));
        Assert.Empty(csproj.Descendants("NoWarn"));

        Assembly kernelAssembly = typeof(KernelRuntime).Assembly;
        foreach (AssemblyName refAsm in kernelAssembly.GetReferencedAssemblies())
        {
            string name = refAsm.Name ?? string.Empty;
            Assert.NotEqual("Avls.Hosting", name);
            bool isBcl = name == "mscorlib" ||
                         name == "netstandard" ||
                         name == "System.Runtime" ||
                         name.StartsWith("System.", StringComparison.Ordinal);
            Assert.True(isBcl, $"Avls.Kernel must only reference BCL assemblies, found '{name}'.");
        }

        // R31-F01：校验 Avls.Hosting 仅引用 Avls.Kernel 与 BCL，零第三方包、零 NoWarn。
        string hostingCsprojPath = Path.Combine(repoRoot, "src", "Avls.Hosting", "Avls.Hosting.csproj");
        XDocument hostingCsproj = XDocument.Load(hostingCsprojPath);
        XElement[] hostingProjectRefs = hostingCsproj.Descendants("ProjectReference").ToArray();
        Assert.Single(hostingProjectRefs);
        string refInclude = hostingProjectRefs[0].Attribute("Include")?.Value ?? string.Empty;
        Assert.Contains("Avls.Kernel.csproj", refInclude, StringComparison.Ordinal);
        Assert.Empty(hostingCsproj.Descendants("PackageReference"));
        Assert.Empty(hostingCsproj.Descendants("NoWarn"));

        Assembly hostingAssembly = typeof(BoundedKernelHost).Assembly;
        foreach (AssemblyName refAsm in hostingAssembly.GetReferencedAssemblies())
        {
            string name = refAsm.Name ?? string.Empty;
            bool isAllowed = name == "Avls.Kernel" ||
                             name == "mscorlib" ||
                             name == "netstandard" ||
                             name == "System.Runtime" ||
                             name.StartsWith("System.", StringComparison.Ordinal);
            Assert.True(isAllowed, $"Avls.Hosting must only reference Avls.Kernel and BCL, found '{name}'.");
        }

        static void CollectKernelTypes(Type? type, HashSet<Type> sink, HashSet<Type> visited)
        {
            if (type is null || !visited.Add(type))
            {
                return;
            }

            if (type.IsArray || type.IsByRef || type.IsPointer)
            {
                CollectKernelTypes(type.GetElementType(), sink, visited);
                return;
            }

            if (type.Assembly == typeof(KernelRuntime).Assembly && !type.IsGenericParameter)
            {
                sink.Add(type.IsGenericType && !type.IsGenericTypeDefinition
                    ? type.GetGenericTypeDefinition()
                    : type);
            }

            if (type.IsGenericType)
            {
                if (!type.IsGenericTypeDefinition)
                {
                    CollectKernelTypes(type.GetGenericTypeDefinition(), sink, visited);
                }

                foreach (Type arg in type.GetGenericArguments())
                {
                    CollectKernelTypes(arg, sink, visited);
                }
            }
        }

        const BindingFlags memberFlags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        foreach (Type type in kernelAssembly.GetTypes())
        {
            if (type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false) ||
                type.Name == "<Module>" ||
                type.Name.StartsWith("<>", StringComparison.Ordinal) ||
                type.FullName?.StartsWith("<PrivateImplementationDetails>", StringComparison.Ordinal) == true)
            {
                continue;
            }

            string? ns = type.Namespace;
            Type? ownerType = type;
            while (ns is null && ownerType.DeclaringType is not null)
            {
                ownerType = ownerType.DeclaringType;
                ns = ownerType.Namespace;
            }

            if (ownerType.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false))
            {
                continue;
            }

            Assert.True(
                ns is not null,
                $"Type '{type.FullName}' (Name='{type.Name}', IsNested={type.IsNested}) has null namespace.");
            Assert.True(
                AllowedDependenciesByLayer.TryGetValue(ns!, out string[]? allowedDeps),
                $"Type '{type.FullName}' resides in unexpected namespace '{ns}'.");

            var referencedKernelTypes = new HashSet<Type>();
            var visited = new HashSet<Type>();
            CollectKernelTypes(type.BaseType, referencedKernelTypes, visited);
            foreach (Type iface in type.GetInterfaces())
            {
                CollectKernelTypes(iface, referencedKernelTypes, visited);
            }

            foreach (FieldInfo field in type.GetFields(memberFlags))
            {
                CollectKernelTypes(field.FieldType, referencedKernelTypes, visited);
            }

            foreach (PropertyInfo prop in type.GetProperties(memberFlags))
            {
                CollectKernelTypes(prop.PropertyType, referencedKernelTypes, visited);
            }

            foreach (ConstructorInfo ctor in type.GetConstructors(memberFlags))
            {
                foreach (ParameterInfo p in ctor.GetParameters())
                {
                    CollectKernelTypes(p.ParameterType, referencedKernelTypes, visited);
                }
            }

            foreach (MethodInfo method in type.GetMethods(memberFlags))
            {
                CollectKernelTypes(method.ReturnType, referencedKernelTypes, visited);
                foreach (ParameterInfo p in method.GetParameters())
                {
                    CollectKernelTypes(p.ParameterType, referencedKernelTypes, visited);
                }

                MethodBody? body = method.GetMethodBody();
                if (body is not null)
                {
                    foreach (LocalVariableInfo local in body.LocalVariables)
                    {
                        CollectKernelTypes(local.LocalType, referencedKernelTypes, visited);
                    }
                }
            }

            foreach (Type targetType in referencedKernelTypes)
            {
                string? targetNs = targetType.Namespace;
                if (targetNs is null || targetNs == ns)
                {
                    continue;
                }

                Assert.Contains(targetNs, allowedDeps!);
            }
        }
    }

    /// <summary>
    /// 验证 <c>Avls.Kernel</c> 与 <c>Avls.Hosting</c> 程序集中均不存在任何可变静态字段（仅允许 <c>const</c> 与 <c>static readonly</c>）。
    /// </summary>
    [Fact]
    public void CompiledAssembly_ZeroMutableStaticFields_ShouldBeEnforced()
    {
        Assembly[] assemblies = [typeof(KernelRuntime).Assembly, typeof(BoundedKernelHost).Assembly];
        const BindingFlags staticFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        foreach (Assembly asm in assemblies)
        {
            foreach (Type type in asm.GetTypes())
            {
                foreach (FieldInfo field in type.GetFields(staticFlags))
                {
                    // 编译器生成的匿名委托缓存类 <>c 的 <>9 缓存字段由运行时安全管理，但静态缓存字段同样为 readonly 或编译器合成分派缓存。
                    if (type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false))
                    {
                        continue;
                    }

                    bool isImmutableStatic = field.IsLiteral || field.IsInitOnly;
                    Assert.True(
                        isImmutableStatic,
                        $"Mutable static field detected: '{type.FullName}.{field.Name}'. All runtime state must be scoped per instance.");
                }
            }
        }
    }

    /// <summary>
    /// 验证 <c>Avls.Kernel</c> 全部源码保持彻底语义失明、不使用真实墙钟/随机数/I/O/网络/休眠，
    /// 且不含已废除的 R2 机制符号或告警屏蔽指令。
    /// </summary>
    [Fact]
    public void SourceFiles_SemanticBlindnessPurityAndNoPragmas_ShouldBeEnforced()
    {
        string repoRoot = FindRepoRoot();
        string kernelSrcRoot = Path.Combine(repoRoot, "src", "Avls.Kernel");
        string hostingSrcRoot = Path.Combine(repoRoot, "src", "Avls.Hosting");

        string[] kernelCsFiles = Directory
            .GetFiles(kernelSrcRoot, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                        !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToArray();

        string[] hostingCsFiles = Directory
            .GetFiles(hostingSrcRoot, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                        !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToArray();

        // R31-F01：Avls.Kernel 源码绝不得引用 Avls.Hosting。
        foreach (string file in kernelCsFiles)
        {
            string codeOnly = StripComments(File.ReadAllText(file), alsoStripStringLiterals: true);
            Assert.DoesNotContain("Avls.Hosting", codeOnly, StringComparison.Ordinal);
        }

        string[] csFiles = [.. kernelCsFiles, .. hostingCsFiles];

        string[] forbiddenCodeOrStringTokens =
        [
            "Avls.Framework", "System.Text.Json", "DirectValueSafety", "ValueStorageMode",
            "ValueSlotIsolation", "IValueCodec", "StructuredPayload", "StructuredSchema",
            "ExportId", "InvokeExport", "TryInvokeExport", "TryResolveExport", "ExecuteExport", "QueryExport",
            "ScheduleExport", "IsPublicPath", "EncodeStructuredResult", "StructuredExecuteReceipt",
            "SubmitExecuteExportAsync", "SubmitScheduleExportAsync",
            "Avls.Legacy",
            "Avls.Life",
            "DateTime.Now",
            "DateTimeOffset.Now",
            "DateTime.UtcNow",
            "DateTimeOffset.UtcNow",
            "TimeProvider",
            "System.Random",
            "System.IO",
            "System.Net",
            "Thread" + ".Sleep",
            "Task" + ".Delay",
            "Attention",
            "Cognition",
            "Emotion",
            "Body",
            "LifeCore",
            "ResourcePlan",
            "ParticipantId",
            "Microstep",
            "FixedSamplingGrid",
            "StateChangeRule",
            "TryInvokeCandidate",
            "OwnsTopic",
            "EventBus"
        ];

        foreach (string file in csFiles)
        {
            string raw = File.ReadAllText(file);
            Assert.DoesNotContain("#pragma warning" + " disable", raw, StringComparison.Ordinal);

            // 保留字符串字面量、剥离注释后扫描禁用领域词、墙钟、非确定性 API 及旧 R2 残留符号。
            string codeAndStrings = StripComments(raw, alsoStripStringLiterals: false);
            foreach (string forbidden in forbiddenCodeOrStringTokens)
            {
                Match match = Regex.Match(codeAndStrings, $@"\b{Regex.Escape(forbidden)}\b");
                Assert.False(
                    match.Success,
                    $"Forbidden token '{forbidden}' found in '{Path.GetRelativePath(repoRoot, file)}'.");
            }
        }
    }
}
