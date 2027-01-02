#!/usr/bin/env python3
"""Muse小助手 v2.0.0 原生协议客户端。

用法示例：
  muse_client.py --card card.json status
  muse_client.py --card-json '{"machine":{...},"channels":{...}}' capture
  muse_client.py --batch-file batch.txt          # 已配对过时可不带连接卡
  muse_client.py --card card.json --pair-only    # 只配对，不发指令
  muse_client.py --selftest                      # 纯逻辑自测，不连任何电脑

通道自动选择顺序：本地命名管道（仅 Windows）→ Tailscale TCP 15299 → MQTT。
可用 --channel local|tailscale|mqtt|file 锁死一条通道，不自动降级。
文件兼容通道不在自动顺序里（连接卡默认也不含），需要时显式 --channel file。

连接卡 JSON（小助手「复制连接卡」生成，字段见 AGENT.md）大致长这样：
  {"version":2,"kind":"remote",
   "machine":{"id":"...","hostname":"pc-yuchen","label":"家里机",
              "os":"Windows","screen":"1920x1080","helperVersion":"2.0.0"},
   "pairingCode":"123456","pairingExpiresAt":1767225600,
   "channels":{"local":{"pipe":"MuseHelper"},
               "tailscale":{"host":"100.x.x.x","port":15299},
               "mqtt":{"broker":"broker.emqx.io","port":1883,"tls":false,
                       "username":"","password":"","baseTopic":"..."}},
   "order":["local","tailscale","mqtt"]}
解析时也接受扁平写法（pipeName / tailscaleHost / mqttTopic 等）和
「说明文字里嵌一段 JSON」的粘贴文本，见 normalize_card()。

配对：本地管道 / Tailscale 可不带配对码，小助手弹窗让主人确认；
MQTT 必须带连接卡里的 6 位配对码，且仍需主人在电脑上点允许。
配对必须自报名称 + 稳定 client_id：本脚本自动生成一个 UUID 并持久保存到
~/.muse-helper-client-id（--client-id-file 可改，环境变量
MUSE_HELPER_CLIENT_ID 可覆盖），以后每次配对都复用同一个 client_id。
同一 client_id 重复配对会复用小助手里的原智能体记录（短编号不变，
只轮换令牌），不会新建条目；换了 client_id 就等于换一个新智能体。
配对成功后拿到本智能体专属令牌，存到令牌文件（默认 ~/.muse-helper-token.json，
权限 600），之后发指令不用再配对。令牌不要贴进聊天、不要提交到仓库。

协议（管道 / TCP / MQTT 解密后 / 文件共用同一套 JSON）：
  配对  {"type":"pair","code":"123456","name":"智能体名"}
     -> {"type":"paired","brainId":"...","token":"...","machine":{...},
         "sessionTopic":"...（MQTT 时给）"}
  指令  {"type":"cmd","brainId":"...","token":"...","id":"批次id",
         "ts":unix秒,"commands":["status","capture"]}
     -> {"type":"result","id":"...","result":"ok|partial|fail|...",
         "lines":["OK status 12ms", ...],"out":"...","shot":"<base64 jpg>"}
  出错  {"type":"error","code":"auth|rejected|...","error":"说明"}

MQTT 线格式（v2，旧共享 key 的 v1 帧一律拒绝）：
  v2.<brainId>.<iv base64>.<AES-256-CBC 密文 base64>.<HMAC-SHA256 base64>
  主密钥 = SHA256(令牌的 UTF-8 字节)（小助手侧只存这个哈希，用它派生）；
  enc/mac 子密钥 = HMAC-SHA256(主密钥, "muse-helper-enc" / "muse-helper-mac")，
  与 v1 相同的派生标签，MAC 覆盖 iv+密文。配对消息 brainId 段写 "pair"，
  主密钥 = SHA256("muse-helper-pair:" + 配对码)，明文里也带 code。
  topic：配对发 <baseTopic>/pair、收 <baseTopic>/pair-result；
  指令发 <sessionTopic>/cmd、收 <sessionTopic>/result。sessionTopic 由
  配对响应下发并存进令牌文件；没下发时按 <baseTopic>/brain/<brainId> 推导。

文件兼容通道：首行 "#brain <brainId>"，第二行 "#sig <base64>"，
签名密钥 = HMAC-SHA256(SHA256(令牌), "muse-helper-file-mac")，
被签内容为 #sig 行之后全部内容规范化（逐行去空白、去空行、\\n 连接）。

依赖：只有 MQTT 通道需要系统装有 openssl（做 AES）；管道 / TCP / 文件
通道是纯 Python。openssl 缺失时脚本会明确报错，不会含糊失败。
"""
import argparse
import base64
import hashlib
import hmac
import json
import os
import shutil
import socket
import ssl
import struct
import subprocess
import sys
import threading
import time
import uuid
from urllib.parse import urlparse

CHANNEL_ORDER = ["local", "tailscale", "mqtt"]
DEFAULT_TOKEN_FILE = os.path.join(os.path.expanduser("~"), ".muse-helper-token.json")
DEFAULT_CLIENT_ID_FILE = os.path.join(os.path.expanduser("~"), ".muse-helper-client-id")
DEFAULT_TCP_PORT = 15299


class HelperError(Exception):
    """配置/用法类错误，退出码 2。"""


class ChannelUnavailable(Exception):
    """这条通道连不上，可以试下一条。"""


class AuthError(Exception):
    """令牌被拒（吊销/权限/通道不允许），换通道也没用，退出码 3。"""


class PairingRejected(Exception):
    """主人拒绝或配对码不对，不要再换通道反复弹窗，退出码 3。"""


def eprint(*args):
    print(*args, file=sys.stderr)


# ---------------------------------------------------------------- 加密

def require_openssl():
    if shutil.which("openssl") is None:
        raise HelperError(
            "MQTT 通道需要系统装有 openssl（用来做 AES 加密），当前环境找不到 openssl。\n"
            "请先安装 openssl 后重试；或改走本地管道 / Tailscale 通道（不需要 openssl）。")


def derive(key: bytes, label: str) -> bytes:
    return hmac.new(key, label.encode(), hashlib.sha256).digest()


def token_master_key(token: str) -> bytes:
    """令牌主密钥。小助手侧只存 SHA256(令牌) 这个哈希，双方都用它派生。"""
    return hashlib.sha256(token.encode("utf-8")).digest()


def pair_master_key(code: str) -> bytes:
    return hashlib.sha256(("muse-helper-pair:" + code).encode("utf-8")).digest()


def aes_cbc(data: bytes, key: bytes, iv: bytes, decrypt: bool) -> bytes:
    require_openssl()
    cmd = ["openssl", "enc", "-aes-256-cbc", "-K", key.hex(), "-iv", iv.hex()]
    if decrypt:
        cmd.append("-d")
    try:
        proc = subprocess.run(cmd, input=data, capture_output=True)
    except FileNotFoundError:
        require_openssl()  # 抛带明确说明的错误
        raise
    if proc.returncode != 0:
        raise HelperError("openssl 执行失败: " + proc.stderr.decode(errors="replace").strip())
    return proc.stdout


