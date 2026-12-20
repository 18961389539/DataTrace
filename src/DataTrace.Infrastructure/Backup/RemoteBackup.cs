using System.Security.Cryptography;
using System.Text.Json;

namespace DataTrace.Infrastructure.Backup;

public enum RemoteBackupTargetKind
{
    NasShare = 0,
    SmbShare = 1,
    Sftp = 2,
    ObjectStorage = 3,
    OffsiteDirectory = 4
}

/// <summary>远程备份目标：NAS/SMB/SFTP/对象存储/异地目录；凭据只保存外部引用，不落明文。</summary>
public sealed record RemoteBackupTarget(
    string Id,
    string Name,
    RemoteBackupTargetKind Kind,
    string Location,
    string? Prefix = null,
    string? CredentialReference = null,
    bool Enabled = true,
    bool RequireTls = false,
    int MaxRetries = 2,
    bool Offsite = true)
{
    public string SafeDisplayName => $"{Name} ({Kind})";
}

/// <summary>远程备份单文件传输结果。</summary>
public sealed record RemoteBackupTransferResult(
    string RelativePath,
    long SizeBytes,
    string Sha256,
    bool Success,
    string? Error = null,
    int Attempts = 1);

/// <summary>远程存储后端抽象：SFTP/对象存储/共享目录由具体实现提供字节流或路径操作。</summary>
public interface IRemoteBackupTransport
{
    RemoteBackupTargetKind Kind { get; }
    Task<string> PutAsync(RemoteBackupTarget target, string relativePath, Stream content, string contentType, CancellationToken cancellationToken = default);
    Task<Stream?> OpenReadAsync(RemoteBackupTarget target, string relativePath, CancellationToken cancellationToken = default);
    Task<bool> ExistsAsync(RemoteBackupTarget target, string relativePath, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> ListAsync(RemoteBackupTarget target, string prefix, CancellationToken cancellationToken = default);
    Task DeleteAsync(RemoteBackupTarget target, string relativePath, CancellationToken cancellationToken = default);
    Task<bool> TestConnectionAsync(RemoteBackupTarget target, CancellationToken cancellationToken = default);
}

/// <summary>本地/挂载目录传输：适用于 NAS 挂载点、SMB UNC 路径与异地同步目录。</summary>
public sealed class LocalDirectoryRemoteTransport : IRemoteBackupTransport
{
    public RemoteBackupTargetKind Kind => RemoteBackupTargetKind.OffsiteDirectory;

    public bool Supports(RemoteBackupTargetKind kind)
        => kind is RemoteBackupTargetKind.NasShare or RemoteBackupTargetKind.SmbShare
            or RemoteBackupTargetKind.OffsiteDirectory or RemoteBackupTargetKind.Sftp or RemoteBackupTargetKind.ObjectStorage;

    public Task<string> PutAsync(RemoteBackupTarget target, string relativePath, Stream content, string contentType, CancellationToken cancellationToken = default)
    {
        var destination = ResolvePath(target, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temp = destination + ".partial-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                content.CopyTo(output);
            }

            File.Move(temp, destination, overwrite: true);
            return Task.FromResult(destination);
        }
        catch
        {
            try { File.Delete(temp); } catch { /* 清理尽力而为 */ }
            throw;
        }
    }

    public Task<Stream?> OpenReadAsync(RemoteBackupTarget target, string relativePath, CancellationToken cancellationToken = default)
    {
        var path = ResolvePath(target, relativePath);
        return Task.FromResult<Stream?>(File.Exists(path) ? File.OpenRead(path) : null);
    }

    public Task<bool> ExistsAsync(RemoteBackupTarget target, string relativePath, CancellationToken cancellationToken = default)
        => Task.FromResult(File.Exists(ResolvePath(target, relativePath)));

    public Task<IReadOnlyList<string>> ListAsync(RemoteBackupTarget target, string prefix, CancellationToken cancellationToken = default)
    {
        var root = ResolveRoot(target);
        var results = new List<string>();
        if (!Directory.Exists(root))
        {
            return Task.FromResult<IReadOnlyList<string>>(results);
        }

        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (string.IsNullOrWhiteSpace(prefix) || relative.StartsWith(prefix.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase) || relative.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(relative);
            }
        }

