using DataTrace.Application.Evaluation;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Plc.Codec;
using DataTrace.Plc.Planning;

namespace DataTrace.Collector;

/// <summary>阶段 5：字段解码（纯计算，不做限值与判据）。</summary>
public static class StationFieldDecoder
{
    public static DecodedStationSample Decode(
        Station station,
        PlcConnection connection,
        ReadPlan plan,
        ushort[][] buffers,
        FileSourceRead? source)
    {
        var occupied = new bool[station.PositionCount + 1];
        occupied[0] = true;
        for (var i = 1; i <= station.PositionCount; i++)
        {
            var key = $"occ_{i}";
            if (plan.Items.ContainsKey(key))
            {
                var w = plan.GetWords(key, buffers);
                occupied[i] = w.Length > 0 && w[0] != 0;
            }
            else
            {
                occupied[i] = true;
            }
        }

        var tags = new Dictionary<int, DecodedTagSample>();
        var curves = new Dictionary<(int CurveId, int SeriesId), DecodedCurveSeries>();
        var decodeAllPositions = station.PositionCount > 1;
        for (var pos = 0; pos <= station.PositionCount; pos++)
        {
            if (pos > 0 && !occupied[pos] && !decodeAllPositions)
            {
                continue;
            }

            foreach (var tag in station.Tags.Where(t => t.Enabled && t.PositionIndex == pos && t.Source != TagDataSource.Computed))
            {
                var fromFile = tag.Source == TagDataSource.JsonFile;
                double? numeric = null;
                double? rawNumeric = null;
                string? text = null;
                var hasWords = false;
                var invalid = false;
                string? qualityReason = null;
                string? decodeError = null;
                if (fromFile)
                {
                    var read = source?.Values.GetValueOrDefault(tag.Id);
                    text = read?.Text;
                    var transform = read?.Numeric is null
                        ? new TagNumberTransform(null, null, false, null, null)
                        : TagSampleTransform.FromValue(tag, read.Numeric);
                    rawNumeric = transform.Raw;
                    numeric = transform.Engineering;
                    invalid = transform.Invalid;
                    qualityReason = transform.Reason;
                    decodeError = transform.Error;
                }
                else
                {
                    var words = plan.GetWords($"tag_{tag.Id}", buffers);
                    hasWords = words.Length > 0;
                    if (tag.DataType == PlcDataType.String)
                    {
                        text = ValueCodec.DecodeAscii(words, tag.Length, connection.StringHighByteFirst);
                    }
                    else
                    {
                        rawNumeric = ValueCodec.DecodeRawNumeric(words, tag.DataType, connection.FloatWordOrder);
                        var transform = TagSampleTransform.FromPlc(tag, rawNumeric);
                        rawNumeric = transform.Raw;
                        numeric = transform.Engineering;
                        invalid = transform.Invalid;
                        qualityReason = transform.Reason;
                        decodeError = transform.Error;
                    }
                }

                tags[tag.Id] = new DecodedTagSample(numeric, text, hasWords, fromFile, rawNumeric, invalid, qualityReason, decodeError);
            }

            foreach (var curve in station.Curves.Where(c => c.Enabled && c.PointCount > 0 && c.PositionIndex == pos))
            {
                foreach (var series in curve.Series)
                {
                    var words = plan.GetWords($"curve_{curve.Id}_{series.Id}", buffers);
                    var typeWords = ValueCodec.WordCountOf(series.DataType);
                    var stride = Math.Max(typeWords, series.StrideWords);
                    var values = new float[curve.PointCount];
                    var truncated = false;
                    for (var i = 0; i < curve.PointCount; i++)
                    {
                        var offset = i * stride;
                        if (offset + typeWords > words.Length)
                        {
                            truncated = true;
                            break;
                        }

                        values[i] = (float)ValueCodec.DecodeNumeric(
                            words.AsSpan(offset, typeWords).ToArray(),
                            series.DataType,
                            connection.FloatWordOrder,
                            series.Scale,
                            series.Offset);
                    }

                    curves[(curve.Id, series.Id)] = new DecodedCurveSeries(values, truncated);
                }
            }
        }

        // 计算点位在基础点位全部解码后按依赖拓扑顺序求值；不占用 PLC 读计划。
        var computedTags = station.Tags.Where(t => t.Enabled && t.Source == TagDataSource.Computed).ToList();
        if (computedTags.Count > 0)
        {
            var variables = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);
            foreach (var tag in station.Tags.Where(t => t.Enabled))
            {
                if (tag.Source == TagDataSource.Computed)
                {
                    continue;
                }

                if (tags.TryGetValue(tag.Id, out var sample))
                {
                    variables[tag.Name.Trim()] = sample.Invalid ? null : sample.Numeric;
                }
            }

            var computed = CalculatedTagGraph.EvaluateAll(station.Tags.ToList(), variables);
            foreach (var tag in computedTags)
            {
                if (!computed.TryGetValue(tag.Id, out var result))
                {
                    result = new ComputedTagValue(false, null, "计算点位未参与求值（可能依赖循环或已停用）");
                }

                if (result.Ok && result.Value is { } value)
                {
                    var transform = TagSampleTransform.FromValue(tag, value);
                    tags[tag.Id] = new DecodedTagSample(
                        transform.Engineering,
                        null,
                        true,
                        false,
                        transform.Raw,
                        transform.Invalid,
                        transform.Reason,
                        transform.Error);
                }
                else
                {
                    tags[tag.Id] = new DecodedTagSample(
                        null,
                        null,
                        false,
                        false,
                        null,
                        true,
                        result.Error ?? "表达式求值失败",
                        result.Error ?? "表达式求值失败");
                }
            }
        }

        var decoded = new DecodedStationSample
        {
            Occupied = occupied,
            Tags = tags,
            Curves = curves
        };
        CavityPresence.Apply(station, decoded);
        return decoded;
    }
}
