# 给智能体的接入说明（v2.0.0）

你正在通过 Muse小助手操作一台 Windows 电脑。它以管理员权限常驻托盘，你发指令批次给它，它排队执行、逐条回结果。

v2 和旧版最大的区别：**没有共享 key 了**。旧版 `muse-helper-mqtt.json` 里的 key、旧连接信息、旧线格式全部作废。接入靠「连接卡 + 配对」：主人把连接卡给你，你配对一次拿到自己专属的令牌，之后凭令牌发指令。每个智能体一个令牌，主人可以单独吊销某一个，不影响其他智能体。

小助手界面支持中文 / English 切换（默认跟随系统，设置里可改，切换即时生效）；连接卡跟随界面语言生成，卡里 `language` 字段注明 `zh`/`en`。智能体英文叫 Agent。`tools/` 脚本输出以中文为主。

## 快速开始

仓库 `tools/` 里三个脚本（必须放在同一目录，`muse_client.py` 是本体，另外两个是薄封装）：

```
tools/muse_client.py   # 主客户端：自动选通道（本地管道 → Tailscale → MQTT）
tools/muse_mqtt.py     # 锁死 MQTT 通道
tools/muse_file.py     # 文件兼容通道（默认关，主人手动开才有）
```

第一次接入，主人会给你一张连接卡（JSON）。存成文件后：

```
python3 tools/muse_client.py --card card.json status
```

这一步会先配对（本地/Tailscale 通道小助手弹窗让主人点允许；MQTT 通道用连接卡里的配对码，且仍需主人在电脑上确认），配对成功后令牌存到 `~/.muse-helper-token.json`，然后发 `status` 并打印结果。之后不用再带连接卡：

```
python3 tools/muse_client.py status capture
python3 tools/muse_client.py --batch-file batch.txt
```

不给指令时默认发 `status`。`capture` 的截图存成本地 jpg（默认 `muse-helper-shot.jpg`，`--shot 路径` 可改）。退出码：0 成功，1 指令执行失败/超时，2 配置或用法错误，3 配对被拒或令牌失效。

常用参数：`--channel local|tailscale|mqtt|file` 锁死通道不自动降级；`--name 名字` 配对时报的智能体显示名（默认本机主机名，建议起个主人认得出的名字）；`--pair` 强制重新配对；`--pair-only` 只配对不发指令；`--token-file 路径` 令牌存别处；`--timeout 秒` 等结果时长（默认 120）；`--machine 机器标识/标签` 令牌文件里有多台电脑时选一台。

**依赖**：只有 MQTT 通道需要系统装有 `openssl`（做 AES 加密）。缺失时脚本会明确报错，先装 openssl，或改走本地管道/Tailscale（纯 Python，不需要）。Python 3 即可，无第三方包。

## 连接卡

连接卡是主人从小助手复制给你的整段文本，固定分段：标题行 / 这台电脑 / 连接方式（含连接卡 JSON 代码块）/ 配对 / 指令说明 / 注意事项，中英文版式一致。JSON 含这台电脑是谁、能走哪些通道、一次性配对码。长这样（通道按主人复制时选的类型裁剪，给本地智能体的卡只有 local，给远程智能体的卡只有 tailscale/mqtt，全通道卡都有）：

```json
{
  "version": 2,
  "kind": "remote",
  "language": "zh",
  "machine": {
    "id": "机器标识",
    "hostname": "pc-yuchen",
    "label": "家里机",
    "os": "Windows",
    "screen": "1920x1080",
    "helperVersion": "2.0.0"
  },
  "pairingCode": "123456",
  "pairingExpiresAt": 1767225600,
  "channels": {
    "local":     { "pipe": "MuseHelper" },
    "tailscale": { "host": "100.x.x.x", "port": 15299 },
    "mqtt":      { "broker": "broker.emqx.io", "port": 1883, "tls": false,
                   "username": "", "password": "", "baseTopic": "随机topic" },
    "file":      { "dir": "C:\\Users\\...\\AppData\\Local\\MuseHelper" }
  },
  "order": ["local", "tailscale", "mqtt"]
}
```

要点：

- 连接卡类型分三种：给本地智能体（`kind: local`）、给远程智能体（`kind: remote`）、全通道（`kind: all`），主人复制时选，卡里通道按类型裁剪。
- 连接卡里**没有长期令牌**，只有 5 分钟有效、只能用一次的配对码。过期或用过就让主人刷新后重新复制，不要反复试错码（输错次数有限制）。
- 多台电脑时每台一张卡，靠 `machine.id` 和 `label`（用途标签，如家里机/公司机）区分。客户端握手时会核对机器标识，对不上直接中止，防止连错电脑。你自己也要看清标签再发指令。
- EMQX 私有 broker 的卡里，`mqtt.username/password` 是共享账号；无配对码和主人确认执行不了指令。
- 连接卡可以直接以文件给 `--card card.json`，也可以 `--card-json '<JSON 字符串>'`；卡外面带说明文字也能解析。脚本也接受扁平写法（`pipeName`、`tailscaleHost`、`mqttBroker`/`mqttTopic`、`code` 等字段名）。

