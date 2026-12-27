<div align="center">
  <img src="assets/logo.png" width="128" height="128" alt="Muse 小助手 Logo">

  <h1>Muse 小助手</h1>

  <p><strong>为 AI 智能体提供 Windows 桌面与手机操控能力的常驻助手</strong></p>

  [![Release](https://img.shields.io/github/v/release/mobaiit/muse-helper?label=release)](https://github.com/mobaiit/muse-helper/releases/latest)
  [![License](https://img.shields.io/badge/license-AGPL--3.0-blue.svg)](LICENSE)
  [![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-lightgrey.svg)](#系统要求)

</div>

---

## 简介

**Muse 小助手** 是一个以管理员权限常驻 Windows 系统托盘的辅助程序。AI 智能体通过 MQTT 或文件通道向它发送指令，由它代为完成鼠标点击、键盘输入、屏幕截图、PowerShell 命令执行；并可借助 ESP32 板子以蓝牙 HID 操控 iPhone、通过 UxPlay 接收 AirPlay 投屏。

- 单文件 exe，约 208 KB；托盘常驻，内存几十 MB，空闲 CPU 占用可忽略
- 双击托盘图标打开主窗口；开机自启默认开启，自启时安静进入托盘
- 不绑定特定智能体：任何能读写指令文件或连接 MQTT Broker 的程序均可接入

## 功能特性

| 能力 | 说明 |
|---|---|
| 桌面操作 | 点击、右键、双击、拖拽、滚动、移动鼠标 |
| 键盘输入 | `type` 文本输入（中文走剪贴板）、`key` 组合键 |
| 屏幕截图 | 全屏 / 区域截图，随回执返回 |
| 命令执行 | `ps` 以管理员权限运行 PowerShell |
| 手机操控 | 经 ESP32 板子（BLE HID）向 iPhone / 安卓手机发送鼠标、键盘指令 |
| AirPlay 投屏 | 集成 UxPlay：一键安装、启停，画质预设（最低 / 拉满）与微调：解码、延迟、帧率、画面、音频、H.265；窗口置顶、自适应屏幕、窗口尺寸（5 档）与窗口复位（iPhone / iPad；安卓见「手机支持」） |
| 双指令通道 | MQTT（AES 加密 + HMAC 签名）与文件通道（HMAC 签名） |
| 自动更新 | 检查 GitHub Release，校验大小与 SHA-256 后静默替换 |

## 手机支持

| 手机 | 操控（ESP32 蓝牙 HID） | 看屏 / 投屏 |
|---|---|---|
| iPhone / iPad | 支持 | AirPlay 投屏到电脑（UxPlay，本软件「投屏」页） |
| 安卓 | 支持（安卓原生支持蓝牙鼠标、键盘） | 用手机自带的「无线投屏 / 多屏互动」（Miracast）投到 Windows 自带的「连接」应用 |

**安卓手机说明**

- 操控走 ESP32 的 BLE HID 鼠标键盘：点按、滑动、输入、滚动均可用；返回键可发 `esp32 key esc`，回桌面用屏幕底部上滑手势。
- 投屏不用 AirPlay（UxPlay 只支持苹果协议），也不走 ADB 调试通道：用 Windows 10/11 自带的「连接」应用接收安卓的 Miracast 镜像（要求无线网卡支持 Wi-Fi Direct），或使用手机厂商自带的投屏工具。
## 为什么需要它

智能体直接操作 Windows 应用时，通常会遇到三类障碍：

1. **权限隔离**：目标应用以管理员身份运行时，普通权限的点击、按键会被 UIPI 拦截；
2. **窗口保护**：部分窗口带捕获保护，截图是黑的；
3. **系统权限**：修改管理员目录、停止进程、更改系统设置，普通权限无法完成。

小助手的做法是自身以最高权限常驻，智能体不直接接触目标窗口，只需向它发送指令。

## 工作原理

两种指令通道共用同一个执行队列：

- **文件通道（兜底，始终可用）**：智能体向 `%LOCALAPPDATA%\MuseHelper\muse-helper-cmd.txt` 写入指令，一行一条。小助手通过文件事件监听，逐行执行：截图保存为 `muse-helper-shot.jpg`，命令输出与状态写入 `muse-helper-out.txt`，执行完成后写入 `muse-helper-done.txt` 作为完成标记。不监听网络端口。文件批次必须携带 HMAC 签名（与 MQTT 同一把密钥，格式见 [AGENT.md](AGENT.md)，可用 `tools/muse_file.py` 发送）；无签名、签名不符或时间戳过期的批次一律拒绝执行，因此本机其他程序无法通过写指令文件借用管理员权限。
- **MQTT 通道（快通道，可选）**：小助手主动连接 MQTT Broker，智能体通过 Broker 下发指令并接收回执，无需等待文件轮询。首次启动自动生成随机主题与密钥，写入同目录的 `muse-helper-mqtt.json`，默认连接免费公共 Broker `broker.emqx.io:1883`。指令与回执使用密钥进行 AES 加密与 HMAC 签名，带时间戳防重放、`#id` 防重复执行。主窗口的「MQTT 设置」页可修改 Broker、端口、TLS、账号密码、主题与密钥，或关闭 MQTT；也可使用 EMQX Cloud Serverless 私有部署（设置页可一键创建）。仓库中的 `tools/muse_mqtt.py` 是现成的智能体侧客户端。

其他实现细节：

- **提权与自启**：exe 双击后自动请求管理员权限，复制到 `%LOCALAPPDATA%\MuseHelper`，创建登录时以最高权限运行的计划任务 `MuseHelper` 并立即启动。覆盖升级无需手动退出旧版，自启等设置保留不重置。
- **防重复执行**：启动时及读取批次前都会先清空指令文件，重启后不会重复执行旧指令。
- **点击**：光标先移到目标附近再移到目标点，按下抬起带随机延迟，坐标带几像素抖动。
- **打字**：中文走剪贴板粘贴，按键走 SendKeys，键名先校验，写错直接报错。
- **截图**：全屏缩到 1280×720 存 JPEG（1920×1080 屏幕上坐标乘 1.5 即物理坐标）；区域截图保留原生分辨率，查看小字时使用。
- **执行命令**：`ps` 指令以管理员权限运行 PowerShell，不弹黑窗口，输出写回文件。

## 快速开始

### 系统要求

- Windows 10 / 11（x64）
- .NET Framework 4.x

### 安装

1. 从 [Releases](https://github.com/mobaiit/muse-helper/releases/latest) 下载 `MuseHelper.exe`，双击运行；
2. 在用户账户控制弹窗中点击「是」；
3. 托盘出现图标即安装完成。

开机自启默认开启，可在托盘右键菜单或设置页关闭。

### 更新

自动更新默认开启：启动时及每 6 小时检查一次 GitHub 最新 Release，校验通过后静默替换；关闭后仅提示，需手动点击「检查更新」。新版本校验大小与 SHA-256 通过后才替换，失败保留旧版。

### 卸载

退出小助手，删除计划任务 `MuseHelper` 及 `%LOCALAPPDATA%\MuseHelper` 目录。

## 指令参考

指令一行一条，一批可包含多条，按顺序执行：

| 指令 | 说明 |
|---|---|
| `click x y` | 左键单击（物理坐标） |
| `rclick x y` | 右键单击 |
| `dblclick x y` | 双击 |
| `drag x1 y1 x2 y2` | 拖拽 |
| `scroll n` | 滚轮滚动 |
| `move x y` | 移动鼠标 |
| `type 文本` | 输入文本（中文走剪贴板） |
| `key 键名` | 按键，如 `key ENTER`、`key ^v` |
| `capture` | 全屏截图 |
| `capture x y 宽 高` | 区域截图 |
| `ps <命令>` | 以管理员权限运行 PowerShell |
| `status` | 查询版本与状态 |
| `sleep 毫秒` | 等待 |
| `esp32 pair\|connect\|disconnect\|status` | ESP32 板子蓝牙配对 / 连接 / 断开 / 状态 |
| `esp32 ping\|home\|move 200 0\|click` | 直接向板子发送 HID 指令 |
| `airplay start\|stop\|status\|install` | 投屏组件启停、状态与安装 |

每条指令的成败、耗时与失败原因写入 `muse-helper-done.txt` 及操作日志 `muse-helper-log.txt`，单条失败不影响整批。

典型用法：截图识别界面 → 计算坐标 → 发送点击与输入 → 再次截图验证，逐步推进；不要按旧界面盲点坐标。

> 通过 ESP32 操控手机前，需先在板子屏幕上点「配对电脑」打开配对窗口。

## 智能体接入

仓库中的 [AGENT.md](AGENT.md) 是面向智能体的接入说明，提供给智能体后即可按说明调用。

| 文件 | 用途 |
|---|---|
| `AGENT.md` | 智能体接入说明（通道选择、指令格式、回执） |
| `tools/muse_mqtt.py` | MQTT 通道客户端：加密签名、发送指令、等待回执并保存截图 |
| `tools/muse_file.py` | 文件通道客户端：生成带 HMAC 签名的指令批次 |

## 安全说明

**权限模型**：谁能够发送指令（持有密钥完成文件批次签名，或通过 MQTT），谁就可以以管理员权限在这台电脑上执行任意命令。请只在个人电脑上使用，只允许可信的智能体接入，妥善保管 MQTT 密钥，不要共享安装目录。

**做不到的事**：

- 电脑关机、锁屏、未登录时无法操作；
- 登录界面与管理员确认弹窗位于安全桌面，无法点击也无法截图；
- 带强反作弊的游戏窗口可能截图失败或点击无效；本程序模拟鼠标键盘输入，在游戏中使用可能被规则判定违规，风险请自行判断。

**控制权**：托盘右键可退出、关闭自启与自动更新；删除计划任务与安装目录即彻底卸载。

## 开发

### 编译

C# / .NET Framework WinForms。请使用 .NET Framework 的参考程序集编译，不要使用 Mono 类库，否则单字符 `Split` 等重载会绑定到 .NET Core 才有的方法，在 Windows 上启动即崩溃。

```
csc /target:winexe /codepage:65001 /win32icon:MuseHelper.ico /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll /r:System.Web.Extensions.dll /r:System.Web.dll /r:System.Numerics.dll /r:System.Runtime.WindowsRuntime.dll /r:C:\Windows\System32\WinMetadata\Windows.winmd /out:MuseHelper.exe MuseHelper.cs MuseUi.cs UiKit.cs EmqxCloud.cs Esp32Ble.cs AirPlay.cs
```

仓库仅存放源码，exe 随 Release 发布。

### 目录结构

| 文件 | 说明 |
|---|---|
| `MuseHelper.cs` | 主程序：指令解析与执行、配置、托盘、更新 |
| `MuseUi.cs` | 主窗口与各页面 |
| `UiKit.cs` | 界面基础控件与主题 |
| `Esp32Ble.cs` | ESP32 BLE 连接与指令 |
| `AirPlay.cs` | UxPlay 投屏组件管理与窗口控制 |
| `EmqxCloud.cs` | EMQX Cloud 部署 |
| `tools/` | 智能体侧客户端脚本 |
| `assets/` | README 资源 |

## 第三方组件与许可

「投屏」页使用独立的开源组件 **UxPlay**（不打包进 `MuseHelper.exe`，首次使用「一键安装投屏组件」时下载到 `%LOCALAPPDATA%\MuseHelper\uxplay\`）：

| 组件 | 版本 | 许可 | 源码 |
|---|---|---|---|
| UxPlay | 1.74（commit 026f9ba） | GPL-3.0-or-later（`lib/` 部分子目录 LGPL-2.1-or-later） | https://github.com/FDH2/UxPlay |
| GStreamer 及插件 | 1.x（MSYS2 UCRT64） | LGPL-2.1-or-later | https://gstreamer.freedesktop.org/ |
| FFmpeg（gst-libav） | 9.1 | LGPL / GPL | https://ffmpeg.org/ |
| GLib | 2.90.3 | LGPL-2.1-or-later | https://gitlab.gnome.org/GNOME/glib |

- 组件包内附 `LICENSE-UxPlay-GPL-3.0.txt`、`LICENSE-libgomp.txt`、`NOTICE.txt`、`THIRD-PARTY-LIBRARIES.txt`。
- 对应源码包 [`uxplay-win64-source.zip`](https://github.com/mobaiit/muse-helper/releases/download/v1.3.7/uxplay-win64-source.zip)，与二进制组件包同处 [v1.3.7 release](https://github.com/mobaiit/muse-helper/releases/tag/v1.3.7)：UxPlay 1.74（commit 026f9ba）未修改源码 + 构建说明 `BUILD-NOTES.md` + 许可文本。
## 更新日志

完整版本历史见 [CHANGELOG.md](CHANGELOG.md)。当前版本 **v1.3.7**。

## 许可证

本项目以 [GNU Affero General Public License v3.0（AGPL-3.0）](LICENSE) 开源。

- 可自由使用、修改、分发，包括商业用途；
- 分发修改版本，或以网络服务形式提供本软件（含修改版）时，须以 AGPL-3.0 公开相应源代码；
- 须保留版权声明与许可声明；
- 如不愿承担 AGPL 的开源义务，可联系作者洽谈商业授权。

## 致谢

本项目在 [LINUX DO](https://linux.do) 社区分享，感谢社区朋友的反馈与建议。

## 免责声明

- 本项目为个人开源项目，与 Anthropic、Meta 等任何公司无关，非官方工具；文中提及的产品名称归其权利人所有。
- 本项目仅用于学习研究，请勿用于生产环境或商业用途。
- 本项目按「现状」提供，不作任何明示或默示的担保，包括但不限于可用性、稳定性、安全性及对特定用途的适用性。
- 本项目以管理员权限运行，能够执行任意命令。谁能发送指令，谁就能控制这台电脑。请只在个人电脑上使用，只允许可信的智能体接入，妥善保管 MQTT 密钥，不要共享安装目录。因指令误发、密钥泄露、未授权接入等造成的任何损失，包括但不限于数据丢失、系统损坏、账号异常，作者不承担责任。
- 本项目模拟鼠标键盘输入，在游戏等场景使用可能违反相关规则并导致账号处罚，风险由使用者自行判断和承担。
- 使用本项目即表示你自行承担全部风险，并遵守所在地法律法规及所用平台、服务的条款，不得将本项目用于违法或侵权用途。
