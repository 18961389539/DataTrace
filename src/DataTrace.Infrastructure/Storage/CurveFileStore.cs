using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;
using System.Security.Cryptography;
using System.Text;
using DataTrace.Application.Runtime;
using DataTrace.Application.Storage;
using DataTrace.Domain.Enums;

namespace DataTrace.Infrastructure.Storage;

public sealed class CurveFileStore : ICurveFileStore, IStorageUsageStore
{
    private readonly string _root;
    private readonly StorageCapacityOptions _capacity;
    private readonly StorageManifestStore _manifest;
    private readonly StorageUsageLedger _usage;
    private const byte Version = 2;

    /// <summary>单条序列的点数上限。仅用于挡住损坏文件里的非法长度，远高于任何真实配置。</summary>
    private const int MaxPointsPerSeries = 1_000_000;

    /// <summary>单条曲线的序列数上限，同为防御性上限。</summary>
    private const int MaxSeriesPerCurve = 64;
    private const int MaxCompressedBytes = 32 * 1024 * 1024;
    private const int MaxExpandedBytes = 64 * 1024 * 1024;

    private static readonly byte[] Magic = "DTCR"u8.ToArray();

    public CurveFileStore(string root, StorageCapacityOptions? capacity = null)
    {
        _capacity = (capacity ?? new StorageCapacityOptions()).Normalize();
        _root = root;
        Directory.CreateDirectory(_root);
        _manifest = new StorageManifestStore(_root, StorageFileKind.Curve);
        _usage = new StorageUsageLedger(_root, StorageFileKind.Curve, _capacity.MaxCurveTotalBytes, _capacity.MinFreeDiskBytes);
        _usage.Initialize();
    }

    public Task<StorageUsageSnapshot> GetUsageAsync(CancellationToken cancellationToken = default)
        => _usage.GetSnapshotAsync(cancellationToken);

    public Task<StorageUsageSnapshot> ReconcileUsageAsync(CancellationToken cancellationToken = default)
        => _usage.ReconcileAsync(cancellationToken);

    public async Task<(string RelativePath, long FileSize, uint Crc32)> WriteAsync(
        DateTime triggerTime,
        string serialNo,
        int stationId,
        int positionIndex,
        string curveCode,
        CurvePayload payload,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var relative = Path.Combine(
            triggerTime.ToString("yyyy"),
            triggerTime.ToString("MM"),
            triggerTime.ToString("dd"),
            $"{triggerTime:yyyyMMddHHmmssfff}_{Truncate(Sanitize(serialNo), 64)}_{stationId}_{positionIndex}_{Truncate(Sanitize(curveCode), 48)}.curve");
        var baseFinal = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(baseFinal)!);

