# AmdCoTuner — AMD 自动分核负压工具

面向 **AMD AM5（Ryzen 7000 / 9000，Zen4/Zen5）** 的桌面调参工具：通过 SMU 逐核写入
Curve Optimizer（负压），用 y-cruncher 跑 BKT / VT3 压测验证稳定性，报错核心自动回退；
支持超外频（BCLK / eCLK）、实时状态监控、冻屏恢复与精细调教。

## 功能

- **自动分核负压**：全核模式（统一负压 → 压测 → 报错核 +2 回退 → 重测，直到稳定），逐核精细模式（绑定单核找各自极限）。
- **超外频**：读取/设置 BCLK，显示 eCLK 同步/异步模式。
- **实时状态**：CPU/CCD 温度、BCLK、PPT/TDC/EDC、VID、SOC、逐核频率/有效频率/电压/CO；
  压测期间可一键自动暂停刷新，降低对 SMU 的干扰，让压测结果更干净。
- **冻屏提醒 + 恢复**：压测前强提醒；每测一个核心前都把「正在测哪个核 + 各核 CO」立即落盘，
  冻屏强制重启后自动识别**是哪个核心负压过激进导致冻屏**，把该核 +步长回退，并从下一核断点续跑。
- **精细调教**：PBO Scalar、FMax、PPT/TDC/EDC、Curve Shaper（Zen5）、配置档保存/加载。
- **自动告警**：SOC 电压超限（X3D ≤1.25V / 非 X3D ≤1.30V，实时显示+超限变红+弹窗）、CPU 温度过高、
  **时钟拉伸检测**（欠压不稳的典型信号：负载下频率远高于有效频率）、CO 过激进提醒、WHEA 硬件错误自动检测。
  所有阈值都可在「告警设置」页调整并持久化。
- **AI 助手**：一键把实时遥测 + 调教历史打包发给大模型（OpenAI 兼容接口，支持 Ollama/DeepSeek/OpenAI），
  获得具体到核心与数值的调参建议（AI 只建议、不自动写 SMU）。

## 环境要求

1. **Windows 10 / 11 x64**，**管理员权限**运行（UAC 弹窗点是）。
2. **PawnIO 驱动**已安装：<https://pawnio.eu/>（注册表能读到即视为已装）。
3. **CPU 为 AM5 Zen4/Zen5**（Ryzen 7000/9000）。Zen3/AM4 部分功能可用但未经充分验证。
4. **主板未锁 SMU 接口**（A620 / B840 及多数笔记本会锁，CO/PBO 无法调整）。
5. **y-cruncher**：从 <https://www.numberworld.org/y-cruncher/> 下载，解压后放到程序同级
   `tools\y-cruncher\y-cruncher.exe`（或桌面/下载目录，程序会自动检测）。

## 快速上手

1. 双击 `AmdCoTuner.exe`（首次会弹 UAC，点是）。
2. 启动后先看日志确认「SMU 初始化成功」，左侧表格会读出当前逐核 CO。
3. 在「CO 调教」页设置 **起始 CO**（建议 -20）、步长、测试项（默认 BKT+VT3）。
4. 点 **开始全核自动负压**，或 **开始逐核精细调教**（更细致、更耗时）。
5. 观察日志：报错核心会自动 +步长回退并重测，直到全部通过。
6. 稳定后点 **保存配置档** 留档。

## AI 助手

在「AI 助手」页配置 OpenAI 兼容接口（本地 Ollama 默认 `http://localhost:11434/v1`，或 DeepSeek/OpenAI 等），
点「分析当前状态并给建议」即可把 CPU 型号、逐核 CO、温度/功率/频率/VID、最近调教日志打包发给大模型，
得到具体到核心与数值的调参建议。AI 只给建议、不自动写 SMU，请人工确认后再应用。

## ⚠ 冻屏提醒（重要）

压测会让 CPU 满载，若负压过激进，系统可能**硬冻屏**（黑屏/无响应，无蓝屏），只能长按电源键
强制重启。这是正常现象，工具已把每一步状态写入 `%LOCALAPPDATA%\AmdCoTuner\journal.json`，
重启后会自动识别并提示「回滚到最后稳定配置」。

## 风险提示

- 调参可能造成系统不稳定、数据丢失或硬件损坏，请**先备份重要数据**。
- 每次只改动少量参数，逐步验证。BCLK 改动会影响内存/PCIe，风险自负。
- 工具为个人用途提供，不提供任何稳定性/安全性保证，使用风险自负。

## 自行构建

需 .NET 8 SDK：

```bash
dotnet publish src/AmdCoTuner/AmdCoTuner.csproj -c Release -r win-x64 --self-contained true -o dist
```

## 许可证

本项目基于 GPL-3.0 的 [ZenStates-Core](https://github.com/irusanov/ZenStates-Core)（SMU 访问层），
因此整体以 **GPL-3.0** 发布。第三方组件详见 `THIRD-PARTY-NOTICES.txt`。y-cruncher 为外部程序，
不随本工具分发。
