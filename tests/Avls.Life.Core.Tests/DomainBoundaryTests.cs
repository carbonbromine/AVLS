// ============================================================================
// 模块分层：A0 领域契约测试层 - 包边界与不可变性 (Avls.Life.Core.Tests)
// 文件职责：以反射验证 A0 数据形状不包含运行态，也验证 Life Core 不依赖模型或旧内核；
//           后续协调、刺激注册与 Kernel 关联可以留在同一领域程序集。
// ============================================================================

using System.Collections;
using System.Reflection;
using Avls.Life.Core.Activities;
using Avls.Life.Core.Common;
using Avls.Life.Core.Intentions;
using Avls.Life.Core.Motivation;
using Avls.Life.Core.Perception;
using Avls.Life.Core.Profiles;

namespace Avls.Life.Core.Tests;

/// <summary>
/// 针对 A0 程序集边界、纯领域依赖与不可变公开契约的静态约束测试。
/// </summary>
public sealed class DomainBoundaryTests
{
    private static readonly Assembly LifeCoreAssembly = typeof(ContextState).Assembly;

    // 只约束 A0 冻结的数据形状，不把 A0 交付时的全程序集快照变成 A1/A2 的禁令。
    private static readonly Type[] A0ContractTypes =
    [
        typeof(ContextId), typeof(ActivityId), typeof(StimulusId), typeof(IntentionId), typeof(MotivationId),
        typeof(ContextState), typeof(ActivityState), typeof(ActivityLifecycle), typeof(ExecutionMode),
        typeof(StimulusDescriptor), typeof(StimulusRecord), typeof(StimulusAvailability),
        typeof(AwarenessStatus), typeof(StimulusKind), typeof(MotivationSignal),
        typeof(BehaviorIntention), typeof(BehaviorIntentionStatus), typeof(ResumeIntention), typeof(ResumePolicy),
        typeof(ResourceDemandProfile), typeof(ResourceDemandLevel)
    ];

    /// <summary>
    /// 验证 Life Core 不引用 Legacy、其他非 Kernel 的 Avls 项目或模型 SDK。A0 目前零引用；允许后续显式接入 Kernel。
    /// </summary>
    [Fact]
    public void LifeCore_ShouldNotReferenceLegacyOrModelAssemblies()
    {
        var references = LifeCoreAssembly.GetReferencedAssemblies();

        Assert.DoesNotContain(references, reference =>
            reference.Name is not null &&
            reference.Name.StartsWith("Avls.", StringComparison.OrdinalIgnoreCase) &&
            !reference.Name.Equals("Avls.Kernel", StringComparison.OrdinalIgnoreCase));

        Assert.DoesNotContain(references, reference =>
            reference.Name is not null &&
            (reference.Name.StartsWith("Microsoft.Extensions.AI", StringComparison.OrdinalIgnoreCase) ||
             reference.Name.Contains("SemanticKernel", StringComparison.OrdinalIgnoreCase) ||
             reference.Name.Contains("OpenAI", StringComparison.OrdinalIgnoreCase) ||
             reference.Name.Contains("Anthropic", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// 验证 A0 不声明任何 Operation 类型、成员或临时任务标识。
    /// </summary>
    [Fact]
    public void LifeCore_ShouldNotExposeOperationTypesOrMembers()
    {
        Assert.DoesNotContain(A0ContractTypes, type =>
            type.Name.Contains("Operation", StringComparison.Ordinal));

        var publicMembers = A0ContractTypes
            .SelectMany(type => type.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .ToArray();

        Assert.DoesNotContain(publicMembers, member =>
            member.Name.Contains("Operation", StringComparison.Ordinal));
    }

    /// <summary>
    /// 验证 A0 不新增公共分派、存储、注册表、评分或调度接口与类型。
    /// </summary>
    [Fact]
    public void LifeCore_ShouldNotDeclareDispatchStorageOrRegistryTypes()
    {
        Assert.DoesNotContain(A0ContractTypes, type => type.IsInterface);

        var forbiddenTypeNameFragments = new[]
        {
            "Registry",
            "Dispatcher",
            "Repository",
            "Store",
            "Scheduler",
            "Allocator",
            "Scorer"
        };

        Assert.DoesNotContain(A0ContractTypes, type =>
            forbiddenTypeNameFragments.Any(fragment =>
                type.Name.Contains(fragment, StringComparison.Ordinal)));

        var publicMethodNames = A0ContractTypes
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Select(method => method.Name)
            .ToArray();

        foreach (var forbiddenMethodName in new[]
        {
            "Upsert",
            "Withdraw",
            "Expire",
            "Observe",
            "Allocate",
            "Score",
            "Schedule",
            "Tick",
            "Transition",
            "Start",
            "Complete",
            "Pause",
            "Resume",
            "Execute",
            "Cancel",
            "Fail",
            "Commit"
        })
        {
            Assert.DoesNotContain(forbiddenMethodName, publicMethodNames);
        }
    }

    /// <summary>
    /// 验证 A0 固定数据契约只暴露只读标量或领域引用。后续协调者可有自己独立的不可变集合。
    /// </summary>
    [Fact]
    public void LifeCore_ShouldExposeOnlyImmutablePublicProperties()
    {
        foreach (var type in A0ContractTypes)
        {
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                Assert.False(
                    property.SetMethod is { IsPublic: true },
                    $"类型 {type.Name} 的属性 {property.Name} 不应暴露公开 setter。");

                Assert.False(
                    property.PropertyType.IsArray,
                    $"类型 {type.Name} 的属性 {property.Name} 不应暴露数组。");

                var isEnumerable = typeof(IEnumerable).IsAssignableFrom(property.PropertyType);
                Assert.False(
                    isEnumerable && property.PropertyType != typeof(string),
                    $"类型 {type.Name} 的属性 {property.Name} 不应暴露可变集合。");
            }
        }
    }

    /// <summary>
    /// 验证 A0 的公开类型均不包含内核生命周期或资源分配的影子状态。
    /// </summary>
    [Fact]
    public void LifeCore_ShouldNotExposeKernelLifecycleOrAllocationState()
    {
        var propertyNames = A0ContractTypes
            .SelectMany(type => type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            .Select(property => property.Name)
            .ToArray();

        Assert.DoesNotContain("KernelOperation", propertyNames);
        Assert.DoesNotContain("OperationId", propertyNames);
        Assert.DoesNotContain("AllocationPlan", propertyNames);
        Assert.DoesNotContain("ResourceAllocation", propertyNames);
        Assert.DoesNotContain("Pending", propertyNames);
    }
}
