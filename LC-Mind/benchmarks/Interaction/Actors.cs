// ============================================================================
// 模块分层：Test / 并发负载
// 文件职责：复用现有装配和调用路径。每个角色独立处理一帧，并对照已提交的提案、求解与答案。
// ============================================================================

using System.Globalization;
using Avls.Framework;
using Avls.Life.Mind.Framework;
using Avls.Life.Mind.Sdk;
using Avls.Life.Motivation;
using Avls.Life.Psyche;

namespace IntegrationTests;

public sealed partial class IntegrationCases
{
    private const int Hz = 60;
    private static void Require(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
    }

    private sealed class Actor(AvlsApplication host, bool sensor, int id)
    {
        private const long Due = Begin + 120 * Minute;
        private long _seq;
        private long _turns;
        private long _hits;
        private long _risks;

        internal static async Task<Actor> Create(int id, bool sensor)
        {
            // 底层信号单独走原感知入口；心理、动机、思考和错峰组均使用同一套报告插件。
            if (sensor) return new Actor(await Start(), true, id);
            var app = ReportAssembly.Create(Samples()[0]);
            try
            {
                await app.StartAsync();
                var actor = new Actor(app, false, id);
                await actor.Fact("goal_due", 8, Due.ToString(CultureInfo.InvariantCulture));
                await actor.Fact("work_estimate", 1, (id & 1) == 0 ? "48" : "105");
                return actor;
            }
            catch
            {
                await app.DisposeAsync();
                throw;
            }
        }

        private async Task Fact(string alias, long revision, string value)
        {
            var ack = await Run<WriteAck>(host, "report.source.publish",
                new MaterialArgs(new("facts", 3, alias, revision, value, Due)));
            Require(ack.Status == "Recorded" && ack.Version == revision, "材料登记失败");
        }

        private long AtFrame(long frame) => (sensor ? 0 : Begin) + frame * Second / Hz;

        internal async Task Frame(Task gate, bool think)
        {
            await gate.ConfigureAwait(false);
            long seq = ++_seq;
            if (sensor)
            {
                long observed = AtFrame(seq - 1);
                var signal = new SenseEnvelope("hall", new(seq, seq, observed, observed + Second,
                    18 + (int)((seq + id) % 11)));
                var ack = await Run<SenseAck>(host, "sensor.push", signal);
                Require(!think && ack.Status == "Applied" && ack.Sequence == seq, "感知回执失败");
            }
            else
            {
                // 将新估时登记的代价计入思考帧。轮流落在时间窗两侧，答案必须随版本改变。
                if (think) _turns++;
                bool fits = ((_turns + id) & 1) == 0;
                if (think) await Fact("work_estimate", _turns + 1, fits ? "48" : "105");
                int pull = think ? 72 : 88 + (int)((seq + id) % 4);
                var input = new PsycheInput(seq, "R17", Due, think ? 80 : (int)(seq & 1), pull, true);
                var obs = await Run<WriteAck>(host, "report.source.observe", new ObservationArgs(input));
                Require(obs.Status == "Recorded" && obs.Version == seq, "心理输入未提交");
                var goal = new GoalObservation(seq, Due, 8, _turns + 1, 45, 105, pull, true);
                var commit = await Run<WriteAck>(host, "report.source.compare", new GoalArgs(goal));
                Require(commit.Status == "Applied", "动机比较失败");
            }

            // 每个角色每帧都推进一次时钟。输入在帧首，提案的私有派发在帧内下一刻度。
            await At(host, AtFrame(seq));
            if (think)
            {
                var read = host.Client("tester").Query(new("lc.mind.problem_result"),
                    new ReadArgs(new("r17", 41, _turns))).Result.ReadAs<ResultView>();
                bool expect = ((_turns + id) & 1) == 0;
                Require(read.Status == "View" && read.Answer == (expect ? "feasible" : "at_risk"),
                    "未按当前材料版本返回正确结论");
                if (expect) _hits++; else _risks++;
            }
        }

        internal (long Seen, long Turns, long Calls, long Fits, long Risks) Check()
        {
            Require(host.Now.Ticks == AtFrame(_seq), "角色时钟落后");
            var mind = Read<MindView>(host);
            Require(mind.Turns == _turns && mind.Calls == 2 * _turns && mind.Pending == 0 &&
                mind.IntentId == 0 && mind.Dropped == 0 && _hits + _risks == _turns, "求解数量或积压异常");
            if (sensor) Require(mind.Received == _seq, "感知丢失");
            else
            {
                var motive = Read<MotiveView>(host, "motive.goal.inspect");
                Require(Read<PsycheView>(host, "psy.state.inspect").Sequence == _seq &&
                    motive.Sequence == _seq && motive.Submitted == Math.Min(1L, _turns) &&
                    motive.Updated == Math.Max(0, _turns - 1) && motive.Withdrawn == 0, "版本或提交总数错误");
            }
            return (_seq, mind.Turns, mind.Calls, _hits, _risks);
        }
        internal ValueTask DisposeAsync() => host.DisposeAsync();
    }
}
