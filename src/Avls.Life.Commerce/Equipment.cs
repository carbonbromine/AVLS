// ============================================================================
// 模块分层：Domain / Commerce（Avls.Life.Commerce）
// 文件职责：只读取与职业资格有关的随身工具类别，按实际占用的岗位控制机会换版。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;

namespace Avls.Life.Commerce;

public sealed partial class CommercePlugin
{
    // 仅记录上一次公告使用的条件。实际开工和交付都从提供者重新读取。
    private readonly StateRef<string[]> _shownTools = StateRef.Define<string[]>("shown_tools", []);

    private void RegisterEquipment(PluginBuilder b)
    {
        if (_market?.EquipmentSource is not { } source) return;
        b.RequireState<string[]>(source + ".equipment");
        b.Grant("equipment", source, Access.Invoke);
        if (_member is not null) b.Grant("release", source, Access.Invoke);
    }

    private string[] Tools(PluginReadContext ctx) => _market?.EquipmentSource is { } source
        ? ctx.States.Get<string[]>(source + ".equipment") : [];

    [Transaction("equipment", Description = "复核工具变化对当前工作资格的影响"), Export]
    private void Equipment(PluginTransactionContext ctx) => RefreshOffers(ctx);

    // 提供者知道这是不是最后一件，只有岗位知道它是不是在用。普通物品不受限制。
    [Transaction("release", Description = "复核交接后将失去的工具类别是否正在使用"), Export]
    private bool Release(PluginTransactionContext ctx, [Description("随身将不再具备的类别")] string tool) =>
        !_jobs.Any(j => j.RequiredTool == tool && _clock.IsOpen(ctx, "w_" + j.Id));

    private void RefreshOffers(PluginTransactionContext ctx)
    {
        if (HasShifts)
        {
            RefreshShiftBoard(ctx);
            return;
        }
        if (_contract is not null)
        {
            if (!Occupied(ctx)) Publish(ctx);
            return;
        }
        if (_market?.EquipmentSource is null) return;
        var tools = Tools(ctx);
        if (ctx.States.Get(_shownTools).SequenceEqual(tools)) return;
        // 正在练习或仍具备原工作条件时，业务位置仍由原目标独占。其他岗位的变化
        // 等这次释放位置后合并公布。失去原工作必需的工具则立即撤回旧版本。
        if (Available(ctx.States.Get(_accounts), tools).Any(o => _clock.IsOpen(ctx, o.Target))) return;
        Publish(ctx);
    }
}
