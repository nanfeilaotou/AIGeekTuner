using AIGeekTuner.Models;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.Hardware;
using AIGeekTuner.Services.Telemetry;
using AIGeekTuner.ViewModels;

namespace AIGeekTuner.Tests.ViewModels;

public sealed class LiveDashboardTests
{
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
