// ============================================================================
// 模块分层：Layer 3 - 依赖边界与空宿主验收测试层 (Avls.Runtime.Tests)
// 文件职责：以“编译后程序集引用”与“工程 ProjectReference”双重证据检查 K-02
//           依赖边界：Kernel 不引用 Legacy、Life Core 或模型 SDK，V2 运行时测试
//           只引用 Kernel；并冻结 K0 对外公开类型与门面成员集合。
// ============================================================================

using System.Reflection;
using System.Xml.Linq;
using Avls.Kernel.Hosting;

namespace Avls.Runtime.Tests;

/// <summary>
/// K0 依赖边界、程序集闭包与冻结公开门面的静态验收测试。
/// </summary>
public sealed class DependencyBoundaryTests
{
    private static readonly string[] ForbiddenAssemblyPrefixes =
    [
        "Avls.Legacy.M1",
        "Avls.Life.Core",
        "Microsoft.Extensions.AI",
        "OpenAI",
        "Anthropic",
        "SemanticKernel",
        "Ollama",
    ];

    private static readonly string RepositoryRoot = FindRepositoryRoot();

    private static string KernelProjectPath =>
        Path.Combine(RepositoryRoot, "src", "Avls.Kernel", "Avls.Kernel.csproj");

    private static string LegacyProjectPath =>
        Path.Combine(RepositoryRoot, "src", "Avls.Legacy.M1", "Avls.Legacy.M1.csproj");

    private static string RuntimeTestsProjectPath =>
        Path.Combine(RepositoryRoot, "tests", "Avls.Runtime.Tests", "Avls.Runtime.Tests.csproj");

    private static string LegacyRegressionProjectPath =>
        Path.Combine(RepositoryRoot, "tests", "Avls.Kernel.Tests", "Avls.Kernel.Tests.csproj");

