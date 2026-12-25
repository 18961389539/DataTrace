using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;

namespace DataTrace.Plc.Diagnostics;

/// <summary>
/// 读取 PLC 系统时钟并与服务器本地时间比对。
/// 支持可配置时钟寄存器 + 常见品牌默认地址。
/// </summary>
public interface IPlcClockReader
{
    Task<PlcClockReadResult> ReadClockAsync(
        PlcConnection connection,
        IPlcDriver driver,
        CancellationToken cancellationToken = default);
}

public sealed class PlcClockReader : IPlcClockReader
{
    private readonly Func<DateTime> _serverNow;

    public PlcClockReader(Func<DateTime>? serverNow = null)
    {
        _serverNow = serverNow ?? (static () => DateTime.Now);
    }

    public async Task<PlcClockReadResult> ReadClockAsync(
        PlcConnection connection,
        IPlcDriver driver,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(driver);

        var serverNow = _serverNow();
        var (address, format, sourceDesc) = ResolveClockTarget(connection);

        if (address is null)
        {
            if (connection.Brand == PlcBrand.Simulator)
            {
                if (driver is Simulator.InMemoryPlcDriver sim)
                {
                    if (sim.Faults.ReadTimeout > TimeSpan.Zero)
                    {
                        return new PlcClockReadResult(
                            PlcClockReadStatus.ReadFailed,
                            null,
                            serverNow,
                            null,
                            "模拟器虚拟时钟",
                            $"模拟读取超时（{sim.Faults.ReadTimeout.TotalMilliseconds:0}ms）");
                    }

                    var drift = sim.Faults.ClockDrift;
                    var simTime = serverNow + drift;
                    return new PlcClockReadResult(
                        PlcClockReadStatus.Success,
                        simTime,
                        serverNow,
                        Math.Round(drift.TotalSeconds, 3),
                        drift == TimeSpan.Zero ? "模拟器虚拟时钟" : $"模拟器虚拟时钟（偏移 {drift.TotalSeconds:+0.###;-0.###;0}s）");
                }

                return new PlcClockReadResult(
                    PlcClockReadStatus.Success,
                    serverNow,
                    serverNow,
                    0,
                    "模拟器虚拟时钟");
            }

            return new PlcClockReadResult(
                PlcClockReadStatus.NotConfigured,
                null,
                serverNow,
                null,
                sourceDesc,
                "未配置 PLC 时钟寄存器地址");
        }

        if (!driver.TryParseAddress(address, out var parsed))
        {
            return new PlcClockReadResult(
                PlcClockReadStatus.DecodeFailed,
                null,
                serverNow,
                null,
                sourceDesc,
                $"时钟地址「{address}」格式无效");
        }

        var wordCount = GetWordCount(format);
        ushort[] words;
        try
        {
            words = await driver.ReadWordsAsync(parsed, wordCount, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new PlcClockReadResult(
                PlcClockReadStatus.ReadFailed,
                null,
                serverNow,
                null,
                sourceDesc,
                $"读取时钟寄存器失败: {ex.Message}");
        }

        if (!TryDecodeClock(words, format, connection.FloatWordOrder, out var plcTime))
        {
            return new PlcClockReadResult(
                PlcClockReadStatus.DecodeFailed,
                null,
                serverNow,
                null,
                sourceDesc,
                $"无法按 {format} 解码时钟寄存器（{string.Join(',', words.Select(w => $"0x{w:X4}"))}）");
        }

        var offsetSeconds = Math.Round((plcTime - serverNow).TotalSeconds, 3);
        return new PlcClockReadResult(
            PlcClockReadStatus.Success,
            plcTime,
            serverNow,
            offsetSeconds,
            sourceDesc);
    }

    internal static (string? Address, string Format, string SourceDescription) ResolveClockTarget(PlcConnection connection)
    {
        var configuredAddr = string.IsNullOrWhiteSpace(connection.ClockAddress) ? null : connection.ClockAddress.Trim();
        var configuredFmt = string.IsNullOrWhiteSpace(connection.ClockFormat) ||
                            string.Equals(connection.ClockFormat, PlcClockFormats.Auto, StringComparison.OrdinalIgnoreCase)
            ? null
            : connection.ClockFormat.Trim();

        if (configuredAddr is not null)
        {
            var fmt = configuredFmt ?? DefaultFormatForBrand(connection.Brand);
            return (configuredAddr, fmt, $"自定义 {configuredAddr} ({fmt})");
        }

        return connection.Brand switch
        {
            PlcBrand.MitsubishiMc3E => ("SD210", PlcClockFormats.WordYmdHms, "三菱默认 SD210..SD215"),
            PlcBrand.KeyenceKv => ("CM700", PlcClockFormats.WordYmdHms, "基恩士默认 CM700..CM705"),
            PlcBrand.OmronFins => ("A351", PlcClockFormats.BcdYmdHms, "欧姆龙默认 A351..A354"),
            _ => (null, PlcClockFormats.Auto, $"{connection.Brand} 需配置时钟寄存器")
        };
    }

    private static string DefaultFormatForBrand(PlcBrand brand) => brand switch
    {
        PlcBrand.SiemensS7 => PlcClockFormats.S7DateAndTime,
        PlcBrand.OmronFins => PlcClockFormats.BcdYmdHms,
        PlcBrand.ModbusTcp or PlcBrand.InovanceH5U or PlcBrand.XinjeModbusTcp => PlcClockFormats.WordYmdHms,
        _ => PlcClockFormats.WordYmdHms
    };

    internal static int GetWordCount(string format) => format switch
    {
        PlcClockFormats.UnixSeconds32 => 2,
        PlcClockFormats.BcdYmdHms => 4,
        PlcClockFormats.S7DateAndTime => 4,
        _ => 6
    };

    public static bool TryDecodeClock(ushort[] words, string format, FloatWordOrder wordOrder, out DateTime time)
    {
        time = default;
        if (words.Length == 0)
        {
            return false;
        }

        return format switch
        {
            PlcClockFormats.WordYmdHms => TryDecodeWordYmdHms(words, out time),
            PlcClockFormats.BcdYmdHms => TryDecodeBcdYmdHms(words, out time),
            PlcClockFormats.UnixSeconds32 => TryDecodeUnix32(words, wordOrder, out time),
            PlcClockFormats.S7DateAndTime => TryDecodeS7DateAndTime(words, out time),
            _ => TryDecodeWordYmdHms(words, out time)
        };
    }

    private static bool TryDecodeWordYmdHms(ushort[] words, out DateTime time)
    {
        time = default;
        if (words.Length < 6)
        {
            return false;
        }

        int year = words[0];
        if (year < 100) year += 2000;
        int month = words[1];
        int day = words[2];
        int hour = words[3];
        int minute = words[4];
        int second = words[5];

        return TryBuildDateTime(year, month, day, hour, minute, second, out time);
    }

    private static bool TryDecodeBcdYmdHms(ushort[] words, out DateTime time)
    {
        time = default;
        if (words.Length < 4)
        {
            return false;
        }

        var sec = FromBcd((byte)(words[0] & 0xFF));
        var min = FromBcd((byte)(words[0] >> 8));
        var hour = FromBcd((byte)(words[1] & 0xFF));
        var day = FromBcd((byte)(words[1] >> 8));
        var month = FromBcd((byte)(words[2] & 0xFF));
        var year = FromBcd((byte)(words[2] >> 8));
        if (year >= 0) year += 2000;

        return TryBuildDateTime(year, month, day, hour, min, sec, out time);
    }

    private static bool TryDecodeUnix32(ushort[] words, FloatWordOrder wordOrder, out DateTime time)
    {
        time = default;
        if (words.Length < 2)
        {
            return false;
        }

        uint seconds = wordOrder is FloatWordOrder.ABCD or FloatWordOrder.BADC
            ? ((uint)words[0] << 16) | words[1]
            : ((uint)words[1] << 16) | words[0];

        if (seconds < 946684800)
        {
            return false;
        }

        time = DateTimeOffset.FromUnixTimeSeconds(seconds).LocalDateTime;
        return true;
    }

    private static bool TryDecodeS7DateAndTime(ushort[] words, out DateTime time)
    {
        time = default;
        if (words.Length < 4)
        {
            return false;
        }

        var b0 = (byte)(words[0] >> 8);
        var b1 = (byte)(words[0] & 0xFF);
        var b2 = (byte)(words[1] >> 8);
        var b3 = (byte)(words[1] & 0xFF);
        var b4 = (byte)(words[2] >> 8);
        var b5 = (byte)(words[2] & 0xFF);

        var y2 = FromBcd(b0);
        var year = y2 >= 90 ? 1900 + y2 : 2000 + y2;
        var month = FromBcd(b1);
        var day = FromBcd(b2);
        var hour = FromBcd(b3);
        var min = FromBcd(b4);
        var sec = FromBcd(b5);

        return TryBuildDateTime(year, month, day, hour, min, sec, out time);
    }

    private static int FromBcd(byte b)
    {
        var hi = b >> 4;
        var lo = b & 0x0F;
        if (hi > 9 || lo > 9)
        {
            return -1;
        }

        return hi * 10 + lo;
    }

    private static bool TryBuildDateTime(int year, int month, int day, int hour, int minute, int second, out DateTime time)
    {
        time = default;
        if (year is < 2000 or > 2099 || month is < 1 or > 12 || day is < 1 or > 31
            || hour is < 0 or > 23 || minute is < 0 or > 59 || second is < 0 or > 59)
        {
            return false;
        }

        try
        {
            time = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Local);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }
}
