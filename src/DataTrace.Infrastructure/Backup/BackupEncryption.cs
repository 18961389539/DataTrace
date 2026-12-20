using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DataTrace.Infrastructure.Backup;

public sealed class BackupEncryptionException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>备份加密密钥（版本化）；密钥只允许来自数据目录外的密钥文件或环境变量。</summary>
public sealed record BackupEncryptionKey(
    int Version,
    [property: JsonConverter(typeof(Base64KeyConverter))] byte[] Key,
    DateTimeOffset CreatedAtUtc)
{
    public const int RequiredKeyBytes = 32;
}

public sealed class Base64KeyConverter : JsonConverter<byte[]>
{
    public override byte[] Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var text = reader.GetString() ?? "";
        var bytes = Convert.FromBase64String(text);
        if (bytes.Length != BackupEncryptionKey.RequiredKeyBytes)
        {
            throw new BackupEncryptionException($"备份加密密钥必须为 {BackupEncryptionKey.RequiredKeyBytes} 字节（AES-256）");
        }

        return bytes;
    }

    public override void Write(Utf8JsonWriter writer, byte[] value, JsonSerializerOptions options)
        => writer.WriteStringValue(Convert.ToBase64String(value));
}

public sealed class BackupKeyRingFile
{
    public int CurrentVersion { get; set; }
    public List<BackupEncryptionKey> Keys { get; set; } = [];
}

/// <summary>
/// 备份密钥环：支持多版本、当前版本与轮换；密钥外置在仓库之外的文件中。
/// 加密用 CurrentVersion，解密按文件头记录的 KeyVersion 取密钥。
/// </summary>
public sealed class BackupKeyRing
{
    private readonly Dictionary<int, byte[]> _keys;

    public BackupKeyRing(IEnumerable<BackupEncryptionKey> keys, int currentVersion)
    {
        var list = keys?.ToList() ?? [];
        if (list.Count == 0)
        {
            throw new BackupEncryptionException("备份密钥环为空");
        }

        _keys = new Dictionary<int, byte[]>();
        foreach (var key in list)
        {
            if (key.Key is null || key.Key.Length != BackupEncryptionKey.RequiredKeyBytes)
            {
                throw new BackupEncryptionException($"密钥版本 {key.Version} 长度非法");
            }

            if (!_keys.TryAdd(key.Version, key.Key.ToArray()))
            {
                throw new BackupEncryptionException($"密钥版本重复：{key.Version}");
            }
        }

        if (!_keys.ContainsKey(currentVersion))
        {
            throw new BackupEncryptionException($"当前密钥版本不存在：{currentVersion}");
        }

        CurrentVersion = currentVersion;
        KeyVersions = _keys.Keys.OrderBy(x => x).ToList();
    }

    public int CurrentVersion { get; }
    public IReadOnlyList<int> KeyVersions { get; }

    public byte[] GetKey(int version)
    {
        if (!_keys.TryGetValue(version, out var key))
        {
            throw new BackupEncryptionException($"缺少备份密钥版本 {version}，无法解密或校验");
        }

        return key.ToArray();
    }

    public bool HasKey(int version) => _keys.ContainsKey(version);

    /// <summary>轮换：生成新版本密钥并切换为当前版本；旧版本保留用于解密历史备份。</summary>
    public BackupKeyRing Rotate(byte[]? newKey = null)
    {
        var key = newKey ?? RandomNumberGenerator.GetBytes(BackupEncryptionKey.RequiredKeyBytes);
        if (key.Length != BackupEncryptionKey.RequiredKeyBytes)
        {
            throw new BackupEncryptionException($"备份加密密钥必须为 {BackupEncryptionKey.RequiredKeyBytes} 字节");
        }

        var nextVersion = _keys.Keys.Max() + 1;
        var list = _keys.Select(kv => new BackupEncryptionKey(kv.Key, kv.Value.ToArray(), DateTimeOffset.UtcNow))
            .ToList();
        list.Add(new BackupEncryptionKey(nextVersion, key.ToArray(), DateTimeOffset.UtcNow));
        return new BackupKeyRing(list, nextVersion);
    }