def encrypt_wire(plain: str, master: bytes, brain_id: str) -> str:
    iv = os.urandom(16)
    cipher = aes_cbc(plain.encode("utf-8"), derive(master, "muse-helper-enc"), iv, False)
    mac = hmac.new(derive(master, "muse-helper-mac"), iv + cipher, hashlib.sha256).digest()
    return "v2.{}.{}.{}.{}".format(
        brain_id,
        base64.b64encode(iv).decode(),
        base64.b64encode(cipher).decode(),
        base64.b64encode(mac).decode(),
    )


def decrypt_wire(wire: str, master: bytes):
    """返回 (brainId, 明文)。v1 旧帧明确拒绝。"""
    parts = wire.strip().split(".")
    if parts and parts[0] == "v1":
        raise ValueError("v1 旧协议帧已停用（v2 不兼容旧共享 key），请让对方升级到 v2 并重新配对")
    if len(parts) != 5 or parts[0] != "v2":
        raise ValueError("bad wire format")
    brain_id = parts[1]
    iv, cipher, mac = (base64.b64decode(p) for p in parts[2:])
    expect = hmac.new(derive(master, "muse-helper-mac"), iv + cipher, hashlib.sha256).digest()
    if not hmac.compare_digest(mac, expect):
        raise ValueError("bad mac")
    plain = aes_cbc(cipher, derive(master, "muse-helper-enc"), iv, True).decode("utf-8")
    return brain_id, plain


# ---------------------------------------------------------------- 文件签名

def canonical_batch(body: str) -> str:
    kept = [line.strip() for line in body.replace("\r\n", "\n").replace("\r", "\n").split("\n")]
    return "\n".join(line for line in kept if line)


def sign_file_batch(body: str, token: str) -> str:
    mac = hmac.new(derive(token_master_key(token), "muse-helper-file-mac"),
                   canonical_batch(body).encode("utf-8"), hashlib.sha256).digest()
    return base64.b64encode(mac).decode()


def build_file_batch(brain_id: str, token: str, commands, batch_id: str) -> str:
    body_lines = ["#id " + batch_id, "#ts " + str(int(time.time()))]
    body_lines += [c for c in commands if c.strip()
                   and not c.strip().startswith(("#id ", "#ts ", "#sig ", "#brain "))]
    body = "\r\n".join(body_lines) + "\r\n"
    return "#brain {}\r\n#sig {}\r\n{}".format(brain_id, sign_file_batch(body, token), body)


# ---------------------------------------------------------------- 连接卡解析

def _first(d, *keys):
    for k in keys:
        if isinstance(d, dict) and d.get(k) not in (None, ""):
            return d[k]
    return None


def _as_bool(v, default=False):
    if isinstance(v, bool):
        return v
    if isinstance(v, str):
        return v.strip().lower() in ("1", "true", "yes", "on")
    return default if v is None else bool(v)


def extract_json(text: str):
    """从纯 JSON 或「说明文字 + JSON」的粘贴文本里取出连接卡 JSON 对象。

    连接卡文本里除了卡 JSON 还有协议示例（{"type":"hello"} 之类），
    逐个候选解析，优先选带 channels/machine/kind 的那张卡。
    """
    text = text.strip().lstrip("\ufeff")
    try:
        return json.loads(text)
    except ValueError:
        pass
    decoder = json.JSONDecoder()
    candidates = []
    pos = 0
    while True:
        start = text.find("{", pos)
        if start < 0:
            break
        try:
            obj, end = decoder.raw_decode(text[start:])
        except ValueError:
            pos = start + 1
            continue
        if isinstance(obj, dict):
            candidates.append(obj)
        pos = start + max(end, 1)
    for obj in candidates:
        if "channels" in obj or "machine" in obj or "kind" in obj:
            return obj
    if candidates:
        return candidates[0]
    raise HelperError("连接卡里找不到 JSON 对象")


def load_or_create_client_id(path: str = None) -> str:
    """稳定 client_id：环境变量优先，其次本地文件，没有就生成 UUID 落盘复用。"""
    env = os.environ.get("MUSE_HELPER_CLIENT_ID", "").strip()
    if env:
        return env
    path = path or DEFAULT_CLIENT_ID_FILE
    try:
        with open(path, encoding="utf-8") as f:
            existing = f.read().strip()
        if existing:
            return existing
    except OSError:
        pass
    client_id = str(uuid.uuid4())
    directory = os.path.dirname(os.path.abspath(path))
    os.makedirs(directory, exist_ok=True)
    tmp = path + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        f.write(client_id + "\n")
    try:
        os.chmod(tmp, 0o600)
    except OSError:
        pass
    os.replace(tmp, path)
    return client_id


