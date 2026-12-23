using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;

namespace DataTrace.Plc.Codec;

/// <summary>编码结果，与解码结果同样给出成功标志和错误原因，不吞掉失败。</summary>
public sealed record PlcCodecEncodeResult(bool Success, ushort[] Words, string ErrorReason)
{
    public static PlcCodecEncodeResult Fail(string reason) => new(false, [], reason);
}

/// <summary>
/// 统一编解码入口。字序与字节序先归一成"自然大端字节流"，再交给 BinaryPrimitives，
/// 避免数值与字符串各写一套顺序映射后慢慢长歪。
/// </summary>
public static class PlcCodec
{
    public static PlcCodecResult Decode(ReadOnlySpan<ushort> words, PlcCodecOptions options)
    {
        var rawWords = words.ToArray();
        var rawBytes = ToRawBytes(rawWords, options.ByteOrder);

        if (!double.IsFinite(options.Scale) || options.Scale == 0 || !double.IsFinite(options.Offset))
        {
            return PlcCodecResult.Failure(PlcDecodeStatus.InvalidConfiguration,
                $"缩放因子与偏移量必须是有限数且缩放因子非 0（Scale={options.Scale}, Offset={options.Offset}）",
                rawWords, rawBytes);
        }

        if (options.Type.IsString() && options.StringLength <= 0)
        {
            return PlcCodecResult.Failure(PlcDecodeStatus.InvalidConfiguration,
                "字符串类型必须给出大于 0 的字符长度", rawWords, rawBytes);
        }

        var required = options.RequiredWordCount;
        if (required <= 0)
        {
            return PlcCodecResult.Failure(PlcDecodeStatus.UnsupportedType,
                $"未知数据类型 {options.Type}", rawWords, rawBytes);
        }

        // 字符串按实际回传字数解码，StringLength 只是上限；PLC 不需要把整块填到上限。
        var usable = options.Type.IsString() ? Math.Min(rawWords.Length, required) : required;
        if (rawWords.Length < usable)
        {
            return PlcCodecResult.Failure(PlcDecodeStatus.InsufficientData,
                $"类型 {options.Type} 需要 {required} 字，实际只有 {rawWords.Length} 字", rawWords, rawBytes);
        }

        var natural = ToNaturalBytes(rawWords.AsSpan(0, usable), options.ByteOrder, options.WordOrder);
        return options.Type.IsString()
            ? DecodeText(natural, rawWords, rawBytes, options)
            : DecodeNumber(natural, rawWords, rawBytes, options);
    }

