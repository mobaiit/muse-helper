<div align="center">
  <img src="assets/logo.png" width="128" height="128" alt="Muse 小助手 Logo">

  <h1>Muse 小助手</h1>

  <p><strong>让任何 AI 智能体远程操控你的 Windows 电脑和手机，配对授权、随时吊销</strong></p>

  [![Release](https://img.shields.io/github/v/release/mobaiit/muse-helper?label=release)](https://github.com/mobaiit/muse-helper/releases/latest)
  [![License](https://img.shields.io/badge/license-AGPL--3.0-blue.svg)](LICENSE)
  [![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-lightgrey.svg)](#系统要求)

</div>

---

## 简介

Muse 小助手是一个以管理员权限常驻 Windows 系统托盘的单文件程序，初衷很简单：**AI 智能体想操作你的电脑时，给它一双手，但钥匙始终在你手里。**

它替智能体完成鼠标点击、键盘输入、屏幕截图和管理员权限的 PowerShell 命令，普通权限智能体过不去的管理员窗口（UIPI 拦截）它能过。接入不靠共享密钥：你复制一张**连接卡**发给智能体，它用 5 分钟有效的一次性配对码申请接入，你在电脑上点允许，它拿到自己专属的令牌。每个智能体一个令牌、一种颜色、一条日志线，谁在操作、操作了什么一目了然，不想让谁用了单独吊销，不影响其他智能体。

- 单文件 exe，约 442 KB（452,608 字节，以 Release 资产为准），双击即装，托盘常驻
- 下载就能远程：公共 MQTT 通道默认开，不用注册不用配置；本地 AI 走命名管道 / MCP 开箱即用
- 还能控制手机：ESP32 板子蓝牙 HID 操控 iPhone / 安卓，UxPlay 接收 AirPlay 投屏看屏
- 界面中文 / English 即时切换；日志英文打印、按等级着色

## 核心特性

**配对安全**

- 连接卡不含长期令牌，只有 5 分钟一次性配对码；配对还要你在电脑上点允许，卡泄露了也指挥不动电脑
- 每个智能体独立令牌（小助手只存哈希），可单独吊销、刷新连接（旧令牌立即失效，新令牌自动加密下发，不用重新发卡）
- 权限分三档：只读截图 / 点击输入 / 执行命令，配对时选，默认全部，可随时改
- 暂停即全部拒绝：点暂停后所有指令一律拒绝（包括截图），恢复后再发
- 配置文件泄露不等于失控：没有令牌，谁也发不了指令

**多通道，任选其一或同时开**

| 通道 | 适合谁 | 说明 |
|---|---|---|
| 本地直连 | 本机 AI | 命名管道原生协议 + MCP 双协议（Cursor、Claude Desktop 等 MCP 客户端直接配），仅当前登录用户可连，首次弹窗确认 |
| 私有直连 | 装了 Tailscale 的 | 100.x 地址直连，端口 15299；未装有一键安装引导，已登录自动识别 |
| 远程连接 | 云端 AI | MQTT：公共 broker 默认开、零配置；也可换 EMQX Cloud 私有部署或自定义 broker。指令 AES 加密 + HMAC 签名，带时间戳防重放 |
| 文件兼容 | 只有文件读写的沙盒智能体 | 默认关，兜底救援用；指令必须带令牌签名 |

客户端按 本地管道 → Tailscale → MQTT 自动选通道，一次会话只走一条；多台电脑靠机器标识区分，不会认错。

**多智能体并发**

多个智能体可同时接入、同时干活：只读指令并行，点击输入串行防抢鼠标，命令执行、投屏、ESP32 各走各的锁，互不堵。智能体页小卡片网格管理全部智能体，日志逐条标明是谁、走哪条通道、做了什么、成败耗时。

**控制手机**

- ESP32 板子以蓝牙 HID 操控 iPhone / 安卓：点按、滑动、输入、滚动
- UxPlay 接收 iPhone / iPad AirPlay 投屏到电脑：一键安装组件，画质、帧率、音频、H.265 等可调；智能体也能用指令启停投屏、改参数
- 安卓投屏用系统自带「连接」应用（Miracast）

## 快速开始

### 系统要求

- Windows 10 / 11（x64）
- .NET Framework 4.x
- 智能体侧用 `tools/` 脚本走 MQTT 时，智能体所在环境需装有系统 `openssl`（做 AES 加密，缺失时脚本会明确报错）；本地管道 / Tailscale 通道不需要

### 安装

1. 从 [Releases](https://github.com/mobaiit/muse-helper/releases/latest) 下载 `MuseHelper.exe`，双击运行；
2. 在用户账户控制弹窗中点击「是」；
3. 托盘出现图标即安装完成，开机自启默认开启。

### 接入智能体

1. 点首页「接入智能体」，选类型：给本地智能体 / 给远程智能体 / 全通道；
2. 连接卡已自动复制到剪贴板，远程和全通道还会显示配对码；把卡粘贴给智能体；
3. 智能体连过来后弹窗显示「XX 请求接入」，选好权限点允许，接入完成弹窗自动关闭。

连接卡是自包含的：智能体只凭卡面说明就能写最小客户端完成配对，不依赖仓库脚本。仓库里的 `tools/muse_client.py` 是现成客户端，`AGENT.md` 是给智能体的接入说明。

### 从旧版升级

- EMQX 等已有配置自动保留，不用重新配；
- **旧版令牌和共享 key 不兼容**：升级后所有智能体需用新连接卡重新配对一次；
- 自动更新默认开启，检查 GitHub 最新 Release，校验大小与 SHA-256 后静默替换；也可手动下载覆盖。

### 卸载

退出小助手，删除计划任务 `MuseHelper` 及 `%LOCALAPPDATA%\MuseHelper` 目录。

## 指令参考

指令一行一条，一批多条按序执行，单条失败不影响整批：

| 指令 | 说明 |
|---|---|
| `click x y` / `rclick` / `dblclick` | 左键 / 右键 / 双击（物理坐标） |
| `drag x1 y1 x2 y2` / `scroll n` / `move x y` | 拖拽 / 滚轮 / 移动鼠标 |
| `type 文本` / `key 键名` | 输入文本（中文走剪贴板）/ 按键 |
| `capture [x y 宽 高]` | 全屏或区域截图，随回执返回 |
| `ps <命令>` | 以管理员权限运行 PowerShell |
| `status` / `sleep 毫秒` | 查询状态 / 等待 |
| `esp32 scan\|pair\|connect\|disconnect\|status\|<板子指令>` | ESP32 板子管理与 HID 指令 |
| `airplay install\|uninstall\|start\|stop\|status\|diag\|set 键=值` | 投屏组件管理与参数 |

## 安全说明

**权限模型**：配对拿到令牌的智能体，按你给的权限档操作这台电脑；「执行命令」档等于管理员权限。请只在个人电脑上使用，只允许可信智能体接入。连接卡若包含 EMQX 账号密码（生成时会弹窗提醒），请勿泄露给无关的人。

**做不到的事**：电脑关机、锁屏、未登录时无法操作；登录界面与管理员确认弹窗位于安全桌面，无法点击也无法截图；带强反作弊的游戏窗口可能截图失败或点击无效，模拟输入在游戏中使用可能被判定违规，风险自行判断。

## 开发

C# / .NET Framework WinForms，单文件发布，无第三方 UI 库。编译请用 .NET Framework 参考程序集（不要用 Mono 类库），并引用 Windows 元数据以编译 ESP32 蓝牙代码：

```
csc /target:winexe /codepage:65001 /win32icon:MuseHelper.ico /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll /r:System.Web.Extensions.dll /r:System.Web.dll /r:System.Numerics.dll /r:System.Runtime.WindowsRuntime.dll /r:C:\Windows\System32\WinMetadata\Windows.winmd /out:MuseHelper.exe MuseHelper.cs MuseUi.cs UiKit.cs Channels.cs TaskQueueCore.cs EmqxCloud.cs Esp32Ble.cs AirPlay.cs
```

| 文件 | 说明 |
|---|---|
| `MuseHelper.cs` | 主程序：指令执行、配置、托盘、更新 |
| `Channels.cs` | 通道与认证：配对、令牌、连接卡、MCP |
| `MuseUi.cs` / `UiKit.cs` | 主窗口与界面控件 |
| `TaskQueueCore.cs` | 多智能体并发调度 |
| `Esp32Ble.cs` / `AirPlay.cs` / `EmqxCloud.cs` | ESP32 蓝牙 / 投屏 / EMQX 部署 |
| `tools/` | 智能体侧客户端脚本 |
| `AGENT.md` | 给智能体的接入说明 |

## 第三方组件与许可

投屏使用独立开源组件 **UxPlay**（不打包进 exe，首次使用时下载到 `%LOCALAPPDATA%\MuseHelper\uxplay\`），含 GStreamer、FFmpeg、GLib 等，许可与源码见组件包内说明及 [v1.3.8 release](https://github.com/mobaiit/muse-helper/releases/tag/v1.3.8) 的源码包。

## 更新日志

完整版本历史见 [CHANGELOG.md](CHANGELOG.md)。当前版本 **v2.0.0**。

## 许可证

[GNU Affero General Public License v3.0（AGPL-3.0）](LICENSE)。可自由使用、修改、分发，包括商业用途；分发修改版或以网络服务形式提供时须以 AGPL-3.0 公开源码。如不愿承担开源义务，可联系作者洽谈商业授权。

## 致谢

本项目在 [LINUX DO](https://linux.do) 社区分享，感谢社区朋友的反馈与建议。

## 免责声明

- 本项目为个人开源项目，与 Anthropic、Meta 等任何公司无关，非官方工具。
- 本项目以管理员权限运行，能够执行任意命令；请只允许可信智能体接入，妥善保管连接卡。因指令误发、凭据泄露、未授权接入造成的损失，作者不承担责任。
- 本项目按「现状」提供，不作任何明示或默示担保；模拟输入在游戏等场景可能违反相关规则，风险自行判断。
- 使用本项目即表示自行承担全部风险，并遵守所在地法律法规及所用平台条款，不得用于违法或侵权用途。
