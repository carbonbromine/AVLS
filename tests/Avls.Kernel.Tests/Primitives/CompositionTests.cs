// ============================================================================
// 模块分层：Test - Layer 0 Primitives 验收测试（Avls.Kernel.Tests.Primitives）
// 文件职责：验证 Layer 0 原语零上层/领域依赖（P01）、不可变值语义与 Primitives 公开表面（P02）、
//           上层开放组合能力（P09）、身份/版本作用域独立性（P10）、
//           L0 原语无全局可变状态（P11）及 L0 语义失明（P12）。
//           按 Layer 1 开发指导 §2（L0-F01..F04）收紧检查作用域至 Primitives 命名空间与目录，
//           不再锁死整个 Avls.Kernel 程序集的后续合法分层扩展。
// ============================================================================

using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Avls.Kernel.Primitives;

namespace Avls.Kernel.Tests.Primitives;

/// <summary>
/// 针对 Layer 0（<c>Avls.Kernel.Primitives</c>）依赖边界、不可变性、无全局状态、
/// 语义失明与上层组合开放性的验收测试。
/// </summary>
public sealed class CompositionTests
{
    private readonly record struct StateAddress(NamespaceId Namespace, SymbolName Name);

    private readonly record struct DeviceAddress(NamespaceId Namespace, SymbolName Name);

    private readonly record struct JobId(Guid Value);

    private readonly record struct DeviceId(string ExternalKey);

    private readonly record struct ScopedNamespaceInstance(NamespaceId Namespace, Guid InstanceId);

    private readonly record struct SnapshotCoordinate(LogicalInstant Instant, Revision Revision);

    private readonly record struct RuntimeRevision(Guid RuntimeId, Revision Revision);

    private static readonly Assembly KernelAssembly = typeof(NamespaceId).Assembly;

    private static readonly Type[] ExpectedPrimitivePublicTypes =
    [
        typeof(LogicalInstant),
        typeof(NamespaceId),
        typeof(Revision),
        typeof(SymbolName),
    ];

    /// <summary>
    /// P01 / L0-F03：验证生产工程 <c>Avls.Kernel.csproj</c> 无任何项目引用、第三方 NuGet 包引用或外部程序集引用。
    /// </summary>
    [Fact]
    public void KernelProject_HasZeroProjectOrPackageReferences()
    {
        var repoRoot = FindRepositoryRoot();
        var csprojPath = Path.Combine(repoRoot, "src", "Avls.Kernel", "Avls.Kernel.csproj");
        var document = XDocument.Load(csprojPath);

        Assert.Empty(document.Descendants("ProjectReference"));
        Assert.Empty(document.Descendants("PackageReference"));
        Assert.Empty(document.Descendants("Reference"));
    }

    /// <summary>
    /// P01 / L0-F03：验证解决方案包含核心工程与测试工程，且无旧版 M1 或领域插件程序集参与编译。
    /// </summary>
    [Fact]
    public void Solution_ContainsCoreProjectsAndExcludesLegacyOrDomainAssemblies()
    {
        var repoRoot = FindRepositoryRoot();
        var slnText = File.ReadAllText(Path.Combine(repoRoot, "Avls.sln"));

        Assert.Contains(@"src\Avls.Kernel\Avls.Kernel.csproj", slnText, StringComparison.Ordinal);
        Assert.Contains(@"tests\Avls.Kernel.Tests\Avls.Kernel.Tests.csproj", slnText, StringComparison.Ordinal);
        Assert.DoesNotContain("Avls.Legacy.M1", slnText, StringComparison.Ordinal);
        Assert.DoesNotContain("Avls.Life.Core", slnText, StringComparison.Ordinal);
        Assert.DoesNotContain("Avls.Runtime.Tests", slnText, StringComparison.Ordinal);
    }