        return Task.FromResult<IReadOnlyList<string>>(results.OrderBy(x => x, StringComparer.Ordinal).ToList());
    }

    public Task DeleteAsync(RemoteBackupTarget target, string relativePath, CancellationToken cancellationToken = default)
    {
        var path = ResolvePath(target, relativePath);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        return Task.CompletedTask;
    }

    public Task<bool> TestConnectionAsync(RemoteBackupTarget target, CancellationToken cancellationToken = default)
    {
        try
        {
            var root = ResolveRoot(target);
            Directory.CreateDirectory(root);
            var probe = Path.Combine(root, $".probe-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return Task.FromResult(true);
        }
        catch
        {
            return Task.FromResult(false);
        }
    }

    private static string ResolveRoot(RemoteBackupTarget target)
    {
        if (string.IsNullOrWhiteSpace(target.Location))
        {
            throw new InvalidOperationException("远程备份目标缺少位置配置");
        }

        var location = target.Location.Trim();
        if (string.IsNullOrWhiteSpace(target.Prefix))
        {
            return location;
        }

        return Path.Combine(location, target.Prefix.Trim().Replace('/', Path.DirectorySeparatorChar));
    }

    private static string ResolvePath(RemoteBackupTarget target, string relativePath)
    {
        var root = Path.GetFullPath(ResolveRoot(target));
        var combined = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!combined.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"远程路径越界：{relativePath}");
        }

        return combined;
    }
}

/// <summary>可注入后端的远程传输（SFTP/对象存储/测试替身）：把具体协议留给部署适配器。</summary>
public interface IRemoteBackupEndpoint
{
    Task UploadAsync(RemoteBackupTarget target, string relativePath, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default);
    Task<byte[]?> DownloadAsync(RemoteBackupTarget target, string relativePath, CancellationToken cancellationToken = default);
    Task<bool> ExistsAsync(RemoteBackupTarget target, string relativePath, CancellationToken cancellationToken = default);
    Task DeleteAsync(RemoteBackupTarget target, string relativePath, CancellationToken cancellationToken = default);
    Task<bool> ProbeAsync(RemoteBackupTarget target, CancellationToken cancellationToken = default);
}

public sealed class EndpointRemoteTransport(RemoteBackupTargetKind kind, IRemoteBackupEndpoint endpoint) : IRemoteBackupTransport
{
    public RemoteBackupTargetKind Kind => kind;

    public async Task<string> PutAsync(RemoteBackupTarget target, string relativePath, Stream content, string contentType, CancellationToken cancellationToken = default)
    {
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        await endpoint.UploadAsync(target, relativePath, buffer.ToArray(), cancellationToken).ConfigureAwait(false);
        return $"{target.Location.TrimEnd('/')}/{relativePath}";
    }

    public async Task<Stream?> OpenReadAsync(RemoteBackupTarget target, string relativePath, CancellationToken cancellationToken = default)
    {
        var data = await endpoint.DownloadAsync(target, relativePath, cancellationToken).ConfigureAwait(false);
        return data is null ? null : new MemoryStream(data);
    }

    public Task<bool> ExistsAsync(RemoteBackupTarget target, string relativePath, CancellationToken cancellationToken = default)
        => endpoint.ExistsAsync(target, relativePath, cancellationToken);