## 配对与令牌

- **本地管道 / Tailscale**：不用配对码。发起连接后小助手弹窗「XX 要接入，允许吗」，主人点允许并选权限档，配对完成。60 秒没人理自动过期拒绝。
- **MQTT**：必须带配对码（连接卡里的 `pairingCode`，或 `--code 123456`）。配对码不在 broker 上明文传输，用码派生的密钥加密配对消息；主人仍要在电脑上点确认才发令牌。
- **文件通道不能配对**，只能用已配对的令牌发指令。

令牌规则：

- 每个智能体一个专属令牌，默认不过期，主人在小助手左侧导航「智能体」页一键吊销。令牌绑智能体不绑通道，换通道不用重新配对（但受主人给你的允许通道限制，比如「这个智能体只能走 MQTT」）。
- 令牌文件默认 `~/.muse-helper-token.json`，权限 600，里面按机器标识存每个智能体的 brainId、令牌、通道信息。**令牌等于操作这台电脑的钥匙**：不要贴进聊天、不要提交仓库、不要发给别人。
- 令牌被吊销后发指令会收到拒绝（退出码 3），用新连接卡 `--pair` 重新配对即可。主人点「刷新连接」后旧令牌立即失效，新令牌经 MQTT retained 加密下发（本地/Tailscale 在拒绝响应里附带），客户端下次运行自动换新并回 ack，不用转交连接卡、不用重新配对。
- **身份唯一性**：配对必须自报 `name` + 稳定 `client_id`（客户端本地生成 UUID 并持久保存、每次配对复用同一个）。`tools/muse_client.py` 自动生成并保存到 `~/.muse-helper-client-id`（`--client-id-file` 可改）。同一 `client_id` 重复配对会复用原智能体记录：短编号（brainId）配对时生成一次、固定不变，只轮换令牌，响应带 `existing: true`，不会新建条目。换了 `client_id` 就等于换一个新智能体。配对成功后身份由令牌绑定，之后每次连接凭 brainId + 令牌识别为同一智能体，不新建记录。

## 通道

四个通道同时可开、各自独立开关，进来后走同一道认证（令牌 + 权限档），执行侧多智能体按资源域并行（见「队列语义」）。客户端自动选择顺序：**本地管道 → Tailscale（TCP 15299）→ MQTT**，一条连不上自动试下一条；刚配对成功的通道优先。文件兼容不在自动顺序里，需要时显式 `--channel file`。

| 通道 | 适用 | 说明 |
|---|---|---|
| 本地命名管道 `MuseHelper` | AI 和小助手在同一台电脑 | 仅 Windows；管道只放行当前登录用户，连进来后仍要令牌认证。在 Linux 上客户端会跳过并说明 |
| Tailscale TCP 15299 | 两台都登录了同一个 Tailscale | 私有直连，地址是连接卡里的 100.x。连不上先查两边 Tailscale 登录状态和小助手私有直连开关 |
| MQTT | 云端/远程智能体 | 公共 broker 默认 `broker.emqx.io:1883` 无 TLS，payload 用令牌派生密钥 AES 加密加 HMAC 签名，broker 看不到指令和截图内容。需要 openssl |
| 文件兼容 | 只有文件读写能力的沙箱智能体、救援 | 默认关，主人手动开。指令文件必须带智能体标识和令牌签名，无签名拒绝 |

本地智能体也可以不用原生协议：小助手支持 MCP（stdio），主人复制 MCP 配置粘到 Cursor / Claude Desktop 等客户端即可，工具与核心指令一一对应。MCP 和原生协议共用同一道认证和同一套执行资源锁。

## 权限档

配对时主人选档（默认全部权限，可改低），之后可在智能体页调整。超档指令会被拒绝并在结果里说明，不要换通道绕——权限绑智能体，换通道一样。

| 档位 | 能做什么 |
|---|---|
| `readonly` 只读 | `status`、`capture`、`esp32 status`、`airplay status`、`airplay diag` |
| `control` 可点击打字 | 只读全部 + 点击/拖拽/滚轮/移动、`type`、`key`、ESP32 板子 HID 指令、`airplay start`/`stop`/`set` |
| `full` 可执行命令 | 以上全部 + `ps`、`esp32 pair`/`connect`/`disconnect`、`airplay install`/`uninstall` |

## 指令全集

一行一条指令，一批一起发、按顺序执行。一条失败不拖垮整批，结果逐条打印 `OK/FAIL + 耗时`，先看结果确认每条真的执行了。