    /// <summary>
    /// 从 PLC 报文字节直接解码，字节按配置的字节序组成寄存器字。
    /// 刻意不叫 Decode：集合表达式会在两个重载之间产生歧义，调用方容易把字节喂给字入口。
    /// </summary>
    public static PlcCodecResult DecodeBytes(byte[] bytes, PlcCodecOptions options)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length % 2 != 0)
        {
            return PlcCodecResult.Failure(PlcDecodeStatus.InvalidConfiguration,
                $"PLC 报文字节数 {bytes.Length} 不是偶数，无法组成寄存器字", [], bytes.ToArray());
        }

        var words = new ushort[bytes.Length / 2];
        for (var i = 0; i < words.Length; i++)
        {
            words[i] = options.ByteOrder == PlcByteOrder.BigEndian
                ? (ushort)((bytes[i * 2] << 8) | bytes[i * 2 + 1])
                : (ushort)((bytes[i * 2 + 1] << 8) | bytes[i * 2]);
        }

        return Decode(words, options);
    }

    public static PlcCodecEncodeResult Encode(object? value, PlcCodecOptions options)
    {
        if (value is null)
        {
            return PlcCodecEncodeResult.Fail("待编码值为 null");
        }

        if (!double.IsFinite(options.Scale) || options.Scale == 0 || !double.IsFinite(options.Offset))
        {
            return PlcCodecEncodeResult.Fail("缩放因子与偏移量配置无效");
        }

        var required = options.RequiredWordCount;
        if (required <= 0)
        {
            return PlcCodecEncodeResult.Fail($"未知数据类型 {options.Type}");
        }

        byte[] natural;
        if (options.Type.IsString())
        {
            if (options.StringLength <= 0)
            {
                return PlcCodecEncodeResult.Fail("字符串类型必须给出字符长度");
            }

            natural = EncodeText(value.ToString() ?? "", options, required * 2);
        }
        else
        {
            if (!TryToDouble(value, out var engineering))
            {
                return PlcCodecEncodeResult.Fail($"无法把 {value} 编码为 {options.Type}");
            }

            var raw = (engineering - options.Offset) / options.Scale;
            natural = EncodeNumber(raw, options.Type, required * 2, out var reason);
            if (reason is not null)
            {
                return PlcCodecEncodeResult.Fail(reason);
            }
        }

        return new PlcCodecEncodeResult(true, FromNaturalBytes(natural, options.ByteOrder, options.WordOrder), "");
    }

    private static PlcCodecResult DecodeNumber(
        byte[] natural, ushort[] words, byte[] rawBytes, PlcCodecOptions options)
    {
        object rawValue;
        switch (options.Type)
        {
            case PlcCodecType.Int16:
                rawValue = BinaryPrimitives.ReadInt16BigEndian(natural);
                break;
            case PlcCodecType.UInt16:
                rawValue = BinaryPrimitives.ReadUInt16BigEndian(natural);
                break;
            case PlcCodecType.Int32:
                rawValue = BinaryPrimitives.ReadInt32BigEndian(natural);
                break;
            case PlcCodecType.UInt32:
                rawValue = BinaryPrimitives.ReadUInt32BigEndian(natural);
                break;
            case PlcCodecType.Float:
                rawValue = BinaryPrimitives.ReadSingleBigEndian(natural);
                break;
            case PlcCodecType.Double:
                rawValue = BinaryPrimitives.ReadDoubleBigEndian(natural);
                break;
            default:
                return PlcCodecResult.Failure(PlcDecodeStatus.UnsupportedType,
                    $"类型 {options.Type} 不是数值类型", words, rawBytes);
        }

        var rawNumber = Convert.ToDouble(rawValue, CultureInfo.InvariantCulture);
        if (IsInvalid(rawNumber, rawValue, options))
        {
            return PlcCodecResult.Failure(PlcDecodeStatus.InvalidValue,
                $"原始值 {FormatDisplay(rawValue, null)} 命中无效值标记 {options.InvalidValue}", words, rawBytes)
            with
            {
                RawValue = rawValue
            };
        }

        var decoded = rawNumber * options.Scale + options.Offset;
        if (double.IsNaN(decoded) || double.IsInfinity(decoded))
        {
            return PlcCodecResult.Failure(PlcDecodeStatus.InvalidValue,
                "缩放后的值不是有限数", words, rawBytes) with
            { RawValue = rawValue };
        }

        return new PlcCodecResult(
            rawValue, decoded, FormatDisplay(decoded, options.Format),
            PlcDecodeStatus.Success, "", PlcQualityCode.Good, words, rawBytes);
    }

    private static PlcCodecResult DecodeText(
        byte[] natural, ushort[] words, byte[] rawBytes, PlcCodecOptions options)
    {
        Encoding encoding;
        try
        {
            encoding = options.Type switch
            {
                PlcCodecType.Ascii => Encoding.ASCII,
                PlcCodecType.Utf8 => new UTF8Encoding(false, true),
                PlcCodecType.Utf16 => new UnicodeEncoding(
                    options.ByteOrder == PlcByteOrder.BigEndian, false, true),
                _ => throw new NotSupportedException($"未知字符串类型 {options.Type}")
            };
        }
        catch (NotSupportedException ex)
        {
            return PlcCodecResult.Failure(PlcDecodeStatus.UnsupportedType, ex.Message, words, rawBytes);
        }

        string text;
        try
        {
            text = encoding.GetString(natural);
        }
        catch (DecoderFallbackException ex)
        {
            return PlcCodecResult.Failure(PlcDecodeStatus.InvalidEncoding,
                $"字符串解码失败：{ex.Message}", words, rawBytes);
        }

        text = text.TrimEnd('\0');
        if (options.InvalidValue is not null && text == options.InvalidValue)
        {
            return PlcCodecResult.Failure(PlcDecodeStatus.InvalidValue,
                $"原始值 {text} 命中无效值标记 {options.InvalidValue}", words, rawBytes) with
            { RawValue = text };
        }

        if (text.Length > options.StringLength)
        {
            text = text[..options.StringLength];
        }

        text = text.Trim();
        return new PlcCodecResult(
            text, text, FormatDisplay(text, options.Format),
            PlcDecodeStatus.Success, "", PlcQualityCode.Good, words, rawBytes);
    }

    private static bool IsInvalid(double rawNumber, object rawValue, PlcCodecOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.InvalidValue))
        {
            return false;
        }

        if (TryParseInvalidNumber(options.InvalidValue, out var sentinel)
            && Math.Abs(rawNumber - sentinel) < double.Epsilon)
        {
            return true;
        }

        return FormatDisplay(rawValue, null) == options.InvalidValue;
    }

    private static bool TryParseInvalidNumber(string text, out double value)
    {
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(text[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex))
        {
            value = hex;
            return true;
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    private static string FormatDisplay(object value, string? format)
        => value is double number
            ? number.ToString(string.IsNullOrWhiteSpace(format) ? "G" : format, CultureInfo.InvariantCulture)
            : value.ToString() ?? "";

    private static bool TryToDouble(object value, out double result)
    {
        switch (value)
        {
            case double d:
                result = d;
                return true;
            case float f:
                result = f;
                return true;
            case IConvertible convertible when value is not string:
                result = convertible.ToDouble(CultureInfo.InvariantCulture);
                return true;
            default:
                result = 0;
                return double.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out result);
        }
    }

    private static byte[] EncodeNumber(double raw, PlcCodecType type, int byteLength, out string? reason)
    {
        reason = null;
        var bytes = new byte[byteLength];
        try
        {
            switch (type)
            {
                case PlcCodecType.Int16:
                    BinaryPrimitives.WriteInt16BigEndian(bytes, checked((short)Math.Round(raw)));
                    break;
                case PlcCodecType.UInt16:
                    BinaryPrimitives.WriteUInt16BigEndian(bytes, checked((ushort)Math.Round(raw)));
                    break;
                case PlcCodecType.Int32:
                    BinaryPrimitives.WriteInt32BigEndian(bytes, checked((int)Math.Round(raw)));
                    break;
                case PlcCodecType.UInt32:
                    BinaryPrimitives.WriteUInt32BigEndian(bytes, checked((uint)Math.Round(raw)));
                    break;
                case PlcCodecType.Float:
                    BinaryPrimitives.WriteSingleBigEndian(bytes, (float)raw);
                    break;
                case PlcCodecType.Double:
                    BinaryPrimitives.WriteDoubleBigEndian(bytes, raw);
                    break;
                default:
                    reason = $"类型 {type} 不是数值类型";
                    break;
            }
        }
        catch (OverflowException ex)
        {
            reason = $"数值 {raw} 超出 {type} 的表示范围：{ex.Message}";
        }

        return reason is null ? bytes : [];
    }

    private static byte[] EncodeText(string text, PlcCodecOptions options, int byteLength)
    {
        var bytes = options.Type switch
        {
            PlcCodecType.Ascii => Encoding.ASCII.GetBytes(text.Select(ch => ch <= 127 ? ch : '?').ToArray()),
            PlcCodecType.Utf8 => Encoding.UTF8.GetBytes(text),
            PlcCodecType.Utf16 => options.ByteOrder == PlcByteOrder.BigEndian
                ? Encoding.BigEndianUnicode.GetBytes(text)
                : Encoding.Unicode.GetBytes(text),
            _ => []
        };

        if (bytes.Length >= byteLength)
        {
            return bytes[..byteLength];
        }

        Array.Resize(ref bytes, byteLength);
        return bytes;
    }

    private static byte[] ToRawBytes(ushort[] words, PlcByteOrder byteOrder)
    {
        var bytes = new byte[words.Length * 2];
        for (var i = 0; i < words.Length; i++)
        {
            if (byteOrder == PlcByteOrder.BigEndian)
            {
                bytes[i * 2] = (byte)(words[i] >> 8);
                bytes[i * 2 + 1] = (byte)words[i];
            }
            else
            {
                bytes[i * 2] = (byte)words[i];
                bytes[i * 2 + 1] = (byte)(words[i] >> 8);
            }
        }

        return bytes;
    }

    /// <summary>把寄存器字节按字序重排成自然大端流（高字在前、字内高字节在前）。</summary>
    private static byte[] ToNaturalBytes(ReadOnlySpan<ushort> words, PlcByteOrder byteOrder, FloatWordOrder wordOrder)
    {
        var raw = ToRawBytes(words.ToArray(), byteOrder);
        var result = new byte[raw.Length];
        for (var offset = 0; offset + 1 < raw.Length; offset += 4)
        {
            // 单字（2 字节）没有字序可换，直接原样带过，不能让循环条件吃掉它。
            if (offset + 3 >= raw.Length)
            {
                result[offset] = raw[offset];
                result[offset + 1] = raw[offset + 1];
                break;
            }

            var a = raw[offset];
            var b = raw[offset + 1];
            var c = raw[offset + 2];
            var d = raw[offset + 3];
            var pair = wordOrder switch
            {
                FloatWordOrder.ABCD => new[] { a, b, c, d },
                FloatWordOrder.BADC => new[] { b, a, d, c },
                FloatWordOrder.CDAB => new[] { c, d, a, b },
                FloatWordOrder.DCBA => new[] { d, c, b, a },
                _ => new[] { a, b, c, d }
            };
            Array.Copy(pair, 0, result, offset, 4);
        }

        return result;
    }

    /// <summary><see cref="ToNaturalBytes"/> 的逆运算，用于把编码后的自然字节流写回寄存器。</summary>
    private static ushort[] FromNaturalBytes(byte[] natural, PlcByteOrder byteOrder, FloatWordOrder wordOrder)
    {
        var raw = new byte[natural.Length];
        for (var offset = 0; offset + 1 < natural.Length; offset += 4)
        {
            if (offset + 3 >= natural.Length)
            {
                raw[offset] = natural[offset];
                raw[offset + 1] = natural[offset + 1];
                break;
            }

            var a = natural[offset];
            var b = natural[offset + 1];
            var c = natural[offset + 2];
            var d = natural[offset + 3];
            var pair = wordOrder switch
            {
                FloatWordOrder.ABCD => new[] { a, b, c, d },
                FloatWordOrder.BADC => new[] { b, a, d, c },
                FloatWordOrder.CDAB => new[] { c, d, a, b },
                FloatWordOrder.DCBA => new[] { d, c, b, a },
                _ => new[] { a, b, c, d }
            };
            Array.Copy(pair, 0, raw, offset, 4);
        }

        var words = new ushort[raw.Length / 2];
        for (var i = 0; i < words.Length; i++)
        {
            words[i] = byteOrder == PlcByteOrder.BigEndian
                ? (ushort)((raw[i * 2] << 8) | raw[i * 2 + 1])
                : (ushort)((raw[i * 2 + 1] << 8) | raw[i * 2]);
        }

        return words;
    }
}
