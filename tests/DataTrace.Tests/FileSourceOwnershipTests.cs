using System.Text;
using DataTrace.Collector;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace DataTrace.Tests;

/// <summary>
/// 文件源归属校验与格式状态：半写、上一件残留、缺列、两行 CSV、错误编码、同值不同件、跨夜文件。
/// </summary>
public sealed class FileSourceOwnershipTests
{
    private static Station NewStation(
        string path,
        DataFileFormat format,
        string eventField = "",
        int stabilityWindowMs = 0,
        int maxAgeMs = 300_000)
    {
        var station = new Station
        {
            Id = 7,
            Code = "ST010",
            Name = "文件源工站",
            DataFilePath = path,
            DataFileFormat = format,
            DataFileEventField = eventField,
            DataFileStabilityWindowMs = stabilityWindowMs,
            DataFileMaxAgeMs = maxAgeMs
        };
        station.Tags.Add(new TagDefinition
        {
            Id = 1,
            Name = "压力",
            Address = format == DataFileFormat.Csv ? "force" : "force",
            DataType = PlcDataType.Float,
            Source = TagDataSource.JsonFile,
            Enabled = true,
            IsRequired = true
        });
        station.Tags.Add(new TagDefinition
        {
            Id = 2,
            Name = "温度",
            Address = format == DataFileFormat.Csv ? "temp" : "temp",
            DataType = PlcDataType.Float,
            Source = TagDataSource.JsonFile,
            Enabled = true,
            IsRequired = true
        });
        return station;
    }

    private static FileSourceReader NewReader(string root)
        => new(new CollectArchiveFileStore(Path.Combine(root, "archive")), NullLogger.Instance);

