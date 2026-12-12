// ============================================================================
// 模块分层：Sample - Avls.DeviceSimulation
// 文件职责：定义设备样例的二进制线协议，固定小端字段顺序，拒绝截断、尾随字节和越界参数。
// ============================================================================

using System.Text;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;

namespace Avls.DeviceSimulation;

/// <summary>设备控制协议。零字节表示无参数，数据包以非 UTF-8 标记 0xff 起始。</summary>
/// <remarks>每次读取从独立副本构造记录。验证和解码共用字段次序，不依赖运行时结构体内存布局。</remarks>
public static class DeviceWire
{
    /// <summary>无参数命令和无返回内容的成功结果。</summary>
    public static EncodedValue Empty { get; } = EncodedValue.CopyFrom([]);

    internal static bool IsEmpty(EncodedValue value) => value.Length == 0;

    internal static EncodedValue Pack(Action<BinaryWriter> write)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, new UTF8Encoding(false, true));
        writer.Write((byte)0xff);
        write(writer);
        writer.Flush();
        return EncodedValue.CopyFrom(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length)));
    }

    private static T Unpack<T>(EncodedValue value, Func<BinaryReader, T> read)
    {
        using var buffer = new MemoryStream(value.ToArray(), writable: false);
        using var reader = new BinaryReader(buffer, new UTF8Encoding(false, true));
        if (reader.ReadByte() != 0xff) throw new InvalidDataException();
        var result = read(reader);
        if (buffer.Position != buffer.Length) throw new InvalidDataException();
        return result;
    }

    internal static PayloadValidator Valid<T>(Func<EncodedValue, T> read) => bytes =>
    {
        try { read(bytes); return true; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or ArgumentException)
        {
            return false;
        }
    };

    private static double Number(BinaryReader reader) =>
        reader.ReadDouble() is var n && double.IsFinite(n) ? n : throw new InvalidDataException();

    private static T Mode<T>(BinaryReader reader) where T : struct, Enum
    {
        var value = (T)(object)reader.ReadInt32();
        return Enum.IsDefined(value) ? value : throw new InvalidDataException();
    }

    /// <summary>编码一个有限功率或速率数值。</summary>
    /// <param name="value">设备标量。</param>
    /// <returns>带协议头的双精度值。</returns>
    public static EncodedValue Encode(double value) => Pack(w => w.Write(value));

    internal static double Scalar(EncodedValue bytes) => Unpack(bytes, Number);
    internal static string Text(EncodedValue bytes) => Unpack(bytes, r => r.ReadString());

    // 跨设备协作的前置失败也必须令本次根回滚，禁止只发布部分功率调整。
    internal static void Require(InvokeReceipt receipt, TransactionContext context)
    {
        if (!receipt.HasResult) context.Reject("DEVICE_LINK", "Required device operation was unavailable.");
    }

    /// <summary>按设备字段定义顺序编码 <see cref="ThermalState"/>。</summary>
    /// <param name="value">本次发送的完整记录。</param>
    /// <returns>可直接提交给对应句柄的独立数据包。</returns>
    public static EncodedValue Encode(ThermalState value) => Pack(w =>
    {
        w.Write(value.TemperatureC);
        w.Write(value.HeatingRateCPerMinute);
        w.Write(value.OverheatThresholdC);
        w.Write(value.IsOverheated);
    });

    /// <summary>读取并检查 <see cref="ThermalState"/> 的全部字段。</summary>
    /// <param name="bytes">来自对应设备接口的数据包。</param>
    /// <returns>与权威字节隔离的设备记录。</returns>
    /// <exception cref="InvalidDataException">标记、字段或包长错误。</exception>
    public static ThermalState ReadThermalState(EncodedValue bytes) =>
        Unpack(bytes, r => new ThermalState(
            Number(r),
            Number(r),
            Number(r),
            r.ReadByte() switch { 0 => false, 1 => true, _ => throw new InvalidDataException() }));

    /// <summary>按设备字段定义顺序编码 <see cref="PowerSupplyState"/>。</summary>
    /// <param name="value">本次发送的完整记录。</param>
    /// <returns>可直接提交给对应句柄的独立数据包。</returns>
    public static EncodedValue Encode(PowerSupplyState value) => Pack(w =>
    {
        w.Write(value.NominalWatts);
        w.Write(value.AvailableWatts);
        w.Write(value.AllocatedWatts);
    });

    /// <summary>读取并检查 <see cref="PowerSupplyState"/> 的全部字段。</summary>
    /// <param name="bytes">来自对应设备接口的数据包。</param>
    /// <returns>与权威字节隔离的设备记录。</returns>
    /// <exception cref="InvalidDataException">标记、字段或包长错误。</exception>
    public static PowerSupplyState ReadPowerSupplyState(EncodedValue bytes) =>
        Unpack(bytes, r => new PowerSupplyState(
            Number(r),
            Number(r),
            Number(r)));

    /// <summary>按设备字段定义顺序编码 <see cref="ControllerState"/>。</summary>
    /// <param name="value">本次发送的完整记录。</param>
    /// <returns>可直接提交给对应句柄的独立数据包。</returns>
    public static EncodedValue Encode(ControllerState value) => Pack(w =>
    {
        w.Write((int)value.Mode);
        w.Write(value.RequestedWatts);
        w.Write(value.ProcessedUnits);
        w.Write(value.MaintenanceCycles);
    });

    /// <summary>读取并检查 <see cref="ControllerState"/> 的全部字段。</summary>
    /// <param name="bytes">来自对应设备接口的数据包。</param>
    /// <returns>与权威字节隔离的设备记录。</returns>
    /// <exception cref="InvalidDataException">标记、字段或包长错误。</exception>
    public static ControllerState ReadControllerState(EncodedValue bytes) =>
        Unpack(bytes, r => new ControllerState(
            Mode<DeviceOperatingMode>(r),
            Number(r),
            Number(r),
            r.ReadInt32()));

    /// <summary>按设备字段定义顺序编码 <see cref="WearExtensionState"/>。</summary>
    /// <param name="value">本次发送的完整记录。</param>
    /// <returns>可直接提交给对应句柄的独立数据包。</returns>
    public static EncodedValue Encode(WearExtensionState value) => Pack(w =>
    {
        w.Write(value.WearUnits);
        w.Write(value.WearThreshold);
        w.Write(value.AlertsTriggered);
    });

    /// <summary>读取并检查 <see cref="WearExtensionState"/> 的全部字段。</summary>
    /// <param name="bytes">来自对应设备接口的数据包。</param>
    /// <returns>与权威字节隔离的设备记录。</returns>
    /// <exception cref="InvalidDataException">标记、字段或包长错误。</exception>
    public static WearExtensionState ReadWearExtensionState(EncodedValue bytes) =>
        Unpack(bytes, r => new WearExtensionState(
            Number(r),
            Number(r),
            r.ReadInt32()));

    /// <summary>按设备字段定义顺序编码 <see cref="DiagnosticCommandArgs"/>。</summary>
    /// <param name="value">本次发送的完整记录。</param>
    /// <returns>可直接提交给对应句柄的独立数据包。</returns>
    public static EncodedValue Encode(DiagnosticCommandArgs value) => Pack(w =>
    {
        w.Write(value.ExpectedMaxTemperatureC);
        w.Write(value.DiagnosticTag);
    });

    /// <summary>读取并检查 <see cref="DiagnosticCommandArgs"/> 的全部字段。</summary>
    /// <param name="bytes">来自对应设备接口的数据包。</param>
    /// <returns>与权威字节隔离的设备记录。</returns>
    /// <exception cref="InvalidDataException">标记、字段或包长错误。</exception>
    public static DiagnosticCommandArgs ReadDiagnosticCommandArgs(EncodedValue bytes) =>
        Unpack(bytes, r => new DiagnosticCommandArgs(
            Number(r),
            r.ReadString()));

    /// <summary>按设备字段定义顺序编码 <see cref="DeviceControlState"/>。</summary>
    /// <param name="value">本次发送的完整记录。</param>
    /// <returns>可直接提交给对应句柄的独立数据包。</returns>
    public static EncodedValue Encode(DeviceControlState value) => Pack(w =>
    {
        w.Write(value.TemperatureC);
        w.Write(value.HeatingRateCPerMinute);
        w.Write(value.OverheatThresholdC);
        w.Write(value.PowerPercent);
        w.Write((int)value.RunMode);
        w.Write((int)value.MaintenanceState);
        w.Write(value.OverheatCount);
        w.Write(value.MaintenanceCompletedCount);
        w.Write(value.AdjustPowerExecutions);
    });

    /// <summary>读取并检查 <see cref="DeviceControlState"/> 的全部字段。</summary>
    /// <param name="bytes">来自对应设备接口的数据包。</param>
    /// <returns>与权威字节隔离的设备记录。</returns>
    /// <exception cref="InvalidDataException">标记、字段或包长错误。</exception>
    public static DeviceControlState ReadDeviceControlState(EncodedValue bytes) =>
        Unpack(bytes, r => new DeviceControlState(
            Number(r),
            Number(r),
            Number(r),
            Number(r),
            Mode<DeviceRunMode>(r),
            Mode<DeviceMaintenanceState>(r),
            r.ReadInt32(),
            r.ReadInt32(),
            r.ReadInt32()));

    /// <summary>按设备字段定义顺序编码 <see cref="DeviceTemperatureReading"/>。</summary>
    /// <param name="value">本次发送的完整记录。</param>
    /// <returns>可直接提交给对应句柄的独立数据包。</returns>
    public static EncodedValue Encode(DeviceTemperatureReading value) => Pack(w =>
    {
        w.Write(value.TemperatureC);
        w.Write((int)value.RunMode);
        w.Write(value.PowerPercent);
        w.Write((int)value.MaintenanceState);
        w.Write(value.OverheatCount);
        w.Write(value.MaintenanceCompletedCount);
    });

    /// <summary>读取并检查 <see cref="DeviceTemperatureReading"/> 的全部字段。</summary>
    /// <param name="bytes">来自对应设备接口的数据包。</param>
    /// <returns>与权威字节隔离的设备记录。</returns>
    /// <exception cref="InvalidDataException">标记、字段或包长错误。</exception>
    public static DeviceTemperatureReading ReadDeviceTemperatureReading(EncodedValue bytes) =>
        Unpack(bytes, r => new DeviceTemperatureReading(
            Number(r),
            Mode<DeviceRunMode>(r),
            Number(r),
            Mode<DeviceMaintenanceState>(r),
            r.ReadInt32(),
            r.ReadInt32()));

    /// <summary>按设备字段定义顺序编码 <see cref="AdjustPowerArgs"/>。</summary>
    /// <param name="value">本次发送的完整记录。</param>
    /// <returns>可直接提交给对应句柄的独立数据包。</returns>
    public static EncodedValue Encode(AdjustPowerArgs value) => Pack(w =>
    {
        w.Write(value.TargetPowerPercent);
    });

    /// <summary>读取并检查 <see cref="AdjustPowerArgs"/> 的全部字段。</summary>
    /// <param name="bytes">来自对应设备接口的数据包。</param>
    /// <returns>与权威字节隔离的设备记录。</returns>
    /// <exception cref="InvalidDataException">标记、字段或包长错误。</exception>
    public static AdjustPowerArgs ReadAdjustPowerArgs(EncodedValue bytes) =>
        Unpack(bytes, r => new AdjustPowerArgs(
            Number(r)));
}
