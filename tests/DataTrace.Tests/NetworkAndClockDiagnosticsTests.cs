using System.Text;
using System.Text.Json;
using DataTrace.Application.Alarms;
using DataTrace.Application.Diagnostics;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Diagnostics;

namespace DataTrace.Tests;

public sealed class NetworkAndClockDiagnosticsTests
{
    [Fact]
    public void Classifier_Distinguishes_Network_Plc_And_Application_Faults()
    {
        var healthyNet = new PlcNetworkWindowSummary(
            10, 10, 0, 0, 1.2, 1.3, 1.8, 1.5, 1.5, 1.6, 2.0, 1.8, 0, DateTime.Now, null);
        var lossyNet = new PlcNetworkWindowSummary(
            10, 8, 2, 0.20, 2.0, 2.5, 5.0, 2.0, 3.0, 3.0, 5.0, 2.0, 0, DateTime.Now, "Ping TimedOut");

        var networkPlc = new PlcFaultInput(1, "PLC-NET", true, lossyNet, 10, 15, 0, 0, null);
        var netResult = CommunicationFaultClassifier.ClassifySystem(
            [networkPlc], new ApplicationHealthInput(0, 0, 10, 0));
        Assert.Equal(FaultDomain.Network, netResult.PrimaryDomain);

        var disconnectedPlc = new PlcFaultInput(2, "PLC-DOWN", false, healthyNet, 10, 15, 0.5, 3, null);
        var plcResult = CommunicationFaultClassifier.ClassifySystem(
            [disconnectedPlc], new ApplicationHealthInput(0, 0, 10, 0));
        Assert.Equal(FaultDomain.Plc, plcResult.PrimaryDomain);

        var okPlc = new PlcFaultInput(3, "PLC-OK", true, healthyNet, 8, 12, 0, 0, null);
        var appResult = CommunicationFaultClassifier.ClassifySystem(
            [okPlc], new ApplicationHealthInput(CollectorOverrunCount: 4, SaturatedQueueCount: 1, DbWriteP95Ms: 1200, SpoolBacklogCount: 0));
        Assert.Equal(FaultDomain.Application, appResult.PrimaryDomain);
    }

    [Fact]
    public void Classifier_Raises_LatencyPreWarning_Before_Disconnect()
    {
        var risingLatencyNet = new PlcNetworkWindowSummary(
            20, 20, 0, 0, 42.0, 22.0, 45.0, 5.0, 48.0, 24.0, 50.0, 6.0, 0, DateTime.Now, null);
        var plc = new PlcFaultInput(1, "PLC-1", Connected: true, risingLatencyNet, ReadP95Ms: 180, ReadP99Ms: 220, FailureRate: 0, RetryCount: 0, Clock: null);

        var result = CommunicationFaultClassifier.ClassifySystem([plc], new ApplicationHealthInput(0, 0, 20, 0));

        Assert.Equal(FaultDomain.Healthy, result.PrimaryDomain);
        Assert.True(result.HasLatencyPreWarning);
        Assert.NotEmpty(result.PreWarningDetails);
    }

    [Fact]
    public async Task PlcClockReader_Decodes_Word_Bcd_And_Computes_Offset()
    {
        var serverNow = new DateTime(2026, 12, 25, 18, 0, 0, DateTimeKind.Local);
        var reader = new PlcClockReader(() => serverNow);

        var conn = new PlcConnection
        {
            Id = 1,
            Name = "Mitsu",
            Brand = PlcBrand.MitsubishiMc3E,
            ClockAddress = "SD210",
            ClockFormat = PlcClockFormats.WordYmdHms
        };

        // PLC 比服务器快 12 秒
        var driver = new FakeClockDriver(PlcBrand.MitsubishiMc3E, [2026, 12, 25, 18, 0, 12]);
        var res = await reader.ReadClockAsync(conn, driver);

        Assert.True(res.Ok);
        Assert.Equal(12.0, res.OffsetSeconds);
        Assert.Equal(new DateTime(2026, 12, 25, 18, 0, 12), res.PlcTime);

        // BCD 4 字：2026-12-25 18:00:05
        var bcdWords = new ushort[] { 0x0005, 0x2518, 0x2612, 0x0005 };
        Assert.True(PlcClockReader.TryDecodeClock(bcdWords, PlcClockFormats.BcdYmdHms, FloatWordOrder.CDAB, out var bcdTime));
        Assert.Equal(new DateTime(2026, 12, 25, 18, 0, 5), bcdTime);
    }

