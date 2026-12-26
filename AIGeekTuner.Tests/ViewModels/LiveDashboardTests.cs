using AIGeekTuner.Models;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.Hardware;
using AIGeekTuner.Services.Telemetry;
using AIGeekTuner.Services.SessionAnalysis;
using AIGeekTuner.Services.Storage.Timeline;
using AIGeekTuner.Tests.TestSupport;
using AIGeekTuner.ViewModels;

namespace AIGeekTuner.Tests.ViewModels;

public sealed class LiveDashboardTests
{
    [Fact]
    public void Trend_IsBounded_AndNeverConnectsMissingSamplesOrDifferentSources()
    {
        var first = DateTimeOffset.UnixEpoch;
        DashboardSnapshot? last = null;
        OverviewMetric Push(int i, double? n = 0, TelemetrySourceKind source = TelemetrySourceKind.HwInfo)
        {
            var at = first.AddSeconds(i);
            TelemetryReading[] readings = n == null ? [] : [new(TelemetryMetricKey.CpuTotalUtilization, n.Value,
                TelemetryUnit.Percent, TelemetryDeviceIdentity.Cpu("合成"), source, "test", null, at)];
            last = DashboardSnapshot.Create(new(at, readings, [], []), last, 1000);
            return last.Metrics[0];
        }
        Assert.Equal("0 %", Push(0).Value);
        Assert.False(Push(1).History[^1].Break);
        Assert.Equal("—", Push(2, null).Value);
        Assert.True(Push(3).History[^1].Break);
        Assert.True(Push(4, 1, TelemetrySourceKind.Aida64).History[^1].Break);
        Assert.True(Push(10, 1, TelemetrySourceKind.Aida64).History[^1].Break);
        for (var i = 11; i < 120; i++) Push(i);
        Assert.Equal(60, Push(120).History.Count);
        Assert.Single(Push(200).History);
        Assert.Empty(Push(300, null).History);
    }

    [Fact]
    public async Task Recent_ExcludesExamplesInNormalModeAndPointsToTheRecordedGap()
    {
        using var temp = new TempDirectory();
        var db = new SessionDatabase(temp.FullPath);
        Assert.Null(RecentObservation.Read(db, false));
        await OfflineCase.SeedAsync(db, OfflineCase.NoIncident);
        Assert.Null(RecentObservation.Read(db, false));
        var demo = RecentObservation.Read(db, true)!;
        Assert.Contains("6 帧", demo.Quality);
        Assert.Equal(OfflineCase.NoIncident, demo.Target.Id);
        Assert.Contains("合成", demo.Title);
        var sample = Services.Storage.Timeline.SessionDatabaseTests.Example("actual-path");
        db.Write(sample);
        var info = RecentObservation.Read(db, false)!;
        Assert.Equal(sample.Id, info.Target.Id);
        Assert.Equal(sample.Samples[1].CapturedAtUtc, info.Target.At);
        Assert.Contains("未采集系统事件", info.Quality);
    }

    [Fact]
    public async Task HubOwnsReadingAndTimestamp_NoExtraLegacySensorRead()
    {
        var source = new Sources();
        var vm = new HardwareInfoViewModel(source, source, source);
        await vm.InitializeSensorsAsync();
        Assert.Equal(0, source.UnusedReads);
        Assert.True(vm.HasSensorData);
        Assert.Contains("1", vm.SensorStatus);
        Assert.Equal(source.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"), vm.SensorCapturedAt);
        source.Available = false;
        await vm.RefreshSensorsCommand.ExecuteAsync();
        Assert.False(vm.HasSensorData);
        Assert.False(vm.HasLiveCards);
    }

    private sealed class Sources : ITelemetryHub, IHardwareDetectionService, IHardwareSensorService
    {
        public int UnusedReads;
        public bool Available = true;
        public readonly DateTimeOffset Time = DateTimeOffset.UnixEpoch.AddDays(1);
        public Task<HardwareInfo> DetectAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new HardwareInfo());
        Task<HardwareSensorSnapshot> IHardwareSensorService.ReadAsync(CancellationToken cancellationToken)
        {
            UnusedReads++;
            return Task.FromResult(new HardwareSensorSnapshot());
        }
        public Task<TelemetrySnapshot> ReadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new TelemetrySnapshot(Time, Available ?
                [new(TelemetryMetricKey.CpuTotalUtilization, 0, TelemetryUnit.Percent,
                    TelemetryDeviceIdentity.Cpu("CPU"), TelemetrySourceKind.HwInfo, "load", null, Time)] : [], [], []));
    }
}
