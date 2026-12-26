namespace AIGeekTuner.Models.Telemetry
{
    /// <summary>
    /// Canonical Metric Catalog —— 本轮唯一事实源。
    /// 可用 canonical 指标以 <see cref="All"/> 为准。
    /// 每个键都必须至少被一个 Provider 真实映射；
    /// 不允许存在 phantom / dead key。新增指标必须同步：
    /// 本目录 + 各来源 mapper + UI 标签 + 测试。
    /// </summary>
    public static class TelemetryMetricCatalog
    {
        public static string ShortLabel(string metricKey) => metricKey switch
        {
            "cpu.package.temperature" => "温度",
            "cpu.package.power" => "Package Power",
            "cpu.total.utilization" => "使用率",
            "cpu.clock" => "时钟频率",
            "cpu.throttling" => "降频占比",
            "gpu.core.temperature" => "温度",
            "gpu.hotspot.temperature" => "热点温度",
            "gpu.memory.temperature" => "显存温度",
            "gpu.board.power" => "功耗",
            "gpu.core.utilization" => "使用率",
            "gpu.core.clock" => "核心频率",
            "gpu.memory.clock" => "显存频率",
            "memory.module.temperature" => "内存条温度",
            "gpu.memory.used" => "已用显存",
            "memory.used" => "已用内存",
            "memory.utilization" => "使用率",
            "memory.clock" => "内存频率",
            "storage.temperature" => "温度",
            _ => metricKey,
        };

        public static IReadOnlyList<TelemetryMetricKey> Cpu { get; } =
        [
            TelemetryMetricKey.CpuPackageTemperature,
            TelemetryMetricKey.CpuTotalUtilization,
            TelemetryMetricKey.CpuClock,
            TelemetryMetricKey.CpuPackagePower,
            TelemetryMetricKey.CpuThrottling,
        ];

        public static IReadOnlyList<TelemetryMetricKey> Gpu { get; } =
        [
            TelemetryMetricKey.GpuCoreTemperature,
            TelemetryMetricKey.GpuHotspotTemperature,
            TelemetryMetricKey.GpuMemoryTemperature,
            TelemetryMetricKey.GpuBoardPower,
            TelemetryMetricKey.GpuCoreUtilization,
            TelemetryMetricKey.GpuCoreClock,
            TelemetryMetricKey.GpuMemoryClock,
            TelemetryMetricKey.GpuMemoryUsed,
        ];

        public static IReadOnlyList<TelemetryMetricKey> Memory { get; } =
        [
            TelemetryMetricKey.MemoryUsed,
            TelemetryMetricKey.MemoryUtilization,
            TelemetryMetricKey.MemoryClock,
            // V2-M4.5B Gate C：per-module 温度（每根 DIMM 一个 DeviceKey）。
            TelemetryMetricKey.MemoryModuleTemperature,
        ];

        public static IReadOnlyList<TelemetryMetricKey> Storage { get; } =
        [
            TelemetryMetricKey.StorageTemperature,
        ];

        public static IReadOnlyList<TelemetryMetricKey> All { get; } =
            Cpu.Concat(Gpu).Concat(Memory).Concat(Storage).ToArray();
    }
}
