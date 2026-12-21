namespace DataTrace.Application.Configuration;

/// <summary>配置版本在“已入库”和“采集器已加载”两个阶段的状态。</summary>
public sealed record ConfigurationReloadStatus(
    int CommittedVersion,
    long? CommittedRevisionId,
    int LoadedVersion,
    long? LoadedRevisionId,
    bool IsReloadPending,
    string? LastError,
    DateTime? CommittedAt,
    DateTime? LoadedAt)
{
    public bool IsLoaded => !IsReloadPending && CommittedVersion == LoadedVersion;

    public string Describe()
    {
        var text = $"已入库 v{CommittedVersion}，采集器当前运行 v{LoadedVersion}";
        if (IsReloadPending)
        {
            text += string.IsNullOrWhiteSpace(LastError)
                ? "（等待重新加载）"
                : $"（重新加载失败：{LastError}）";
        }

        return text;
    }
}

/// <summary>跟踪配置入库与采集器加载状态，刷新失败时可单独重试加载而不重复提交配置。</summary>
public interface IConfigurationRuntimeReloadState
{
    ConfigurationReloadStatus Status { get; }

    void EnsureBaseline(int version, long? revisionId);

    void MarkCommitted(int version, long? revisionId);

    void MarkLoaded(int version, long? revisionId);

    void MarkReloadFailed(string error);
}

public sealed class ConfigurationRuntimeReloadState : IConfigurationRuntimeReloadState
{
    private readonly object _gate = new();
    private ConfigurationReloadStatus _status = new(0, null, 0, null, false, null, null, null);

    public ConfigurationReloadStatus Status
    {
        get
        {
            lock (_gate)
            {
                return _status;
            }
        }
    }

    public void EnsureBaseline(int version, long? revisionId)
    {
        lock (_gate)
        {
            if (_status.CommittedVersion == 0 && _status.LoadedVersion == 0)
            {
                var now = DateTime.UtcNow;
                _status = new ConfigurationReloadStatus(version, revisionId, version, revisionId, false, null, now, now);
            }
        }
    }

    public void MarkCommitted(int version, long? revisionId)
    {
        lock (_gate)
        {
            _status = _status with
            {
                CommittedVersion = version,
                CommittedRevisionId = revisionId,
                IsReloadPending = true,
                LastError = null,
                CommittedAt = DateTime.UtcNow
            };
        }
    }

    public void MarkLoaded(int version, long? revisionId)
    {
        lock (_gate)
        {
            _status = _status with
            {
                LoadedVersion = version,
                LoadedRevisionId = revisionId,
                IsReloadPending = version != _status.CommittedVersion,
                LastError = null,
                LoadedAt = DateTime.UtcNow
            };
        }
    }

    public void MarkReloadFailed(string error)
    {
        lock (_gate)
        {
            _status = _status with
            {
                IsReloadPending = true,
                LastError = error
            };
        }
    }
}
