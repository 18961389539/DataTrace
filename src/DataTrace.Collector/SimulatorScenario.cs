using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Codec;
using DataTrace.Plc.Planning;
using DataTrace.Plc.Simulator;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace DataTrace.Collector;

public sealed class SimulatedCycleOptions
{
    public Random Random { get; init; } = Random.Shared;
    public bool InjectNg { get; init; }
}

public static class SimulatorScenario
{
    private static long _fileEventSeq;

    public static void LoadStationCycle(
        InMemoryPlcDriver plc,
        PlcConnection connection,
        Station station,
        string palletCode,
        SimulatedCycleOptions? options = null)
    {
        options ??= new SimulatedCycleOptions();
        var random = options.Random;

        var normalizedPalletCode = NormalizePalletCode(station, palletCode);
        if (station.PalletCodeDataType == PlcDataType.String)
        {
            plc.SetAscii(station.PalletCodeAddress, normalizedPalletCode, station.PalletCodeLength, connection.StringHighByteFirst);
        }
        else
        {
            var palletNumber = int.Parse(normalizedPalletCode, CultureInfo.InvariantCulture);
            plc.SetWords(station.PalletCodeAddress,
                ValueCodec.EncodeNumeric(palletNumber, station.PalletCodeDataType, connection.FloatWordOrder));
        }

        var palletWordRange = GetPalletWordRange(plc, station);

        foreach (var pos in station.Positions)
        {
            if (!string.IsNullOrWhiteSpace(pos.OccupiedAddress))
            {
                WriteBitOrWord(plc, pos.OccupiedAddress!, true, 1);
            }
        }

        TagDefinition? ngTag = null;
        CurveDefinition? ngCurve = null;
        if (options.InjectNg)
        {
            var ngTagCandidates = station.Tags
                .Where(t => t.Enabled
                            && t.Source is TagDataSource.Plc or TagDataSource.JsonFile
                            && t.DataType != PlcDataType.String
                            && (t.LowerLimit is not null || t.UpperLimit is not null))
                .ToList();
            var ngCurveCandidates = station.Curves
                .Where(c => c.Enabled && c.Criteria.Any(cr => cr.Enabled))
                .ToList();

            var totalChoices = ngTagCandidates.Count + ngCurveCandidates.Count;
            if (totalChoices > 0)
            {
                var pick = random.Next(totalChoices);
                if (pick < ngTagCandidates.Count)
                {
                    ngTag = ngTagCandidates[pick];
                }
                else
                {
                    ngCurve = ngCurveCandidates[pick - ngTagCandidates.Count];
                }
            }
        }

        foreach (var tag in station.Tags.Where(t => t.Enabled && t.Source == TagDataSource.Plc))
        {
            if (OverlapsPallet(plc, tag, palletWordRange))
            {
                continue;
            }

            if (tag.DataType == PlcDataType.String)
            {
                plc.SetAscii(tag.Address, tag == ngTag ? "NG" : "OK", Math.Max(2, tag.Length), connection.StringHighByteFirst);
                continue;
            }

            var engValue = tag == ngTag ? OutOfLimit(tag) : InRange(tag, random);
            if (IsBitTag(plc, tag))
            {
                plc.SetBit(tag.Address, engValue != 0);
                continue;
            }

            var rawValue = ToRawValue(tag, engValue, tag == ngTag);
            // 按点位自己的类型编码：采集端按 WordCountOf(DataType) 取数（Int32=2 字、Double=4 字），
            // 统一按 Int16/Float 写会让读回的值与这里写进去的值不是一回事。
            plc.SetWords(tag.Address, ValueCodec.EncodeNumeric(rawValue, tag.DataType, connection.FloatWordOrder));
        }

        WriteFileSourceIfNeeded(station, normalizedPalletCode, ngTag, random);

        foreach (var curve in station.Curves.Where(c => c.Enabled))
        {
            var injectCurveNg = curve == ngCurve;
            var phase = random.NextDouble() * Math.PI;
            var primary = curve.Series.FirstOrDefault(s => s.Role == SeriesRole.Y) ?? curve.Series.FirstOrDefault();
            foreach (var series in curve.Series)
            {
                var criterion = curve.Criteria.FirstOrDefault(cr =>
                    cr.Enabled
                    && (string.Equals(cr.SeriesName?.Trim(), series.Name?.Trim(), StringComparison.OrdinalIgnoreCase)
                        || (string.IsNullOrWhiteSpace(cr.SeriesName) && primary?.Id == series.Id)));
                // 正常循环保持压装过程量级（基线约 7.5）。判据只用于注入 NG，
                // 不能把 PeakMin=999 这类阈值反写成波形，否则采集判定会被仿真“配合”过去。
                var (baseOffset, amp) = injectCurveNg
                    ? ResolveCurveWaveParams(criterion, injectNg: true, random)
                    : (7.5, 3.5 + random.NextDouble() * 2.5);

                for (var i = 0; i < curve.PointCount; i++)
                {
                    var ratio = curve.PointCount <= 1 ? 0 : (double)i / (curve.PointCount - 1);
                    var value = series.Role == SeriesRole.X
                        ? ratio * (4.5 + random.NextDouble())
                        : baseOffset + amp * Math.Sin(ratio * Math.PI + phase) + random.NextDouble() * 0.15;
                    if (injectCurveNg && series.Role != SeriesRole.X && i == curve.PointCount / 2)
                    {
                        value = ResolveCurveNgSpike(criterion, value);
                    }

                    var typeWords = ValueCodec.WordCountOf(series.DataType);
                    var stride = Math.Max(typeWords, series.StrideWords);
                    if (!plc.TryParseAddress(series.StartAddress, out var start))
                    {
                        continue;
                    }

                    var offset = start.Offset + i * stride;
                    plc.SetWords(
                        start with { Offset = offset },
                        ValueCodec.EncodeNumeric(value, series.DataType, connection.FloatWordOrder));
                }
            }
        }

        if (DeviceEventProtocol.Enabled(station))
        {
            plc.RegisterConfirmationChannel(station.EventIdAddress, station.ConfirmationRequestAddress, station.ConfirmationAckAddress);
            if (plc.CurrentEventId == 0)
            {
                plc.SetEventId(1);
            }
            else
            {
                plc.AdvanceEventId();
            }

            if (plc.TryParseAddress(station.EventIdAddress, out var evtAddr))
            {
                var raw = unchecked((ulong)plc.CurrentEventId);
                plc.SetWords(evtAddr,
                [
                    (ushort)raw,
                    (ushort)(raw >> 16),
                    (ushort)(raw >> 32),
                    (ushort)(raw >> 48)
                ]);
            }
        }

        plc.Trigger(station.TriggerAddress, station.TriggerValue);
    }