    /// <summary>
    /// 编译后的 Kernel 程序集不得引用任何 Avls 模块、Life Core 或模型 SDK。
    /// </summary>
    [Fact]
    public void KernelAssembly_ReferencesNoAvlsModuleLifeCoreOrModelSdk()
    {
        var kernelAssembly = typeof(RuntimeCoordinator).Assembly;

        var referencedNames = kernelAssembly.GetReferencedAssemblies()
            .Select(assemblyName => assemblyName.Name)
            .OfType<string>()
            .ToArray();

        Assert.DoesNotContain(
            referencedNames,
            name => name.StartsWith("Avls.", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(
            referencedNames,
            name => ForbiddenAssemblyPrefixes.Any(
                prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// Kernel 工程不得声明任何 ProjectReference 或 PackageReference（K0 无领域或模型依赖）。
    /// </summary>
    [Fact]
    public void KernelProject_DeclaresNoProjectOrPackageReferences()
    {
        var document = XDocument.Load(KernelProjectPath);

        Assert.Empty(document.Descendants("ProjectReference"));
        Assert.Empty(document.Descendants("PackageReference"));
    }

    /// <summary>
    /// V2 运行时测试工程必须且只能通过 ProjectReference 引用 Avls.Kernel。
    /// </summary>
    [Fact]
    public void RuntimeTestsProject_ReferencesOnlyKernel()
    {
        var references = ReadProjectReferencePaths(RuntimeTestsProjectPath);

        var reference = Assert.Single(references);
        Assert.Equal(KernelProjectPath, reference, ignoreCase: true);
    }

    /// <summary>
    /// Legacy 工程单向引用 Kernel，Kernel 不得反向引用 Legacy，保证旧组件不进入 V2 闭包。
    /// </summary>
    [Fact]
    public void LegacyProject_ReferencesKernelButKernelDoesNotReferenceLegacy()
    {
        var legacyReferences = ReadProjectReferencePaths(LegacyProjectPath);
        var legacyReference = Assert.Single(legacyReferences);
        Assert.Equal(KernelProjectPath, legacyReference, ignoreCase: true);

        var kernelReferences = ReadProjectReferencePaths(KernelProjectPath);
        Assert.Empty(kernelReferences);
    }

    /// <summary>
    /// 旧 34 个回归用例源码保持不变，其工程文件只改为引用 Legacy 工程。
    /// </summary>
    [Fact]
    public void LegacyRegressionProject_ReferencesLegacyInsteadOfKernel()
    {
        var references = ReadProjectReferencePaths(LegacyRegressionProjectPath);

        var reference = Assert.Single(references);
        Assert.Equal(LegacyProjectPath, reference, ignoreCase: true);
    }

    /// <summary>
    /// V2 测试运行目录不得加载 Legacy 或 Life Core 程序集，验证旧组件不在测试依赖闭包内。
    /// </summary>
    [Fact]
    public void RuntimeTestOutput_DoesNotContainLegacyOrLifeCoreAssemblies()
    {
        var outputDirectory = AppContext.BaseDirectory;

        Assert.False(File.Exists(Path.Combine(outputDirectory, "Avls.Legacy.M1.dll")));
        Assert.False(File.Exists(Path.Combine(outputDirectory, "Avls.Life.Core.dll")));
    }

    /// <summary>
    /// Kernel 程序集内不得混入旧时钟、旧事件子系统或默认上海时区适配器等 Legacy 类型。
    /// </summary>
    [Fact]
    public void KernelAssembly_DoesNotContainLegacyClockOrEventSubsystemTypes()
    {
        var kernelAssembly = typeof(RuntimeCoordinator).Assembly;

        Assert.Null(kernelAssembly.GetType("Avls.Kernel.Common.ISimulationClock", throwOnError: false));
        Assert.Null(kernelAssembly.GetType("Avls.Kernel.Common.SystemSimulationClock", throwOnError: false));
        Assert.Null(kernelAssembly.GetType("Avls.Kernel.Common.ManualSimulationClock", throwOnError: false));
        Assert.Null(kernelAssembly.GetType("Avls.Kernel.Common.SimulationTimeZones", throwOnError: false));
        Assert.Null(kernelAssembly.GetType("Avls.Kernel.Events.EventKernelSubsystem", throwOnError: false));
    }

    /// <summary>
    /// Kernel 对外公开类型必须精确等于 K3 裁决后的集合，不暴露 Legacy 与领域接口。
    /// </summary>
    [Fact]
    public void KernelAssembly_ExposesOnlyApprovedRuntimePublicTypes()
    {
        var exportedTypeNames = typeof(RuntimeCoordinator).Assembly.GetExportedTypes()
            .Select(type => type.FullName)
            .OfType<string>()
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            [
                "Avls.Kernel.Common.NamespaceId",
                "Avls.Kernel.Execution.ExecutionAdmission",
                "Avls.Kernel.Execution.ExecutionStatus",
                "Avls.Kernel.Execution.RuntimeExecutionAdmission",
                "Avls.Kernel.Execution.RuntimeExecutionLease",
                "Avls.Kernel.Execution.RuntimeExecutionOptions",
                "Avls.Kernel.Execution.RuntimeExecutionQueue",
                "Avls.Kernel.Execution.RuntimeExecutionReceipt",
                "Avls.Kernel.Execution.RuntimeExecutionRequest",
                "Avls.Kernel.Hosting.RuntimeBoundaryOptions",
                "Avls.Kernel.Hosting.RuntimeClient",
                "Avls.Kernel.Hosting.RuntimeCommand",
                "Avls.Kernel.Hosting.RuntimeCommandRegistration",
                "Avls.Kernel.Hosting.RuntimeCommandResult",
                "Avls.Kernel.Hosting.RuntimeCommandStatus",
                "Avls.Kernel.Hosting.RuntimeCoordinator",
                "Avls.Kernel.Hosting.RuntimeFact",
                "Avls.Kernel.Hosting.RuntimeInterval",
                "Avls.Kernel.Hosting.RuntimeIntervalRegistration",
                "Avls.Kernel.Hosting.RuntimeSnapshot",
                "Avls.Kernel.Hosting.RuntimeStateEntry",
                "Avls.Kernel.Hosting.RuntimeTransaction",
                "Avls.Kernel.Operations.OperationChange",
                "Avls.Kernel.Operations.OperationId",
                "Avls.Kernel.Operations.OperationPlan",
                "Avls.Kernel.Operations.OperationPlanCode",
                "Avls.Kernel.Operations.OperationPlanResult",
                "Avls.Kernel.Operations.OperationProgress",
                "Avls.Kernel.Operations.OperationSnapshot",
                "Avls.Kernel.Operations.OperationStart",
                "Avls.Kernel.Operations.OperationStatus",
                "Avls.Kernel.Operations.OperationTransition",
                "Avls.Kernel.Operations.OperationWait",
                "Avls.Kernel.Operations.OperationWork",
                "Avls.Kernel.Operations.ResourceAllocation",
                "Avls.Kernel.Operations.ResourceAllocationChange",
                "Avls.Kernel.Operations.ResourceCapacityChange",
                "Avls.Kernel.Operations.ResourceId",
                "Avls.Kernel.Operations.ResourceKind",
                "Avls.Kernel.Operations.ResourceQuantity",
                "Avls.Kernel.Operations.ResourceRegistration",
                "Avls.Kernel.Operations.ResourceSnapshot",
                "Avls.Kernel.Operations.RuntimePlanGrant",
            ],
            exportedTypeNames);
    }

    /// <summary>
    /// K0 的调用签名仍符合 D1；K1 允许额外的宿主注册、绑定入口和投递故障计数。
    /// </summary>
    [Fact]
    public void RuntimeCoordinator_PublicSurface_MatchesFrozenD1Contract()
    {
        var coordinatorType = typeof(RuntimeCoordinator);

        Assert.True(coordinatorType.IsSealed);
        Assert.True(typeof(IAsyncDisposable).IsAssignableFrom(coordinatorType));

        var constructor = Assert.Single(coordinatorType.GetConstructors(), ctor => ctor.GetParameters().Length == 1);
        var constructorParameter = Assert.Single(constructor.GetParameters());
        Assert.Equal(typeof(DateTimeOffset), constructorParameter.ParameterType);

        var methods = coordinatorType
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .OrderBy(method => method.Name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            ["AdvanceToAsync", "Bind", "DisposeAsync", "GetSnapshot", "get_FactDeliveryFailureCount"],
            methods.Select(method => method.Name));

        var getSnapshot = Assert.Single(methods, method => method.Name == "GetSnapshot");
        Assert.Equal(typeof(RuntimeSnapshot), getSnapshot.ReturnType);
        Assert.Empty(getSnapshot.GetParameters());

        var advanceToAsync = Assert.Single(methods, method => method.Name == "AdvanceToAsync");
        Assert.Equal(typeof(ValueTask), advanceToAsync.ReturnType);
        var advanceParameters = advanceToAsync.GetParameters();
        Assert.Equal(2, advanceParameters.Length);
        Assert.Equal(typeof(DateTimeOffset), advanceParameters[0].ParameterType);
        Assert.Equal(typeof(CancellationToken), advanceParameters[1].ParameterType);
        Assert.True(advanceParameters[1].HasDefaultValue);

        var disposeAsync = Assert.Single(methods, method => method.Name == "DisposeAsync");
        Assert.Equal(typeof(ValueTask), disposeAsync.ReturnType);
        Assert.Empty(disposeAsync.GetParameters());
    }

    /// <summary>
    /// RuntimeSnapshot 必须是不可改的 sealed record，只公开只读 Revision 与 UTC Now，且外部不可自行构造。
    /// </summary>
    [Fact]
    public void RuntimeSnapshot_IsSealedRecordWithOnlyReadOnlyRevisionAndNow()
    {
        var snapshotType = typeof(RuntimeSnapshot);

        Assert.True(snapshotType.IsSealed);
        Assert.True(snapshotType.IsClass);

        var properties = snapshotType
            .GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .OrderBy(property => property.Name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(["Now", "Revision"], properties.Select(property => property.Name));
        Assert.All(properties, property =>
        {
            var getter = property.GetMethod;
            Assert.NotNull(getter);
            Assert.True(getter.IsPublic);
            Assert.Null(property.SetMethod);
        });

        Assert.Equal(typeof(DateTimeOffset), Assert.Single(properties, property => property.Name == "Now").PropertyType);
        Assert.Equal(typeof(long), Assert.Single(properties, property => property.Name == "Revision").PropertyType);
        Assert.Empty(snapshotType.GetConstructors());
    }

    private static string[] ReadProjectReferencePaths(string projectPath)
    {
        var projectDirectory = Path.GetDirectoryName(projectPath)
            ?? throw new InvalidOperationException($"无法解析工程文件目录：{projectPath}");
        var document = XDocument.Load(projectPath);

        return document.Descendants("ProjectReference")
            .Select(element => (string?)element.Attribute("Include"))
            .OfType<string>()
            .Select(include => Path.GetFullPath(
                Path.Combine(projectDirectory, include.Replace('\\', Path.DirectorySeparatorChar))))
            .ToArray();
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Avls.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("无法从测试输出目录向上定位 Avls.sln。");
    }
}