def normalize_card(raw) -> dict:
    """把各种写法的连接卡归一成内部结构。只保留真正写了的通道。"""
    if not isinstance(raw, dict):
        raise HelperError("连接卡必须是 JSON 对象")
    if raw.get("key") and not raw.get("channels") and not raw.get("pairingCode"):
        raise HelperError("这看起来是旧版 muse-helper-mqtt.json（共享 key 配置），v2 已停用。"
                          "请在小助手里复制连接卡，重新配对。")

    machine_raw = raw.get("machine") if isinstance(raw.get("machine"), dict) else {}
    machine = {
        "id": _first(machine_raw, "id", "machineId") or _first(raw, "machineId", "machine_id"),
        "hostname": _first(machine_raw, "hostname", "host", "name") or _first(raw, "hostname"),
        "label": _first(machine_raw, "label", "purpose", "tag") or _first(raw, "label", "purpose"),
        "os": _first(machine_raw, "os", "system") or _first(raw, "os"),
        "screen": _first(machine_raw, "screen", "resolution") or _first(raw, "screen"),
        "helperVersion": (_first(machine_raw, "helperVersion", "version")
                          or _first(raw, "helperVersion")),
    }
    if isinstance(raw.get("machine"), str):
        machine["id"] = machine["id"] or raw["machine"]

    ch_raw = raw.get("channels") or {}
    if isinstance(ch_raw, list):  # [{"type":"mqtt",...}, ...]
        ch_map = {}
        for item in ch_raw:
            if isinstance(item, dict):
                kind = _first(item, "type", "name", "kind")
                if kind:
                    ch_map[str(kind).lower()] = item
        ch_raw = ch_map
    if not isinstance(ch_raw, dict):
        ch_raw = {}

    channels = {}

    local = ch_raw.get("local") or ch_raw.get("pipe") or {}
    pipe = (_first(local, "pipe", "pipeName", "name") if isinstance(local, dict) else None) \
        or _first(raw, "pipe", "pipeName", "localPipe")
    if pipe:
        channels["local"] = {"pipe": str(pipe)}

    ts = ch_raw.get("tailscale") or {}
    ts_host = (_first(ts, "host", "address", "ip") if isinstance(ts, dict) else None) \
        or _first(raw, "tailscaleHost", "tailscaleAddress", "tailscaleIp")
    if ts_host:
        port = (_first(ts, "port") if isinstance(ts, dict) else None) \
            or _first(raw, "tailscalePort") or DEFAULT_TCP_PORT
        channels["tailscale"] = {"host": str(ts_host), "port": int(port)}

    mq = ch_raw.get("mqtt") or {}
    if not isinstance(mq, dict):
        mq = {}
    broker = _first(mq, "broker", "host") or _first(raw, "mqttBroker", "broker")
    base_topic = (_first(mq, "baseTopic", "topic", "base_topic")
                  or _first(raw, "mqttBaseTopic", "mqttTopic", "baseTopic"))
    if broker and base_topic:
        channels["mqtt"] = {
            "broker": str(broker),
            "port": int(_first(mq, "port") or _first(raw, "mqttPort") or 1883),
            "tls": _as_bool(_first(mq, "tls") if mq.get("tls") is not None
                            else _first(raw, "mqttTls")),
            "username": _first(mq, "username", "user") or _first(raw, "mqttUsername") or "",
            "password": _first(mq, "password", "pass") or _first(raw, "mqttPassword") or "",
            "baseTopic": str(base_topic).strip("/"),
        }

    fc = ch_raw.get("file") or {}
    file_dir = (_first(fc, "dir", "directory", "path") if isinstance(fc, dict) else None) \
        or _first(raw, "fileDir")
    if file_dir:
        channels["file"] = {"dir": str(file_dir)}

    order = raw.get("order") or raw.get("channelOrder") or CHANNEL_ORDER
    order = [str(c).lower() for c in order if str(c).lower() in CHANNEL_ORDER + ["file"]]
    for c in CHANNEL_ORDER:
        if c not in order:
            order.append(c)

    return {
        "version": raw.get("version", 2),
        "kind": raw.get("kind") or raw.get("cardKind"),
        "machine": machine,
        "pairingCode": _first(raw, "pairingCode", "pairCode", "code"),
        "pairingExpiresAt": _first(raw, "pairingExpiresAt", "pairingExpireAt", "expiresAt"),
        "channels": channels,
        "order": order,
    }


def channel_candidates(card: dict, requested: str = "auto", platform_name: str = None):
    """返回 (按顺序可尝试的通道列表, 跳过原因说明列表)。"""
    if platform_name is None:
        platform_name = sys.platform
    notes = []
    present = card.get("channels") or {}
    if requested != "auto":
        if requested not in present:
            raise HelperError("连接卡里没有 {} 通道（卡里只有：{}）".format(
                requested, "、".join(present) or "无"))
        if requested == "local" and not platform_name.startswith("win"):
            raise HelperError("本地命名管道只在 Windows 上可用，当前系统是 {}，"
                              "请改走 Tailscale 或 MQTT。".format(platform_name))
        return [requested], notes
    out = []
    for ch in card.get("order") or CHANNEL_ORDER:
        if ch == "file":
            continue  # 文件兼容不进自动顺序
        if ch not in present:
            continue
        if ch == "local" and not platform_name.startswith("win"):
            notes.append("本地管道：当前不是 Windows，跳过")
            continue
        out.append(ch)
    return out, notes


# ---------------------------------------------------------------- 令牌文件

def load_token_store(path: str) -> dict:
    if not os.path.exists(path):
        return {"version": 2, "brains": {}}
    try:
        with open(path, encoding="utf-8") as f:
            data = json.load(f)
    except (ValueError, OSError) as exc:
        raise HelperError("令牌文件读不了（{}）: {}".format(path, exc))
    if isinstance(data, dict) and "brains" not in data and data.get("brainId"):
        # 扁平单智能体写法也认
        key = str(data.get("machineId") or data["brainId"])
        return {"version": 2, "brains": {key: data}}
    if not isinstance(data, dict) or not isinstance(data.get("brains"), dict):
        raise HelperError("令牌文件格式不对: " + path)
    return data


def save_token_store(path: str, store: dict):
    directory = os.path.dirname(os.path.abspath(path))
    os.makedirs(directory, exist_ok=True)
    tmp = path + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(store, f, ensure_ascii=False, indent=2)
        f.write("\n")
    try:
        os.chmod(tmp, 0o600)
    except OSError:
        pass
    os.replace(tmp, path)


def entry_key(card: dict, entry: dict = None) -> str:
    machine = (card or {}).get("machine") or {}
    if machine.get("id"):
        return str(machine["id"])
    if entry and entry.get("machineId"):
        return str(entry["machineId"])
    ch = (card or {}).get("channels") or {}
    if ch.get("mqtt"):
        return "mqtt:" + ch["mqtt"]["baseTopic"]
    if ch.get("tailscale"):
        return "tailscale:" + ch["tailscale"]["host"]
    if ch.get("local"):
        return "local:" + ch["local"]["pipe"]
    return "default"


def find_entry(store: dict, card: dict, selector: str = None):
    brains = store.get("brains") or {}
    if selector:
        for key, entry in brains.items():
            if selector in (key, entry.get("machineId"), entry.get("label"),
                            entry.get("hostname"), entry.get("brainId")):
                return key, entry
        raise HelperError("令牌文件里没有匹配「{}」的智能体（已有：{}）".format(
            selector, "、".join(brains) or "无"))
    if card:
        key = entry_key(card)
        if key in brains:
            return key, brains[key]
        # 卡里机器标识对不上时，再按 baseTopic / Tailscale 地址找同一台
        ch = card.get("channels") or {}
        for key, entry in brains.items():
            ech = entry.get("channels") or {}
            if ch.get("mqtt") and (ech.get("mqtt") or {}).get("baseTopic") == ch["mqtt"]["baseTopic"]:
                return key, entry
            if ch.get("tailscale") and (ech.get("tailscale") or {}).get("host") == ch["tailscale"]["host"]:
                return key, entry
        return None, None
    if len(brains) == 1:
        key = next(iter(brains))
        return key, brains[key]
    if not brains:
        return None, None
    raise HelperError("令牌文件里有多台电脑的智能体，请用 --card 指定连接卡，"
                      "或 --machine <机器标识/标签> 选一台（已有：{}）".format("、".join(brains)))


def merge_card_with_entry(card, entry):
    """连接卡优先；没给卡时用令牌文件里存的通道信息。"""
    if card is None:
        if not entry:
            return None
        return {
            "version": 2, "kind": None,
            "machine": {"id": entry.get("machineId"), "hostname": entry.get("hostname"),
                        "label": entry.get("label"), "os": None, "screen": None,
                        "helperVersion": None},
            "pairingCode": None, "pairingExpiresAt": None,
            "channels": entry.get("channels") or {},
            "order": list(CHANNEL_ORDER),
        }
    if entry and entry.get("channels"):
        merged = dict(entry["channels"])
        merged.update(card["channels"])
        card = dict(card, channels=merged)
    return card


# ---------------------------------------------------------------- 管道 / TCP

