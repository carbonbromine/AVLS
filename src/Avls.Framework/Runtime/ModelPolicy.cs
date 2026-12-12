// ============================================================================
// 模块分层：Framework - Runtime（Avls.Framework）
// 文件职责：由受信应用指定模型身份及唯一的观察、意图入口，装配完成前核验真实授权意图。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;

namespace Avls.Framework;

/// <summary>定义当前应用在一次装配中允许模型访问的两个入口。</summary>
public sealed partial class AvlsApplicationBuilder
{
    // 仅存在于装配器。模型身份由受信应用决定，不能通过插件声明、请求参数或身份字符串前缀推断。
    private readonly Dictionary<string, (string Observation, string Intent)> _models = new(StringComparer.Ordinal);

    /// <summary>声明一个模型主体并开启严格装配检查，限制其只能查询指定观察、执行指定意图。</summary>
    /// <remarks>
    /// 该声明不向模型自动授权。两个入口均须由提供者导出并显式 Grant，意图必须声明可消费拒绝。
    /// 一旦注册模型，所有动态导出的执行或排期入口都必须显式声明失败策略。
    /// 此方法无法判定处理器内部的行为，应用仍须校验意图白名单并过滤对模型展示的内容。
    /// </remarks>
    /// <param name="id">与其他主体及插件名互斥的外部身份。</param>
    /// <param name="observation">获准查询的完整名称，含插件名和局部名。</param>
    /// <param name="intent">获准执行的完整命令名，含插件名和局部名。</param>
    /// <returns>当前一次性装配器。</returns>
    /// <exception cref="ArgumentException">主体重复，或身份、入口名称不合法。</exception>
    /// <exception cref="InvalidOperationException">装配器已经构建。</exception>
    public AvlsApplicationBuilder AddModelPrincipal(string id, string observation, string intent)
    {
        Check();
        // 在添加外部主体前先验证两条路线。错误不能使原本受限的主体降级成普通外部客户。
        _ = PluginBuilder.ProviderOf(observation);
        _ = PluginBuilder.ProviderOf(intent);
        AddPrincipal(id);
        _models.Add(id, (observation, intent));
        return this;
    }

    private bool IsModel(string id) => _models.ContainsKey(id);

    private void ValidatePolicies(List<PluginBuilder> plans, Bindings table)
    {
        // 1. 全图均已注册，此时引用与授权意图都还在。不能等第一个 Bind 清空意图后再检查消费者。
        var providers = plans.ToDictionary(plan => plan.Id, StringComparer.Ordinal);
        foreach (var plan in plans)
        {
            plan.ValidateRequirements(providers, table);
            if (_models.Count != 0) plan.ValidateFailureDeclarations(table);
        }

        // 2. 分别检查所有提供者的授予内容，缺任一入口或多出任何权限都拒绝本次装配。
        //    通过后仅由原 Bind 把这些授权交到内核，不建立运行期的额外鉴权或路由路径。
        foreach (var (id, routes) in _models)
        {
            var grants = Access.None;
            foreach (var plan in plans)
                grants |= plan.ValidateModelGrants(id, routes.Observation, routes.Intent, table);
            if (grants != (Access.Query | Access.Execute))
                throw new InvalidOperationException(
                    $"模型 {id} 需要 Query {routes.Observation} 和 Execute {routes.Intent}，实际授权为 {grants}。");
        }
    }
}
