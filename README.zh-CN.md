# Agent Panel

[English](README.md)

Agent Panel 是给 Windows 上 1920×480 条形副屏用的状态面板。面板上显示这些内容：

- [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) 读到的硬件传感器；
- 日期和时间；
- 各块硬盘；
- 你自己的脚本写出来的任何数字，比如编程 agent 的额度、另一台机器的负载。

画面用 [SkiaSharp](https://github.com/mono/SkiaSharp) 原生绘制。托盘图标会显示面板是否正常运行。

![Agent Panel](docs/screenshot.png)

- **占用低。** 整个面板连同传感器读取，大约占一个 CPU 核心的 10–13%，内存不到 250 MB。风扇每秒重画 30 次，其余内容每秒重画 10 次。硬盘的 SMART 数据每 30 秒读一次，读写活动则来自 Windows 的性能计数器。
- **不用编译环境。** 三个 C# 文件在第一次启动时由 PowerShell 的 `Add-Type` 编译并缓存，所以不需要 .NET SDK。
- **布局写在 JSON 里。** 有哪些列、圈和条，各接哪个传感器，都在一个配置文件里设置。
- **自己照看自己。** 托盘程序负责把渲染器一直放在条形屏上。Windows 调整显示器排列时，面板跟着屏幕走；屏幕没了就自动隐藏。

## 需要

- Windows 10 或 11，并且桌面里有一块 1920×480 的屏幕。面板按尺寸找这块屏幕。字体用的是 Windows 11 自带的 Segoe UI Variable Display。
- [PowerShell 7](https://github.com/PowerShell/PowerShell)（在 7.6 上测试过）。
- 安装时需要一次管理员权限。之后数据服务每次登录都以管理员权限运行，因为读 CPU 和内存温度、硬盘 SMART 都需要它。

## 安装

在管理员权限的 PowerShell 7 里，进入克隆下来的文件夹：

```powershell
./get_dependencies.ps1   # 从 nuget.org 下载 LibreHardwareMonitorLib 和 SkiaSharp
./install.ps1            # 如果还没有配置文件，就把 config.example.json 复制到 ~/.config/agentpanel/config.json，
                         # 然后注册并启动两个计划任务
```

几秒后面板就会出现。

要让面板适合你的机器，编辑 `~/.config/agentpanel/config.json`，然后在托盘菜单里点“重启渲染器”。改了 `port`、`paths`、`sensors`、`external` 或 `disks` 的话，要点“重启数据服务”才生效。

查自己硬件的传感器 id：在服务运行时打开 <http://127.0.0.1:8830/api/sensors>，或者运行：

```powershell
Invoke-RestMethod http://127.0.0.1:8830/api/sensors | Format-Table id, hardware, name, type, value
```

卸载：在管理员权限下运行 `./uninstall.ps1`。它会停掉面板、删除两个计划任务，但不删除任何文件。

## 托盘图标

Windows 11 会把新的托盘图标先放进隐藏区（任务栏右下角的 `^`）。想让它一直显示在任务栏上，打开“设置 → 个性化 → 任务栏 → 其他系统托盘图标”。

图标里圆点的颜色表示状态：

- 绿：正常。
- 橙：渲染器正在启动，或者数据服务没有提权（没有温度）。
- 红：数据服务 5 秒没有响应。
- 灰：已暂停，或者已切换到另一个面板程序。

右键菜单里有这些项：

- 暂停显示 / 恢复显示
- 重启渲染器
- 重启数据服务：会弹 UAC
- 预览截图：把当前画面存成 PNG 并打开。双击图标也是这个功能。
- 打开日志文件夹
- 切换到另一个面板程序，或者切回来：配置了 `alternate` 才有这一项，会弹 UAC。
- 退出：下次登录会再启动。

菜单默认是英文；配置里设 `"language": "zh-CN"` 就是中文。

## 配置

所有配置项、列的类型和每个字段，见英文 README 的 [Configuration](README.md#configuration) 一节。这里只列要点：

- **数字从哪里来。** 每个数字都要写明来源。`"lhm:<id>"` 是 LibreHardwareMonitor 的一个传感器；`"ext:<n>"` 是一个外部值，从注册表读取。
- **三种列。**
  - `rings`：最多四个圈，排成 2×2，下面还能放两条进度条。
  - `device`：CPU 或 GPU 卡片。有一个负载圈，圈里显示温度，下面是功耗；旁边三行带进度条的数值；底部是温度曲线；还有风扇。
  - `clock_storage`：日期和时间，下面每块硬盘一行。
- **列的位置。** 没写 `x` 的列会在屏幕上平均分布。

## 外部值

任何能写注册表的东西，都能往面板上放数字。按默认设置，外部值 `n` 就是 `HKCU\SOFTWARE\HWiNFO64\VSB\ValueRaw<n>`。

这个位置正是 [HWiNFO](https://www.hwinfo.com/) 的 Gadget 输出写入的地方，所以 LibreHardwareMonitor 读不到的主板风扇，可以从 HWiNFO 拿。你自己的脚本请用 HWiNFO 不用的编号：

```powershell
Set-ItemProperty 'HKCU:\SOFTWARE\HWiNFO64\VSB' -Name ValueRaw900 -Value '184.2'
```

## 许可

本项目使用 MIT 许可，见 [LICENSE](LICENSE)。`get_dependencies.ps1` 会从 nuget.org 下载 LibreHardwareMonitorLib（MPL-2.0）和 SkiaSharp（MIT）；这两个库都不包含在本仓库里。
