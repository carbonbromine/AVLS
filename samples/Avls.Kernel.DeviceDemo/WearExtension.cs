// Independent optional domain module. No Kernel production changes are required.
using Avls.Kernel.Primitives;

namespace Avls.Kernel.DeviceDemo;

internal static class WearExtension
{
    internal static void Register(DeviceAssembly assembly)
    {
        const int threshold = 6;
        var config = assembly.Config;
        var participant = config.RegisterParticipant(new NamespaceId("wear"));
        var owner = config.RegisterOwner(participant, new NamespaceId("wear"));
        var wear = config.RegisterJson(owner, new SymbolName("wear"), 0);
        config.Allow(participant, assembly.Maintenance);
        config.Constrain(view => view.ReadCurrent(wear) is >= 0 and <= threshold);
        config.RegisterPrediction((snapshot, horizon) =>
        {
            if (snapshot.Read(assembly.Mode) != DeviceMode.Processing) return null;
            var next = snapshot.Now + TimeSpan.FromMinutes(threshold - snapshot.Read(wear));
            return next <= horizon ? next : null;
        });
        config.RegisterEvolution(participant, (ctx, interval) =>
        {
            if (ctx.ReadBefore(assembly.Mode) == DeviceMode.Processing)
                ctx.Write(wear, checked(ctx.ReadBefore(wear) + DeviceScenario.WholeMinutes(interval)));
            return true;
        });
        config.RegisterBoundary(participant, (ctx, _) =>
        {
            if (ctx.ReadCurrent(wear) < threshold) return true;
            ctx.Write(wear, 0);
            ctx.Invoke(assembly.RequestMaintenance, 0);
            ctx.RecordJsonFact(new SymbolName("wear-service"), DeviceScenario.AsMinute(ctx.Now));
            return true;
        });
    }
}