class LineConn:
    """一行一个 JSON 的连接（命名管道或 TCP）。"""

    def __init__(self, sock=None, pipe_file=None):
        self.sock = sock
        self.pipe_file = pipe_file
        self.buf = b""

    def send_line(self, text: str):
        data = (text + "\n").encode("utf-8")
        if self.sock is not None:
            self.sock.sendall(data)
        else:
            self.pipe_file.write(data)
            self.pipe_file.flush()

    def read_line(self, timeout: float):
        deadline = time.time() + timeout
        while b"\n" not in self.buf:
            remain = deadline - time.time()
            if remain <= 0:
                return None
            if self.sock is not None:
                self.sock.settimeout(remain)
                try:
                    chunk = self.sock.recv(65536)
                except (socket.timeout, TimeoutError):
                    return None
            else:
                chunk = self._pipe_read(remain)
                if chunk is None:
                    return None
            if not chunk:
                break
            self.buf += chunk
        if b"\n" in self.buf:
            line, self.buf = self.buf.split(b"\n", 1)
            return line.decode("utf-8", errors="replace").strip()
        if self.buf:
            line, self.buf = self.buf, b""
            return line.decode("utf-8", errors="replace").strip()
        return None

    def _pipe_read(self, timeout: float):
        result = {}

        def reader():
            try:
                result["data"] = self.pipe_file.read1(65536) \
                    if hasattr(self.pipe_file, "read1") else self.pipe_file.read(65536)
            except Exception as exc:  # 管道被对端关闭等
                result["error"] = exc

        t = threading.Thread(target=reader, daemon=True)
        t.start()
        t.join(timeout)
        if t.is_alive():
            return None
        if "error" in result:
            raise ChannelUnavailable("命名管道读取失败: {}".format(result["error"]))
        return result.get("data") or b""

    def close(self):
        for obj in (self.sock, self.pipe_file):
            try:
                if obj is not None:
                    obj.close()
            except Exception:
                pass


def connect_pipe(pipe_name: str) -> LineConn:
    if not sys.platform.startswith("win"):
        raise ChannelUnavailable(
            "本地命名管道只在 Windows 上可用，当前系统是 {}，跳过".format(sys.platform))
    path = pipe_name if pipe_name.startswith("\\\\") else r"\\.\pipe" + "\\" + pipe_name.strip("\\")
    # 多个智能体同时连管道时，服务端在两个实例之间有短暂空窗，
    # 直接 open 会报 Invalid argument；等一等重试，不要一失败就降级。
    last = None
    for _ in range(50):
        try:
            return LineConn(pipe_file=open(path, "r+b", buffering=0))
        except OSError as exc:
            last = exc
            time.sleep(0.2)
    raise ChannelUnavailable("连不上命名管道 {}（小助手在运行吗？）: {}".format(path, last))


def connect_tcp(host: str, port: int, timeout: float = 10) -> LineConn:
    try:
        sock = socket.create_connection((host, int(port)), timeout=timeout)
    except OSError as exc:
        raise ChannelUnavailable(
            "连不上 Tailscale 地址 {}:{}（两台都登录了同一个 Tailscale 吗？"
            "小助手的私有直连开关开了吗？）: {}".format(host, port, exc))
    sock.settimeout(timeout)
    return LineConn(sock=sock)


def request_line(conn: LineConn, payload: dict, timeout: float, expect_types) -> dict:
    conn.send_line(json.dumps(payload, ensure_ascii=False))
    deadline = time.time() + timeout
    while time.time() < deadline:
        line = conn.read_line(max(0.1, deadline - time.time()))
        if line is None:
            break
        if not line:
            continue
        try:
            msg = json.loads(line)
        except ValueError:
            eprint("收到非 JSON 行，已忽略: " + line[:200])
            continue
        if isinstance(msg, dict) and msg.get("type") in expect_types + ("error",):
            return msg
        eprint("收到无关消息，已忽略: " + line[:200])
    raise ChannelUnavailable("等回复超时（{} 秒）".format(int(timeout)))


# ---------------------------------------------------------------- MQTT

def enc_len(n: int) -> bytes:
    out = b""
    while True:
        b = n % 128
        n //= 128
        out += bytes([b | (0x80 if n > 0 else 0)])
        if n == 0:
            return out


def mqtt_utf(s: str) -> bytes:
    data = s.encode("utf-8")
    return struct.pack(">H", len(data)) + data


class Mqtt:
    """最小 MQTT 3.1.1 客户端，只做 CONNECT/SUBSCRIBE/PUBLISH。"""

    def __init__(self, cfg: dict):
        self.cfg = cfg
        self.sock = None
        self.packet_id = 0

    def _connect_socket(self):
        host, port = self.cfg["broker"], int(self.cfg.get("port", 1883))
        proxy = os.environ.get("https_proxy") or os.environ.get("HTTPS_PROXY")
        try:
            if proxy and host not in ("localhost", "127.0.0.1"):
                p = urlparse(proxy)
                sock = socket.create_connection((p.hostname, p.port), timeout=15)
                headers = "CONNECT {0}:{1} HTTP/1.1\r\nHost: {0}:{1}\r\n".format(host, port)
                if p.username:
                    auth = base64.b64encode(
                        "{}:{}".format(p.username, p.password or "").encode()).decode()
                    headers += "Proxy-Authorization: Basic {}\r\n".format(auth)
                sock.sendall((headers + "\r\n").encode())
                resp = b""
                while b"\r\n\r\n" not in resp:
                    chunk = sock.recv(4096)
                    if not chunk:
                        break
                    resp += chunk
                if b" 200 " not in resp.split(b"\r\n")[0]:
                    raise ChannelUnavailable(
                        "代理 CONNECT 失败: " + resp[:200].decode(errors="replace"))
            else:
                sock = socket.create_connection((host, port), timeout=15)
        except ChannelUnavailable:
            raise
        except OSError as exc:
            raise ChannelUnavailable("连不上 MQTT broker {}:{}: {}".format(host, port, exc))
        if self.cfg.get("tls"):
            sock = ssl.create_default_context().wrap_socket(sock, server_hostname=host)
        sock.settimeout(15)
        self.sock = sock

    def _send(self, ptype: int, payload: bytes):
        self.sock.sendall(bytes([ptype]) + enc_len(len(payload)) + payload)

    def _read_exact(self, n: int) -> bytes:
        data = b""
        while len(data) < n:
            chunk = self.sock.recv(n - len(data))
            if not chunk:
                raise ConnectionError("connection closed")
            data += chunk
        return data

    def _read_packet(self):
        ptype = self._read_exact(1)[0]
        multiplier, length = 1, 0
        while True:
            b = self._read_exact(1)[0]
            length += (b & 0x7F) * multiplier
            if not (b & 0x80):
                break
            multiplier *= 128
        return ptype, self._read_exact(length)

    def connect(self, client_id: str):
        self._connect_socket()
        flags = 0x02
        if self.cfg.get("username"):
            flags |= 0x80
        if self.cfg.get("password"):
            flags |= 0x40
        body = mqtt_utf("MQTT") + bytes([4, flags]) + struct.pack(">H", 60) + mqtt_utf(client_id)
        if self.cfg.get("username"):
            body += mqtt_utf(self.cfg["username"])
        if self.cfg.get("password"):
            body += mqtt_utf(self.cfg["password"])
        self._send(0x10, body)
        ptype, payload = self._read_packet()
        if ptype & 0xF0 != 0x20 or len(payload) < 2 or payload[1] != 0:
            raise ChannelUnavailable(
                "MQTT 连接被 broker 拒绝（connack={}），检查连接卡里的 broker 账号".format(
                    payload.hex()))

    def subscribe(self, topic: str):
        self.packet_id += 1
        self._send(0x82, struct.pack(">H", self.packet_id) + mqtt_utf(topic) + b"\x01")

    def publish(self, topic: str, text: str):
        self.packet_id += 1
        self._send(0x32, mqtt_utf(topic) + struct.pack(">H", self.packet_id) + text.encode())

    def read_message(self, timeout: float):
        deadline = time.time() + timeout
        while time.time() < deadline:
            self.sock.settimeout(max(0.1, deadline - time.time()))
            try:
                ptype, payload = self._read_packet()
            except (socket.timeout, TimeoutError):
                return None
            except (ConnectionError, OSError) as exc:
                raise ChannelUnavailable("MQTT 连接中断: {}".format(exc))
            if ptype & 0xF0 != 0x30:
                continue
            qos = (ptype >> 1) & 0x03
            topic_len = struct.unpack(">H", payload[:2])[0]
            topic = payload[2:2 + topic_len].decode()
            pos = 2 + topic_len
            if qos > 0:
                packet_id = struct.unpack(">H", payload[pos:pos + 2])[0]
                pos += 2
                if qos == 1:
                    self._send(0x40, struct.pack(">H", packet_id))
            return topic, payload[pos:].decode(errors="replace")
        return None

    def close(self):
        try:
            self._send(0xE0, b"")
        except Exception:
            pass
        try:
            if self.sock is not None:
                self.sock.close()
        except Exception:
            pass


