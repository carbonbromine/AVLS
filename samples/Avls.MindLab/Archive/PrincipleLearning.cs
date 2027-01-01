// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：把两难经历分期，区分先后兼顾、单向侧重、反例与沉默，在原有原则上缓慢修正。
// ============================================================================

using Avls.Framework;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

public sealed partial class RecordedMindPlugin
{
    // 不预先列举组合。首次得到有用的结果才有对应的观察史。
    // 一期内只要两边都获益却没有可核实的回头，就保留分歧，不能称作有意识的兼顾。
    private sealed record ValuePeriod(long Since, long? Left = null, long? Right = null,
        long? First = null, long? Second = null, long? FailedLeft = null, long? FailedRight = null)
    {
        internal string Pattern => Second.HasValue ? "Together" :
            (Left.HasValue, Right.HasValue) switch
            {
                (true, true) => "Mixed",
                (true, false) => "Left",
                (false, true) => "Right",
                _ => FailedLeft.HasValue && FailedRight.HasValue ? "Setback" :
                    FailedLeft.HasValue ? "LeftSetback" : "RightSetback"
            };

        internal long Example => Second ?? Left ?? Right ?? FailedLeft ?? FailedRight ??
            throw new InvalidOperationException("空白时间不应成为有取舍的观察期。");

        internal ValuePeriod Include(bool left, long key, bool helped, long? returned)
        {
            if (!helped) return left ? this with { FailedLeft = key } : this with { FailedRight = key };
            var updated = left ? this with { Left = key } : this with { Right = key };
            return returned is null ? updated : updated with { First = returned, Second = key };
        }
    }

    // 闭合后只需方向、时刻及代表尝试。无须把当期的所有成功和受挫键留到下一次印证。
    private sealed record ClosedPeriod(long Since, string Pattern, long Example);

    // 每对需要有独立的时间轴。一个人的需要至多八项，故最多有二十八条如此产生的关系。
    // Origin 是形成时的证据，Revision 是最近一次改变。二者都不因近期细节遗忘而凭空消失。
    private sealed record PrincipleTrack(string Left, string Right, ClosedPeriod[] Past, ValuePeriod? Open = null,
        ValueClaim? Pending = null, PrincipleChange? Origin = null, PrincipleChange? Revision = null,
        string? Title = null, long? Asked = null)
    {
        private int Priority => Revision?.Priority ?? 0;
        private int Care => Revision?.Care ?? 0;
        private static int Shape(int priority, int care) => care > 0 ? 2 : Math.Sign(priority);

        // 反向印证先抵消旧的偏向。兼顾和坚定可以共存，两个分量每次最多各走一步。
        // 单边受挫只能削弱本来依赖该方向的认识，不能证明没试的另一方一定更好。
        private (int Bias, int Balance) Revise(string pattern)
        {
            int bias = Priority, balance = Care;
            switch (pattern)
            {
                case "Together":
                    bias -= Math.Sign(bias);
                    balance++;
                    break;
                case "Left":
                case "Right":
                    bias += pattern == "Left" ? 1 : -1;
                    balance--;
                    break;
                case "Setback":
                case "LeftSetback":
                case "RightSetback":
                    if (pattern == "Setback" || pattern == "LeftSetback" && bias > 0 ||
                        pattern == "RightSetback" && bias < 0) bias -= Math.Sign(bias);
                    balance--;
                    break;
            }
            return (Math.Clamp(bias, -4, 4), Math.Clamp(balance, 0, 4));
        }

        private static int Agree(ClosedPeriod[] periods)
        {
            if (periods.Length == 0 || periods[^1].Pattern == "Mixed") return 0;
            string latest = periods[^1].Pattern;
            return periods.Reverse().TakeWhile(p => p.Pattern == latest).Count();
        }

        internal PrincipleTrack At(IdentityPolicy rules, long now)
        {
            long life = rules.MemoryDays * TimeSpan.TicksPerDay;
            var next = this;
            if (Open is { } period && now - period.Since >= TimeSpan.TicksPerDay)
            {
                // 先在历史闭合时刻结清唯一未完的一期，再滤掉当前已过期的细节。
                // 经过相同逻辑时间，频繁看自己与一直不看得到的结果必须相同。
                long closed = period.Since + TimeSpan.TicksPerDay;
                ClosedPeriod[] complete = [.. Past.TakeLast(7), new(period.Since, period.Pattern, period.Example)];
                next = this with { Past = complete, Open = null };
                var (bias, balance) = Revise(period.Pattern);
                if ((bias != Priority || balance != Care) && Agree(complete) >= rules.AgreementDays)
                {
                    var first = complete[^rules.AgreementDays];
                    if (closed - first.Since <= life)
                    {
                        var change = new PrincipleChange(first.Since, closed, Priority, Care, bias, balance,
                            first.Example, period.Example, period.First);
                        bool rename = Shape(Priority, Care) != Shape(bias, balance);
                        next = next with { Origin = Origin ?? change, Revision = change,
                            Title = rename ? null : Title, Asked = rename ? null : Asked };
                    }
                }
            }
            return next with { Past = next.Past.Where(p => now - p.Since < life).ToArray(),
                Pending = Pending?.Until > now ? Pending : null };
        }

        // 必须在先前收获已知之后重新面对同一两难，亲自决定照顾另一方且真正有所得。
        // 已经在途的旧行动不能补写这层意图。一次收获只配一次，不把来回切换当成两次兼顾。
        internal PrincipleTrack Note(ValueTrade trade, long now, int hours, bool helped, out long? returned)
        {
            var claim = Pending;
            returned = null;
            if (helped)
            {
                if (claim is not null && claim.OperationKey == trade.Claim && claim.Need == trade.Chosen.Need)
                {
                    returned = claim.OperationKey;
                    claim = null;
                }
                else if (claim is null || claim.Need != trade.Foregone.Need)
                    claim = new(trade.Foregone.Need, now, End(now, hours * TimeSpan.TicksPerHour), trade.OperationKey);
            }
            var period = (Open ?? new ValuePeriod(now)).Include(trade.Chosen.Need == Left, trade.OperationKey, helped, returned);
            return this with { Past = Past.TakeLast(7).ToArray(), Open = period, Pending = claim };
        }

        internal PersonalPrinciple Describe()
        {
            string pattern = Open?.Pattern ?? Past.LastOrDefault()?.Pattern ?? "";
            var (bias, balance) = Revise(pattern);
            // 还有机会回头时，暂时只完成一方不构成对兼顾的反例。
            bool waiting = Care > 0 && Pending is not null && Open?.Pattern is "Left" or "Right";
            bool doubt = Origin is not null && !waiting && (Math.Abs(bias) < Math.Abs(Priority) || balance < Care);
            return new(Left, Right, Origin, Revision, Priority, Care, Past.Length + (Open is null ? 0 : 1),
                pattern, Agree(Past), doubt, Pending, Title, Asked);
        }
    }
}
