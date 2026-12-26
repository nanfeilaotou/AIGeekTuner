# 2.2 · 故障调查与证据回溯

从 5faa374a309d4e71e3c5ef574876954bc6664b41 对齐本地与远端 v2.1，独立工作树 feature/v2.2-evidence-workbench。只做本地分阶段提交，不合并、不推送、不发布，不接触私有数据、系统设置和其他软件。所有验证使用隔离数据根、合成事件及仓库 venv。真实硬件只作只读采样，推理类型单独记录。

目标是从实际采样推导缺口，让选择、提交、历史报告、引用和导出保持一致，并让本机队列在响应丢失时复用请求。先做基线和可操作的曲线工作区，再逐项落地检测、范围快照与迁移、报告、队列、视觉复审和实验。稳定后只选一项扩展。

## 接手

- 先核对 git status -sb、git log -3 --oneline、git diff。稳定基线 5faa374，根目录原工作树与旧包保留。
- 基线命令为 dotnet test -c Release、dotnet run -c Release --project AIGeekTuner.Lab -- review <空目录>、./scripts/Test-Desktop.ps1 -CheckSql。完整回归 ./scripts/Test-Project.ps1 -WithService -Publish -Desktop。
- 已确认测试模块和 Lab 自建临时根，子进程继承 AIGEEKTUNER_DATA_DIR。Windows SDK 9.0.315、Desktop 8.0.28、Python 3.13.7。基线编译成功。当前的短时测试均由各自脚本创建、回收，未启动常驻任务。
- 待核实演示缺口、范围泄露、旧库归属与响应丢失。尚未修改业务代码。