    [Fact]
    public void ClockDriftAlarmRules_Triggers_When_Offset_Exceeds_Threshold()
    {
        var now = new DateTime(2026, 12, 25, 18, 0, 0);
        var snapshot = new NetworkAndClockSnapshot(
            now,
            new NtpStatusSnapshot(true, true, "ntp.local", 3500, 2, now, "ok", now),
            [
                new PlcNetworkClockDiagnosticView(
                    1, "PLC-A", "192.168.1.10", 6000, "SW1/P8", true,
                    1.0, 1.0, 1.5, 1.2, 1.2, 1.8, 0, 0, 0, 0, 10, 15, 0,
                    now.AddSeconds(15), now, 15.0, PlcClockReadStatus.Success, "SD210", null,
                    false, null, true, FaultDomain.Healthy, "正常", now)
            ],
            [],
            FaultDomainClassification.Healthy);

        var alarms = ClockDriftAlarmRules.Evaluate(snapshot);
        Assert.Equal(2, alarms.Count);
        Assert.All(alarms, a => Assert.Equal(LineAlarmKind.ClockDrift, a.Kind));
    }

    [Fact]
    public void CommunicationReportExporter_Exports_Csv_And_Json()
    {
        var now = new DateTime(2026, 12, 25, 18, 0, 0);
        var snapshot = new NetworkAndClockSnapshot(
            now,
            new NtpStatusSnapshot(true, true, "pool.ntp.org", 1.5, 2, now, "已同步", now),
            [
                new PlcNetworkClockDiagnosticView(
                    1, "PLC-1", "192.168.1.10", 6000, "SW-L1/Gi1/0/3", true,
                    1.2, 1.3, 2.0, 1.5, 1.6, 2.5, 0.01, 2, 1, 1, 18.5, 24.0, 0.005,
                    now, now, 0.2, PlcClockReadStatus.Success, "SD210", null,
                    false, null, false, FaultDomain.Healthy, "通信正常", now)
            ],
            [new NetworkTimelineEvent(now.AddMinutes(-10), 1, "PLC-1", "Disconnected", "TCP 超时")],
            FaultDomainClassification.Healthy);

        var csvBytes = CommunicationReportExporter.ExportCsv(snapshot);
        var csvText = Encoding.UTF8.GetString(csvBytes);
        Assert.Contains("PLC-1", csvText);
        Assert.Contains("SW-L1/Gi1/0/3", csvText);
        Assert.Contains("Disconnected", csvText);

        var jsonBytes = CommunicationReportExporter.ExportJson(snapshot);
        using var doc = JsonDocument.Parse(jsonBytes);
        Assert.Equal(1, doc.RootElement.GetProperty("Plcs").GetArrayLength());
        Assert.Equal(1, doc.RootElement.GetProperty("Timeline24h").GetArrayLength());
    }

    private sealed class FakeClockDriver(PlcBrand brand, ushort[] words) : IPlcDriver
    {
        public PlcBrand Brand { get; } = brand;
        public PlcCapabilities Capabilities { get; } = new()
        {
            MaxWordsPerRead = 64,
            MaxWordsPerWrite = 0,
            Supported = PlcCapability.ReadWord
        };
        public bool IsConnected => true;

        public bool TryParseAddress(string text, out PlcAddress address)
            => AddressParsers.For(Brand).TryParse(text, out address);

        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ushort[]> ReadWordsAsync(PlcAddress start, int wordCount, CancellationToken cancellationToken = default)
            => Task.FromResult(words);
        public Task WriteWordsAsync(PlcAddress start, ushort[] words, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
