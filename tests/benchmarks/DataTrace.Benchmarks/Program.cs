using System.Diagnostics;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

var fullScale = args.Contains("--full-scale", StringComparer.OrdinalIgnoreCase);
var months = 36;
var recordsPerMonth = fullScale ? 300_000 : 1_000; // --full-scale => 10.8M records across 36 months

var root = Path.Combine(Path.GetTempPath(), $"datatrace-bench-{Guid.NewGuid():N}");
var runtimeDir = Path.Combine(root, "runtime");
Directory.CreateDirectory(runtimeDir);

try
{
    var factory = new RuntimeDbFactory(runtimeDir);
    var queries = new RuntimeQueryService(factory);
    var baseMonth = new DateTime(2024, 1, 1);

    Console.WriteLine($"[Benchmark] Seeding {months} monthly DBs x {recordsPerMonth} records ({months * (long)recordsPerMonth:N0} total)...");
    var seedSw = Stopwatch.StartNew();
    for (var m = 0; m < months; m++)
    {
        var monthStart = baseMonth.AddMonths(m);
        var monthKey = monthStart.ToString("yyyyMM");
        await using var db = factory.Open(monthKey);
        var batch = new List<CollectRecord>(1000);
        for (var i = 0; i < recordsPerMonth; i++)
        {
            var ts = monthStart.AddSeconds(i * 2);
            batch.Add(new CollectRecord
            {
                StationId = (i % 6) + 1,
                StationCode = $"ST0{(i % 6) + 1}",
                PalletCode = $"P{i % 200:D4}",
                SerialNo = $"SN-{monthKey}-{i:D7}",
                RecipeCode = i % 2 == 0 ? "MODEL-A" : "MODEL-B",
                TriggerTime = ts,
                TriggerTimeUtc = ts.ToUniversalTime(),
                CompleteTime = ts.AddMilliseconds(180),
                DurationMs = 180,
                Judgement = i % 50 == 0 ? Judgement.Ng : Judgement.Ok,
                ResultCode = i % 50 == 0 ? (short)1 : (short)0
            });
            if (batch.Count >= 1000)
            {
                db.CollectRecords.AddRange(batch);
                await db.SaveChangesAsync();
                db.ChangeTracker.Clear();
                batch.Clear();
            }
        }
        if (batch.Count > 0)
        {
            db.CollectRecords.AddRange(batch);
            await db.SaveChangesAsync();
        }
    }
    Console.WriteLine($"[Benchmark] Seeded in {seedSw.Elapsed.TotalSeconds:0.2f}s");

    var latencies = new List<double>();
    for (var run = 0; run < 20; run++)
    {
        var sw = Stopwatch.StartNew();
        await queries.AggregateAsync(
            "bench.36m.station",
            async (db, month, ct) =>
            {
                return await db.CollectRecords.AsNoTracking()
                    .Where(r => r.StationId == 1)
                    .OrderByDescending(r => r.TriggerTime)
                    .Take(50)
                    .Select(r => new { month, r.Id, r.SerialNo })
                    .ToListAsync(ct);
            });
        sw.Stop();
        latencies.Add(sw.Elapsed.TotalMilliseconds);
    }

    latencies.Sort();
    var p95 = latencies[(int)Math.Ceiling(0.95 * latencies.Count) - 1];
    var p99 = latencies[(int)Math.Ceiling(0.99 * latencies.Count) - 1];
    var baseline = QueryPerformanceBaselines.ThirtySixMonthBaseline;
    var violations = QueryPerformanceBaselines.Evaluate(baseline, p95, p99);
    Console.WriteLine($"[Benchmark] 36-month query P95={p95:0.1f}ms, P99={p99:0.1f}ms (Target P95<={baseline.TargetP95Ms}ms, P99<={baseline.TargetP99Ms}ms)");
    Console.WriteLine(violations.Count == 0
        ? "[Benchmark] Baseline PASS"
        : $"[Benchmark] Baseline VIOLATIONS: {string.Join("; ", violations)}");

    var health = await queries.GetMonthlyHealthReportAsync();
    Console.WriteLine($"[Benchmark] Health report: {health.TotalMonths} months, {health.TotalCollectRecords:N0} records, {health.TotalSizeBytes:N0} bytes");
}
finally
{
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    try { Directory.Delete(root, recursive: true); } catch { }
}
