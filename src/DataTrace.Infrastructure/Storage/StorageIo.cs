using System.Buffers;
using System.IO.Hashing;
using System.Security.Cryptography;

namespace DataTrace.Infrastructure.Storage;

internal readonly record struct StorageHash(long SizeBytes, uint Crc32, string Sha256);

/// <summary>
/// 存储模块共用的底层 I/O：路径约束、临时文件原子发布、流式哈希。
/// 所有写入都先落到同目录的唯一临时文件，刷盘后再改名发布，避免半截文件被数据库引用。
/// </summary>
internal static class StorageIo
{
    public static string ResolveUnderRoot(string root, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new InvalidDataException("存储文件路径为空");
        }

        if (Path.IsPathRooted(relativePath))
        {
            throw new InvalidDataException("存储文件路径不允许是绝对路径");
        }

        var rootFull = Path.GetFullPath(root)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var full = Path.GetFullPath(Path.Combine(rootFull, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && !full.StartsWith(rootFull + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("存储文件路径越出存储根目录");
        }

        return full;
    }

    public static string EnsureSafeFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)
            || fileName is "." or ".."
            || Path.IsPathRooted(fileName)
            || fileName.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) >= 0)
        {
            throw new InvalidDataException("非法存储文件名");
        }

        return fileName;
    }

    public static string NormalizeRelativePath(string path) => path.Replace('\\', '/');

    /// <summary>写入新文件：目标已存在时让开一格，绝不覆盖已有文件。</summary>
    public static async Task<string> WriteUniqueAsync(
        string baseFinalPath,
        Func<Stream, Task> write,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(baseFinalPath)!);
        for (var attempt = 0; attempt < 64; attempt++)
        {
            var finalPath = AvailablePath(baseFinalPath);
            var tempPath = TempPathFor(finalPath);
            try
            {
                await WriteTempAsync(tempPath, write, cancellationToken).ConfigureAwait(false);
                try
                {
                    File.Move(tempPath, finalPath, overwrite: false);
                    return finalPath;
                }
                catch (IOException) when (File.Exists(finalPath))
                {
                    TryDelete(tempPath);
                }
            }
            catch
            {
                TryDelete(tempPath);
                throw;
            }
        }

        throw new IOException("存储文件写入冲突，无法分配唯一文件名");
    }

    /// <summary>原子替换既有文件（旁车、索引、清单）：写临时文件后改名覆盖。</summary>
    public static async Task WriteAtomicAsync(
        string finalPath,
        Func<Stream, Task> write,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
        var tempPath = TempPathFor(finalPath);
        try
        {
            await WriteTempAsync(tempPath, write, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, finalPath, overwrite: true);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    public static void WriteAtomicBytes(string finalPath, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
        var tempPath = TempPathFor(finalPath);
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, finalPath, overwrite: true);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    public static async Task<StorageHash> ComputeHashAsync(string path, CancellationToken cancellationToken)
    {
        var crc = new Crc32();
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            await using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
                crc.Append(buffer.AsSpan(0, read));
                sha.AppendData(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return new StorageHash(
            total,
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(crc.GetCurrentHash()),
            Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant());
    }

    public static string AvailablePath(string path)
    {
        if (!File.Exists(path))
        {
            return path;
        }

        var directory = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        for (var i = 2; ; i++)
        {
            var candidate = Path.Combine(directory, $"{stem}-{i}{extension}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    public static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    internal static string TempPathFor(string finalPath)
        => $"{finalPath}.{Guid.NewGuid():N}.tmp";

    internal static async Task WriteTempAsync(string tempPath, Func<Stream, Task> write, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            tempPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            81920,
            FileOptions.Asynchronous | FileOptions.WriteThrough);
        await write(stream).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        stream.Flush(flushToDisk: true);
    }
}
