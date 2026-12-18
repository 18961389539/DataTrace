using System.IO.Hashing;
using System.Security.Cryptography;
using DataTrace.Application.Runtime;
using DataTrace.Application.Storage;

namespace DataTrace.Infrastructure.Storage;

/// <summary>
/// 文件源工站的原始 JSON 归档：按 年/月/日 分目录存放，原样字节落盘（不压缩、不重新序列化），
/// 记录里只留相对路径、大小与 CRC32。
/// </summary>
/// <remarks>
/// 命名用「采集时间 + PLC 读到的托盘码 + 工站」—— JSON 里没有序列号/托盘码，
/// 而设备每件覆写同一个固定文件，所以路径必须自己带唯一性：
/// 撞名时像曲线一样让开一格，绝不覆盖（否则回滚与保留策略删掉的会是别人的那一份）。
/// </remarks>
public sealed class CollectArchiveFileStore : ICollectArchiveStore
{
    private readonly string _root;
    private readonly StorageCapacityOptions _capacity;
    private readonly StorageManifestStore _manifest;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public CollectArchiveFileStore(string root, StorageCapacityOptions? capacity = null)
    {
        _capacity = (capacity ?? new StorageCapacityOptions()).Normalize();
        _root = root;
        Directory.CreateDirectory(_root);
        _manifest = new StorageManifestStore(_root, StorageFileKind.Archive);
    }

    public async Task<(string RelativePath, long FileSize, uint Crc32)> WriteAsync(
        DateTime triggerTime,
        string palletCode,
        int stationId,
        byte[] content,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (content.LongLength > _capacity.MaxArchiveFileBytes)
        {
            throw new IOException($"归档文件超过单文件容量上限（{_capacity.MaxArchiveFileBytes} 字节）");
        }

        var relative = Path.Combine(
            triggerTime.ToString("yyyy"),
            triggerTime.ToString("MM"),
            triggerTime.ToString("dd"),
            $"{triggerTime:yyyyMMddHHmmssfff}_{Truncate(Sanitize(palletCode), 64)}_{stationId}.json");
        var baseFinal = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(baseFinal)!);

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var currentTotal = GetDirectoryBytes();
            if (content.LongLength > _capacity.MaxArchiveTotalBytes - currentTotal)
            {
                throw new IOException($"归档存储目录容量不足（已用 {currentTotal}，本次 {content.LongLength}，上限 {_capacity.MaxArchiveTotalBytes} 字节）");
            }

            // 先写临时文件再改名：进程中途被打断时不会留下一个内容只写了一半、
            // 却已经记进库的"原始数据"。
            var finalFull = await StorageIo.WriteUniqueAsync(
                baseFinal,
                async stream => await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);

            var relativePath = StorageIo.NormalizeRelativePath(Path.GetRelativePath(_root, finalFull));
            var crc = Crc32.HashToUInt32(content);
            var sha256 = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
            await RecordManifestAsync(
                relativePath,
                $"{palletCode}|{stationId}",
                triggerTime,
                content.LongLength,
                crc,
                sha256).ConfigureAwait(false);
            return (relativePath, content.LongLength, crc);
        }
        finally
        {
            _writeGate.Release();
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
                StorageFileKind.Archive,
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
        }
    }

    public async Task<byte[]> ReadAsync(string relativePath, uint? expectedCrc = null, CancellationToken cancellationToken = default)
    {
        var full = StorageIo.ResolveUnderRoot(_root, relativePath);
        var info = new FileInfo(full);
        if (info.Length > _capacity.MaxArchiveFileBytes)
        {
            throw new InvalidDataException("归档文件超过单文件容量上限");
        }

        var bytes = await File.ReadAllBytesAsync(full, cancellationToken).ConfigureAwait(false);

        // 损坏与缺失必须区分开：都报"文件缺失"的话，现场会去查备份而不是查磁盘。
        if (expectedCrc is { } expected && Crc32.HashToUInt32(bytes) != expected)
        {
            throw new InvalidDataException("归档文件校验失败：CRC 与入库值不一致");
        }

        return bytes;
    }

    public async Task DeleteFileAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var full = StorageIo.ResolveUnderRoot(_root, relativePath);
        if (File.Exists(full))
        {
            File.Delete(full);
        }

        try
        {
            await _manifest.RemoveAsync(relativePath).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public async Task DeleteMonthAsync(string yyyy, string mm, CancellationToken cancellationToken = default)
    {
        ValidateMonthPart(yyyy, 4, nameof(yyyy));
        ValidateMonthPart(mm, 2, nameof(mm));
        var dir = Path.Combine(_root, yyyy, mm);
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }

        try
        {
            await _manifest.RemovePrefixAsync($"{yyyy}/{mm}/").ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private long GetDirectoryBytes()
    {
        if (!Directory.Exists(_root))
        {
            return 0;
        }

        long total = 0;
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(_root, file);
            if (relative.StartsWith("_meta" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || relative.StartsWith("_quarantine" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                total = checked(total + new FileInfo(file).Length);
            }
            catch (FileNotFoundException)
            {
            }
        }

        return total;
    }

    private static string Sanitize(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray();
        var text = new string(chars).Trim();
        return text.Length == 0 ? "nopallet" : text;
    }

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength];

    private static void ValidateMonthPart(string value, int length, string name)
    {
        if (value is null || value.Length != length || !value.All(char.IsAsciiDigit))
        {
            throw new ArgumentException($"非法月份路径片段：{name}", name);
        }
    }
}
