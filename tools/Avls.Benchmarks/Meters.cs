// ============================================================================
// 模块分层：诊断工具 - Avls.Benchmarks
// 文件职责：提供固定规模的独立插件夹具，每个安装实例拥有自己的身份和槽位，不修改生产装配协议。
// ============================================================================

using Avls.Framework;

namespace Avls.Benchmarks;

// 副本同时含数值和可变集合，防止基准退化为对单个标量的读写。
internal sealed record Sample(long Sequence, List<long> Points);
internal sealed record ChainInput(bool Rollback);

/// <summary>相同工作量的插件夹具。每个固定插件名都是一个独立所有者，可选择连续演化或逐层调用。</summary>
/// <param name="index">当前插件的零基序号。</param>
/// <param name="depth">零表示连续演化，正数表示调用链的总帧数。</param>
internal abstract class Meter(int index, int depth) : IAvlsPlugin
{
    private static readonly StateRef<long> Count = StateRef.Define("count", 0L);
    private static readonly StateRef<Sample> Composite = StateRef.Define("sample", new Sample(0, [0, 1, 2, 3]));

    // 诊断夹具等价于生成器的声明输出，不在产品中增加动态插件名或额外的装配入口。
    /// <summary>按压测类型声明状态和调用适配器，每个实例使用由框架生成的独立句柄。</summary>
    /// <param name="builder">当前夹具专属的声明收集器。</param>
    public void Declare(PluginBuilder builder)
    {
        builder.RegisterState(Count);
        if (depth == 0)
        {
            builder.RegisterState(Composite);
            return;
        }
        builder.Transaction<ChainInput, int>("relay", "逐层写入", index == 0 ? Access.Execute : Access.Invoke,
            true, true, null, Relay, false);
        builder.Query<Empty, long>("inspect", "核对每一层实际提交数", true, null,
            (ctx, _) => ctx.States.Get(Count), false);
    }

    /// <summary>显式为前一层授权，首层仅允许外部发起，避免用宽权限掩盖逐层鉴权的开销。</summary>
    /// <param name="builder">配置作用域，不能在业务执行中复用。</param>
    public void Configure(PluginBuilder builder)
    {
        if (depth == 0)
        {
            builder.Evolve(Evolve);
            return;
        }
        builder.Grant("inspect", "probe", Access.Query);
        if (index + 1 < depth) builder.Require($"meter_{index + 1:D2}");
        if (index == 0) builder.Grant("relay", "probe", Access.Execute);
        else builder.Grant("relay", $"meter_{index - 1:D2}", Access.Invoke);
    }

    private int Relay(PluginTransactionContext ctx, ChainInput args)
    {
        // 1. 每一层都写入自己的槽位，所有嵌套返回均已经过对应输出契约。
        ctx.States.Set(Count, checked(ctx.States.Get(Count) + 1));
        int hops = index + 1 == depth ? 1 : 1 + ctx.Invoke(new($"meter_{index + 1:D2}.relay"), args).Result.GetInt32();
        // 2. 等所有子调用完成才拒绝，测量最深调用链整根回滚而非首层提前退出。
        if (index == 0 && args.Rollback) ctx.Reject("ROLLBACK", "测量整个调用链回滚。");
        return hops;
    }

    private static void Evolve(PluginTransactionContext ctx, TimeSpan elapsed)
    {
        long count = checked(ctx.States.GetBefore(Count) + 1);
        var before = ctx.States.GetBefore(Composite);
        before.Points[0] = elapsed.Ticks;
        ctx.States.Set(Count, count);
        ctx.States.Set(Composite, before with { Sequence = count });
        if (ctx.States.Get(Count) != ctx.States.Get(Composite).Sequence)
            throw new InvalidOperationException("草稿读写不一致。");
    }

    internal static Meter[] Create(int depth) =>
    [
        new M00(depth), new M01(depth), new M02(depth), new M03(depth), new M04(depth),
        new M05(depth), new M06(depth), new M07(depth), new M08(depth), new M09(depth),
        new M10(depth), new M11(depth), new M12(depth), new M13(depth), new M14(depth),
        new M15(depth), new M16(depth), new M17(depth), new M18(depth), new M19(depth),
        new M20(depth), new M21(depth), new M22(depth), new M23(depth), new M24(depth),
        new M25(depth), new M26(depth), new M27(depth), new M28(depth), new M29(depth),
        new M30(depth), new M31(depth), new M32(depth), new M33(depth), new M34(depth),
        new M35(depth), new M36(depth), new M37(depth), new M38(depth), new M39(depth),
        new M40(depth), new M41(depth), new M42(depth), new M43(depth), new M44(depth),
        new M45(depth), new M46(depth), new M47(depth), new M48(depth), new M49(depth),
        new M50(depth), new M51(depth), new M52(depth), new M53(depth), new M54(depth),
        new M55(depth), new M56(depth), new M57(depth), new M58(depth), new M59(depth),
        new M60(depth), new M61(depth), new M62(depth), new M63(depth), new M64(depth),
        new M65(depth), new M66(depth), new M67(depth), new M68(depth), new M69(depth),
        new M70(depth), new M71(depth), new M72(depth), new M73(depth), new M74(depth),
        new M75(depth), new M76(depth), new M77(depth), new M78(depth), new M79(depth),
        new M80(depth), new M81(depth), new M82(depth), new M83(depth), new M84(depth),
        new M85(depth), new M86(depth), new M87(depth), new M88(depth), new M89(depth),
        new M90(depth), new M91(depth), new M92(depth), new M93(depth), new M94(depth),
        new M95(depth), new M96(depth), new M97(depth), new M98(depth), new M99(depth),
    ];
}