    public static BackupKeyRing LoadFromFile(string keyFilePath)
    {
        if (string.IsNullOrWhiteSpace(keyFilePath) || !File.Exists(keyFilePath))
        {
            throw new BackupEncryptionException($"备份密钥文件不存在：{keyFilePath}");
        }

        var json = File.ReadAllText(keyFilePath);
        var file = JsonSerializer.Deserialize<BackupKeyRingFile>(json, JsonOptions)
                   ?? throw new BackupEncryptionException("备份密钥文件解析失败");
        return new BackupKeyRing(file.Keys, file.CurrentVersion);
    }

    /// <summary>从环境变量读取 JSON 格式密钥环（推荐部署时通过密钥管理系统注入）。</summary>
    public static BackupKeyRing LoadFromEnvironment(string variableName)
    {
        var json = Environment.GetEnvironmentVariable(variableName);
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new BackupEncryptionException($"环境变量 {variableName} 未配置备份密钥环");
        }

        var file = JsonSerializer.Deserialize<BackupKeyRingFile>(json, JsonOptions)
                   ?? throw new BackupEncryptionException("环境变量中的备份密钥环解析失败");
        return new BackupKeyRing(file.Keys, file.CurrentVersion);
    }

    /// <summary>把密钥环写入外部密钥文件（仅用于密钥初始化/轮换运维命令，测试中写到临时目录）。</summary>
    public void SaveToFile(string keyFilePath)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(keyFilePath));
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var file = new BackupKeyRingFile
        {
            CurrentVersion = CurrentVersion,
            Keys = _keys.OrderBy(kv => kv.Key)
                .Select(kv => new BackupEncryptionKey(kv.Key, kv.Value.ToArray(), DateTimeOffset.UtcNow))
                .ToList()
        };
        File.WriteAllText(keyFilePath, JsonSerializer.Serialize(file, JsonOptions));
    }

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

/// <summary>备份文件加密描述：记录密钥版本、分块大小与明密文哈希，恢复前用于完整性校验。</summary>
public sealed record EncryptedBackupFileDescriptor(
    string OriginalRelativePath,
    string EncryptedRelativePath,
    long PlaintextSize,
    long EncryptedSize,
    string PlaintextSha256,
    string CiphertextSha256,
    int KeyVersion,
    int ChunkSize);

public sealed class BackupEncryptionManifest
{
    public string FormatVersion { get; set; } = "1";
    public string Algorithm { get; set; } = BackupFileEncryption.AlgorithmName;
    public int KeyVersion { get; set; }
    public int ChunkSize { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public List<EncryptedBackupFileDescriptor> Files { get; set; } = [];
}

public sealed record BackupIntegrityReport(
    bool Success,
    int KeyVersion,
    int VerifiedFiles,
    long VerifiedBytes,
    IReadOnlyList<string> Errors);

/// <summary>
/// 备份文件 AES-256-GCM 分块加密实现：每块独立 nonce 与认证标签，头部绑定密钥版本；
/// 恢复前可先调用校验接口，验证密钥版本存在、GCM 认证通过、明文哈希一致。
/// </summary>
public static class BackupFileEncryption
{
    public const string AlgorithmName = "AES-256-GCM";
    public const string EncryptedExtension = ".dtbe";
    public const string ManifestFileName = "encryption.manifest.json";
    public const int DefaultChunkSize = 1024 * 1024;
    private const int HeaderSize = 4 + 1 + 4 + 4 + 8;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private static readonly byte[] Magic = "DTB1"u8.ToArray();