    /// <summary>
    /// P01 / L0-F01 / L0-F03：验证 <c>Avls.Kernel</c> 仅引用 .NET BCL 程序集，
    /// 且 <c>Avls.Kernel.Primitives</c> 命名空间仅导出四个既有原语类型及内部 <c>SymbolRules</c>。
    /// </summary>
    [Fact]
    public void KernelAssembly_ReferencesOnlyBclAndPrimitivesNamespaceExportsExactFourTypes()
    {
        var referencedNames = KernelAssembly
            .GetReferencedAssemblies()
            .Select(name => name.Name ?? string.Empty)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.NotEmpty(referencedNames);
        Assert.All(
            referencedNames,
            name => Assert.True(
                name.Equals("System.Runtime", StringComparison.Ordinal)
                || name.StartsWith("System.", StringComparison.Ordinal)
                || name.Equals("netstandard", StringComparison.Ordinal),
                $"Non-BCL assembly reference detected in Avls.Kernel: {name}"));

        Assert.DoesNotContain(
            referencedNames,
            name => name.StartsWith("Avls.Legacy", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("Avls.Life", StringComparison.OrdinalIgnoreCase));

        var exportedPrimitiveTypes = KernelAssembly
            .GetExportedTypes()
            .Where(type => string.Equals(type.Namespace, "Avls.Kernel.Primitives", StringComparison.Ordinal))
            .OrderBy(type => type.FullName, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(ExpectedPrimitivePublicTypes, exportedPrimitiveTypes);

        var symbolRules = KernelAssembly.GetType("Avls.Kernel.Primitives.SymbolRules");
        Assert.NotNull(symbolRules);
        Assert.True(symbolRules.IsNotPublic);
    }

    /// <summary>
    /// P02：验证四个公开原语均为 <c>readonly struct</c>，无公开/私有可写字段、无 <c>set</c>/<c>init</c> 属性、
    /// 无隐式或显式类型转换运算符，且不继承统一基类或统一 ID 接口。
    /// </summary>
    [Fact]
    public void Primitives_AreReadOnlyValueTypesWithNoSettersInitPropertiesOrConversions()
    {
        const BindingFlags allMembers = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        foreach (var type in ExpectedPrimitivePublicTypes)
        {
            Assert.True(type.IsValueType, $"{type.Name} must be a value type.");
            Assert.Equal(typeof(ValueType), type.BaseType);
            Assert.True(
                type.IsDefined(typeof(IsReadOnlyAttribute), inherit: false),
                $"{type.Name} must be declared readonly.");

            foreach (var field in type.GetFields(allMembers))
            {
                Assert.True(
                    field.IsInitOnly || field.IsLiteral,
                    $"{type.Name}.{field.Name} must be readonly or const.");
                Assert.False(field.IsPublic, $"{type.Name}.{field.Name} must not be public.");
            }

            foreach (var property in type.GetProperties(allMembers))
            {
                Assert.Null(property.SetMethod);
            }

            foreach (var method in type.GetMethods(allMembers))
            {
                Assert.NotEqual("op_Implicit", method.Name);
                Assert.NotEqual("op_Explicit", method.Name);
            }

            var interfaces = type.GetInterfaces().OrderBy(i => i.FullName, StringComparer.Ordinal).ToArray();
            var expectedInterfaces = new[]
            {
                typeof(IComparable<>).MakeGenericType(type),
                typeof(IEquatable<>).MakeGenericType(type),
            }.OrderBy(i => i.FullName, StringComparer.Ordinal).ToArray();

            Assert.Equal(expectedInterfaces, interfaces);
        }
    }

    /// <summary>
    /// P02 / P08 / P12：验证各原语的公开成员表面不包含旧版权限/归属方法、时间服务入口或版本递增算术。
    /// </summary>
    [Fact]
    public void Primitives_DoNotExposeLegacyOrProhibitedMembers()
    {
        const BindingFlags publicDeclared = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        var namespaceMemberNames = typeof(NamespaceId).GetMembers(publicDeclared).Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain("Kernel", namespaceMemberNames);
        Assert.DoesNotContain("IsKernel", namespaceMemberNames);
        Assert.DoesNotContain("CreateForPlugin", namespaceMemberNames);
        Assert.DoesNotContain("OwnsTopic", namespaceMemberNames);
        Assert.DoesNotContain("IsParentOf", namespaceMemberNames);

        var instantMemberNames = typeof(LogicalInstant).GetMembers(publicDeclared).Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain("Now", instantMemberNames);
        Assert.DoesNotContain("Advance", instantMemberNames);
        Assert.DoesNotContain("FromUtc", instantMemberNames);

        var revisionMemberNames = typeof(Revision).GetMembers(publicDeclared).Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain("Next", revisionMemberNames);
        Assert.DoesNotContain("op_Increment", revisionMemberNames);
        Assert.DoesNotContain("op_Decrement", revisionMemberNames);
        Assert.DoesNotContain("op_Addition", revisionMemberNames);
        Assert.DoesNotContain("op_Subtraction", revisionMemberNames);
    }

    /// <summary>
    /// P09：验证上层可自由组合 Layer 0 原语与 <see cref="Guid"/> / 普通 <see cref="string"/>（含不符合符号文法的外部键），
    /// 无需修改 Layer 0、注册类型或实现统一接口。
    /// </summary>
    [Fact]
    public void UpperLayerTypes_ComposeFreelyWithPrimitivesAndBclTypes()
    {
        var stateKey = new StateAddress(new NamespaceId("device.power"), new SymbolName("output-watts"));
        var deviceKey = new DeviceAddress(new NamespaceId("device.power"), new SymbolName("output-watts"));
        var jobId = new JobId(Guid.Parse("11111111-2222-3333-4444-555555555555"));
        var externalDevice = new DeviceId("9001-EXT/Free Text #1");

        Assert.Equal(new StateAddress(new NamespaceId("device.power"), new SymbolName("output-watts")), stateKey);
        Assert.False(stateKey.Equals((object)deviceKey));
        Assert.Equal(Guid.Parse("11111111-2222-3333-4444-555555555555"), jobId.Value);
        Assert.Equal("9001-EXT/Free Text #1", externalDevice.ExternalKey);
        Assert.False(SymbolName.TryParse(externalDevice.ExternalKey, out _));

        var stateTable = new Dictionary<StateAddress, string> { [stateKey] = "active" };
        Assert.Equal("active", stateTable[new StateAddress(new NamespaceId("device.power"), new SymbolName("output-watts"))]);
    }

    /// <summary>
    /// P10：验证身份与版本的作用域独立性：同名符号配不同命名空间可区分、同命名空间可配不同实例 ID、
    /// 同逻辑时刻可配不同版本、不同运行时 ID 可配相同版本。
    /// </summary>
    [Fact]
    public void ScopedIdentityAndRevision_RemainIndependent()
    {
        var localName = new SymbolName("power");
        var rackA = new StateAddress(new NamespaceId("rack.a"), localName);
        var rackB = new StateAddress(new NamespaceId("rack.b"), localName);
        Assert.NotEqual(rackA, rackB);

        var sharedNamespace = new NamespaceId("sensor.thermal");
        var instance1 = new ScopedNamespaceInstance(sharedNamespace, Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"));
        var instance2 = new ScopedNamespaceInstance(sharedNamespace, Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"));
        Assert.NotEqual(instance1, instance2);

        var sameInstant = new LogicalInstant(1000);
        var snap1 = new SnapshotCoordinate(sameInstant, new Revision(1));
        var snap2 = new SnapshotCoordinate(sameInstant, new Revision(2));
        Assert.NotEqual(snap1, snap2);
        Assert.Equal(snap1.Instant, snap2.Instant);
        Assert.True(snap1.Revision < snap2.Revision);

        var sameRevision = new Revision(7);
        var runtime1 = new RuntimeRevision(Guid.Parse("10000000-0000-0000-0000-000000000001"), sameRevision);
        var runtime2 = new RuntimeRevision(Guid.Parse("20000000-0000-0000-0000-000000000002"), sameRevision);
        Assert.NotEqual(runtime1, runtime2);
        Assert.Equal(runtime1.Revision, runtime2.Revision);

        var ns = new NamespaceId("alpha");
        var sym = new SymbolName("alpha");
        Assert.False(ns.Equals((object)sym));
        Assert.False(sym.Equals((object)ns));
    }

    /// <summary>
    /// P11 / L0-F04：验证 <c>Avls.Kernel.Primitives</c> 命名空间内所有类型（含内部类型）均不含任何静态字段
    /// 或仅包含编译期不可变常量（如 <see cref="string"/> 字面量与值类型常量），不持有可变静态状态。
    /// </summary>
    [Fact]
    public void PrimitivesNamespace_ContainsNoMutableStaticState()
    {
        const BindingFlags staticFields = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly;

        var primitiveTypes = KernelAssembly
            .GetTypes()
            .Where(type => string.Equals(type.Namespace, "Avls.Kernel.Primitives", StringComparison.Ordinal))
            .ToArray();

        Assert.NotEmpty(primitiveTypes);

        foreach (var type in primitiveTypes)
        {
            foreach (var field in type.GetFields(staticFields))
            {
                Assert.True(
                    field.IsLiteral || (field.IsInitOnly && (field.FieldType == typeof(string) || field.FieldType.IsPrimitive)),
                    $"Potentially mutable static field detected in Primitives: {type.FullName}.{field.Name} ({field.FieldType.FullName})");
            }
        }
    }

    /// <summary>
    /// P12 / L0-F02 / L0-F04：验证 <c>src/Avls.Kernel/Primitives</c> 目录精确包含 5 个原语源码文件，
    /// 不引用任何上层命名空间、时钟、随机数、线程或 I/O，且 <c>kernel</c>/<c>system</c> 仅为普通合法名称。
    /// </summary>
    [Fact]
    public void PrimitiveSources_MatchExpectedFileSetAndHaveNoUpperLayerOrEnvironmentDependencies()
    {
        Assert.True(NamespaceId.TryParse("kernel", out var kernelNs));
        Assert.True(NamespaceId.TryParse("system", out var systemNs));
        Assert.True(SymbolName.TryParse("kernel", out var kernelSym));
        Assert.Equal("kernel", kernelNs.Value);
        Assert.Equal("system", systemNs.Value);
        Assert.Equal("kernel", kernelSym.Value);

        var repoRoot = FindRepositoryRoot();
        var primitivesDir = Path.Combine(repoRoot, "src", "Avls.Kernel", "Primitives");
        var sourceFiles = Directory
            .GetFiles(primitivesDir, "*.cs", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(primitivesDir, path).Replace('\\', '/'))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            [
                "LogicalInstant.cs",
                "NamespaceId.cs",
                "Revision.cs",
                "SymbolName.cs",
                "SymbolRules.cs",
            ],
            sourceFiles);

        var forbiddenPrimitiveReferences = new[]
        {
            "Avls.Kernel.State",
            "Avls.Kernel.Transactions",
            "Avls.Kernel.Messaging",
            "Avls.Kernel.Scheduling",
            "Avls.Kernel.Runtime",
            "Avls.Legacy",
            "Avls.Life",
            "DateTime",
            "TimeProvider",
            "Random",
            "System.IO",
            "System.Net",
            "System.Threading",
        };

        foreach (var relativePath in sourceFiles)
        {
            var content = File.ReadAllText(Path.Combine(primitivesDir, relativePath));
            foreach (var token in forbiddenPrimitiveReferences)
            {
                Assert.DoesNotContain(token, content, StringComparison.OrdinalIgnoreCase);
            }
        }

        // L0 成员签名也不得出现任何上层命名空间类型。
        var primitiveTypes = KernelAssembly
            .GetTypes()
            .Where(type => string.Equals(type.Namespace, "Avls.Kernel.Primitives", StringComparison.Ordinal))
            .ToArray();

        foreach (var type in primitiveTypes)
        {
            foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                AssertNotUpperKernelType(field.FieldType, $"{type.Name}.{field.Name}");
            }

            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                AssertNotUpperKernelType(method.ReturnType, $"{type.Name}.{method.Name} return");
                foreach (var param in method.GetParameters())
                {
                    AssertNotUpperKernelType(param.ParameterType, $"{type.Name}.{method.Name}({param.Name})");
                }
            }
        }
    }

    private static void AssertNotUpperKernelType(Type type, string site)
    {
        var ns = type.Namespace ?? string.Empty;
        if (ns.StartsWith("Avls.Kernel.", StringComparison.Ordinal))
        {
            Assert.Equal("Avls.Kernel.Primitives", ns);
        }

        Assert.False(
            ns.StartsWith("Avls.Legacy", StringComparison.Ordinal)
            || ns.StartsWith("Avls.Life", StringComparison.Ordinal),
            $"Prohibited namespace dependency at {site}: {type.FullName}");
    }

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "Avls.sln")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new InvalidOperationException("Could not locate Avls.sln above AppContext.BaseDirectory.");
    }
}
