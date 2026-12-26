# Muse小助手

给 Muse 这类 AI 智能体当手的 Windows 常驻小助手。智能体发指令，小助手以管理员权限替它点击、打字、按键、截图、执行 PowerShell 命令，结果再传回去。

单文件 exe 约 129 KB，托盘常驻，常驻内存几十 MB，空闲 CPU 占用可忽略。双击托盘打开主窗口，日常自启安静进托盘不弹窗。

**v1.3.3**：修复 ESP32 配对等回复超时（维持 GATT 会话等 MTU 协商，配对回复不再因默认 MTU 23 被丢弃；旧连接通知不串入新会话）；ESP32 页拆状态面板与控制面板，操作中禁用按钮防重复点击排队。

**v1.3.2**：ESP32 电脑入口与手机入口分清——列表显示完整 `CLI ESP32 Agent XXXX`（电脑入口）并合并双身份为一条；本地无配对记录时「连接」自动转配对发配对帧，不再误导报错；界面 ESP32 操作写日志。配对前点板子屏幕「配对电脑」（新固件双入口，配对电脑不踢手机）。投屏默认竖屏填满 1080x1920、GPU 色彩转换，投屏页可切画面模式。

**v1.3.1**：修复 ESP32 扫描/连接与投屏卡顿断线，加投屏设置。

**v1.3.0**：ESP32 页改多板子流程——先扫描附近板子列表（名字/信号/是否已配对），选中哪块再配对连接，已配对的逐块记住、上次选中的自动连；指令加 `esp32 scan`、`esp32 pair/connect <名字片段>`。投屏组件包补齐 GStreamer level 等插件（之前缺 level 导致启动后退出、手机搜不到），更新后需在投屏页重新一键安装组件。

**v1.2.9**：修复投屏组件缺 libgomp-1.dll 导致 libav 插件加载失败、启动即退出；启动日志落盘、自动放行防火墙。

**v1.2.8**：新增 ESP32 板子蓝牙直连（界面「ESP32 板子」页一键配对连接、托盘看状态、指令 `esp32 <命令>` 给板子发 HID 指令），走板子固件自带 CLI 协议，不经 esp32agent，与 Manina App 共存。另加「投屏」页：一键自动下载安装 UxPlay 投屏组件（组件包约几十 MB，装到 `%LOCALAPPDATA%\MuseHelper\uxplay\`，不打包进 exe；UxPlay 为 GPL-3.0，许可证随组件包附带，源码 https://github.com/FDH2/UxPlay ）、一键启停，指令 `airplay start|stop|status`。

**v1.2.6**：文件通道加 HMAC 签名（与 MQTT 同一把密钥、同一套派生），无签名/签不对/时间戳过期的批次一律拒绝执行；新增 `tools/muse_file.py` 签名客户端。旧的无签名写文件方式不再可用。

## 为什么需要它

智能体操作 Windows 应用时有三堵墙：目标应用以管理员身份运行时，普通权限的点击按键会被界面权限隔离（UIPI）挡掉；有些窗口带捕获保护，截图是黑的；改管理员文件夹、停进程、改系统设置，智能体自己的电脑控制也碰不了。

小助手的办法是自己以最高权限常驻，智能体不用直接碰目标窗口，发指令给它就行。

## 原理

两条指令通道，共用同一个执行队列：

- **文件通道（兜底，永远可用）**：智能体往 `%LOCALAPPDATA%\MuseHelper` 目录的 `muse-helper-cmd.txt` 写指令，一行一条；小助手用文件事件监听，读到就逐行执行，截图存 `muse-helper-shot.jpg`，命令输出和状态写 `muse-helper-out.txt`，执行完写 `muse-helper-done.txt` 作为完成标记。没有网络端口。文件批次必须带 HMAC 签名（与 MQTT 同一把密钥，格式见 AGENT.md，用 `tools/muse_file.py` 发），无签名、签不对或时间戳过期的批次一律拒绝执行，本机其他程序写指令文件借不到管理员权限。
- **MQTT 通道（快通道，可选）**：小助手主动外连一个 MQTT broker，智能体通过 broker 发指令、收回执，不用等文件轮询。首次启动自动随机生成主题和密钥，写进同目录的 `muse-helper-mqtt.json`，默认连免费公共 broker `broker.emqx.io:1883`，不用注册账号；指令和回执用密钥 AES 加密加 HMAC 签名，带时间戳防重放、`#id` 防重复执行。主窗口的 MQTT 页可改 broker、端口、TLS、账号密码、主题和密钥，或关掉 MQTT；想更稳可以换 EMQX Cloud Serverless 私有部署，设置页可一键创建。仓库 `tools/muse_mqtt.py` 是现成的智能体侧客户端。

其他细节：

- **提权与自启**：exe 双击后自动请求管理员权限，把自己复制到 `%LOCALAPPDATA%\MuseHelper`，建登录时以最高权限运行的计划任务 `MuseHelper` 并立即启动。覆盖升级不用手动退出旧版，自启等设置保留不重置。
- **防重演**：启动时和读到一批指令时都先清空指令文件，重启后不会把旧指令再执行一遍。
- **点击**：光标先移到目标附近再移到目标点，按下抬起带随机延迟，坐标带几像素抖动。
- **打字**：中文走剪贴板粘贴不乱码，按键走 SendKeys，键名先校验，写错直接报错。
- **截图**：全屏缩到 1280×720 存 JPEG（1920×1080 屏幕上坐标乘 1.5 就是物理坐标）；区域截图是原生分辨率，看小字时用。
- **执行命令**：`ps` 指令以管理员权限跑 PowerShell，不弹黑窗口，输出写回文件。