    [Fact]
    public async Task Half_written_file_is_rejected_as_unstable_and_not_archived()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Path("device", "result.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // 稳定窗口必须足够长，让后台持续写入能覆盖等待期限；这样 Unix 上即使
        // FileShare 不阻止并发读取，也仍会按"尚未写完"拒绝，而不是解析半截 JSON。
        var station = NewStation(path, DataFileFormat.Json, stabilityWindowMs: 300);

        await using (var writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
        {
            await writer.WriteAsync(Encoding.UTF8.GetBytes("""{"force": 12"""));
            await writer.FlushAsync();

            var reading = NewReader(workspace.Path("store"))
                .ReadAsync(station, DateTime.Now, "P0001", CancellationToken.None);
            while (!reading.IsCompleted)
            {
                await writer.WriteAsync(Encoding.UTF8.GetBytes(" "));
                await writer.FlushAsync();
                await Task.Delay(50);
            }

            var read = await reading;

            Assert.Equal(FileSourceReadStatus.Unstable, read.Status);
            Assert.Contains("尚未写完", read.Error);
            Assert.Empty(Directory.Exists(workspace.Path("store", "archive"))
                ? Directory.GetFiles(workspace.Path("store", "archive"), "*.*", SearchOption.AllDirectories)
                    .Where(file => !file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                : []);
        }
    }

    [Fact]
    public async Task Previous_part_residual_is_rejected_and_never_recorded_for_next_part()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Path("device", "result.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var station = NewStation(path, DataFileFormat.Json, eventField: "eventId");
        File.WriteAllText(path, """{"eventId": "A001", "force": 12.5, "temp": 40}""", new UTF8Encoding(false));
        var reader = NewReader(workspace.Path("store"));

        var first = await reader.ReadAsync(station, DateTime.Now, "P0001", CancellationToken.None);
        Assert.Equal(FileSourceReadStatus.Ok, first.Status);
        Assert.Equal("A001", first.EventIdentity);

        // 下一件触发时设备还没覆写文件：文件完整、语法正确、点位也合法，但事件标识仍是上一件。
        var second = await reader.ReadAsync(station, DateTime.Now.AddSeconds(1), "P0002", CancellationToken.None);
        Assert.Equal(FileSourceReadStatus.Stale, second.Status);
        Assert.Contains("上一件", second.Error);
        Assert.Contains("人工核对", second.Error);
        Assert.Empty(second.Values);
    }

    [Fact]
    public async Task Legacy_device_same_unchanged_file_is_stale_but_rewritten_same_values_is_accepted()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Path("device", "result.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var station = NewStation(path, DataFileFormat.Json);
        File.WriteAllText(path, """{"force": 12.5, "temp": 40}""", new UTF8Encoding(false));
        var reader = NewReader(workspace.Path("store"));

        var first = await reader.ReadAsync(station, DateTime.Now, "P0001", CancellationToken.None);
        Assert.Equal(FileSourceReadStatus.Ok, first.Status);

        var residual = await reader.ReadAsync(station, DateTime.Now.AddSeconds(1), "P0002", CancellationToken.None);
        Assert.Equal(FileSourceReadStatus.Stale, residual.Status);

        // 设备为新一件重写了同样数值：文件标识已变化，不能仅凭内容相同判重复。
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMilliseconds(50));
        var second = await reader.ReadAsync(station, DateTime.Now.AddSeconds(2), "P0003", CancellationToken.None);
        Assert.Equal(FileSourceReadStatus.Ok, second.Status);
        Assert.Equal(12.5, second.Values[1].Numeric);
    }

    [Fact]
    public async Task Event_identity_allows_same_values_for_different_part_and_blocks_reused_identity()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Path("device", "result.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var station = NewStation(path, DataFileFormat.Json, eventField: "eventId");
        var reader = NewReader(workspace.Path("store"));

        File.WriteAllText(path, """{"eventId": "A001", "force": 12.5, "temp": 40}""", new UTF8Encoding(false));
        var first = await reader.ReadAsync(station, DateTime.Now, "P0001", CancellationToken.None);
        Assert.Equal(FileSourceReadStatus.Ok, first.Status);

        // 相同测量数值、新事件标识：合法重复，必须接受。
        File.WriteAllText(path, """{"eventId": "A002", "force": 12.5, "temp": 40}""", new UTF8Encoding(false));
        var second = await reader.ReadAsync(station, DateTime.Now.AddSeconds(1), "P0002", CancellationToken.None);
        Assert.Equal(FileSourceReadStatus.Ok, second.Status);
        Assert.Equal("A002", second.EventIdentity);

        // 新内容但事件标识重复：上一件残留/重放，拒绝。
        File.WriteAllText(path, """{"eventId": "A001", "force": 99, "temp": 50}""", new UTF8Encoding(false));
        var replay = await reader.ReadAsync(station, DateTime.Now.AddSeconds(2), "P0003", CancellationToken.None);
        Assert.Equal(FileSourceReadStatus.Stale, replay.Status);
        Assert.Contains("A001", replay.Error);
    }

    [Fact]
    public async Task Csv_missing_column_and_two_rows_and_wrong_encoding_return_exact_status()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Path("device", "result.csv");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var station = NewStation(path, DataFileFormat.Csv);
        var reader = NewReader(workspace.Path("store"));

        File.WriteAllText(path, "force,temp\n12.5,40\n", new UTF8Encoding(false));
        var ok = await reader.ReadAsync(station, DateTime.Now, "P0001", CancellationToken.None);
        Assert.Equal(FileSourceReadStatus.Ok, ok.Status);
        Assert.Equal("csv", ok.SourceFormat);
        Assert.EndsWith(".csv", ok.ArchivePath);

        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMilliseconds(50));
        File.WriteAllText(path, "force\n12.5\n", new UTF8Encoding(false));
        var missingColumn = await reader.ReadAsync(station, DateTime.Now.AddSeconds(1), "P0002", CancellationToken.None);
        Assert.Equal(FileSourceReadStatus.MissingColumn, missingColumn.Status);
        Assert.Contains("缺少列", missingColumn.Error);
        Assert.Contains("temp", missingColumn.Error);

        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMilliseconds(50));
        File.WriteAllText(path, "force,temp\n12.5,40\n13,41\n", new UTF8Encoding(false));
        var twoRows = await reader.ReadAsync(station, DateTime.Now.AddSeconds(2), "P0003", CancellationToken.None);
        Assert.Equal(FileSourceReadStatus.FormatError, twoRows.Status);
        Assert.Contains("只能有表头和一行数据", twoRows.Error);
        Assert.Contains("已归档", twoRows.Error);

        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMilliseconds(50));
        // GBK 字节序列：force,temp\n<中文列值>,40\n —— 严格 UTF-8 解码必须拒绝。
        await File.WriteAllBytesAsync(path, [0x66, 0x6F, 0x72, 0x63, 0x65, 0x2C, 0x74, 0x65, 0x6D, 0x70, 0x0A, 0xB1, 0xB4, 0xB2, 0xE2, 0x2C, 0x34, 0x30, 0x0A]);
        var wrongEncoding = await reader.ReadAsync(station, DateTime.Now.AddSeconds(3), "P0004", CancellationToken.None);
        Assert.Equal(FileSourceReadStatus.EncodingError, wrongEncoding.Status);
        Assert.Contains("UTF-8", wrongEncoding.Error);
    }

    [Fact]
    public async Task Cross_night_file_is_accepted_and_old_residual_is_rejected()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Path("device", "result.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var station = NewStation(path, DataFileFormat.Json, maxAgeMs: 300_000);
        var reader = NewReader(workspace.Path("store"));

        File.WriteAllText(path, """{"force": 12.5, "temp": 40}""", new UTF8Encoding(false));
        var triggerTime = new DateTime(2026, 3, 5, 0, 0, 2, DateTimeKind.Local);
        var lastWrite = new DateTime(2026, 3, 4, 23, 59, 59, DateTimeKind.Local);
        File.SetLastWriteTime(path, lastWrite);

        var crossNight = await reader.ReadAsync(station, triggerTime, "P0001", CancellationToken.None);
        Assert.Equal(FileSourceReadStatus.Ok, crossNight.Status);
        Assert.StartsWith("2026/03/05/", crossNight.ArchivePath.Replace('\\', '/'));

        // 再触发时仍是同一份未更新文件：按上一件残留拒绝。
        var stale = await reader.ReadAsync(station, triggerTime.AddMinutes(5), "P0002", CancellationToken.None);
        Assert.Equal(FileSourceReadStatus.Stale, stale.Status);

        // 文件是两天前的旧残留（且从未消费过）：同样拒绝，提示人工核对。
        var oldPath = workspace.Path("device", "old.json");
        File.WriteAllText(oldPath, """{"force": 1, "temp": 2}""", new UTF8Encoding(false));
        File.SetLastWriteTime(oldPath, triggerTime.AddDays(-2));
        var oldStation = NewStation(oldPath, DataFileFormat.Json, maxAgeMs: 300_000);
        var oldRead = await reader.ReadAsync(oldStation, triggerTime, "P0003", CancellationToken.None);
        Assert.Equal(FileSourceReadStatus.Stale, oldRead.Status);
        Assert.Contains("人工核对", oldRead.Error);
    }

    [Fact]
    public async Task Archive_saves_format_encoding_original_name_digest_event_identity_and_relative_path()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Path("device", "result.csv");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var station = NewStation(path, DataFileFormat.Csv, eventField: "temp");
        File.WriteAllText(path, "force,temp\n12.5,40\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        var archiveRoot = workspace.Path("store", "archive");

        var read = await NewReader(workspace.Path("store"))
            .ReadAsync(station, new DateTime(2026, 3, 5, 8, 0, 0), "P0001", CancellationToken.None);

        Assert.Equal(FileSourceReadStatus.Ok, read.Status);
        Assert.Equal("csv", read.SourceFormat);
        Assert.Equal("utf-8-bom", read.SourceEncoding);
        Assert.Equal("result.csv", read.OriginalFileName);
        Assert.Equal("40", read.EventIdentity);
        Assert.Equal(64, read.Sha256!.Length);
        Assert.EndsWith(".csv", read.ArchivePath);
        Assert.True(File.Exists(Path.Combine(archiveRoot, read.ArchivePath.Replace('/', Path.DirectorySeparatorChar))));

        var manifest = await File.ReadAllTextAsync(Path.Combine(archiveRoot, "_meta", "storage-manifest.meta"));
        Assert.Contains("\"SourceFormat\":\"csv\"", manifest);
        Assert.Contains("\"SourceEncoding\":\"utf-8-bom\"", manifest);
        Assert.Contains("\"OriginalFileName\":\"result.csv\"", manifest);
        Assert.Contains("\"EventIdentity\":\"40\"", manifest);
        Assert.Contains(read.Sha256!, manifest);
        Assert.Contains(read.ArchivePath, manifest);
    }

    [Fact]
    public async Task Event_identity_history_evicts_oldest_fifo_instead_of_clearing_all()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Path("device", "result.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var station = NewStation(path, DataFileFormat.Json, eventField: "eventId");
        var reader = new FileSourceReader(new MemoryArchiveStore(), NullLogger.Instance);
        var baseTime = new DateTime(2026, 3, 5, 8, 0, 0);

        for (var i = 1; i <= FileSourceReader.MaxIdentityHistory + 2; i++)
        {
            File.WriteAllText(path, $$"""{"eventId": "E{{i:D4}}", "force": 12.5, "temp": 40}""", new UTF8Encoding(false));
            var read = await reader.ReadAsync(station, baseTime.AddSeconds(i), $"P{i:D4}", CancellationToken.None);
            Assert.Equal(FileSourceReadStatus.Ok, read.Status);
        }

        // 第 1025 条刚消费过，只能淘汰最老的 1、2 号，不能整批清空导致 1025 放行。
        File.WriteAllText(path, """{"eventId": "E1025", "force": 12.5, "temp": 40}""", new UTF8Encoding(false));
        var replayRecent = await reader.ReadAsync(station, baseTime.AddSeconds(2000), "P9991", CancellationToken.None);
        Assert.Equal(FileSourceReadStatus.Stale, replayRecent.Status);
        Assert.Contains("E1025", replayRecent.Error);

        // 最老的 E0001 已被逐出 1024 窗口，再次出现可被接收。
        File.WriteAllText(path, """{"eventId": "E0001", "force": 12.5, "temp": 40}""", new UTF8Encoding(false));
        var replayEvicted = await reader.ReadAsync(station, baseTime.AddSeconds(2001), "P9992", CancellationToken.None);
        Assert.Equal(FileSourceReadStatus.Ok, replayEvicted.Status);
    }

    [Fact]
    public async Task Concurrent_reads_of_same_event_allow_at_most_one_success_and_do_not_double_archive()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Path("device", "result.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var station = NewStation(path, DataFileFormat.Json, eventField: "eventId");
        File.WriteAllText(path, """{"eventId": "CONC-01", "force": 12.5, "temp": 40}""", new UTF8Encoding(false));

        var archiveEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseArchive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var archive = new MemoryArchiveStore(onWriteAsync: async _ =>
        {
            archiveEntered.TrySetResult();
            await releaseArchive.Task.ConfigureAwait(false);
        });
        var reader = new FileSourceReader(archive, NullLogger.Instance);

        var firstTask = reader.ReadAsync(station, DateTime.Now, "P0001", CancellationToken.None);
        await archiveEntered.Task;

        var second = await reader.ReadAsync(station, DateTime.Now.AddMilliseconds(10), "P0002", CancellationToken.None);
        releaseArchive.TrySetResult();
        var first = await firstTask;

        Assert.Equal(FileSourceReadStatus.Ok, first.Status);
        Assert.Equal(FileSourceReadStatus.Stale, second.Status);
        Assert.Equal(1, archive.WriteCount);
    }

    [Fact]
    public async Task Archive_failure_releases_inflight_reservation_so_retry_can_succeed()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Path("device", "result.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var station = NewStation(path, DataFileFormat.Json, eventField: "eventId");
        File.WriteAllText(path, """{"eventId": "RETRY-01", "force": 12.5, "temp": 40}""", new UTF8Encoding(false));

        var shouldFail = true;
        var archive = new MemoryArchiveStore(onWriteAsync: _ =>
        {
            if (shouldFail)
            {
                throw new IOException("模拟磁盘暂时不可用");
            }

            return Task.CompletedTask;
        });
        var reader = new FileSourceReader(archive, NullLogger.Instance);

        var failed = await reader.ReadAsync(station, DateTime.Now, "P0001", CancellationToken.None);
        Assert.Equal(FileSourceReadStatus.ArchiveFailed, failed.Status);

        shouldFail = false;
        var retried = await reader.ReadAsync(station, DateTime.Now.AddSeconds(1), "P0001", CancellationToken.None);
        Assert.Equal(FileSourceReadStatus.Ok, retried.Status);
        Assert.Equal(1, archive.WriteCount);
    }

    [Fact]
    public async Task Legacy_mode_concurrent_reads_and_archive_retry_behave_safely()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Path("device", "legacy.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var station = NewStation(path, DataFileFormat.Json);
        File.WriteAllText(path, """{"force": 12.5, "temp": 40}""", new UTF8Encoding(false));

        var shouldFail = true;
        var archive = new MemoryArchiveStore(onWriteAsync: _ =>
        {
            if (shouldFail)
            {
                throw new IOException("模拟归档故障");
            }

            return Task.CompletedTask;
        });
        var reader = new FileSourceReader(archive, NullLogger.Instance);

        var failed = await reader.ReadAsync(station, DateTime.Now, "P0001", CancellationToken.None);
        Assert.Equal(FileSourceReadStatus.ArchiveFailed, failed.Status);

        shouldFail = false;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var concurrentArchive = new MemoryArchiveStore(onWriteAsync: async _ =>
        {
            entered.TrySetResult();
            await release.Task.ConfigureAwait(false);
        });
        var concurrentReader = new FileSourceReader(concurrentArchive, NullLogger.Instance);

        var retryTask = concurrentReader.ReadAsync(station, DateTime.Now.AddSeconds(1), "P0001", CancellationToken.None);
        await entered.Task;
        var second = await concurrentReader.ReadAsync(station, DateTime.Now.AddSeconds(2), "P0002", CancellationToken.None);
        release.TrySetResult();
        var first = await retryTask;

        Assert.Equal(FileSourceReadStatus.Ok, first.Status);
        Assert.Equal(FileSourceReadStatus.Stale, second.Status);
        Assert.Equal(1, concurrentArchive.WriteCount);
    }

    [Theory]
    [InlineData("force,temp\n12\n", "期望 2 列，实际 1 列")]
    [InlineData("force,temp\n12,34,56\n", "期望 2 列，实际 3 列")]
    public async Task Csv_column_count_mismatch_returns_format_error_archives_keeps_source_and_emits_no_values(
        string csv,
        string expectedDetail)
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Path("device", "result.csv");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var station = NewStation(path, DataFileFormat.Csv);
        var reader = NewReader(workspace.Path("store"));

        File.WriteAllText(path, csv, new UTF8Encoding(false));
        var read = await reader.ReadAsync(station, DateTime.Now, "P0001", CancellationToken.None);

        Assert.Equal(FileSourceReadStatus.FormatError, read.Status);
        Assert.Contains(expectedDetail, read.Error);
        Assert.Contains("已归档", read.Error);
        Assert.Empty(read.Values);
        Assert.True(File.Exists(path));
        Assert.Equal(csv, File.ReadAllText(path));
    }

    [Fact]
    public async Task Csv_empty_cell_and_quoted_comma_follow_column_rules_without_false_mismatch()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Path("device", "result.csv");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var station = NewStation(path, DataFileFormat.Csv);
        station.Tags.Add(new TagDefinition
        {
            Id = 3,
            Name = "说明",
            Address = "note",
            DataType = PlcDataType.String,
            Source = TagDataSource.JsonFile,
            Enabled = true,
            IsRequired = false
        });
        var reader = NewReader(workspace.Path("store"));

        // 12,,note1 -> 3 列均存在，第 2 列空值按空值规则不产出数值，不误报格式错误或缺列。
        File.WriteAllText(path, "force,temp,note\n12,,\n", new UTF8Encoding(false));
        var emptyCell = await reader.ReadAsync(station, DateTime.Now, "P0001", CancellationToken.None);
        Assert.Equal(FileSourceReadStatus.Ok, emptyCell.Status);
        Assert.Equal(12, emptyCell.Values[1].Numeric);
        Assert.False(emptyCell.Values.ContainsKey(2));
        Assert.Equal("", emptyCell.Values[3].Text);

        // 带引号的逗号不误判为额外一列。
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMilliseconds(50));
        File.WriteAllText(path, "force,temp,note\n12.5,40,\"A,B\"\n", new UTF8Encoding(false));
        var quotedComma = await reader.ReadAsync(station, DateTime.Now.AddSeconds(1), "P0002", CancellationToken.None);
        Assert.Equal(FileSourceReadStatus.Ok, quotedComma.Status);
        Assert.Equal(12.5, quotedComma.Values[1].Numeric);
        Assert.Equal(40, quotedComma.Values[2].Numeric);
        Assert.Equal("A,B", quotedComma.Values[3].Text);
    }

    private sealed class MemoryArchiveStore : DataTrace.Application.Runtime.ICollectArchiveStore
    {
        private readonly Func<CancellationToken, Task>? _onWriteAsync;
        private int _writeCount;

        public MemoryArchiveStore(Func<CancellationToken, Task>? onWriteAsync = null)
        {
            _onWriteAsync = onWriteAsync;
        }

        public int WriteCount => Volatile.Read(ref _writeCount);

        public async Task<(string RelativePath, long FileSize, uint Crc32)> WriteAsync(
            DateTime triggerTime,
            string palletCode,
            int stationId,
            byte[] content,
            CancellationToken cancellationToken = default)
        {
            if (_onWriteAsync is not null)
            {
                await _onWriteAsync(cancellationToken).ConfigureAwait(false);
            }

            var seq = Interlocked.Increment(ref _writeCount);
            return ($"{triggerTime:yyyy/MM/dd}/{palletCode}-{seq}.json", content.Length, 1u);
        }

        public async Task<(string RelativePath, long FileSize, uint Crc32)> WriteWithMetadataAsync(
            DataTrace.Application.Runtime.CollectArchiveWriteRequest request,
            CancellationToken cancellationToken = default)
        {
            if (_onWriteAsync is not null)
            {
                await _onWriteAsync(cancellationToken).ConfigureAwait(false);
            }

            var seq = Interlocked.Increment(ref _writeCount);
            var ext = request.Format == DataFileFormat.Csv ? "csv" : "json";
            return ($"{request.TriggerTime:yyyy/MM/dd}/{request.PalletCode}-{seq}.{ext}", request.Content.Length, 1u);
        }

        public Task<byte[]> ReadAsync(string relativePath, uint? expectedCrc = null, CancellationToken cancellationToken = default)
            => Task.FromResult(Array.Empty<byte>());

        public Task DeleteFileAsync(string relativePath, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteMonthAsync(string yyyy, string mm, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