def mqtt_exchange(cfg: dict, sub_topic: str, pub_topic: str, wire: str,
                  master: bytes, timeout: float, want_brain: str = None):
    """订阅 -> 发布 -> 等一条能解开的回复，返回 (brainId, 明文)。"""
    require_openssl()
    client = Mqtt(cfg)
    client.connect("muse-brain-" + uuid.uuid4().hex[:10])
    try:
        client.subscribe(sub_topic)
        time.sleep(0.5)  # 等订阅在 broker 上生效再发，避免回执丢在路上
        client.publish(pub_topic, wire)
        deadline = time.time() + timeout
        while time.time() < deadline:
            msg = client.read_message(max(0.1, deadline - time.time()))
            if not msg:
                break
            if msg[0] != sub_topic:
                continue
            try:
                brain_id, plain = decrypt_wire(msg[1], master)
            except Exception:
                continue  # 不是发给我的（同 topic 上其他智能体的），跳过
            if want_brain and brain_id not in (want_brain, "pair"):
                continue
            return brain_id, plain
        raise ChannelUnavailable("MQTT 等回复超时（{} 秒）。小助手在线吗？"
                                 "配对的话，主人在电脑上点允许了吗？".format(int(timeout)))
    finally:
        client.close()


# ---------------------------------------------------------------- 配对 / 指令

def machine_id_of(msg: dict):
    machine = msg.get("machine")
    if isinstance(machine, dict):
        return machine.get("id") or machine.get("machineId")
    if isinstance(machine, str):
        return machine
    return msg.get("machineId")


def check_machine(card: dict, msg: dict):
    want = (card.get("machine") or {}).get("id")
    got = machine_id_of(msg)
    if want and got and str(want) != str(got):
        raise HelperError("握手到的机器标识和连接卡对不上（卡: {}，对方: {}），"
                          "疑似连错电脑，已中止，没发指令。".format(want, got))


def check_error(msg: dict, pairing: bool = False):
    if msg.get("type") != "error":
        return
    code = str(msg.get("code") or "")
    text = str(msg.get("error") or msg.get("message") or "对方返回错误")
    if pairing or code in ("rejected", "pairing", "bad-code", "expired"):
        raise PairingRejected("配对未通过：{}".format(text))
    raise AuthError("小助手拒绝了这批指令：{}（令牌可能已被吊销，或权限档/允许通道不含本次操作；"
                    "需要时用 --pair 重新配对）".format(text))


def pair_payload(card: dict, code, name: str, channel: str, client_id: str = "") -> dict:
    payload = {"type": "pair", "name": name, "channel": channel}
    if client_id:
        payload["client_id"] = client_id
    if code:
        payload["code"] = str(code)
    machine_id = (card.get("machine") or {}).get("id")
    if machine_id:
        payload["machineId"] = machine_id
    return payload


def pair_over_channel(channel: str, card: dict, code, name: str, timeout: float,
                      client_id: str = "") -> dict:
    payload = pair_payload(card, code, name, channel, client_id)
    if channel == "local":
        conn = connect_pipe(card["channels"]["local"]["pipe"])
        try:
            eprint("已连上本地管道，等主人在小助手弹窗里点允许…")
            msg = request_line(conn, payload, timeout, ("paired",))
        finally:
            conn.close()
    elif channel == "tailscale":
        cfg = card["channels"]["tailscale"]
        conn = connect_tcp(cfg["host"], cfg["port"])
        try:
            eprint("已连上 {}:{}，等主人在小助手弹窗里点允许…".format(cfg["host"], cfg["port"]))
            msg = request_line(conn, payload, timeout, ("paired",))
        finally:
            conn.close()
    elif channel == "mqtt":
        if not code:
            raise ChannelUnavailable("MQTT 配对必须带配对码，连接卡里没有、也没给 --code，跳过")
        cfg = card["channels"]["mqtt"]
        base = cfg["baseTopic"]
        master = pair_master_key(str(code))
        eprint("已通过 MQTT 发出配对请求，等主人在电脑上确认…")
        _, plain = mqtt_exchange(
            cfg, base + "/pair-result", base + "/pair",
            encrypt_wire(json.dumps(payload, ensure_ascii=False), master, "pair"),
            master, timeout)
        msg = json.loads(plain)
    else:
        raise ChannelUnavailable("文件通道不能配对，请先走管道/Tailscale/MQTT 配对")
    check_error(msg, pairing=True)
    if msg.get("type") != "paired" or not msg.get("brainId") or not msg.get("token"):
        raise PairingRejected("配对回复不完整: {}".format(json.dumps(msg, ensure_ascii=False)[:300]))
    check_machine(card, msg)
    return msg


