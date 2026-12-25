# 诊断工作台的使用路径

先看实测状态，再录制一段，或在历史中选择一段。主操作是定位异常时刻，选中后应直接看到数值、来源、数据缺口、对应事件及进入报告的路径。打开示例必须标注合成数据。日志诊断与录制报告保持区分，不能把最近一次日志分析当作当前会话结论。

- 使用 [Fluent 2 间距](https://fluent2.microsoft.design/layout) 划分导航、对象、操作和证据。桌面左栏保持可见，标题栏保留 WPF 原生按钮、移动与最大化约束。按照本机 ui-reference 的布局建议，优先校验 1180×760 与 1024×680 DIP、键盘焦点与长中文。
- 参考 [Material 规范中的列表和详情](https://developer.android.com/develop/ui/compose/layouts/adaptive/canonical-layouts) 与本机手册的 GitHub Primer、Apple HIG、Ant Design 和 shadcn 数据表条目。WPF 复用原来的命令、模板与列表，不引入浏览器内核。
- 参考 [Argus 历史交互](https://github.com/Ray-lea/Argus/blob/main/docs/guide/history.md) 的选时和缺口表达、[存储策略](https://github.com/Ray-lea/Argus/blob/main/docs/guide/settings/data.md) 的年龄和容量维度。这里按手动会话查看，按显示预算保留极值，用户确认后清理。定位后查看关联证据，不枚举或控制进程。Argus 为 AGPL-3.0，仅研究文档，没有复制代码或素材。
- 采集继续使用 [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) 库及既有独立 CPU/GPU 枚举。设备不可见、缺失或降级时说明来源。所有新颜色在 Light/Dark 资源里命名，主题只作用于本应用。

## 显示缩放

桌面脚本对本项目实例调用 GetWindowDpiAwarenessContext 和 AreDpiAwarenessContextsEqual。添加本应用清单前，144 DPI 下 PerMonitorV2 为 false；添加后仍为 144 DPI，PerMonitorV2 为 true。使用进程清单声明，无需更改系统设置。参见 [Windows 的 DPI 清单说明](https://learn.microsoft.com/en-us/windows/win32/hidpi/setting-the-default-dpi-awareness-for-a-process)。此项只验证当前窗口模式；真实跨不同缩放比的显示器仍需另测。