    public static async Task<EncryptedBackupFileDescriptor> EncryptFileAsync(
        string sourcePath,
        string destinationPath,
        BackupKeyRing keyRing,
        int chunkSize = DefaultChunkSize,
        string? originalRelativePath = null,
        CancellationToken cancellationToken = default)
    {
        chunkSize = Math.Clamp(chunkSize, 4096, 64 * 1024 * 1024);
        var keyVersion = keyRing.CurrentVersion;
        var key = keyRing.GetKey(keyVersion);
        var noncePrefix = RandomNumberGenerator.GetBytes(8);
        var header = BuildHeader(keyVersion, chunkSize, noncePrefix);
        var plaintextHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var ciphertextHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long plaintextSize = 0;
        long encryptedSize = 0;

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destinationPath))!);
        await using (var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true))
        await using (var output = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true))
        {
            await output.WriteAsync(header, cancellationToken).ConfigureAwait(false);
            ciphertextHash.AppendData(header);
            encryptedSize += header.Length;

            using var aes = new AesGcm(key, TagSize);
            var buffer = new byte[chunkSize];
            var lengthBuffer = new byte[4];
            var counter = 0u;
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(0, chunkSize), cancellationToken).ConfigureAwait(false)) > 0)
            {
                plaintextHash.AppendData(buffer, 0, read);
                plaintextSize += read;
                var nonce = BuildNonce(noncePrefix, counter);
                var cipher = new byte[read];
                var tag = new byte[TagSize];
                var aad = BuildAad(keyVersion, chunkSize, counter, read);
                aes.Encrypt(nonce, buffer.AsSpan(0, read), cipher, tag, aad);

                BinaryPrimitives.WriteInt32BigEndian(lengthBuffer, read);
                await output.WriteAsync(lengthBuffer, cancellationToken).ConfigureAwait(false);
                await output.WriteAsync(nonce, cancellationToken).ConfigureAwait(false);
                await output.WriteAsync(cipher, cancellationToken).ConfigureAwait(false);
                await output.WriteAsync(tag, cancellationToken).ConfigureAwait(false);

                ciphertextHash.AppendData(lengthBuffer);
                ciphertextHash.AppendData(nonce);
                ciphertextHash.AppendData(cipher);
                ciphertextHash.AppendData(tag);
                encryptedSize += 4 + NonceSize + read + TagSize;
                counter++;
            }

            BinaryPrimitives.WriteInt32BigEndian(lengthBuffer, -1);
            await output.WriteAsync(lengthBuffer, cancellationToken).ConfigureAwait(false);
            ciphertextHash.AppendData(lengthBuffer);
            encryptedSize += 4;
        }

        return new EncryptedBackupFileDescriptor(
            originalRelativePath ?? Path.GetFileName(sourcePath),
            Path.GetFileName(destinationPath),
            plaintextSize,
            encryptedSize,
            Convert.ToHexString(plaintextHash.GetHashAndReset()).ToLowerInvariant(),
            Convert.ToHexString(ciphertextHash.GetHashAndReset()).ToLowerInvariant(),
            keyVersion,
            chunkSize);
    }

    public static async Task DecryptFileAsync(
        string encryptedPath,
        string destinationPath,
        BackupKeyRing keyRing,
        EncryptedBackupFileDescriptor? descriptor = null,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destinationPath))!);
        var tempPath = destinationPath + ".partial-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var input = new FileStream(encryptedPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true))
            await using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true))
            {
                var (noncePrefix, chunkSize, keyVersion) = ReadHeader(await ReadExactAsync(input, HeaderSize, cancellationToken).ConfigureAwait(false));
                var key = keyRing.GetKey(keyVersion);
                using var aes = new AesGcm(key, TagSize);
                using var plainHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var counter = 0u;
                while (true)
                {
                    var lengthBuffer = await ReadExactAsync(input, 4, cancellationToken).ConfigureAwait(false);
                    var length = BinaryPrimitives.ReadInt32BigEndian(lengthBuffer);
                    if (length == -1)
                    {
                        break;
                    }

                    if (length < 0 || length > chunkSize)
                    {
                        throw new BackupEncryptionException("备份密文块长度非法");
                    }

                    var nonce = await ReadExactAsync(input, NonceSize, cancellationToken).ConfigureAwait(false);
                    var cipher = await ReadExactAsync(input, length, cancellationToken).ConfigureAwait(false);
                    var tag = await ReadExactAsync(input, TagSize, cancellationToken).ConfigureAwait(false);
                    var expectedNonce = BuildNonce(noncePrefix, counter);
                    if (!CryptographicOperations.FixedTimeEquals(nonce, expectedNonce))
                    {
                        throw new BackupEncryptionException("备份密文 nonce 顺序异常（文件可能被篡改）");
                    }

                    var plain = new byte[length];
                    try
                    {
                        aes.Decrypt(nonce, cipher, tag, plain, BuildAad(keyVersion, chunkSize, counter, length));
                    }
                    catch (CryptographicException ex)
                    {
                        throw new BackupEncryptionException("备份密文认证失败：密钥错误、密钥版本不匹配或文件被篡改", ex);
                    }

                    plainHash.AppendData(plain);
                    await output.WriteAsync(plain, cancellationToken).ConfigureAwait(false);
                    counter++;
                }

                if (descriptor is not null)
                {
                    var actual = Convert.ToHexString(plainHash.GetHashAndReset()).ToLowerInvariant();
                    if (!string.Equals(actual, descriptor.PlaintextSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new BackupEncryptionException("解密后明文 SHA-256 与清单不一致");
                    }

                    if (descriptor.KeyVersion != keyVersion)
                    {
                        throw new BackupEncryptionException("密文头密钥版本与清单记录不一致");
                    }
                }
            }

            File.Move(tempPath, destinationPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* 清理尽力而为 */ }
            throw;
        }
    }

    public static async Task<BackupEncryptionManifest> EncryptBackupSetAsync(
        string backupSetDirectory,
        BackupKeyRing keyRing,
        int chunkSize = DefaultChunkSize,
        bool removePlaintext = true,
        CancellationToken cancellationToken = default)
    {
        var manifestPath = Path.Combine(backupSetDirectory, ManifestFileName);
        var manifest = new BackupEncryptionManifest
        {
            KeyVersion = keyRing.CurrentVersion,
            ChunkSize = chunkSize,
            CreatedAtUtc = DateTimeOffset.UtcNow
        };

        var files = Directory.EnumerateFiles(backupSetDirectory, "*", SearchOption.AllDirectories)
            .Where(f => !string.Equals(Path.GetFileName(f), ManifestFileName, StringComparison.OrdinalIgnoreCase)
                        && !f.EndsWith(EncryptedExtension, StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(backupSetDirectory, file).Replace('\\', '/');
            var encryptedRelative = relative + EncryptedExtension;
            var destination = Path.Combine(backupSetDirectory, encryptedRelative.Replace('/', Path.DirectorySeparatorChar));
            var descriptor = await EncryptFileAsync(file, destination, keyRing, chunkSize, relative, cancellationToken).ConfigureAwait(false);
            manifest.Files.Add(descriptor with { EncryptedRelativePath = encryptedRelative });
            if (removePlaintext)
            {
                File.Delete(file);
            }
        }

        await File.WriteAllTextAsync(
            manifestPath,
            JsonSerializer.Serialize(manifest, BackupKeyRing.JsonOptions),
            cancellationToken).ConfigureAwait(false);
        return manifest;
    }

    public static async Task<BackupEncryptionManifest> LoadManifestAsync(string backupSetDirectory, CancellationToken cancellationToken = default)
    {
        var manifestPath = Path.Combine(backupSetDirectory, ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            throw new BackupEncryptionException("备份集缺少加密清单 encryption.manifest.json");
        }

        var manifest = JsonSerializer.Deserialize<BackupEncryptionManifest>(
            await File.ReadAllTextAsync(manifestPath, cancellationToken).ConfigureAwait(false),
            BackupKeyRing.JsonOptions);
        if (manifest is null)
        {
            throw new BackupEncryptionException("加密清单解析失败");
        }

        if (!string.Equals(manifest.Algorithm, AlgorithmName, StringComparison.OrdinalIgnoreCase))
        {
            throw new BackupEncryptionException($"不支持的备份加密算法：{manifest.Algorithm}");
        }

        return manifest;
    }

    public static async Task<BackupIntegrityReport> ValidateBackupSetAsync(
        string backupSetDirectory,
        BackupKeyRing keyRing,
        CancellationToken cancellationToken = default)
    {
        var errors = new List<string>();
        BackupEncryptionManifest manifest;
        try
        {
            manifest = await LoadManifestAsync(backupSetDirectory, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new BackupIntegrityReport(false, 0, 0, 0, [ex.Message]);
        }

        if (!keyRing.HasKey(manifest.KeyVersion))
        {
            errors.Add($"缺少密钥版本 {manifest.KeyVersion}，无法验证备份");
        }

        int verified = 0;
        long bytes = 0;
        foreach (var file in manifest.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var encryptedPath = Path.Combine(backupSetDirectory, file.EncryptedRelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(encryptedPath))
            {
                errors.Add($"加密文件缺失：{file.EncryptedRelativePath}");
                continue;
            }

            if (errors.Any(e => e.Contains("缺少密钥版本", StringComparison.Ordinal)))
            {
                continue;
            }

            try
            {
                await using var cipherStream = File.OpenRead(encryptedPath);
                var actualCipher = Convert.ToHexString(await SHA256.HashDataAsync(
                    cipherStream, cancellationToken).ConfigureAwait(false)).ToLowerInvariant();
                if (!string.Equals(actualCipher, file.CiphertextSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new BackupEncryptionException($"密文哈希不一致：{file.EncryptedRelativePath}");
                }

                var temp = Path.Combine(Path.GetTempPath(), $"dt-verify-{Guid.NewGuid():N}.tmp");
                try
                {
                    await DecryptFileAsync(encryptedPath, temp, keyRing, file, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { /* 清理尽力而为 */ }
                }

                verified++;
                bytes += file.PlaintextSize;
            }
            catch (Exception ex) when (ex is BackupEncryptionException or IOException or UnauthorizedAccessException)
            {
                errors.Add($"{file.EncryptedRelativePath}: {ex.Message}");
            }
        }

        return new BackupIntegrityReport(errors.Count == 0, manifest.KeyVersion, verified, bytes, errors);
    }

    public static async Task<IReadOnlyList<string>> DecryptBackupSetAsync(
        string backupSetDirectory,
        BackupKeyRing keyRing,
        string? destinationDirectory = null,
        CancellationToken cancellationToken = default)
    {
        var manifest = await LoadManifestAsync(backupSetDirectory, cancellationToken).ConfigureAwait(false);
        if (!keyRing.HasKey(manifest.KeyVersion))
        {
            throw new BackupEncryptionException($"缺少密钥版本 {manifest.KeyVersion}，恢复前校验失败");
        }

        var destinationRoot = destinationDirectory ?? backupSetDirectory;
        var restored = new List<string>();
        foreach (var file in manifest.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var encryptedPath = Path.Combine(backupSetDirectory, file.EncryptedRelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(encryptedPath))
            {
                throw new BackupEncryptionException($"加密文件缺失：{file.EncryptedRelativePath}");
            }

            var destination = Path.Combine(destinationRoot, file.OriginalRelativePath.Replace('/', Path.DirectorySeparatorChar));
            await DecryptFileAsync(encryptedPath, destination, keyRing, file, cancellationToken).ConfigureAwait(false);
            restored.Add(file.OriginalRelativePath);
        }

        return restored;
    }

    private static byte[] BuildHeader(int keyVersion, int chunkSize, byte[] noncePrefix)
    {
        var header = new byte[HeaderSize];
        Magic.CopyTo(header, 0);
        header[4] = 1;
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(5, 4), keyVersion);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(9, 4), chunkSize);
        noncePrefix.CopyTo(header, 13);
        return header;
    }

    private static (byte[] NoncePrefix, int ChunkSize, int KeyVersion) ReadHeader(byte[] header)
    {
        if (!header.AsSpan(0, 4).SequenceEqual(Magic))
        {
            throw new BackupEncryptionException("不是受支持的备份密文格式");
        }

        if (header[4] != 1)
        {
            throw new BackupEncryptionException($"不支持的密文格式版本：{header[4]}");
        }

        var keyVersion = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(5, 4));
        var chunkSize = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(9, 4));
        if (chunkSize < 4096 || chunkSize > 64 * 1024 * 1024)
        {
            throw new BackupEncryptionException("备份密文分块大小非法");
        }

        var noncePrefix = header.AsSpan(13, 8).ToArray();
        return (noncePrefix, chunkSize, keyVersion);
    }

    private static byte[] BuildNonce(byte[] prefix, uint counter)
    {
        var nonce = new byte[NonceSize];
        prefix.CopyTo(nonce, 0);
        BinaryPrimitives.WriteUInt32BigEndian(nonce.AsSpan(8, 4), counter);
        return nonce;
    }

    private static byte[] BuildAad(int keyVersion, int chunkSize, uint counter, int length)
    {
        var aad = new byte[1 + 4 + 4 + 4 + 4];
        aad[0] = 1;
        BinaryPrimitives.WriteInt32BigEndian(aad.AsSpan(1, 4), keyVersion);
        BinaryPrimitives.WriteInt32BigEndian(aad.AsSpan(5, 4), chunkSize);
        BinaryPrimitives.WriteUInt32BigEndian(aad.AsSpan(9, 4), counter);
        BinaryPrimitives.WriteInt32BigEndian(aad.AsSpan(13, 4), length);
        return aad;
    }

    private static async Task<byte[]> ReadExactAsync(Stream stream, int count, CancellationToken cancellationToken)
    {
        var buffer = new byte[count];
        var offset = 0;
        while (offset < count)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new BackupEncryptionException("备份密文意外截断");
            }

            offset += read;
        }

        return buffer;
    }
}