    public static void ResetOccupied(InMemoryPlcDriver plc, Station station)
    {
        foreach (var pos in station.Positions)
        {
            if (!string.IsNullOrWhiteSpace(pos.OccupiedAddress))
            {
                WriteBitOrWord(plc, pos.OccupiedAddress!, false, 0);
            }
        }
    }

    /// <summary>
    /// 为配置了扩展采集策略（Periodic / OnChange / Condition / HighSpeedContinuous / FileTrigger）的工站
    /// 持续刷新模拟信号，使 AcquisitionStrategyHostedService 在无真实 PLC 时也能采集到变化数据。
    /// </summary>
    public static void TickStrategySignals(
        InMemoryPlcDriver plc,
        PlcConnection connection,
        Station station,
        double phaseRadians,
        Random? random = null)
    {
        random ??= Random.Shared;
        foreach (var tag in station.Tags.Where(t => t.Enabled && t.Source == TagDataSource.Plc))
        {
            if (tag.DataType == PlcDataType.String || IsBitTag(plc, tag))
            {
                continue;
            }

            var lo = tag.LowerLimit ?? 8;
            var hi = tag.UpperLimit ?? 16;
            if (hi <= lo)
            {
                hi = lo + 1;
            }

            var mid = (lo + hi) * 0.5;
            var amp = (hi - lo) * 0.35;
            var engValue = mid + amp * Math.Sin(phaseRadians + tag.Id * 0.7) + (random.NextDouble() - 0.5) * amp * 0.1;
            var rawValue = ToRawValue(tag, engValue, isNg: false);
            plc.SetWords(tag.Address, ValueCodec.EncodeNumeric(rawValue, tag.DataType, connection.FloatWordOrder));
        }

        WriteFileSourceIfNeeded(station, $"STRAT-{station.Code}", ngTag: null, random);
    }