## 指令

一行一条，一批写完一起执行：

- `click x y` / `rclick x y` / `dblclick x y` 点击、右键、双击（物理坐标）
- `drag x1 y1 x2 y2` 拖拽，`scroll n` 滚轮，`move x y` 移动鼠标
- `type 文本` 粘贴输入，`key 键名` 按键（如 `key ENTER`、`key ^v`）
- `capture` 全屏截图，`capture x y 宽 高` 区域截图
- `ps <命令>` 管理员 PowerShell，`status` 查版本和状态，`sleep 毫秒` 等待
- `esp32 pair|connect|disconnect|status` 板子蓝牙配对/连接/断开/状态；`esp32 ping|home|move 200 0|click` 直接给板子发 HID 指令，结果写 `muse-helper-out.txt`（配对前先点板子屏幕「配对电脑」开窗）

每条指令的成败、耗时、失败原因写进 `muse-helper-done.txt` 和操作日志 `muse-helper-log.txt`，一条失败不拖垮整批。典型用法：截图认界面，算坐标，发点击和输入，再截图验证，一轮一轮推进，坐标不能按旧界面盲点。

## 安装与更新

下载 Release 里的 `MuseHelper.exe` 双击，点一次管理员确认，托盘出现图标就是好了。开机自启默认开，托盘右键或设置页可关。卸载：退出小助手，删计划任务 `MuseHelper` 和 `%LOCALAPPDATA%\MuseHelper` 目录。

自动更新默认开启：启动时和每 6 小时查一次 GitHub 最新 Release，静默切换不弹窗；关掉后只提示，手动点「检查更新」再决定。新版校验大小和 sha256 通过才替换，失败保留旧版，不会把自己更新坏。

## 通用接入

不绑定任何智能体：任何能读写指令文件、或能连 MQTT broker 的智能体、脚本、自动化工具都能用，不需要 SDK。仓库里的 `AGENT.md` 是写给智能体看的接入说明，把它喂给智能体，它就知道怎么用。

## 安全说明

权限模型说清楚：谁能发指令（拿到密钥给文件批次签名，或走 MQTT），谁就能以管理员权限在这台电脑上执行任意命令。只在自己的电脑上用，只让可信的智能体接入，安装目录不要共享。

做不到的：电脑关机、锁屏、未登录时操作不了；登录界面和管理员确认弹窗在安全桌面上，点不了也截不到；带强反作弊的游戏窗口可能截不到图或点不动。它做的是模拟鼠标键盘输入，在游戏里用可能被规则判定违规，风险自己判断。

控制权在电脑主人手里：托盘右键可退出、关自启、关自动更新，删计划任务和安装目录即彻底卸载。

## 编译

C#，.NET Framework WinForms。注意要用 .NET Framework 的参考程序集编译，不要用 Mono 的类库，否则单字符 `Split` 这类重载会绑到 .NET Core 才有的方法，在 Windows 上启动就崩。

```
csc /target:winexe /codepage:65001 /win32icon:MuseHelper.ico /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll /r:System.Web.Extensions.dll /r:System.Web.dll /r:System.Numerics.dll /r:System.Runtime.WindowsRuntime.dll /r:C:\Windows\System32\WinMetadata\Windows.winmd /out:MuseHelper.exe MuseHelper.cs MuseUi.cs UiKit.cs EmqxCloud.cs Esp32Ble.cs AirPlay.cs
```

仓库只放源码，exe 发在 Release 里。

## 免责声明

- 本项目为个人开源项目，与 Anthropic、Meta 等任何公司无关，非官方工具；文中提及的产品名称归其权利人所有。
- 本项目仅用于学习研究，请勿用于生产环境或商业用途。
- 本项目按「现状」提供，不作任何明示或默示的担保，包括但不限于可用性、稳定性、安全性及对特定用途的适用性。
- 本项目以管理员权限运行，能执行任意命令。谁能发指令（拿到密钥给文件批次签名，或走 MQTT），谁就能控制这台电脑。请只在自己的电脑上使用，只让可信的智能体接入，妥善保管 MQTT 密钥，不要共享安装目录。因指令误发、密钥泄露、未授权接入等造成的任何损失，包括但不限于数据丢失、系统损坏、账号异常，作者不承担责任。
- 本项目做的是模拟鼠标键盘输入，在游戏等场景使用可能违反相关规则并导致账号处罚，风险由使用者自行判断和承担。
- 使用本项目即表示你自行承担全部风险，并遵守所在地法律法规及所用平台、服务的条款，不得将本项目用于违法或侵权用途。

## 许可证

本项目以 [AGPL-3.0 许可证](LICENSE) 开源。

本项目在 [LINUX DO](https://linux.do) 社区分享，感谢社区佬友的反馈与建议。