def mqtt_check_refresh(cfg: dict, entry: dict) -> bool:
    """每次 MQTT 连接先查旧会话 topic/refresh 的 retained 刷新包。

    主人点「刷新连接」后旧令牌立即失效，新令牌用旧令牌加密 retained 下发；
    这里解密、更新 entry、回 ack（小助手收到后清 retained）。无包返回 False。
    """
    session = (entry.get("sessionTopic") or "").strip("/")
    if not session or not entry.get("token"):
        return False
    old_master = token_master_key(entry["token"])
    client = Mqtt(cfg)
    try:
        client.connect("muse-brain-" + uuid.uuid4().hex[:10])
        client.subscribe(session + "/refresh")
        deadline = time.time() + 2.0
        while time.time() < deadline:
            msg = client.read_message(max(0.1, deadline - time.time()))
            if not msg:
                break
            if msg[0] != session + "/refresh" or not msg[1].strip():
                continue
            try:
                brain_id, plain = decrypt_wire(msg[1], old_master)
                pkg = json.loads(plain)
            except Exception:
                continue
            if pkg.get("type") != "refresh" or pkg.get("brainId") != entry["brainId"]:
                continue
            if not pkg.get("newToken"):
                continue
            ack = {"type": "refresh-ack", "brainId": entry["brainId"]}
            try:
                client.publish(session + "/refresh-ack",
                               encrypt_wire(json.dumps(ack), old_master, entry["brainId"]))
                time.sleep(0.3)
            except Exception:
                pass
            entry["token"] = pkg["newToken"]
            if pkg.get("newSessionTopic"):
                entry["sessionTopic"] = pkg["newSessionTopic"]
            eprint("连接已刷新：已自动换新令牌（旧令牌已失效），身份不变")
            return True
        return False
    except Exception:
        return False
    finally:
        try:
            client.close()
        except Exception:
            pass


def adopt_refresh_fields(entry: dict, msg: dict) -> bool:
    """本地/Tailscale 拒绝响应里附的刷新包字段。"""
    if msg.get("code") == "token-refreshed" and msg.get("newToken"):
        entry["token"] = msg["newToken"]
        if msg.get("newSessionTopic"):
            entry["sessionTopic"] = msg["newSessionTopic"]
        eprint("连接已刷新：已自动换新令牌（旧令牌已失效），身份不变")
        return True
    return False


def cmd_over_channel(channel: str, card: dict, entry: dict, payload: dict,
                     timeout: float, shot_path: str) -> dict:
    if channel in ("local", "tailscale"):
        if channel == "local":
            conn = connect_pipe(card["channels"]["local"]["pipe"])
        else:
            cfg = card["channels"]["tailscale"]
            conn = connect_tcp(cfg["host"], cfg["port"])
        try:
            msg = request_line(conn, payload, timeout, ("result",))
            if adopt_refresh_fields(entry, msg):
                payload = dict(payload, token=entry["token"])
                msg = request_line(conn, payload, timeout, ("result",))
        finally:
            conn.close()
    elif channel == "mqtt":
        cfg = card["channels"]["mqtt"]
        base = cfg["baseTopic"]
        if mqtt_check_refresh(cfg, entry):
            payload = dict(payload, token=entry["token"])
        session = entry.get("sessionTopic") or "{}/brain/{}".format(base, entry["brainId"])
        session = session.strip("/")
        pub = session if session.endswith("/cmd") else session + "/cmd"
        sub = session[:-4] + "/result" if session.endswith("/cmd") else session + "/result"
        master = token_master_key(entry["token"])
        _, plain = mqtt_exchange(
            cfg, sub, pub,
            encrypt_wire(json.dumps(payload, ensure_ascii=False), master, entry["brainId"]),
            master, timeout, want_brain=entry["brainId"])
        try:
            msg = json.loads(plain)
        except ValueError:
            msg = {"type": "result", "id": payload["id"], "lines": plain.splitlines()}
        if isinstance(msg, dict) and adopt_refresh_fields(entry, msg):
            return cmd_over_channel(channel, card, entry,
                                    dict(payload, token=entry["token"]),
                                    timeout, shot_path)
    elif channel == "file":
        return cmd_over_file(card, entry, payload, timeout, shot_path)
    else:
        raise ChannelUnavailable("未知通道: " + channel)
    check_error(msg)
    check_machine(card, msg)
    return msg


def cmd_over_file(card: dict, entry: dict, payload: dict, timeout: float,
                  shot_path: str) -> dict:
    directory = (card["channels"].get("file") or {}).get("dir") or entry.get("fileDir")
    if not directory:
        raise ChannelUnavailable("文件通道需要小助手数据目录（连接卡 file.dir 或 --file-dir）")
    queue = os.path.join(directory, "muse-helper-queue")
    os.makedirs(queue, exist_ok=True)
    batch = build_file_batch(entry["brainId"], entry["token"],
                             payload["commands"], payload["id"])
    name = "{}-{}.cmd".format(int(time.time() * 1000), uuid.uuid4().hex[:8])
    tmp = os.path.join(queue, name + ".tmp")
    target = os.path.join(queue, name)
    with open(tmp, "w", encoding="utf-8", newline="") as f:
        f.write(batch)
    os.rename(tmp, target)
    done_path = target[:-4] + ".done"
    deadline = time.time() + timeout
    while time.time() < deadline:
        if os.path.exists(done_path):
            with open(done_path, encoding="utf-8", errors="replace") as f:
                receipt = f.read()
            return receipt_to_result(receipt, payload, directory, shot_path)
        time.sleep(0.2)
    raise ChannelUnavailable("文件通道等回执超时（{} 秒）: {}".format(int(timeout), done_path))


def receipt_to_result(receipt: str, payload: dict, directory: str, shot_path: str) -> dict:
    result = {"type": "result", "id": payload["id"], "lines": []}
    body = receipt
    if "---SHOT-BASE64---" in body:
        body, shot = body.split("---SHOT-BASE64---", 1)
        result["shot"] = shot.strip()
    if "---OUT---" in body:
        body, out = body.split("---OUT---", 1)
        result["out"] = out.strip("\r\n")
    for line in body.replace("\r\n", "\n").split("\n"):
        line = line.rstrip()
        if line.startswith("result="):
            result["result"] = line[len("result="):].strip()
        elif line.startswith("id="):
            result["id"] = line[3:].strip()
        elif line.strip():
            result["lines"].append(line)
    if result.get("result") == "rejected":
        raise AuthError("文件批次被拒绝（签名/令牌校验未过），令牌可能已被吊销，需要重新配对")
    if "shot" not in result and any(c.strip().startswith("capture") for c in payload["commands"]):
        shot_file = os.path.join(directory, "muse-helper-shot.jpg")
        if os.path.exists(shot_file):
            with open(shot_file, "rb") as f:
                result["shot"] = base64.b64encode(f.read()).decode()
    return result


# ---------------------------------------------------------------- 结果打印

