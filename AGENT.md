# 给智能体的接入说明

你正在通过 Muse小助手操作一台 Windows 电脑。它以管理员权限常驻，你通过文件或 MQTT 给它下指令。

## 通道

工作模式二选一（运行状态页/托盘切换，status 里 mode= 显示当前模式）：MQTT 模式只走 MQTT、除日志外不写文件；文件模式只走文件、MQTT 断开。先看 mode 再选通道，不要两种都试：

- `%LOCALAPPDATA%\MuseHelper` 目录的 `muse-helper-mqtt.json` 是小助手首次启动自动生成的配置（broker、端口、主题、密钥）。读它拿到配置，用仓库里的 `tools/muse_mqtt.py --config <配置路径> <指令...>` 发一批指令，脚本会加密签名、等回执并打印；`capture` 的截图会存成本地 jpg。加 `--online` 只查小助手在不在线。MQTT 批次自动带 `#id` 和 `#ts`，重复 id 回 duplicate，时间戳超过 5 分钟会被丢弃。
- mode=file 时 MQTT 不监听，别发 MQTT；mode=mqtt 时文件通道不监听，别写指令文件。切换模式只能用户在界面/托盘操作。

文件通道（必须签名）：

文件通道和 MQTT 用同一把密钥验签，**没有签名的批次一律拒绝执行**（回执 `result=rejected`，日志记原因）。直接用仓库里的脚本发，不要手写指令文件：

```
tools/muse_file.py --config <muse-helper-mqtt.json 路径> --dir <%LOCALAPPDATA%\MuseHelper> status
tools/muse_file.py --config <配置路径> --dir <目录> --batch-file batch.txt
```

脚本自动加 `#id`、`#ts` 并签名，批次进队列目录，等回执打印。自己实现签名的话格式是：

- 第一行 `#sig <base64 HMAC>`，之后是 `#id`、`#ts <unix 秒>`（必填，与小助手本机时间差超过 300 秒丢弃）和指令行
- 签名密钥 = HMAC-SHA256(配置里的 `key` 解码后的字节, `"muse-helper-file-mac"`)，和 MQTT 同一套派生、标签不同
- 被签内容 = `#sig` 行之后的全部内容规范化：逐行去掉首尾空白、去掉空行、用 `\n` 连接、UTF-8 编码，再做 HMAC-SHA256，结果 base64 写进 `#sig` 行
- 暂停期间留队的批次超过 300 秒会被过期丢弃并回执 `result=expired`，重新发一批即可

都在当前用户的`%LOCALAPPDATA%\MuseHelper` 目录（`%LOCALAPPDATA%\MuseHelper`）：

- `muse-helper-cmd.txt`：你写指令的地方，一行一条，一批写完一起执行
- `muse-helper-queue\`：结构化队列，一批指令一个 `.cmd` 文件，文件名即执行顺序（建议 `<时间戳>-<id>.cmd`）。先写临时名再改名成 `.cmd` 放进来，避免小助手读到写一半的文件；执行完同名 `.done` 是这一批的回执，队列里的批次不会互相覆盖
- `muse-helper-done.txt`：最近一批指令执行完后更新，第一行是完成时间，接着是 `id=`、`result=`（`ok`/`partial`/`fail`/`duplicate`/`rejected`/`empty`/`expired`/`queue-full`/`dropped`/`cleared`）、`source=`，后面逐行是每条指令的 `OK`/`FAIL`、耗时和失败原因；先看这里确认每条真的执行了
- `muse-helper-log.txt`：操作日志，每批每条指令的成败都记在这里，排查问题先看它
- `muse-helper-shot.jpg`：截图结果
- `muse-helper-out.txt`：`ps` 命令输出和 `status` 状态（仅文件模式；MQTT 模式输出随回执 ---OUT--- 返回，截图随 ---SHOT-BASE64--- 返回）

写指令前确认指令文件为空或上一批已完成；写完等完成标记更新再读结果、发下一批。同一时间只由你一个智能体写，不要和别的程序抢。多批排队时用队列目录，不要往指令文件里连写。

批次头（可选，写在指令前面，一行一条）：

- `#id <标识>`：同一 id 只执行一次，重复提交回 `result=duplicate` 不再执行。标识只能用字母、数字、`.`、`_`、`-`，最长 64 字符
- `#timeout <毫秒>`：`ps` 指令超时，默认 60000，超时会终止并在回执里记 FAIL
- `#keep-focus`：本批就是要切窗口，执行完不恢复原来的焦点和鼠标位置（默认会恢复）
- `#wait-user 0`：不等用户停手，立即执行输入类指令（默认会等用户停手 1.2 秒再点击打字，不抢键鼠；`ps`/`status`/`capture` 不等）

