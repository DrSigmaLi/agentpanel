# Agent Panel

**编程 agent 和电脑的状态，抬眼就能看到：Claude Code、Codex、Antigravity 的 token 和额度，旁边是温度、负载、网速和硬盘。可以放在一块条形小屏上、桌面一角，或者手机上。**

用于 Windows。不用账号，没有遥测，数字只留在你自己的电脑上。

[English](README.md) · [使用说明](docs/GUIDE.zh-CN.md) · [更新记录（英文）](CHANGELOG.md)

![Agent Panel：小屏上用快捷键切换的三个页面、手机上的同一组页面、浮在任意桌面上的可点穿卡片](docs/overview.png)

*图由面板自己用演示数据绘制，名称和数字都是虚构的；能统计 token 的 agent 是上面写的三个。壁纸是 Steam 创意工坊的 Wallpaper Engine 场景 [cyberpunk edgerunners](https://steamcommunity.com/sharedfiles/filedetails/?id=2885492021)；《赛博朋克：边缘行者》及其角色归 CD PROJEKT RED 和 Trigger 所有，不在本项目的许可证范围内。*

## 哪些自己就有，哪些要另外准备

| | |
|---|---|
| **自己就有** | Claude Code、Codex、Antigravity 的 token 数，来自它们留在本机的日志，还有同一份日志里的 Codex 额度；负载、内存、网速、硬盘和 NVIDIA 显卡 |
| **要装 [PawnIO](https://pawnio.eu/) 驱动** | 处理器的温度、功耗和频率 |
| **要你自己写个小脚本** | Claude 和 Antigravity 的额度，以及任何你想看的数字。[能写注册表的程序](docs/GUIDE.zh-CN.md#外部值)都可以往面板上放数字 |

## 开始

用**管理员权限**打开 PowerShell 7：

```powershell
git clone https://github.com/DrSigmaLi/agentpanel; cd agentpanel
./get_dependencies.ps1      # 从 nuget.org 下载三个库
./install.ps1               # 启动面板，以后每次登录自动启动
```

有 1920×480 的屏幕时，半分钟内就会显示。**没有这种屏幕？** 主屏一角会出现卡片；想换地方，就右键单击托盘图标（可能收在 `^` 里），在 **显示方式** 里选。想去掉时运行 `./uninstall.ps1`。

左键单击托盘图标可以直接选择页面，也可以按 `Ctrl+Alt+0` 切换。右键打开完整菜单。两个菜单都有 **打开设置**。不想让它读 agent 的日志，就在设置的齿轮里关掉 **扫描 token 用量**，再从托盘菜单重新启动数据服务。

[先看到什么，缺了东西怎么办](docs/GUIDE.zh-CN.md#安装)

## 为什么用它

### 撞上限额之前就看到

![1920×480 条形屏上的 agents 页面：两个 Claude 登录、Codex 和 Antigravity，各有 5 小时和 7 天的额度条、24 小时 token 曲线和合计，右边是两台电脑的负载](docs/pictures/agents-zh.png)

每个额度窗口是一根会变短的条：有颜色的部分是还剩多少额度，白线是还剩多少时间。颜色超过白线，可以继续用；落在白线后面，就该慢一点。同一个工具有几个登录时，各有自己的卡片。

### 整台电脑一眼看完

![硬件页面：agents、服务器、处理器、显卡、这台电脑、时钟和四块硬盘](docs/pictures/hardware-zh.png)

传感器数据来自 [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor)；装了 HWiNFO 的话，主板风扇从它那里读。另一台电脑也可以把负载送过来。

### 放在你会看的地方

![普通桌面一角的卡片，和手机上的同一组页面](docs/pictures/anywhere-zh.png)

不一定要有条形屏。**桌面卡片** 浮在一角，点击会穿过去，鼠标移上去就变淡。**手机网页** 扫一下二维码，同一网络里的手机和平板都能打开。在条形屏上，还有一页会把壁纸让出来：

![壁纸页面：画面四角放着时钟和小圆环](docs/pictures/wallpaper-zh.png)

## 点一点就能设置

在实时预览里点一块区域，选它显示什么，然后应用。

![设置页：硬件页面的预览里选中了一栏，右边是这一栏显示的数据](docs/pictures/settings-zh.png)

## 全部功能

**显示**
- agents 页面、分栏页面、只用四角的页面，用快捷键或托盘菜单切换
- 5 小时和 7 天的额度窗口，单独限额的第三根条，24 小时曲线，今天、7 天和 30 天的 token
- 处理器、显卡、内存、网速、风扇；每块硬盘的空间、温度和读写
- 中文和英文

**位置**
- 1920×480 的屏幕，其他屏幕按比例缩放
- 桌面卡片：放在各角、集中一处，或自由摆放；游戏或视频全屏时自动隐藏
- 手机和平板，需要密钥，只限本地网络

**运行**
- 带实时预览的设置窗口；所有设置也就是一个 JSON 文件
- 几台电脑可以通过其中一台共享数字，用一次性配对码连接
- 托盘图标告诉你是否一切正常，停掉的部分会自动重启
- 不用编译环境，也不用 .NET SDK：PowerShell 在第一次启动时编译

每个选项见[使用说明](docs/GUIDE.zh-CN.md)。

## 使用前要知道

- **只支持 Windows**，需要 PowerShell 7。数据服务以管理员权限运行，因为读传感器必须这样。
- **它会占一点资源。** 在一台电脑上测得：全屏页面约占一个处理器核心的 17%，壁纸页面约 3%，内存约 400 MB（[怎么测的](docs/GUIDE.zh-CN.md#占用)）。
- **它查不了 Claude 和 Antigravity 的额度。** 它不会登录任何账号。
- Antigravity 没有公开它的文件格式，更新之后 token 统计可能失效。
- 还很早期：0.3 版，为一张桌子做的，也在那里使用。没有在 Windows 10 上试过。

## 隐私

agent 的日志里有你的对话。Agent Panel 读它们只为数 token，在这台电脑上只保存数量、时间，以及日志文件的名称和所在文件夹，不保存对话文字。它不向互联网发送任何东西，只有 `get_dependencies.ps1` 会联网。在你打开手机网页或共享之前，数据服务只回答这台电脑。[详细说明](docs/GUIDE.zh-CN.md#隐私和联网)。

## 更新和问题

改了什么见[更新记录](CHANGELOG.md)。
缺了什么、哪里坏了？[提一个 issue](https://github.com/DrSigmaLi/agentpanel/issues)。

MIT 许可。下载的库各有自己的许可：LibreHardwareMonitorLib（MPL-2.0）、SkiaSharp（MIT）、WebView2（微软）。Agent Panel 与 Anthropic、OpenAI、Google 没有关系。