def print_result(msg: dict, shot_path: str) -> int:
    result = str(msg.get("result") or "ok")
    lines = msg.get("lines") or []
    if isinstance(lines, str):
        lines = lines.splitlines()
    print("result={} id={}".format(result, msg.get("id", "-")))
    for line in lines:
        if isinstance(line, dict):
            mark = "OK" if line.get("ok", True) else "FAIL"
            text = "{} {} {}ms".format(mark, line.get("command", ""), line.get("ms", "-"))
            if line.get("error"):
                text += " " + str(line["error"])
            print(text.rstrip())
        else:
            print(line)
    out = msg.get("out")
    if out:
        print("---OUT---")
        print(str(out).rstrip())
    shot = msg.get("shot") or msg.get("screenshot") or msg.get("image")
    if shot:
        with open(shot_path, "wb") as f:
            f.write(base64.b64decode(shot))
        print("shot saved to " + shot_path)
    return 0 if result in ("ok", "partial") else 1


# ---------------------------------------------------------------- 自测

def selftest() -> int:
    checks = []

    def check(name, cond):
        checks.append((name, bool(cond)))
        print(("OK  " if cond else "FAIL") + " " + name)

    card = normalize_card({
        "version": 2, "kind": "all",
        "machine": {"id": "m-1", "hostname": "pc-yuchen", "label": "家里机"},
        "pairingCode": "123456",
        "channels": {
            "local": {"pipe": "MuseHelper"},
            "tailscale": {"host": "100.1.2.3", "port": 15299},
            "mqtt": {"broker": "broker.emqx.io", "baseTopic": "abc/"},
            "file": {"dir": "C:/helper"},
        },
    })
    check("连接卡嵌套写法解析", card["machine"]["id"] == "m-1"
          and card["channels"]["mqtt"]["baseTopic"] == "abc"
          and card["channels"]["mqtt"]["port"] == 1883
          and card["pairingCode"] == "123456")

    flat = normalize_card({"machineId": "m-2", "pipeName": "MuseHelperTest",
                           "tailscaleHost": "100.9.9.9", "mqttBroker": "broker.emqx.io",
                           "mqttTopic": "xyz", "code": "654321"})
    check("连接卡扁平写法解析", flat["channels"]["local"]["pipe"] == "MuseHelperTest"
          and flat["channels"]["tailscale"]["port"] == 15299
          and flat["channels"]["mqtt"]["baseTopic"] == "xyz"
          and flat["pairingCode"] == "654321")

    embedded = extract_json("这是连接卡，粘给 AI：\n{\"machineId\":\"m-3\",\"pipeName\":\"P\"}\n有效期5分钟")
    check("说明文字里嵌 JSON 可提取", embedded["machineId"] == "m-3")
    cardish = extract_json('先发 {"type":"hello"} 核对\n```json\n{"kind":"remote","machine":{"id":"m-9"},"channels":{}}\n```')
    check("示例 JSON 不抢连接卡 JSON", cardish["machine"]["id"] == "m-9")

    listed = normalize_card({"channels": [{"type": "mqtt", "broker": "b", "topic": "t"},
                                          {"type": "local", "pipe": "P"}]})
    check("channels 列表写法解析", set(listed["channels"]) == {"mqtt", "local"})

    win, _ = channel_candidates(card, "auto", "win32")
    check("Windows 通道顺序 管道>Tailscale>MQTT", win == ["local", "tailscale", "mqtt"])
    linux, notes = channel_candidates(card, "auto", "linux")
    check("Linux 跳过管道且说明", linux == ["tailscale", "mqtt"] and bool(notes))
    locked, _ = channel_candidates(card, "mqtt", "linux")
    check("锁死通道不降级", locked == ["mqtt"])
    try:
        channel_candidates(card, "local", "linux")
        check("Linux 锁死管道应报错", False)
    except HelperError:
        check("Linux 锁死管道应报错", True)

    check("令牌主密钥确定性", token_master_key("tok") == hashlib.sha256(b"tok").digest())
    check("配对主密钥与令牌主密钥不同", pair_master_key("123456") != token_master_key("123456"))

    body = "#id x1\r\n#ts 1\r\nstatus\r\n"
    check("文件签名确定性", sign_file_batch(body, "tok") == sign_file_batch(body, "tok")
          and sign_file_batch(body, "tok") != sign_file_batch(body, "other"))
    batch = build_file_batch("brain1", "tok", ["status"], "x1")
    check("文件批次首行 #brain、次行 #sig",
          batch.splitlines()[0] == "#brain brain1"
          and batch.splitlines()[1].startswith("#sig "))

    store = {"version": 2, "brains": {"m-1": {"brainId": "b1", "token": "t",
                                              "channels": card["channels"]}}}
    key, entry = find_entry(store, card)
    check("按机器标识找令牌", key == "m-1" and entry["brainId"] == "b1")
    check("无卡时用令牌里的通道", merge_card_with_entry(None, entry)["channels"] == card["channels"])

    if shutil.which("openssl"):
        wire = encrypt_wire('{"type":"cmd"}', token_master_key("tok"), "brain1")
        brain_id, plain = decrypt_wire(wire, token_master_key("tok"))
        check("MQTT v2 加密往返", brain_id == "brain1" and plain == '{"type":"cmd"}'
              and wire.startswith("v2.brain1."))
        try:
            decrypt_wire(wire, token_master_key("wrong"))
            check("错令牌解不开", False)
        except ValueError:
            check("错令牌解不开", True)
    else:
        print("SKIP MQTT 加密往返（本机没有 openssl；走 MQTT 时脚本会明确报错）")

    import tempfile
    with tempfile.TemporaryDirectory() as td:
        cid_path = os.path.join(td, "client-id")
        cid1 = load_or_create_client_id(cid_path)
        cid2 = load_or_create_client_id(cid_path)
        check("client_id 生成后持久复用", cid1 == cid2 and len(cid1) == 36)
        payload = pair_payload(card, "123456", "Tester", "mqtt", cid1)
        check("配对请求带 name+client_id",
              payload["name"] == "Tester" and payload["client_id"] == cid1)

    failed = [name for name, ok in checks if not ok]
    print("selftest: {}/{} passed".format(len(checks) - len(failed), len(checks)))
    return 1 if failed else 0


# ---------------------------------------------------------------- 主流程