    public Task<IReadOnlyList<string>> ListAsync(RemoteBackupTarget target, string prefix, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<string>>([]);

    public Task DeleteAsync(RemoteBackupTarget target, string relativePath, CancellationToken cancellationToken = default)
        => endpoint.DeleteAsync(target, relativePath, cancellationToken);

    public Task<bool> TestConnectionAsync(RemoteBackupTarget target, CancellationToken cancellationToken = default)
        => endpoint.ProbeAsync(target, cancellationToken);
}

public sealed record RemoteReplicationItem(
    string RelativePath,
    long SizeBytes,
    string Sha256,
    bool Success,
    int Attempts,
    string? Error);

public sealed record RemoteReplicationResult(
    string TargetId,
    string TargetName,
    DateTime StartedAtUtc,
    DateTime FinishedAtUtc,
    bool Success,
    int UploadedFiles,
    long UploadedBytes,
    IReadOnlyList<RemoteReplicationItem> Items,
    string? Error = null);

public sealed record RemoteReplicationJournalEntry(
    DateTime AtUtc,
    string BackupSetName,
    string TargetId,
    bool Success,
    int UploadedFiles,
    long UploadedBytes,
    string? Error);

public sealed class RemoteBackupException(string message) : IOException(message);

/// <summary>
/// 远程备份复制器：备份集完成后逐个目标上传并校验 SHA-256，记录复制日志；
/// 任一目标失败只影响该目标，不破坏本地备份，同时汇总失败原因供告警。
/// </summary>
public sealed class RemoteBackupReplicator
{
    private readonly IReadOnlyList<IRemoteBackupTransport> _transports;
    private readonly string _journalPath;
    private readonly object _gate = new();
    private readonly List<RemoteReplicationJournalEntry> _journal = [];

    public RemoteBackupReplicator(IEnumerable<IRemoteBackupTransport>? transports = null, string? journalPath = null)
    {
        _transports = (transports ?? [new LocalDirectoryRemoteTransport()]).ToList();
        _journalPath = journalPath ?? "";
    }

    public IReadOnlyList<RemoteReplicationJournalEntry> Journal
    {
        get { lock (_gate) return _journal.ToList(); }
    }

    /// <summary>校验目标配置：禁止只有与数据目录同盘的本地目录还声明为异地。</summary>
    public static IReadOnlyList<string> ValidateTarget(RemoteBackupTarget target, string? dataRoot)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(target.Id)) errors.Add("目标 ID 不能为空");
        if (string.IsNullOrWhiteSpace(target.Name)) errors.Add("目标名称不能为空");
        if (string.IsNullOrWhiteSpace(target.Location)) errors.Add("目标位置不能为空");
        if (target.MaxRetries < 0) errors.Add("重试次数不能为负");
        if (target.Kind is RemoteBackupTargetKind.Sftp or RemoteBackupTargetKind.ObjectStorage)
        {
            if (string.IsNullOrWhiteSpace(target.CredentialReference))
            {
                errors.Add($"{target.Kind} 目标必须通过外部凭据引用配置凭据");
            }

            if (target.RequireTls && target.Location.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add("要求 TLS 时不能使用明文 http 地址");
            }
        }

        if (target.Offsite && !string.IsNullOrWhiteSpace(dataRoot)
            && !string.IsNullOrWhiteSpace(target.Location)
            && Path.IsPathRooted(target.Location)
            && Path.GetPathRoot(Path.GetFullPath(target.Location)) is { } targetRoot
            && Path.GetPathRoot(Path.GetFullPath(dataRoot)) is { } dataDrive
            && string.Equals(targetRoot, dataDrive, StringComparison.OrdinalIgnoreCase)
            && !target.Location.Contains("\\\\", StringComparison.Ordinal)
            && target.Kind is RemoteBackupTargetKind.OffsiteDirectory or RemoteBackupTargetKind.NasShare)
        {
            errors.Add("本地同盘目录不能作为唯一的异地备份目标（硬盘损坏会同时丢失源与备份）");
        }

