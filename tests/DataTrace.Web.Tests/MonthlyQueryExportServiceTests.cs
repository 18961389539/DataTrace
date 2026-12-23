using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using CsvHelper;
using DataTrace.Application.Configuration;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace DataTrace.Web.Tests;

public sealed class MonthlyQueryExportServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "datatrace-monthly-export-tests",
        Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // 清理尽力而为
        }
    }

    [Fact]
    public async Task Monthly_export_uses_cursor_paging_splits_parts_packages_zip_manifest_and_reports_complete()
    {
        var items = new List<CollectRecordListItem>();
        for (var i = 0; i < 12; i++)
        {
            items.Add(Item("202612", i + 1, new DateTime(2026, 12, 1, 8, 0, 0).AddMinutes(i), $"DEC-{i + 1:000}"));
        }

        for (var i = 0; i < 5; i++)
        {
            items.Add(Item("202701", 100 + i + 1, new DateTime(2027, 1, 2, 8, 0, 0).AddMinutes(i), $"JAN-{i + 1:000}"));
        }

        var store = CreateStore(items);
        var audit = new Mock<IAuditLogger>();
        audit
            .Setup(a => a.WriteAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .Returns(Task.CompletedTask);
        var service = CreateService(store.Object, audit.Object);
        var request = BuildRequest(
            partRowLimit: 4,
            (new DateTime(2026, 12, 1), new DateTime(2026, 12, 31, 23, 59, 59).AddTicks(9_999_999), "202612"),
            (new DateTime(2027, 1, 1), new DateTime(2027, 1, 31, 23, 59, 59).AddTicks(9_999_999), "202701"));

        var started = service.Start(request);
        var job = await WaitUntilAsync(service, started.JobId, view => !view.IsActive);

        Assert.Equal(MonthlyExportJobStatus.Completed, job.Status);
        Assert.True(job.IsComplete);
        Assert.Equal(17, job.ExpectedRows);
        Assert.Equal(17, job.ExportedRows);
        Assert.Equal(5, job.FilesWritten);
        Assert.False(job.DownloadName!.Contains("incomplete", StringComparison.OrdinalIgnoreCase));
        Assert.Equal($"/query-export/{job.JobId}", job.DownloadUrl);
        Assert.True(service.TryGetDownload(job.JobId, "admin", isAdministrator: false, out var downloadPath, out var downloadName));
        Assert.True(File.Exists(downloadPath));
        Assert.Equal(job.DownloadName, downloadName);
        Assert.False(service.TryGetDownload(job.JobId, "other-user", isAdministrator: false, out _, out _));
        Assert.True(service.TryGetDownload(job.JobId, "other-user", isAdministrator: true, out _, out _));

        var archive = ReadArchive(downloadPath);
        Assert.Contains("202612_001.csv", archive.Keys);
        Assert.Contains("202612_002.csv", archive.Keys);
        Assert.Contains("202612_003.csv", archive.Keys);
        Assert.Contains("202701_001.csv", archive.Keys);
        Assert.Contains("202701_002.csv", archive.Keys);
        Assert.Contains("manifest.json", archive.Keys);
        Assert.Contains("ExportReport.txt", archive.Keys);

        var exportedSerials = new List<string>();
        foreach (var entry in archive.Where(pair => pair.Key.EndsWith(".csv", StringComparison.Ordinal)))
        {
            var text = Encoding.UTF8.GetString(entry.Value);
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, entry.Value[..3]);
            var rows = ReadCsvRows(text);
            Assert.True(rows.Count <= 4, $"{entry.Key} 行数 {rows.Count} 超过分片上限 4");
            exportedSerials.AddRange(rows.Select(row => row["流水号"]));
        }

        Assert.Equal(17, exportedSerials.Count);
        Assert.Equal(17, exportedSerials.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(items.Select(item => item.Record.SerialNo!).OrderBy(x => x), exportedSerials.OrderBy(x => x));

        using var manifest = JsonDocument.Parse(Encoding.UTF8.GetString(archive["manifest.json"]));
        var root = manifest.RootElement;
        Assert.True(root.GetProperty("complete").GetBoolean());
        Assert.Equal("complete", root.GetProperty("status").GetString());
        Assert.Equal(17, root.GetProperty("expectedRows").GetInt64());
        Assert.Equal(17, root.GetProperty("exportedRows").GetInt64());
        Assert.Equal(0, root.GetProperty("missingRows").GetInt64());
        Assert.Equal(0, root.GetProperty("duplicateRowsSkipped").GetInt64());
        Assert.Empty(root.GetProperty("unavailableMonths").EnumerateArray());
        var months = root.GetProperty("months").EnumerateArray().ToList();
        Assert.Equal(2, months.Count);
        Assert.Equal("202612", months[0].GetProperty("month").GetString());
        Assert.Equal(12, months[0].GetProperty("expectedRows").GetInt32());
        Assert.Equal(12, months[0].GetProperty("exportedRows").GetInt64());
        Assert.True(months[0].GetProperty("complete").GetBoolean());
        Assert.Equal(3, months[0].GetProperty("files").GetArrayLength());
        Assert.Equal("202701", months[1].GetProperty("month").GetString());
        Assert.Equal(2, months[1].GetProperty("files").GetArrayLength());

        var report = Encoding.UTF8.GetString(archive["ExportReport.txt"]);
        Assert.Contains("导出状态：完整", report);
        Assert.Contains("预期记录数：17", report);
        Assert.Contains("实际导出记录数：17", report);
        Assert.Contains("202612_001.csv", report);

        audit.Verify(
            a => a.WriteAsync(
                "admin", "Export", "Query", It.IsAny<string?>(), null,
                It.Is<string>(details => details.Contains("exported=17") && details.Contains("total=17") && details.Contains("complete=是")),
                It.IsAny<CancellationToken>(), "Success", "Blazor Server UI", null, job.JobId),
            Times.Once);
    }

    [Fact]
    public async Task Unavailable_month_database_marks_export_incomplete_and_names_and_manifest_say_so()
    {
        var items = new List<CollectRecordListItem>
        {
            Item("202612", 1, new DateTime(2026, 12, 1, 8, 0, 0), "S1"),
            Item("202612", 2, new DateTime(2026, 12, 1, 8, 1, 0), "S2"),
            Item("202612", 3, new DateTime(2026, 12, 1, 8, 2, 0), "S3")
        };
        var store = CreateStore(items, unavailableMonths: ["202611"]);
        var audit = new Mock<IAuditLogger>();
        audit
            .Setup(a => a.WriteAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .Returns(Task.CompletedTask);
        var service = CreateService(store.Object, audit.Object);
        var request = BuildRequest(
            partRowLimit: 2,
            (new DateTime(2026, 12, 1), new DateTime(2026, 12, 31, 23, 59, 59).AddTicks(9_999_999), "202612"));

        var started = service.Start(request);
        var job = await WaitUntilAsync(service, started.JobId, view => !view.IsActive);

        Assert.Equal(MonthlyExportJobStatus.Incomplete, job.Status);
        Assert.False(job.IsComplete);
        Assert.Equal(["202611"], job.UnavailableMonths);
        Assert.NotEmpty(job.IncompleteReasons);
        Assert.Contains("incomplete", job.DownloadName!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("不完整", job.Summary);
        Assert.True(service.TryGetDownload(job.JobId, "admin", isAdministrator: false, out var downloadPath, out _));
        Assert.True(File.Exists(downloadPath));

        var archive = ReadArchive(downloadPath);
        using var manifest = JsonDocument.Parse(Encoding.UTF8.GetString(archive["manifest.json"]));
        var root = manifest.RootElement;
        Assert.False(root.GetProperty("complete").GetBoolean());
        Assert.Equal("incomplete", root.GetProperty("status").GetString());
        Assert.Contains("202611", root.GetProperty("unavailableMonths").EnumerateArray().Select(x => x.GetString()));
        Assert.NotEmpty(root.GetProperty("incompleteReasons").EnumerateArray());
        var month = root.GetProperty("months")[0];
        Assert.False(month.GetProperty("complete").GetBoolean());
        Assert.Contains("202611", month.GetProperty("unavailableMonths").EnumerateArray().Select(x => x.GetString()));

        var report = Encoding.UTF8.GetString(archive["ExportReport.txt"]);
        Assert.Contains("导出状态：不完整", report);
        Assert.Contains("202611", report);
        Assert.Contains("禁止将其作为完整数据集使用", report);
        Assert.DoesNotContain("导出状态：完整", report);

        audit.Verify(
            a => a.WriteAsync(
                "admin", "Export", "Query", It.IsAny<string?>(), null,
                It.Is<string>(details => details.Contains("complete=否") && details.Contains("unavailable=202611")),
                It.IsAny<CancellationToken>(), "Incomplete", "Blazor Server UI", null, job.JobId),
            Times.Once);
    }

    [Fact]
    public async Task Month_boundary_ticks_are_exported_exactly_once_without_overlap_or_gap()
    {
        var items = new List<CollectRecordListItem>
        {
            Item("202612", 1, new DateTime(2026, 12, 1, 0, 0, 0), "DEC-FIRST"),
            Item("202612", 2, new DateTime(2026, 12, 31, 23, 59, 59).AddTicks(9_999_999), "DEC-LAST"),
            Item("202701", 3, new DateTime(2027, 1, 1, 0, 0, 0), "JAN-FIRST"),
            Item("202701", 4, new DateTime(2027, 1, 31, 23, 59, 59).AddTicks(9_999_999), "JAN-LAST")
        };
        var store = CreateStore(items);
        var service = CreateService(store.Object, new Mock<IAuditLogger>().Object);
        var request = BuildRequest(
            partRowLimit: 10,
            (new DateTime(2026, 12, 1), new DateTime(2026, 12, 31, 23, 59, 59).AddTicks(9_999_999), "202612"),
            (new DateTime(2027, 1, 1), new DateTime(2027, 1, 31, 23, 59, 59).AddTicks(9_999_999), "202701"));

        var started = service.Start(request);
        var job = await WaitUntilAsync(service, started.JobId, view => !view.IsActive);

        Assert.Equal(MonthlyExportJobStatus.Completed, job.Status);
        Assert.Equal(4, job.ExpectedRows);
        Assert.Equal(4, job.ExportedRows);
        Assert.True(service.TryGetDownload(job.JobId, "admin", isAdministrator: false, out var downloadPath, out _));
        var archive = ReadArchive(downloadPath);
        var serials = archive
            .Where(pair => pair.Key.EndsWith(".csv", StringComparison.Ordinal))
            .SelectMany(pair => ReadCsvRows(Encoding.UTF8.GetString(pair.Value)))
            .Select(row => row["流水号"])
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();
        Assert.Equal(["DEC-FIRST", "DEC-LAST", "JAN-FIRST", "JAN-LAST"], serials);
    }

    [Fact]
    public async Task Duplicate_records_are_skipped_and_mark_the_export_incomplete()
    {
        var items = new List<CollectRecordListItem>
        {
            Item("202612", 1, new DateTime(2026, 12, 1, 8, 0, 0), "S1"),
            Item("202612", 2, new DateTime(2026, 12, 1, 8, 1, 0), "S2"),
            Item("202612", 2, new DateTime(2026, 12, 1, 8, 1, 0), "S2"),
            Item("202612", 3, new DateTime(2026, 12, 1, 8, 2, 0), "S3")
        };
        var store = CreateStore(items, preserveSourceOrder: true);
        var service = CreateService(store.Object, new Mock<IAuditLogger>().Object);
        var request = BuildRequest(
            partRowLimit: 2,
            (new DateTime(2026, 12, 1), new DateTime(2026, 12, 31, 23, 59, 59).AddTicks(9_999_999), "202612"));

        var started = service.Start(request);
        var job = await WaitUntilAsync(service, started.JobId, view => !view.IsActive);

        Assert.Equal(MonthlyExportJobStatus.Incomplete, job.Status);
        Assert.False(job.IsComplete);
        Assert.True(service.TryGetDownload(job.JobId, "admin", isAdministrator: false, out var downloadPath, out _));
        var archive = ReadArchive(downloadPath);
        using var manifest = JsonDocument.Parse(Encoding.UTF8.GetString(archive["manifest.json"]));
        Assert.False(manifest.RootElement.GetProperty("complete").GetBoolean());
        Assert.Equal(1, manifest.RootElement.GetProperty("duplicateRowsSkipped").GetInt64());
        var serials = archive
            .Where(pair => pair.Key.EndsWith(".csv", StringComparison.Ordinal))
            .SelectMany(pair => ReadCsvRows(Encoding.UTF8.GetString(pair.Value)))
            .Select(row => row["流水号"])
            .ToList();
        Assert.Equal(["S1", "S2", "S3"], serials);
    }

    [Fact]
    public async Task Pause_holds_export_between_pages_and_resume_finishes_all_rows()
    {
        var items = Enumerable.Range(1, 10)
            .Select(i => Item("202612", i, new DateTime(2026, 12, 1, 8, 0, 0).AddMinutes(i), $"S{i:00}"))
            .ToList();
        var enteredSecondPage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondPage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pageCalls = 0;
        var store = CreateStore(items, beforePage: async (request, token) =>
        {
            if (request.Take == 0)
            {
                return;
            }

            if (Interlocked.Increment(ref pageCalls) == 2)
            {
                enteredSecondPage.TrySetResult();
                await releaseSecondPage.Task.WaitAsync(token);
            }
        });
        var service = CreateService(store.Object, new Mock<IAuditLogger>().Object);
        var request = BuildRequest(
            partRowLimit: 2,
            (new DateTime(2026, 12, 1), new DateTime(2026, 12, 31, 23, 59, 59).AddTicks(9_999_999), "202612"));

        var started = service.Start(request);
        await WaitUntilAsync(service, started.JobId, view => view.ExportedRows == 2, requireActive: true);
        await enteredSecondPage.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var paused = service.Pause(started.JobId)!;
        Assert.Equal(MonthlyExportJobStatus.Paused, paused.Status);
        releaseSecondPage.TrySetResult();

        await Task.Delay(400);
        var stillPaused = service.Get(started.JobId)!;
        Assert.Equal(MonthlyExportJobStatus.Paused, stillPaused.Status);
        Assert.Equal(2, stillPaused.ExportedRows);
        Assert.Equal(1, stillPaused.FilesWritten);

        var resumed = service.Resume(started.JobId)!;
        Assert.Equal(MonthlyExportJobStatus.Running, resumed.Status);
        var finished = await WaitUntilAsync(service, started.JobId, view => !view.IsActive);
        Assert.Equal(MonthlyExportJobStatus.Completed, finished.Status);
        Assert.Equal(10, finished.ExportedRows);
        Assert.Equal(5, finished.FilesWritten);
    }

    [Fact]
    public async Task Cancel_stops_running_job_without_leaving_a_downloadable_package()
    {
        var items = Enumerable.Range(1, 10)
            .Select(i => Item("202612", i, new DateTime(2026, 12, 1, 8, 0, 0).AddMinutes(i), $"S{i:00}"))
            .ToList();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = CreateStore(items, beforePage: async (request, token) =>
        {
            if (request.Take == 0)
            {
                return;
            }

            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        });
        var service = CreateService(store.Object, new Mock<IAuditLogger>().Object);
        var request = BuildRequest(
            partRowLimit: 2,
            (new DateTime(2026, 12, 1), new DateTime(2026, 12, 31, 23, 59, 59).AddTicks(9_999_999), "202612"));

        var started = service.Start(request);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        service.Cancel(started.JobId);
        var cancelled = await WaitUntilAsync(service, started.JobId, view => !view.IsActive);

        Assert.Equal(MonthlyExportJobStatus.Cancelled, cancelled.Status);
        Assert.False(cancelled.IsComplete);
        Assert.Null(cancelled.DownloadUrl);
        Assert.False(service.TryGetDownload(started.JobId, "admin", true, out _, out _));
    }

    [Fact]
    public async Task Failed_job_can_be_retried_and_then_completes()
    {
        var items = Enumerable.Range(1, 3)
            .Select(i => Item("202612", i, new DateTime(2026, 12, 1, 8, 0, 0).AddMinutes(i), $"S{i:00}"))
            .ToList();
        var failedOnce = 0;
        var store = CreateStore(items, beforePage: (request, _) =>
        {
            if (request.Take > 0 && Interlocked.Exchange(ref failedOnce, 1) == 0)
            {
                throw new InvalidOperationException("模拟月库读取失败");
            }

            return Task.CompletedTask;
        });
        var service = CreateService(store.Object, new Mock<IAuditLogger>().Object);
        var request = BuildRequest(
            partRowLimit: 2,
            (new DateTime(2026, 12, 1), new DateTime(2026, 12, 31, 23, 59, 59).AddTicks(9_999_999), "202612"));

        var started = service.Start(request);
        var failed = await WaitUntilAsync(service, started.JobId, view => !view.IsActive);
        Assert.Equal(MonthlyExportJobStatus.Failed, failed.Status);
        Assert.Contains("模拟月库读取失败", failed.Error);
        Assert.Null(failed.DownloadUrl);

        var retried = service.Retry(started.JobId);
        Assert.NotNull(retried);
        Assert.NotEqual(started.JobId, retried!.JobId);
        var completed = await WaitUntilAsync(service, retried.JobId, view => !view.IsActive);
        Assert.Equal(MonthlyExportJobStatus.Completed, completed.Status);
        Assert.True(completed.IsComplete);
        Assert.Equal(3, completed.ExportedRows);
        Assert.Equal(2, completed.FilesWritten);
    }

    [Fact]
    public async Task Monthly_export_of_1_2_million_matches_never_duplicates_and_writes_all_rows()
    {
        const int total = 1_200_000;
        const int pageSize = SystemDefaults.ExportRowLimit;
        const int expectedFiles = total / pageSize;
        var service = CreateService(CreateLazyStore(total).Object, new Mock<IAuditLogger>().Object);
        var request = BuildRequest(
            partRowLimit: pageSize,
            (new DateTime(2026, 12, 1), new DateTime(2026, 12, 31, 23, 59, 59).AddTicks(9_999_999), "202612"));

        var started = service.Start(request);
        var job = await WaitUntilAsync(service, started.JobId, view => !view.IsActive, timeoutSeconds: 120);

        Assert.Equal(MonthlyExportJobStatus.Completed, job.Status);
        Assert.True(job.IsComplete);
        Assert.Equal(total, job.ExpectedRows);
        Assert.Equal(total, job.ExportedRows);
        Assert.Equal(expectedFiles, job.FilesWritten);
        Assert.Empty(job.IncompleteReasons);
        Assert.True(service.TryGetDownload(job.JobId, "admin", isAdministrator: false, out var downloadPath, out _));

        var archive = ReadArchive(downloadPath, readContent: false);
        Assert.Equal(expectedFiles + 2, archive.Count);
        using var manifest = JsonDocument.Parse(Encoding.UTF8.GetString(ReadEntry(downloadPath, "manifest.json")));
        var root = manifest.RootElement;
        Assert.True(root.GetProperty("complete").GetBoolean());
        Assert.Equal(total, root.GetProperty("expectedRows").GetInt64());
        Assert.Equal(total, root.GetProperty("exportedRows").GetInt64());
        Assert.Equal(0, root.GetProperty("missingRows").GetInt64());
        Assert.Equal(0, root.GetProperty("extraRows").GetInt64());
        Assert.Equal(0, root.GetProperty("duplicateRowsSkipped").GetInt64());
        var month = root.GetProperty("months")[0];
        Assert.Equal(total, month.GetProperty("exportedRows").GetInt64());
        var files = month.GetProperty("files").EnumerateArray().ToList();
        Assert.Equal(expectedFiles, files.Count);
        Assert.Equal(total, files.Sum(file => file.GetProperty("rows").GetInt64()));
        Assert.Equal(expectedFiles, files.Select(file => file.GetProperty("name").GetString()).Distinct().Count());
        Assert.Equal("202612_001.csv", files[0].GetProperty("name").GetString());
        Assert.Equal("202612_120.csv", files[^1].GetProperty("name").GetString());

        // 独立回读 ZIP 内全部 CSV，逐行核对总数与唯一性，而不是只相信清单里自报的行数。
        var serials = new HashSet<string>(StringComparer.Ordinal);
        long rowCount = 0;
        using var zipStream = File.OpenRead(downloadPath);
        using var zipReader = new ZipArchive(zipStream, ZipArchiveMode.Read);
        foreach (var entry in zipReader.Entries.Where(e => e.FullName.EndsWith(".csv", StringComparison.Ordinal)))
        {
            using var entryStream = entry.Open();
            using var reader = new StreamReader(entryStream, Encoding.UTF8);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (line.Length == 0)
                {
                    break;
                }
            }

            Assert.NotNull(reader.ReadLine()); // 表头
            while ((line = reader.ReadLine()) is not null)
            {
                if (line.Length == 0)
                {
                    continue;
                }

                var firstComma = line.IndexOf(',');
                var secondComma = line.IndexOf(',', firstComma + 1);
                Assert.True(firstComma > 0 && secondComma > firstComma, $"异常 CSV 行：{line[..Math.Min(80, line.Length)]}");
                var serial = line[(firstComma + 1)..secondComma];
                Assert.True(serials.Add(serial), $"{entry.FullName} 出现重复流水号 {serial}");
                rowCount++;
            }
        }

        Assert.Equal(total, rowCount);
        Assert.Equal(total, serials.Count);
        Assert.Contains("SN-0000001", serials);
        Assert.Contains("SN-1200000", serials);
    }

    private MonthlyQueryExportService CreateService(IRuntimeStore store, IAuditLogger audit, IConfigRepository? config = null)
    {
        var configMock = config ?? CreateConfig();
        var services = new ServiceCollection();
        services.AddScoped(_ => store);
        services.AddScoped(_ => configMock);
        services.AddScoped(_ => audit);
        var provider = services.BuildServiceProvider();
        return new MonthlyQueryExportService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Path.Combine(_root, "exports"));
    }

    private static IConfigRepository CreateConfig()
    {
        var config = new Mock<IConfigRepository>();
        config.Setup(c => c.GetVersionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(12);
        return config.Object;
    }

    private static Mock<IRuntimeStore> CreateStore(
        IReadOnlyList<CollectRecordListItem> items,
        IReadOnlyList<string>? unavailableMonths = null,
        bool preserveSourceOrder = false,
        Func<CollectQueryRequest, CancellationToken, Task>? beforePage = null)
    {
        var store = new Mock<IRuntimeStore>();
        store
            .Setup(s => s.QueryAsync(It.IsAny<CollectQueryRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (CollectQueryRequest request, CancellationToken token) =>
            {
                if (beforePage is not null)
                {
                    await beforePage(request, token).ConfigureAwait(false);
                }

                token.ThrowIfCancellationRequested();
                var filtered = items
                    .Where(item => item.Record.TriggerTime >= request.From && item.Record.TriggerTime <= request.To)
                    .ToList();
                if (!preserveSourceOrder)
                {
                    filtered = filtered
                        .OrderByDescending(item => item.Record.TriggerTime)
                        .ThenByDescending(item => item.Record.Id)
                        .ToList();
                }

                if (request.Take == 0)
                {
                    return new CollectQueryResult
                    {
                        Total = filtered.Count,
                        Items = [],
                        UnavailableMonths = unavailableMonths ?? []
                    };
                }

                var offset = ParseCursor(request.AfterCursor);
                var page = filtered.Skip(offset).Take(request.Take).ToList();
                var next = offset + page.Count < filtered.Count ? $"cursor:{offset + page.Count}" : null;
                return new CollectQueryResult
                {
                    Total = filtered.Count,
                    Items = page,
                    NextCursor = next,
                    UnavailableMonths = unavailableMonths ?? []
                };
            });
        return store;
    }

    private static Mock<IRuntimeStore> CreateLazyStore(int total)
    {
        // 120 万条按需生成：不把明细常驻内存，只按游标偏移返回这一页，足以验证逐页读取与分片汇总。
        var start = new DateTime(2026, 12, 1, 0, 0, 0);
        var store = new Mock<IRuntimeStore>();
        store
            .Setup(s => s.QueryAsync(It.IsAny<CollectQueryRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((CollectQueryRequest request, CancellationToken token) =>
            {
                token.ThrowIfCancellationRequested();
                if (request.Take == 0)
                {
                    return new CollectQueryResult { Total = total, Items = [] };
                }

                var offset = ParseCursor(request.AfterCursor);
                var count = Math.Min(request.Take, total - offset);
                var page = new List<CollectRecordListItem>(count);
                for (var i = 0; i < count; i++)
                {
                    var sequence = total - (offset + i);
                    page.Add(new CollectRecordListItem
                    {
                        MonthKey = "202612",
                        Record = new CollectRecord
                        {
                            Id = sequence,
                            SerialNo = $"SN-{sequence:0000000}",
                            PalletCode = $"P-{sequence % 1000:000}",
                            StationCode = "ST01",
                            TriggerTime = start.AddSeconds(sequence),
                            Judgement = Judgement.Ok,
                            ResultCode = ResultCodes.Success,
                            RecipeCode = "R1"
                        }
                    });
                }

                var next = offset + count < total ? $"cursor:{offset + count}" : null;
                return new CollectQueryResult { Total = total, Items = page, NextCursor = next };
            });
        return store;
    }

    private static int ParseCursor(string? cursor)
        => string.IsNullOrWhiteSpace(cursor)
            ? 0
            : int.Parse(cursor["cursor:".Length..], CultureInfo.InvariantCulture);

    private static CollectRecordListItem Item(string monthKey, long id, DateTime triggerTime, string serial)
        => new()
        {
            MonthKey = monthKey,
            Record = new CollectRecord
            {
                Id = id,
                SerialNo = serial,
                PalletCode = $"P{id:000}",
                StationCode = "ST01",
                TriggerTime = triggerTime,
                Judgement = Judgement.Ok,
                ResultCode = ResultCodes.Success,
                RecipeCode = "R1"
            }
        };

    private static MonthlyQueryExportRequest BuildRequest(
        int partRowLimit,
        params (DateTime From, DateTime To, string Label)[] slices)
        => new()
        {
            BaseRequest = new CollectQueryRequest
            {
                From = slices[0].From,
                To = slices[^1].To,
                Take = SystemDefaults.ExportRowLimit,
                SortDescending = true
            },
            Slices = slices.Select(slice => new MonthlyExportSlice(slice.From, slice.To, slice.Label)).ToList(),
            Wide = false,
            PartRowLimit = partRowLimit,
            RangeText = $"{slices[0].From:yyyy-MM-dd} ~ {slices[^1].To:yyyy-MM-dd}",
            FilterDescription = "视图=记录; 托盘码=全部",
            SortDescription = "触发时间 降序",
            RecipeDescription = "全部型号",
            AuditKey = $"{slices[0].From:yyyy-MM-dd HH:mm:ss.fffffff}~{slices[^1].To:yyyy-MM-dd HH:mm:ss.fffffff}",
            AuditFilters = "pallet=;serial=;station=;judge=;result=;recipe=全部;aliases=;warnTag=;onlyWarn=False;wo=;sort=triggerTime;dir=desc;wide=否;pack=monthly",
            AuditStationLabel = "全部工站",
            StationFileLabel = "all-stations",
            FilePrefix = "datatrace_query",
            UserName = "admin"
        };

    private static async Task<MonthlyExportJobView> WaitUntilAsync(
        MonthlyQueryExportService service,
        string jobId,
        Func<MonthlyExportJobView, bool> condition,
        bool requireActive = false,
        int timeoutSeconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (true)
        {
            var view = service.Get(jobId);
            Assert.NotNull(view);
            if (condition(view!))
            {
                return view;
            }

            if (requireActive && !view!.IsActive)
            {
                Assert.Fail($"任务提前结束：{view.Status} {view.Error} {view.Summary}");
            }

            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail($"等待导出任务状态超时：{view!.Status} rows={view.ExportedRows}/{view.ExpectedRows} files={view.FilesWritten} {view.Error}");
            }

            await Task.Delay(25);
        }
    }

    private static Dictionary<string, byte[]> ReadArchive(string path, bool readContent = true)
    {
        using var stream = File.OpenRead(path);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var entry in zip.Entries)
        {
            if (!readContent)
            {
                result[entry.FullName] = [];
                continue;
            }

            using var entryStream = entry.Open();
            using var buffer = new MemoryStream();
            entryStream.CopyTo(buffer);
            result[entry.FullName] = buffer.ToArray();
        }

        return result;
    }

    private static byte[] ReadEntry(string path, string entryName)
    {
        using var stream = File.OpenRead(path);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        var entry = zip.GetEntry(entryName) ?? throw new InvalidOperationException($"ZIP 缺少 {entryName}");
        using var entryStream = entry.Open();
        using var buffer = new MemoryStream();
        entryStream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static List<Dictionary<string, string>> ReadCsvRows(string text)
    {
        var trimmed = text.TrimStart('\uFEFF');
        var separator = trimmed.IndexOf("\n\n", StringComparison.Ordinal);
        Assert.True(separator > 0, "CSV 应以导出元数据块开头");
        var table = trimmed[(separator + 2)..];
        using var reader = new StringReader(table);
        using var csv = new CsvReader(reader, CultureInfo.InvariantCulture);
        Assert.True(csv.Read());
        csv.ReadHeader();
        var headers = csv.HeaderRecord!;
        var rows = new List<Dictionary<string, string>>();
        while (csv.Read())
        {
            var row = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var header in headers)
            {
                row[header] = csv.GetField(header) ?? "";
            }

            rows.Add(row);
        }

        return rows;
    }
}