- `click x y` / `rclick x y` / `dblclick x y`：点击、右键、双击，物理像素坐标
- `move x y`：移动鼠标
- `drag x1 y1 x2 y2`：拖拽
- `scroll n`：滚轮，n 为正向下、为负向上
- `type 文本`：粘贴输入，中文走剪贴板不乱码
- `key 键名`：按键，如 `key ENTER`、`key ^v`（Ctrl+V）、`key %F4`（Alt+F4）
- `sleep 毫秒`：等待
- `capture`：全屏截图缩到 1280×720；`capture x y 宽 高`：区域截图，原生分辨率
- `ps <命令>`：管理员权限跑 PowerShell，输出在结果的 `out` 里
- `status`：版本、各通道状态、屏幕分辨率、暂停状态、队列情况、ESP32/投屏状态，输出在结果的 `out` 里
- `esp32 scan`：扫描附近 ESP32 板子（名字/信号/是否已配对）
- `esp32 pair [名字片段]` / `connect [名字片段]` / `disconnect` / `status`：配对（需板子屏幕点「配对电脑」开窗）/连接/断开/状态；多块板子时带名字片段选一块
- `esp32 <板子指令>`：经蓝牙给板子发 HID 指令操作手机，如 `esp32 ping`、`esp32 home`、`esp32 move 200 0`、`esp32 click`，回复在 `out` 的 `reply=`
- `airplay install|uninstall|start|stop|status|diag|set key=value`：UxPlay 投屏组件（接收 iPhone 投屏）安装/卸载/启停/状态/诊断/设参数，回复在 `out` 里（含当前参数行 `params=`）。参数：`decode=auto|hw|sw`、`fps=5|10|15|30|60`、`sync=low|sync`、`size=portrait|portrait720|landscape`、`audio=on|off`、`h265=on|off`、`topmost=on|off`、`winsize=small|medium|large`，如 `airplay set fps=30 audio=on`，下次启动生效（运行中需 stop 后 start）。MCP 工具 `airplay` 的 action 同样支持，set 时用 `params` 传参数串。看手机画面用区域 `capture` 截投屏窗口

批次头（可选，写在指令前面，一行一条，随批次一起发）：

- `#id <标识>`：同一 id 只执行一次，重复提交回 `result=duplicate` 不再执行。超时重发时沿用同一 `#id` 防重复执行。标识只能用字母、数字、`.`、`_`、`-`，最长 64 字符
- `#timeout <毫秒>`：`ps` 指令超时，默认 60000，超时终止并记 FAIL
- `#keep-focus`：本批就是要切窗口，执行完不恢复原来的焦点和鼠标位置（默认恢复）
- `#wait-user 0`：不等用户停手立即执行输入类指令（默认等用户停手 1.2 秒再点击打字，不抢键鼠；`ps`/`status`/`capture` 不等）

## 队列语义

- 多个智能体可同时在线、按资源域并行执行，不是全串行：只读（`status`/`capture`/`esp32 status`/`airplay status|diag`）无锁并行；输入类（点击/打字/按键等键鼠操作）共用输入锁串行，避免两个智能体同时抢鼠标；`ps` 共用 shell 锁；ESP32 板子指令、投屏启停各有独立锁，互不阻挡。同一智能体的批次保序执行；跨智能体轮转调度，一个智能体连发大批不会饿死别人。排队是正常的，`status` 里能看到队列长度、队头、等待秒数、当前操作者（可多个同时显示）。
- 队列上限 64 批（`status` 只读通道 16 批），超限回 `result=queue-full`。排队超过 300 秒过期丢弃，回 `result=expired`，重新发一批即可。
- 主人按暂停 = 全部拒绝：所有指令（包括 `status`、`capture`、`ps`、ESP32、投屏）一律拒绝，返回 `result=paused`，不排队、恢复后不补执行；暂停时已排队的批次也会被拒绝清空。恢复后再发新指令。
- 主人在界面清理队列时，等待中的批次逐条回 `result=cleared`（正在执行的不受影响），说明批次被清理、没有执行，需要时重新发。
- 每条指令有截止时间（`ps` 用 `#timeout`，其余按类型给默认值），超时记 FAIL 并隔离，不无限挂住队列。
- 结果 `result=` 取值：`ok` / `partial`（部分失败）/ `fail` / `duplicate` / `rejected`（认证或权限拒绝）/ `empty` / `expired` / `queue-full` / `cleared` / `dropped`。

## 协议细节（自己实现客户端时看）

管道 / TCP / MQTT 解密后 / 文件共用同一套 JSON。管道和 TCP 是一行一个 JSON；MQTT 的 payload 是加密帧，解密后是同样的 JSON。