        return errors;
    }

    public async Task<IReadOnlyList<RemoteReplicationResult>> ReplicateAsync(
        string backupSetDirectory,
        IEnumerable<RemoteBackupTarget> targets,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupSetDirectory);
        if (!Directory.Exists(backupSetDirectory))
        {
            throw new DirectoryNotFoundException($"备份集目录不存在：{backupSetDirectory}");
        }

        var setName = Path.GetFileName(Path.TrimEndingDirectorySeparator(backupSetDirectory));
        var results = new List<RemoteReplicationResult>();
        var files = Directory.EnumerateFiles(backupSetDirectory, "*", SearchOption.AllDirectories)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

        foreach (var target in (targets ?? []).Where(t => t is not null && t.Enabled))
        {
            var transport = _transports.FirstOrDefault(t => t.Kind == target.Kind)
                            ?? _transports.FirstOrDefault(t => t is LocalDirectoryRemoteTransport)
                            ?? throw new RemoteBackupException($"未注册远程备份传输：{target.Kind}");
            var started = DateTime.UtcNow;
            var items = new List<RemoteReplicationItem>();
            long uploadedBytes = 0;
            string? error = null;

            try
            {
                if (!await transport.TestConnectionAsync(target, cancellationToken).ConfigureAwait(false))
                {
                    throw new RemoteBackupException($"远程备份目标不可达：{target.SafeDisplayName}");
                }

                foreach (var file in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var relative = Path.GetRelativePath(backupSetDirectory, file).Replace('\\', '/');
                    var bytes = await File.ReadAllBytesAsync(file, cancellationToken).ConfigureAwait(false);
                    var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                    var attempts = 0;
                    string? lastError = null;
                    var success = false;
                    while (attempts <= target.MaxRetries && !success)
                    {
                        attempts++;
                        try
                        {
                            using var stream = new MemoryStream(bytes);
                            await transport.PutAsync(target, relative, stream, GuessContentType(relative), cancellationToken).ConfigureAwait(false);
                            // 上传后校验：存在且可读时对比哈希，防止网络截断。
                            using var remote = await transport.OpenReadAsync(target, relative, cancellationToken).ConfigureAwait(false);
                            if (remote is null)
                            {
                                throw new RemoteBackupException("上传后远程文件不存在");
                            }

                            using var verifyBuffer = new MemoryStream();
                            await remote.CopyToAsync(verifyBuffer, cancellationToken).ConfigureAwait(false);
                            var remoteSha = Convert.ToHexString(SHA256.HashData(verifyBuffer.ToArray())).ToLowerInvariant();
                            if (!string.Equals(remoteSha, sha, StringComparison.OrdinalIgnoreCase))
                            {
                                throw new RemoteBackupException("远程文件 SHA-256 校验不一致");
                            }

                            success = true;
                        }
                        catch (Exception ex) when (ex is IOException or RemoteBackupException or HttpRequestException or OperationCanceledException)
                        {
                            lastError = ex.Message;
                            if (attempts <= target.MaxRetries)
                            {
                                await Task.Delay(TimeSpan.FromMilliseconds(50 * attempts), cancellationToken).ConfigureAwait(false);
                            }
                        }
                    }

                    items.Add(new RemoteReplicationItem(relative, bytes.LongLength, sha, success, attempts, success ? null : lastError));
                    if (success)
                    {
                        uploadedBytes += bytes.LongLength;
                    }
                    else
                    {
                        error ??= $"{relative}: {lastError}";
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error ??= ex.Message;
            }

            var result = new RemoteReplicationResult(
                target.Id,
                target.Name,
                started,
                DateTime.UtcNow,
                error is null && items.All(i => i.Success),
                items.Count(i => i.Success),
                uploadedBytes,
                items,
                error);
            results.Add(result);
            AppendJournal(new RemoteReplicationJournalEntry(
                DateTime.UtcNow, setName, target.Id, result.Success, result.UploadedFiles, result.UploadedBytes, result.Error));
        }

        return results;
    }

    public void AppendJournal(RemoteReplicationJournalEntry entry)
    {
        lock (_gate)
        {
            _journal.Add(entry);
            if (_journal.Count > 200)
            {
                _journal.RemoveRange(0, _journal.Count - 200);
            }
        }

        if (!string.IsNullOrWhiteSpace(_journalPath))
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_journalPath)!);
                File.AppendAllText(_journalPath, JsonSerializer.Serialize(entry) + Environment.NewLine);
            }
            catch
            {
                // 复制日志写入失败不影响已完成的远程传输结果。
            }
        }
    }

    private static string GuessContentType(string relativePath)
        => relativePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? "application/json"
            : relativePath.EndsWith(".db", StringComparison.OrdinalIgnoreCase) ? "application/vnd.sqlite3"
            : "application/octet-stream";
}