// 一次构建不能重复安装同名插件。显式列出全部标识便于核对 10、50、100 组前缀子集。
internal sealed record Empty;
[Plugin("meter_00")] internal sealed class M00(int depth) : Meter(0, depth);
[Plugin("meter_01")] internal sealed class M01(int depth) : Meter(1, depth);
[Plugin("meter_02")] internal sealed class M02(int depth) : Meter(2, depth);
[Plugin("meter_03")] internal sealed class M03(int depth) : Meter(3, depth);
[Plugin("meter_04")] internal sealed class M04(int depth) : Meter(4, depth);
[Plugin("meter_05")] internal sealed class M05(int depth) : Meter(5, depth);
[Plugin("meter_06")] internal sealed class M06(int depth) : Meter(6, depth);
[Plugin("meter_07")] internal sealed class M07(int depth) : Meter(7, depth);
[Plugin("meter_08")] internal sealed class M08(int depth) : Meter(8, depth);
[Plugin("meter_09")] internal sealed class M09(int depth) : Meter(9, depth);
[Plugin("meter_10")] internal sealed class M10(int depth) : Meter(10, depth);
[Plugin("meter_11")] internal sealed class M11(int depth) : Meter(11, depth);
[Plugin("meter_12")] internal sealed class M12(int depth) : Meter(12, depth);
[Plugin("meter_13")] internal sealed class M13(int depth) : Meter(13, depth);
[Plugin("meter_14")] internal sealed class M14(int depth) : Meter(14, depth);
[Plugin("meter_15")] internal sealed class M15(int depth) : Meter(15, depth);
[Plugin("meter_16")] internal sealed class M16(int depth) : Meter(16, depth);
[Plugin("meter_17")] internal sealed class M17(int depth) : Meter(17, depth);
[Plugin("meter_18")] internal sealed class M18(int depth) : Meter(18, depth);
[Plugin("meter_19")] internal sealed class M19(int depth) : Meter(19, depth);
[Plugin("meter_20")] internal sealed class M20(int depth) : Meter(20, depth);
[Plugin("meter_21")] internal sealed class M21(int depth) : Meter(21, depth);
[Plugin("meter_22")] internal sealed class M22(int depth) : Meter(22, depth);
[Plugin("meter_23")] internal sealed class M23(int depth) : Meter(23, depth);
[Plugin("meter_24")] internal sealed class M24(int depth) : Meter(24, depth);
[Plugin("meter_25")] internal sealed class M25(int depth) : Meter(25, depth);
[Plugin("meter_26")] internal sealed class M26(int depth) : Meter(26, depth);
[Plugin("meter_27")] internal sealed class M27(int depth) : Meter(27, depth);
[Plugin("meter_28")] internal sealed class M28(int depth) : Meter(28, depth);
[Plugin("meter_29")] internal sealed class M29(int depth) : Meter(29, depth);
[Plugin("meter_30")] internal sealed class M30(int depth) : Meter(30, depth);
[Plugin("meter_31")] internal sealed class M31(int depth) : Meter(31, depth);
[Plugin("meter_32")] internal sealed class M32(int depth) : Meter(32, depth);
[Plugin("meter_33")] internal sealed class M33(int depth) : Meter(33, depth);
[Plugin("meter_34")] internal sealed class M34(int depth) : Meter(34, depth);
[Plugin("meter_35")] internal sealed class M35(int depth) : Meter(35, depth);
[Plugin("meter_36")] internal sealed class M36(int depth) : Meter(36, depth);
[Plugin("meter_37")] internal sealed class M37(int depth) : Meter(37, depth);
[Plugin("meter_38")] internal sealed class M38(int depth) : Meter(38, depth);
[Plugin("meter_39")] internal sealed class M39(int depth) : Meter(39, depth);
[Plugin("meter_40")] internal sealed class M40(int depth) : Meter(40, depth);
[Plugin("meter_41")] internal sealed class M41(int depth) : Meter(41, depth);
[Plugin("meter_42")] internal sealed class M42(int depth) : Meter(42, depth);
[Plugin("meter_43")] internal sealed class M43(int depth) : Meter(43, depth);
[Plugin("meter_44")] internal sealed class M44(int depth) : Meter(44, depth);
[Plugin("meter_45")] internal sealed class M45(int depth) : Meter(45, depth);
[Plugin("meter_46")] internal sealed class M46(int depth) : Meter(46, depth);
[Plugin("meter_47")] internal sealed class M47(int depth) : Meter(47, depth);
[Plugin("meter_48")] internal sealed class M48(int depth) : Meter(48, depth);
[Plugin("meter_49")] internal sealed class M49(int depth) : Meter(49, depth);
[Plugin("meter_50")] internal sealed class M50(int depth) : Meter(50, depth);
[Plugin("meter_51")] internal sealed class M51(int depth) : Meter(51, depth);
[Plugin("meter_52")] internal sealed class M52(int depth) : Meter(52, depth);
[Plugin("meter_53")] internal sealed class M53(int depth) : Meter(53, depth);
[Plugin("meter_54")] internal sealed class M54(int depth) : Meter(54, depth);
[Plugin("meter_55")] internal sealed class M55(int depth) : Meter(55, depth);
[Plugin("meter_56")] internal sealed class M56(int depth) : Meter(56, depth);
[Plugin("meter_57")] internal sealed class M57(int depth) : Meter(57, depth);
[Plugin("meter_58")] internal sealed class M58(int depth) : Meter(58, depth);
[Plugin("meter_59")] internal sealed class M59(int depth) : Meter(59, depth);
[Plugin("meter_60")] internal sealed class M60(int depth) : Meter(60, depth);
[Plugin("meter_61")] internal sealed class M61(int depth) : Meter(61, depth);
[Plugin("meter_62")] internal sealed class M62(int depth) : Meter(62, depth);
[Plugin("meter_63")] internal sealed class M63(int depth) : Meter(63, depth);
[Plugin("meter_64")] internal sealed class M64(int depth) : Meter(64, depth);
[Plugin("meter_65")] internal sealed class M65(int depth) : Meter(65, depth);
[Plugin("meter_66")] internal sealed class M66(int depth) : Meter(66, depth);
[Plugin("meter_67")] internal sealed class M67(int depth) : Meter(67, depth);
[Plugin("meter_68")] internal sealed class M68(int depth) : Meter(68, depth);
[Plugin("meter_69")] internal sealed class M69(int depth) : Meter(69, depth);
[Plugin("meter_70")] internal sealed class M70(int depth) : Meter(70, depth);
[Plugin("meter_71")] internal sealed class M71(int depth) : Meter(71, depth);
[Plugin("meter_72")] internal sealed class M72(int depth) : Meter(72, depth);
[Plugin("meter_73")] internal sealed class M73(int depth) : Meter(73, depth);
[Plugin("meter_74")] internal sealed class M74(int depth) : Meter(74, depth);
[Plugin("meter_75")] internal sealed class M75(int depth) : Meter(75, depth);
[Plugin("meter_76")] internal sealed class M76(int depth) : Meter(76, depth);
[Plugin("meter_77")] internal sealed class M77(int depth) : Meter(77, depth);
[Plugin("meter_78")] internal sealed class M78(int depth) : Meter(78, depth);
[Plugin("meter_79")] internal sealed class M79(int depth) : Meter(79, depth);
[Plugin("meter_80")] internal sealed class M80(int depth) : Meter(80, depth);
[Plugin("meter_81")] internal sealed class M81(int depth) : Meter(81, depth);
[Plugin("meter_82")] internal sealed class M82(int depth) : Meter(82, depth);
[Plugin("meter_83")] internal sealed class M83(int depth) : Meter(83, depth);
[Plugin("meter_84")] internal sealed class M84(int depth) : Meter(84, depth);
[Plugin("meter_85")] internal sealed class M85(int depth) : Meter(85, depth);
[Plugin("meter_86")] internal sealed class M86(int depth) : Meter(86, depth);
[Plugin("meter_87")] internal sealed class M87(int depth) : Meter(87, depth);
[Plugin("meter_88")] internal sealed class M88(int depth) : Meter(88, depth);
[Plugin("meter_89")] internal sealed class M89(int depth) : Meter(89, depth);
[Plugin("meter_90")] internal sealed class M90(int depth) : Meter(90, depth);
[Plugin("meter_91")] internal sealed class M91(int depth) : Meter(91, depth);
[Plugin("meter_92")] internal sealed class M92(int depth) : Meter(92, depth);
[Plugin("meter_93")] internal sealed class M93(int depth) : Meter(93, depth);
[Plugin("meter_94")] internal sealed class M94(int depth) : Meter(94, depth);
[Plugin("meter_95")] internal sealed class M95(int depth) : Meter(95, depth);
[Plugin("meter_96")] internal sealed class M96(int depth) : Meter(96, depth);
[Plugin("meter_97")] internal sealed class M97(int depth) : Meter(97, depth);
[Plugin("meter_98")] internal sealed class M98(int depth) : Meter(98, depth);
[Plugin("meter_99")] internal sealed class M99(int depth) : Meter(99, depth);