```
配对  {"type":"pair","code":"123456","name":"智能体名","client_id":"<本地保存的UUID>","channel":"mqtt","machineId":"..."}
   -> {"type":"paired","brainId":"...","token":"...","machine":{...},"sessionTopic":"...","existing":false}
指令  {"type":"cmd","brainId":"...","token":"...","id":"批次id","ts":unix秒,
       "commands":["#timeout 30000","status","capture"]}
   -> {"type":"result","id":"...","result":"ok",
       "lines":["OK status 12ms","OK capture 40ms"],"out":"...","shot":"<base64 jpg>"}
出错  {"type":"error","code":"auth|rejected|...","error":"说明"}
```

本地/Tailscale 配对可不带 `code`，靠弹窗确认。`ts` 与小助手本机时间差超过 300 秒的批次会被丢弃（防重放），本机时钟先校准。

MQTT 线格式（v2，旧共享 key 的 v1 帧一律拒绝）：

```
v2.<brainId>.<iv base64>.<AES-256-CBC 密文 base64>.<HMAC-SHA256 base64>
主密钥   = SHA256(令牌的 UTF-8 字节)        # 小助手侧只存这个哈希
enc 子密钥 = HMAC-SHA256(主密钥, "muse-helper-enc")
mac 子密钥 = HMAC-SHA256(主密钥, "muse-helper-mac")，MAC 覆盖 iv+密文
配对消息 brainId 段写 "pair"，主密钥 = SHA256("muse-helper-pair:" + 配对码)，
明文里也带 code。topic：配对发 <baseTopic>/pair、收 <baseTopic>/pair-result；
指令发 <sessionTopic>/cmd、收 <sessionTopic>/result。sessionTopic 由配对响应
下发；没下发时按 <baseTopic>/brain/<brainId> 推导。每个智能体独立会话 topic，
互不串话；基础 topic 只是配对入口，主人重置它不影响已配对智能体。
```

文件兼容通道批次格式（`tools/muse_file.py` 已实现，不要手写）：

```
#brain <brainId>          第一行
#sig <base64 HMAC>        第二行
#id <标识>
#ts <unix 秒>             必填，差超过 300 秒丢弃
<指令...>
签名密钥 = HMAC-SHA256(SHA256(令牌), "muse-helper-file-mac")
被签内容 = #sig 行之后全部内容规范化：逐行去首尾空白、去空行、\n 连接、UTF-8
批次放进 <数据目录>/muse-helper-queue/，先写临时名再改名成 .cmd，
执行完同名 .done 是回执；单指令文件模式写 muse-helper-cmd.txt，
回执看 muse-helper-done.txt，截图在 muse-helper-shot.jpg。
```

## 测试模式

开发/验收时小助手可带 `--test --datadir <目录>` 启动测试实例：数据目录独立、管道名 `MuseHelperTest`、标题带「测试」，不自启、不自动更新、不启动 ESP32 自动重连和投屏组件；Tailscale 端口仍是 15299。环境变量 `MUSEHELPER_TEST_AUTOCONFIRM=1` 时配对弹窗自动确认（仅测试模式），方便自动化验收。连接卡里管道名会是 `MuseHelperTest`，照常给客户端即可。正式实例管道名 `MuseHelper`，数据目录 `%LOCALAPPDATA%\MuseHelper`。

客户端自测（不连任何电脑）：`python3 tools/muse_client.py --selftest`，验连接卡解析、通道选择顺序、签名与加密往返。

## 怎么操作才靠谱

- 先截图认界面，再算坐标，再点击，点完再截图验证，一轮一轮推进。坐标只能当参考，界面变了重新认图标和文字，不要按旧坐标盲点。
- 全屏截图 1280×720 对应 1920×1080 屏幕时坐标乘 1.5；其他分辨率按比例换算，`status` 里有屏幕尺寸。区域截图不用换算。
- 等界面加载用 `sleep`，不要连发点击。弹窗、加载圈没消失前不要下一步。
- `ps` 是管理员命令，威力大：删文件、停进程、改系统设置前先想清楚，优先用可恢复的做法。不要发重启、关机类指令，除非用户明确要求。
- 你操作的是用户真实的电脑和账号。发消息、付款、删东西、改账号设置这类对外或不可逆的动作，先经用户确认再做。
- 登录界面、锁屏、安全桌面（UAC 确认弹窗本身）操作不了，遇到就停下来告诉用户，不要反复重试。
- 多个智能体同时在线是常态：不同资源域的指令可与别人并行，撞同一把锁（如都在点鼠标）时排队等待，日志和界面按智能体标记区分。不要因为排队就重复发同一批；真要重发沿用同一 `#id`。
- 连不上时先分清是哪一层：配对码过期（让主人刷新连接卡）、令牌被吊销（重新配对）、通道没开/Tailscale 没登录（主人侧开关）、openssl 缺失（本机装）、小助手没运行。报错信息里写了是哪种，照着处理，不要四条通道乱试一圈。
