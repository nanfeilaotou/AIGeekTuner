namespace AIGeekTuner.Models.Telemetry
{
    /// <summary>遥测数据来源；数值即默认选择优先级（小者优先）。</summary>
    public enum TelemetrySourceKind
    {
        HwInfo = 0,

        Aida64 = 1,

        LibreHardwareMonitor = 2
    }

    internal static class TelemetrySourceNames
    {
        public static string Display(TelemetrySourceKind kind) => kind switch
        {
            TelemetrySourceKind.HwInfo => "HWiNFO",
            TelemetrySourceKind.Aida64 => "AIDA64",
            TelemetrySourceKind.LibreHardwareMonitor => "LibreHardwareMonitor",
            _ => "未知来源"
        };
    }
}