def load_card(args):
    if args.card_json:
        return normalize_card(extract_json(args.card_json))
    if args.card:
        if args.card.strip().startswith("{"):
            return normalize_card(extract_json(args.card))
        with open(args.card, encoding="utf-8") as f:
            return normalize_card(extract_json(f.read()))
    return None


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(
        description="Muse小助手 v2 原生协议客户端（连接卡配对，多通道自动选择）")
    ap.add_argument("--card", help="连接卡 JSON 文件路径（或直接传 JSON 字符串）")
    ap.add_argument("--card-json", help="连接卡 JSON 字符串")
    ap.add_argument("--token-file", default=DEFAULT_TOKEN_FILE,
                    help="令牌保存文件（默认 ~/.muse-helper-token.json）")
    ap.add_argument("--client-id-file", default=DEFAULT_CLIENT_ID_FILE,
                    help="稳定 client_id 保存文件（默认 ~/.muse-helper-client-id，"
                         "自动生成 UUID 并复用；同一 client_id 重复配对复用原智能体记录）")
    ap.add_argument("--channel", default="auto",
                    choices=["auto", "local", "tailscale", "mqtt", "file"],
                    help="锁死通道；默认 auto 按 管道>Tailscale>MQTT 顺序试")
    ap.add_argument("--code", help="配对码（默认取连接卡里的 pairingCode）")
    ap.add_argument("--name", default=os.environ.get("MUSE_HELPER_BRAIN_NAME")
                    or socket.gethostname(),
                    help="本智能体显示名，配对时报给小助手")
    ap.add_argument("--machine", help="令牌文件里有多台时，按机器标识/标签/主机名选一台")
    ap.add_argument("--pair", action="store_true", help="强制重新配对（换新令牌）")
    ap.add_argument("--pair-only", action="store_true", help="只配对，不发指令")
    ap.add_argument("--file-dir", help="文件通道的小助手数据目录（覆盖连接卡 file.dir）")
    ap.add_argument("--batch-file", help="指令文件，一行一条（#timeout 等批次头照常写）")
    ap.add_argument("--timeout", type=float, default=120, help="等指令结果秒数（默认 120）")
    ap.add_argument("--pair-timeout", type=float, default=180,
                    help="等主人确认配对秒数（默认 180）")
    ap.add_argument("--shot", default="muse-helper-shot.jpg", help="截图保存路径")
    ap.add_argument("--selftest", action="store_true", help="纯逻辑自测，不连任何电脑")
    ap.add_argument("commands", nargs="*", help="指令，一条一个参数，如 status / capture")
    args = ap.parse_args(argv)

    if args.selftest:
        return selftest()

    try:
        card = load_card(args)
        store = load_token_store(args.token_file)
        entry_key_found, entry = find_entry(store, card, args.machine)
        card = merge_card_with_entry(card, entry)
        if card is None or not card.get("channels"):
            raise HelperError(
                "还没有配对过，也没给连接卡。先在小助手里复制连接卡，然后：\n"
                "  muse_client.py --card card.json status")
        if args.file_dir:
            card["channels"]["file"] = {"dir": args.file_dir}

        commands = list(args.commands)
        if args.batch_file:
            with open(args.batch_file, encoding="utf-8") as f:
                commands += [line.rstrip("\n") for line in f if line.strip()]
        if not commands and not args.pair_only:
            commands = ["status"]
            eprint("没给指令，默认发 status")

        candidates, notes = channel_candidates(card, args.channel)
        if args.channel == "file":
            candidates = ["file"]
        for note in notes:
            eprint(note)
        if not candidates:
            raise HelperError("连接卡里没有当前系统能走的通道（通道：{}）".format(
                "、".join(card["channels"]) or "无"))

        code = args.code or card.get("pairingCode")
        need_pair = args.pair or not entry or not entry.get("brainId") or not entry.get("token")
        paired_channel = None
        if need_pair:
            expires = card.get("pairingExpiresAt")
            if code and isinstance(expires, (int, float)) and expires < time.time():
                eprint("提醒：连接卡里的配对码已过期，MQTT 配对多半会失败，"
                       "请让主人在小助手里刷新配对码后重新复制连接卡。")
            errors = []
            for channel in candidates:
                try:
                    msg = pair_over_channel(channel, card, code, args.name,
                                            args.pair_timeout,
                                            load_or_create_client_id(args.client_id_file))
                except PairingRejected:
                    raise
                except ChannelUnavailable as exc:
                    errors.append("{}: {}".format(channel, exc))
                    eprint("配对通道 {} 不可用：{}".format(channel, exc))
                    continue
                machine = msg.get("machine") if isinstance(msg.get("machine"), dict) else {}
                entry = {
                    "brainId": msg["brainId"],
                    "token": msg["token"],
                    "name": args.name,
                    "machineId": machine_id_of(msg) or (card["machine"] or {}).get("id"),
                    "hostname": machine.get("hostname") or (card["machine"] or {}).get("hostname"),
                    "label": machine.get("label") or (card["machine"] or {}).get("label"),
                    "sessionTopic": msg.get("sessionTopic") or msg.get("topic"),
                    "channels": card["channels"],
                    "pairedAt": int(time.time()),
                    "lastChannel": channel,
                }
                key = entry_key(card, entry)
                store["brains"][key] = entry
                save_token_store(args.token_file, store)
                paired_channel = channel
                eprint("配对成功：智能体 {}（{}），令牌已存到 {}，走 {} 通道{}".format(
                    entry["brainId"], args.name, args.token_file, channel,
                    "（同一 client_id，复用原记录、短编号不变）" if msg.get("existing") else ""))
                break
            else:
                raise HelperError("所有通道配对都失败：\n  " + "\n  ".join(errors))
            if args.pair_only:
                print("paired brainId={} machine={} channel={}".format(
                    entry["brainId"], entry.get("machineId") or "-", paired_channel))
                return 0
        elif args.pair_only:
            print("already paired brainId={} machine={}（--pair 可强制重新配对）".format(
                entry["brainId"], entry.get("machineId") or "-"))
            return 0

        batch_id = None
        for line in commands:
            if line.strip().startswith("#id "):
                batch_id = line.strip()[4:].strip()
        if not batch_id:
            batch_id = "cmd-" + uuid.uuid4().hex[:12]
        payload = {
            "type": "cmd",
            "brainId": entry["brainId"],
            "token": entry["token"],
            "id": batch_id,
            "ts": int(time.time()),
            "commands": commands,
        }

        # 刚配对成功的通道放最前面（主人可能只允许这个智能体走这条通道）
        order = list(candidates)
        if paired_channel in order:
            order.remove(paired_channel)
            order.insert(0, paired_channel)
        errors = []
        for channel in order:
            try:
                msg = cmd_over_channel(channel, card, entry, payload,
                                       args.timeout, args.shot)
            except ChannelUnavailable as exc:
                errors.append("{}: {}".format(channel, exc))
                eprint("通道 {} 不可用：{}".format(channel, exc))
                continue
            entry["lastChannel"] = channel
            entry["channels"] = card["channels"]
            if msg.get("sessionTopic"):
                entry["sessionTopic"] = msg["sessionTopic"]
            key = entry_key_found or entry_key(card, entry)
            store["brains"][key] = entry
            save_token_store(args.token_file, store)
            eprint("走 {} 通道，批次 {}".format(channel, batch_id))
            return print_result(msg, args.shot)
        raise HelperError("所有通道都发不出去（批次 {} 未确认执行，"
                          "重发时沿用同一 #id 可防重复执行）：\n  {}".format(
                              batch_id, "\n  ".join(errors)))
    except PairingRejected as exc:
        eprint(str(exc))
        return 3
    except AuthError as exc:
        eprint(str(exc))
        return 3
    except HelperError as exc:
        eprint(str(exc))
        return 2


if __name__ == "__main__":
    sys.exit(main())
