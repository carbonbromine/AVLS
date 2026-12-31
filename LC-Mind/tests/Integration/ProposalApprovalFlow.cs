// ============================================================================
// 模块分层：Test / 外部提案到行为
// 文件职责：在独立许可通路核验实际提交、重放、材料失效、读权撤销与强制保护。
// ============================================================================

using Avls.Framework;
using Avls.Life.Activity;
using Avls.Life.Mind.Framework;
using Avls.Life.Mind.Planning;
using Avls.Life.Mind.Proposals;
using Avls.Life.Mind.Sdk;

namespace IntegrationTests;

public sealed partial class IntegrationCases
{
    /// <summary>用相同提案验证每个交接前变化，最终通过行为端的会话与投入核实。</summary>
    public static async Task<bool> ProposalApprovalAsync(string change)
    {
        var ledger = new ProposalLedger(
            [new("contract_writer", "work", 3, "report", "R17", "personal",
                ["propose", "material", "invalidate", "suggest"], [new("fit", "judge", ["observation"])],
                [new("observation", ["assess"], ["decider"])])],
            [new("decider", "work_proof", "contract_writer", "work", "problem_result", ["allowed"])]);
        var mind = new MindPlugin(PlanningReasoner.Single(["judge"], (_, _, value) =>
                value == "ready" ? "allowed" : "unknown"), "tester",
            [new(new("body", "health", "pain", 100, true), "judge", TimeSpan.FromSeconds(1))],
            new("decider", "report", "allowed", "write"), proposals:
            new(ledger, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), "tester",
                new("contract_writer", "work", "R17", "fit", "judge", "work_proof")));
        await using var app = AvlsApplication.CreateBuilder().UseManualClock().StartAt(TimeSpan.Zero)
            .AddPrincipal("tester").AddPlugin(new ProposalAuthor()).AddPlugin(mind).AddPlugin(new Decider())
            .AddPlugin(new Body()).AddPlugin(new Desk())
            .AddPlugin(new ActivityPlugin(["lc.mind"], "decider", "body", [Desk.Action])).Build();
        await app.StartAsync();
        await Run<WriteAck>(app, "contract_writer.put");
        await Run<WriteAck>(app, "contract_writer.send", new { no = 41L });
        if (change == "before") await Run<SenseAck>(app, "body.injury");
        await At(app, Second);
        var intent = Read<IntentView>(app, "decider.inspect");
        if (change == "before") return intent.TurnId == 0 && Read<MindView>(app).Protected == 1;
        if (intent.TurnId <= 0 || Read<MindView>(app).ActivityId != 0) return false;
        if (change == "invalidate") await Run<WriteAck>(app, "contract_writer.expire");
        if (change == "injury") await Run<SenseAck>(app, "body.injury");
        if (change == "expired") await At(app, 4 * Second);
        if (change == "revoke" && !await Run<bool>(app, "lc.mind.restrict_source",
                new { principal = "decider", mode = "read" })) return false;
        var permit = new { intent.TurnId, DecisionRef = "license" };
        var receipt = await Run<Receipt>(app, "decider.approve", permit);
        if (change != "valid") return receipt is { Accepted: false, Code: "Stale" } &&
            Read<IntentView>(app, "decider.inspect").TurnId == 0 && Read<MindView>(app).ActivityId == 0;
        var replay = await Run<Receipt>(app, "decider.approve", permit);
        await At(app, 3 * Second);
        var progress = Read<Production>(app, "desk.stats");
        await Run<SenseAck>(app, "body.injury");
        return receipt.Accepted && receipt == replay && progress.Sessions == 1 && progress.Points > 0 &&
            Read<MindView>(app).ActivityPhase == "Waiting" && Read<Production>(app, "desk.stats").Points == 0;
    }
}