    public static string NormalizePalletCode(Station station, string palletCode)
    {
        if (station.PalletCodeDataType == PlcDataType.String)
        {
            return palletCode;
        }

        if (!int.TryParse(palletCode, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
        {
            var start = palletCode.Length;
            while (start > 0 && char.IsDigit(palletCode[start - 1]))
            {
                start--;
            }

            if (start == palletCode.Length
                || !int.TryParse(palletCode.AsSpan(start), NumberStyles.None, CultureInfo.InvariantCulture, out number))
            {
                throw new ArgumentException("数值型托盘号必须是整数或以数字结尾", nameof(palletCode));
            }
        }

        if (station.PalletCodeDataType == PlcDataType.Int16 && number is < short.MinValue or > short.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(palletCode), "Int16 托盘号超出有效范围");
        }

        return number.ToString(CultureInfo.InvariantCulture);
    }

    private static double InRange(TagDefinition tag, Random random)
    {
        var lo = tag.LowerLimit ?? 8;
        var hi = tag.UpperLimit ?? 16;
        if (hi <= lo)
        {
            hi = lo + 1;
        }

        var span = hi - lo;
        return lo + span * 0.2 + span * 0.6 * random.NextDouble();
    }

    private static double OutOfLimit(TagDefinition tag)
    {
        if (tag.UpperLimit is { } hi)
        {
            return hi + Math.Max(0.5, Math.Abs(hi) * 0.15);
        }

        if (tag.LowerLimit is { } lo)
        {
            return lo - Math.Max(0.5, Math.Abs(lo) * 0.15);
        }

        return 999;
    }

    private static (string Area, int Start, int End)? GetPalletWordRange(InMemoryPlcDriver plc, Station station)
    {
        if (string.IsNullOrWhiteSpace(station.PalletCodeAddress)
            || !plc.TryParseAddress(station.PalletCodeAddress, out var addr))
        {
            return null;
        }

        var wordCount = station.PalletCodeDataType == PlcDataType.String
            ? Math.Max(1, (station.PalletCodeLength + 1) / 2)
            : ValueCodec.WordCountOf(station.PalletCodeDataType);
        return (addr.Area.ToUpperInvariant(), addr.Offset, addr.Offset + Math.Max(1, wordCount));
    }

    private static bool OverlapsPallet(
        InMemoryPlcDriver plc,
        TagDefinition tag,
        (string Area, int Start, int End)? palletRange)
    {
        if (palletRange is not { } range || string.IsNullOrWhiteSpace(tag.Address))
        {
            return false;
        }

        if (!plc.TryParseAddress(tag.Address, out var addr))
        {
            return false;
        }

        if (!string.Equals(addr.Area, range.Area, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var wordCount = tag.DataType == PlcDataType.String
            ? Math.Max(1, (tag.Length + 1) / 2)
            : ValueCodec.WordCountOf(tag.DataType);
        var tagEnd = addr.Offset + Math.Max(1, wordCount);
        return addr.Offset < range.End && range.Start < tagEnd;
    }

    private static bool IsBitTag(InMemoryPlcDriver plc, TagDefinition tag)
    {
        if (tag.DataType == PlcDataType.Bool)
        {
            return true;
        }

        if (!plc.TryParseAddress(tag.Address, out var parsed))
        {
            return false;
        }

        var range = PlcAddressRanges.For(PlcBrand.Simulator, parsed.Area);
        return parsed.IsBit || range is { IsBitArea: true };
    }

    private static void WriteBitOrWord(InMemoryPlcDriver plc, string address, bool bitValue, short wordValue)
    {
        if (plc.TryParseAddress(address, out var parsed))
        {
            var range = PlcAddressRanges.For(PlcBrand.Simulator, parsed.Area);
            if (parsed.IsBit || range is { IsBitArea: true })
            {
                plc.SetBit(address, bitValue);
                return;
            }
        }

        plc.SetInt16(address, wordValue);
    }

    private static double ToRawValue(TagDefinition tag, double engineeringValue, bool isNg)
    {
        var scale = tag.Scale == 0 ? 1.0 : tag.Scale;
        var raw = (engineeringValue - tag.Offset) / scale;
        if (tag.DataType is PlcDataType.Int16 or PlcDataType.Int32)
        {
            var rounded = Math.Round(raw);
            var decoded = rounded * scale + tag.Offset;
            if (!isNg)
            {
                if (tag.UpperLimit is { } hi && decoded > hi)
                {
                    rounded -= Math.Sign(scale);
                }
                else if (tag.LowerLimit is { } lo && decoded < lo)
                {
                    rounded += Math.Sign(scale);
                }
            }
            else
            {
                if (tag.UpperLimit is { } hi && decoded <= hi && engineeringValue > hi)
                {
                    rounded += Math.Sign(scale);
                }
                else if (tag.LowerLimit is { } lo && decoded >= lo && engineeringValue < lo)
                {
                    rounded -= Math.Sign(scale);
                }
            }

            return rounded;
        }

        return raw;
    }

    private static void WriteFileSourceIfNeeded(
        Station station,
        string palletCode,
        TagDefinition? ngTag,
        Random random)
    {
        if (string.IsNullOrWhiteSpace(station.DataFilePath))
        {
            return;
        }

        var fileTags = station.Tags
            .Where(t => t.Enabled && t.Source == TagDataSource.JsonFile && !string.IsNullOrWhiteSpace(t.Address))
            .ToList();
        if (fileTags.Count == 0)
        {
            return;
        }

        var dir = Path.GetDirectoryName(station.DataFilePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var eventId = $"{palletCode}-{Interlocked.Increment(ref _fileEventSeq)}";
        string content;
        if (station.DataFileFormat == DataFileFormat.Csv)
        {
            var headers = new List<string>();
            var row = new List<string>();
            if (!string.IsNullOrWhiteSpace(station.DataFileEventField))
            {
                headers.Add(station.DataFileEventField.Trim());
                row.Add(eventId);
            }

            foreach (var tag in fileTags)
            {
                headers.Add(tag.Address.Trim());
                if (tag.DataType == PlcDataType.String)
                {
                    row.Add(tag == ngTag ? "NG" : "OK");
                }
                else
                {
                    var val = tag == ngTag ? OutOfLimit(tag) : InRange(tag, random);
                    row.Add(val.ToString("0.####", CultureInfo.InvariantCulture));
                }
            }

            content = string.Join(",", headers) + Environment.NewLine + string.Join(",", row) + Environment.NewLine;
        }
        else
        {
            var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(station.DataFileEventField))
            {
                dict[station.DataFileEventField.Trim()] = eventId;
            }

            foreach (var tag in fileTags)
            {
                var field = tag.Address.Trim();
                if (tag.DataType == PlcDataType.String)
                {
                    dict[field] = tag == ngTag ? "NG" : "OK";
                }
                else
                {
                    var val = tag == ngTag ? OutOfLimit(tag) : InRange(tag, random);
                    dict[field] = Math.Round(val, 4);
                }
            }

            content = JsonSerializer.Serialize(dict, new JsonSerializerOptions { WriteIndented = true });
        }

        var tmpPath = $"{station.DataFilePath}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tmpPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmpPath, station.DataFilePath, overwrite: true);
    }

    private static (double BaseOffset, double Amp) ResolveCurveWaveParams(
        CurveCriterion? criterion,
        bool injectNg,
        Random random)
    {
        if (criterion is null)
        {
            return (7.5, 3.5 + random.NextDouble() * 2.5);
        }

        var lo = criterion.MeanMin ?? criterion.PeakMin ?? 2.0;
        var hi = criterion.PeakMax ?? criterion.MeanMax ?? Math.Max(lo + 10.0, 20.0);
        if (hi <= lo)
        {
            hi = lo + 5.0;
        }

        if (injectNg && criterion.PeakMax is { } pMax)
        {
            return (pMax + 2.0, 3.0);
        }

        var mid = (lo + hi) * 0.5;
        var amp = Math.Max(0.5, (hi - lo) * 0.25);
        return (mid, amp);
    }

    private static double ResolveCurveNgSpike(CurveCriterion? criterion, double currentValue)
    {
        if (criterion is null)
        {
            return 999.0;
        }

        if (criterion.PeakMax is { } pMax)
        {
            return pMax + Math.Max(1.0, Math.Abs(pMax) * 0.25);
        }

        if (criterion.PeakMin is { } pMin)
        {
            return pMin - Math.Max(1.0, Math.Abs(pMin) * 0.25);
        }

        if (criterion.MeanMax is { } mMax)
        {
            return mMax + Math.Max(1.0, Math.Abs(mMax) * 0.5);
        }

        if (criterion.MeanMin is { } mMin)
        {
            return mMin - Math.Max(1.0, Math.Abs(mMin) * 0.5);
        }

        return currentValue + 500.0;
    }
}