用户可以在托盘右键暂停执行，暂停期间输入类批次留在队列里不执行，恢复后按原顺序跑；`status` 和只读批次（`capture`、`esp32 status`、`airplay status|diag`）不受暂停影响，随时能查。队列上限 64 批（status 16 批），超限回执 `result=queue-full`。用户在运行状态页「内存队列」卡片点「清理」会清掉所有等待执行的排队批次并逐条回执 `result=cleared`（正在执行的批次不受影响，暂停状态不变），收到 cleared 说明批次已被用户清理、没有执行，不要当超时处理，需要时重新发一批即可。`status` 输出里有 `paused=`、`state=`、`queue=`、`queue_head=`、`queue_wait_sec=`、`queue_blocked=`、`executor=`，队列堵住时能直接看出卡在哪。每条指令有截止时间（`ps` 用 `#timeout`，其余按类型给默认值），超时记 FAIL 并隔离，不无限挂住队列。

## 指令

- `click x y` / `rclick x y` / `dblclick x y`：点击、右键、双击，物理像素坐标
- `move x y`：移动鼠标
- `drag x1 y1 x2 y2`：拖拽
- `scroll n`：滚轮，n 为正向下、为负向上
- `type 文本`：粘贴输入，中文走剪贴板不乱码
- `key 键名`：按键，如 `key ENTER`、`key ^v`、`key %F4`
- `sleep 毫秒`：等待
- `capture`：全屏截图缩到 1280×720；`capture x y 宽 高` 区域截图原生分辨率
- `ps <命令>`：管理员权限跑 PowerShell，输出写到 `muse-helper-out.txt`
- `status`：版本号、开机自启、自动更新、屏幕分辨率、ESP32 状态写到 `muse-helper-out.txt`
- `esp32 scan`：扫描附近 ESP32 板子列表（名字/信号/是否已配对）
- `esp32 pair [名字片段]|connect [名字片段]|disconnect|status`：配对（需板子屏幕点「配对电脑」开窗（电脑连 CLI 入口，与手机入口分开））/连接/断开/状态；多块板子时带名字片段选一块，不带且只有一块才直接配，已配对的逐块记住
- `airplay install|start|stop|status`：投屏组件（UxPlay，单独下载放 `%LOCALAPPDATA%\MuseHelper\uxplay\uxplay.exe`）启停/状态，回复写 `muse-helper-out.txt`
- `esp32 <板子指令>`：直连蓝牙给板子发 HID 指令，如 `esp32 ping`、`esp32 home`、`esp32 move 200 0`、`esp32 click`，回复写 `muse-helper-out.txt` 的 `reply=`

## 怎么操作才靠谱

- 先截图认界面，再算坐标，再点击，点完再截图验证，一轮一轮推进。坐标只能当参考，界面变了重新认图标和文字，不要按旧坐标盲点。
- 全屏截图 1280×720 对应 1920×1080 屏幕时坐标乘 1.5；其他分辨率按比例换算，`status` 里有屏幕尺寸。区域截图不用换算。
- 等界面加载用 `sleep`，不要连发点击。弹窗、加载圈没消失前不要下一步。
- `ps` 是管理员命令，威力大：删文件、停进程、改系统设置前先想清楚，优先用可恢复的做法。不要发重启、关机类指令，除非用户明确要求。
- 你操作的是用户真实的电脑和账号。发消息、付款、删东西、改账号设置这类对外或不可逆的动作，先经用户确认再做。
- 登录界面、锁屏、管理员确认弹窗你点不了，遇到就停下来告诉用户，不要反复重试。