        // 正常写入只读小账本，不遍历历史目录；压缩与临时文件写入在锁外完成，避免工站互相等待。
        await _usage.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        // 绝不覆盖已存在的文件：文件名里没有记录的唯一标识，序列号重复时
        // （配置库回滚/恢复后计数器重发同一号，或人工改库）两条记录会争同一个路径。
        // 覆盖之后再回滚，删掉的就是上一条记录的波形 —— 而它已经不在事务里，救不回来。
        // 撞名就让开一格，本次写的永远是自己那份。
        var finalFull = StorageIo.AvailablePath(baseFinal);
        var tempFull = StorageIo.TempPathFor(finalFull);
        long size = 0;
        var reserved = false;
        try
        {
            var (crc, sha256) = WriteCompressed(tempFull, payload);
            size = new FileInfo(tempFull).Length;
            if (size > _capacity.MaxCurveFileBytes)
            {
                throw new IOException($"曲线文件超过单文件容量上限（{_capacity.MaxCurveFileBytes} 字节）");
            }

            // 临时文件已落盘：预留按实际压缩大小记账并校验总容量/真实磁盘余量。
            await _usage.ReserveAsync(size, tempAlreadyOnDisk: true, cancellationToken).ConfigureAwait(false);
            reserved = true;

            // 发布前再确认一次目标未被并发写入占用；File.Move(overwrite:false) 保证绝不覆盖。
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(tempFull, finalFull, overwrite: false);
                    break;
                }
                catch (IOException) when (File.Exists(finalFull) && attempt < 64)
                {
                    finalFull = StorageIo.AvailablePath(baseFinal);
                }
            }

            // 发布成功：预留转为已用；之后即使清单记录失败也不能把已落盘文件判失败。
            await _usage.CommitAsync(size).ConfigureAwait(false);
            reserved = false;
            var relativePath = StorageIo.NormalizeRelativePath(Path.GetRelativePath(_root, finalFull));
            await RecordManifestAsync(
                relativePath,
                $"{serialNo}|{stationId}|{positionIndex}|{curveCode}",
                triggerTime,
                size,
                crc,
                sha256).ConfigureAwait(false);
            return (relativePath, size, crc);
        }
        catch
        {
            if (reserved)
            {
                await _usage.ReleaseAsync(size).ConfigureAwait(false);
            }

            StorageIo.TryDelete(tempFull);
            throw;
        }
    }

    private async Task RecordManifestAsync(
        string relativePath,
        string businessKey,
        DateTime timestamp,
        long size,
        uint crc,
        string sha256)
    {
        try
        {
            await _manifest.RecordWrittenAsync(new StorageFileManifestEntry(
                relativePath,
                StorageFileKind.Curve,
                businessKey,
                timestamp,
                size,
                crc,
                sha256,
                StorageConsistencyState.Pending,
                DateTime.Now)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 清单是审计与修复辅助：写入失败不能把已经落盘的业务数据判成失败。
        }
    }

    /// <summary>
    /// 序列化直写压缩流并随写算 CRC / SHA-256。不再先在内存里拼出完整 raw 数组
    /// （最坏 64MB 量级）再交给压缩 —— 中间只留压缩器自身的缓冲（性能审查 P2）。
    /// </summary>
    private static (uint Crc32, string Sha256) WriteCompressed(string tempFull, CurvePayload payload)
    {
        var crc32 = new Crc32();
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using (var output = new FileStream(tempFull, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.WriteThrough))
        using (var hashing = new HashingStream(output, crc32, sha256))
        {
            using (var brotli = new BrotliStream(hashing, CompressionLevel.Fastest, leaveOpen: true))
            {
                using var writer = new BinaryWriter(brotli, Encoding.UTF8, leaveOpen: true);
                WritePayloadFields(writer, payload);
                writer.Flush();
            }

            // hashing 在 brotli 之后关闭：帧尾字节也要进 CRC。两者关闭顺序由 using 嵌套保证。
            output.Flush(flushToDisk: true);
        }

        return (
            BinaryPrimitives.ReadUInt32LittleEndian(crc32.GetCurrentHash()),
            Convert.ToHexString(sha256.GetHashAndReset()).ToLowerInvariant());
    }

    public async Task<CurvePayload> ReadAsync(string relativePath, uint? expectedCrc = null, CancellationToken cancellationToken = default)
    {
        var full = StorageIo.ResolveUnderRoot(_root, relativePath);
        var info = new FileInfo(full);
        var maxBytes = Math.Min(MaxCompressedBytes, _capacity.MaxCurveFileBytes);
        if (info.Length > maxBytes)
            throw new InvalidDataException("曲线文件超过压缩大小上限");
        byte[] compressed;
        await using (var inputFile = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, useAsync: true))
        using (var compressedBuffer = new MemoryStream((int)Math.Min(info.Length, maxBytes)))
        {
            var compressedReadChunk = new byte[81920];
            while (true)
            {
                var read = await inputFile.ReadAsync(compressedReadChunk, cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                if (compressedBuffer.Length + read > maxBytes)
                    throw new InvalidDataException("曲线文件超过压缩大小上限");
                await compressedBuffer.WriteAsync(compressedReadChunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
            compressed = compressedBuffer.ToArray();
        }

        // 校验的是压缩后的字节，与写入口径一致。损坏与缺失必须区分开：
        // 都报"文件缺失"的话，现场会去查备份而不是查磁盘。
        if (expectedCrc is { } expected && Crc32.HashToUInt32(compressed) != expected)
        {
            throw new InvalidDataException("曲线文件校验失败：CRC 与入库值不一致");
        }

        using var input = new MemoryStream(compressed);
        using var brotli = new BrotliStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var chunk = new byte[81920];
        while (true)
        {
            var read = await brotli.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (output.Length + read > MaxExpandedBytes)
                throw new InvalidDataException("曲线文件超过解压大小上限");
            await output.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
        return Deserialize(output.ToArray());
    }

    public async Task DeleteFileAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var full = StorageIo.ResolveUnderRoot(_root, relativePath);
        await _usage.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        long size = 0;
        if (File.Exists(full))
        {
            size = new FileInfo(full).Length;
            File.Delete(full);
        }

        await _usage.AdjustDeleteAsync(size, size > 0 ? 1 : 0, cancellationToken).ConfigureAwait(false);
        await RemoveManifestAsync(relativePath).ConfigureAwait(false);
    }

    public async Task DeleteMonthAsync(string yyyy, string mm, CancellationToken cancellationToken = default)
    {
        ValidateMonthPart(yyyy, 4, nameof(yyyy));
        ValidateMonthPart(mm, 2, nameof(mm));
        await _usage.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        var dir = Path.Combine(_root, yyyy, mm);
        long deletedBytes = 0;
        var deletedFiles = 0;
        if (Directory.Exists(dir))
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.curve", SearchOption.AllDirectories))
            {
                try
                {
                    deletedBytes += new FileInfo(file).Length;
                    deletedFiles++;
                }
                catch (FileNotFoundException)
                {
                }
            }

            Directory.Delete(dir, recursive: true);
        }

        await _usage.AdjustDeleteAsync(deletedBytes, deletedFiles, cancellationToken).ConfigureAwait(false);
        await RemoveManifestPrefixAsync($"{yyyy}/{mm}/").ConfigureAwait(false);
    }

    public static byte[] Serialize(CurvePayload payload)
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WritePayloadFields(writer, payload);
        writer.Flush();
        return ms.ToArray();
    }

    /// <summary>字段布局的唯一写入口：文件直写与内存 Serialize 共用，两端口径永不漂移。</summary>
    private static void WritePayloadFields(BinaryWriter writer, CurvePayload payload)
    {
        writer.Write(Magic);
        writer.Write(Version);
        writer.Write(payload.PointCount);
        writer.Write(payload.Series.Count);
        foreach (var series in payload.Series)
        {
            var nameBytes = Encoding.UTF8.GetBytes(series.Name);
            writer.Write((ushort)nameBytes.Length);
            writer.Write(nameBytes);
            writer.Write((byte)series.Role);
            writer.Write(series.IsDiscrete);
            writer.Write(series.Values.Length);
            foreach (var v in series.Values)
            {
                writer.Write(v);
            }
        }
    }

    public static CurvePayload Deserialize(byte[] data)
    {
        using var ms = new MemoryStream(data);
        using var reader = new BinaryReader(ms, Encoding.UTF8);
        var magic = reader.ReadBytes(4);
        if (magic.Length != 4 || magic[0] != Magic[0] || magic[1] != Magic[1] || magic[2] != Magic[2] || magic[3] != Magic[3])
        {
            throw new InvalidDataException("曲线文件头损坏");
        }

        var version = reader.ReadByte();
        if (version is not (1 or Version))
        {
            throw new InvalidDataException($"不支持的曲线版本 {version}");
        }

        var pointCount = reader.ReadInt32();
        var seriesCount = reader.ReadInt32();
        if (pointCount < 0 || pointCount > MaxPointsPerSeries)
        {
            throw new InvalidDataException($"曲线点数非法：{pointCount}");
        }

        if (seriesCount < 0 || seriesCount > MaxSeriesPerCurve)
        {
            throw new InvalidDataException($"曲线序列数非法：{seriesCount}");
        }

        var series = new List<CurveSeriesPayload>(seriesCount);
        for (var i = 0; i < seriesCount; i++)
        {
            var nameLen = reader.ReadUInt16();
            var name = Encoding.UTF8.GetString(reader.ReadBytes(nameLen));
            var role = (SeriesRole)reader.ReadByte();
            var isDiscrete = version >= 2 && reader.ReadBoolean();
            var n = reader.ReadInt32();
            // 长度先校验再分配：损坏文件里的长度字段是任意的，
            // 直接 new float[n] 会变成一次大内存分配（或直接抛 OverflowException）。
            if (n < 0 || n > MaxPointsPerSeries)
            {
                throw new InvalidDataException($"曲线序列点数非法：{n}");
            }

            var values = new float[n];
            for (var j = 0; j < n; j++)
            {
                values[j] = reader.ReadSingle();
            }

            series.Add(new CurveSeriesPayload { Name = name, Role = role, Values = values, IsDiscrete = isDiscrete });
        }

        return new CurvePayload { PointCount = pointCount, Series = series };
    }

    private async Task RemoveManifestAsync(string relativePath)
    {
        try
        {
            await _manifest.RemoveAsync(relativePath).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private async Task RemoveManifestPrefixAsync(string prefix)
    {
        try
        {
            await _manifest.RemovePrefixAsync(prefix).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void ValidateMonthPart(string value, int length, string name)
    {
        if (value is null || value.Length != length || !value.All(char.IsAsciiDigit))
        {
            throw new ArgumentException($"非法月份路径片段：{name}", name);
        }
    }

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength];

    private static string Sanitize(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray();
        return new string(chars);
    }

    /// <summary>
    /// 把写过的每个字节喂给 CRC32 与 SHA-256。与 Crc32.HashToUInt32（对整个文件内容）同值：
    /// 字节序按 little-endian 取回，读回路径的 expectedCrc 校验就是这条一致性的验收口。
    /// </summary>
    private sealed class HashingStream(Stream inner, Crc32 crc, IncrementalHash sha256) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        private void Append(ReadOnlySpan<byte> buffer)
        {
            crc.Append(buffer);
            sha256.AppendData(buffer);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Append(buffer.AsSpan(offset, count));
            inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Append(buffer);
            inner.Write(buffer);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Append(buffer.Span);
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => await WriteAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
    }
}
