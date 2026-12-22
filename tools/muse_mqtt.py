#!/usr/bin/env python3
"""Muse side client for the MuseHelper MQTT channel.

Usage:
  muse_mqtt.py --config muse-helper-mqtt.json status
  muse_mqtt.py --config muse-helper-mqtt.json --batch-file batch.txt
  muse_mqtt.py --config muse-helper-mqtt.json --online

Reads the config the helper generated in the user's Documents folder
(broker / topic / key), sends one encrypted+signed command batch, and
prints the decrypted receipt. A capture screenshot, when present, is
saved next to this script as muse-helper-shot.jpg (or --shot PATH).

Wire format: v1.<iv b64>.<aes-256-cbc ciphertext b64>.<hmac-sha256 b64>
Keys are derived from the config key with HMAC labels muse-helper-enc /
muse-helper-mac. Plaintext is the normal batch text with #id and #ts
headers; the helper rejects stale timestamps and duplicate ids.
"""
import argparse
import base64
import hashlib
import hmac
import json
import os
import socket
import ssl
import struct
import subprocess
import sys
import time
import uuid
from urllib.parse import urlparse


def derive(key: bytes, label: str) -> bytes:
    return hmac.new(key, label.encode(), hashlib.sha256).digest()


def aes_cbc(data: bytes, key: bytes, iv: bytes, decrypt: bool) -> bytes:
    cmd = ["openssl", "enc", "-aes-256-cbc", "-K", key.hex(), "-iv", iv.hex()]
    if decrypt:
        cmd.append("-d")
    proc = subprocess.run(cmd, input=data, capture_output=True)
    if proc.returncode != 0:
        raise RuntimeError("openssl failed: " + proc.stderr.decode(errors="replace"))
    return proc.stdout


def encrypt(plain: str, key: bytes) -> str:
    iv = os.urandom(16)
    cipher = aes_cbc(plain.encode(), derive(key, "muse-helper-enc"), iv, False)
    mac = hmac.new(derive(key, "muse-helper-mac"), iv + cipher, hashlib.sha256).digest()
    return "v1.{}.{}.{}".format(
        base64.b64encode(iv).decode(),
        base64.b64encode(cipher).decode(),
        base64.b64encode(mac).decode(),
    )


def decrypt(wire: str, key: bytes) -> str:
    parts = wire.strip().split(".")
    if len(parts) != 4 or parts[0] != "v1":
        raise ValueError("bad wire format")
    iv, cipher, mac = (base64.b64decode(p) for p in parts[1:])
    expect = hmac.new(derive(key, "muse-helper-mac"), iv + cipher, hashlib.sha256).digest()
    if not hmac.compare_digest(mac, expect):
        raise ValueError("bad mac")
    return aes_cbc(cipher, derive(key, "muse-helper-enc"), iv, True).decode()


def enc_len(n: int) -> bytes:
    out = b""
    while True:
        b = n % 128
        n //= 128
        if n > 0:
            b |= 0x80
        out += bytes([b | (0x80 if n > 0 else 0)])
        if n == 0:
            return out


def utf(s: str) -> bytes:
    data = s.encode()
    return struct.pack(">H", len(data)) + data


class Mqtt:
    def __init__(self, cfg):
        self.cfg = cfg
        self.sock = None
        self.packet_id = 0

    def _connect_socket(self):
        host, port = self.cfg["broker"], int(self.cfg.get("port", 1883))
        proxy = os.environ.get("https_proxy") or os.environ.get("HTTPS_PROXY")
        if proxy and host not in ("localhost", "127.0.0.1"):
            p = urlparse(proxy)
            sock = socket.create_connection((p.hostname, p.port), timeout=15)
            auth = base64.b64encode(f"{p.username}:{p.password}".encode()).decode()
            sock.sendall(
                f"CONNECT {host}:{port} HTTP/1.1\r\nHost: {host}:{port}\r\n"
                f"Proxy-Authorization: Basic {auth}\r\n\r\n".encode()
            )
            resp = b""
            while b"\r\n\r\n" not in resp:
                chunk = sock.recv(4096)
                if not chunk:
                    break
                resp += chunk
            if b" 200 " not in resp.split(b"\r\n")[0]:
                raise RuntimeError("proxy CONNECT failed: " + resp[:200].decode(errors="replace"))
        else:
            sock = socket.create_connection((host, port), timeout=15)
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
        body = utf("MQTT") + bytes([4, flags]) + struct.pack(">H", 60) + utf(client_id)
        if self.cfg.get("username"):
            body += utf(self.cfg["username"])
        if self.cfg.get("password"):
            body += utf(self.cfg["password"])
        self._send(0x10, body)
        ptype, payload = self._read_packet()
        if ptype & 0xF0 != 0x20 or len(payload) < 2 or payload[1] != 0:
            raise RuntimeError(f"connack failed: {payload.hex()}")

    def subscribe(self, topic: str):
        self.packet_id += 1
        self._send(0x82, struct.pack(">H", self.packet_id) + utf(topic) + b"\x01")

    def publish(self, topic: str, text: str):
        self.packet_id += 1
        self._send(0x32, utf(topic) + struct.pack(">H", self.packet_id) + text.encode())

    def read_message(self, timeout: float):
        """Return (topic, text) or None on timeout; non-publish packets are skipped."""
        deadline = time.time() + timeout
        while time.time() < deadline:
            self.sock.settimeout(max(0.1, deadline - time.time()))
            try:
                ptype, payload = self._read_packet()
            except (socket.timeout, TimeoutError):
                return None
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
            return topic, payload[pos:].decode()
        return None

    def close(self):
        try:
            self._send(0xE0, b"")
        except Exception:
            pass
        try:
            self.sock.close()
        except Exception:
            pass


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--config", required=True, help="path to muse-helper-mqtt.json")
    ap.add_argument("--batch-file", help="file with batch text (headers added if missing)")
    ap.add_argument("--online", action="store_true", help="only check helper presence")
    ap.add_argument("--timeout", type=float, default=120)
    ap.add_argument("--shot", default="muse-helper-shot.jpg")
    ap.add_argument("commands", nargs="*", help="commands, one per argument")
    args = ap.parse_args()

    cfg = json.load(open(args.config))
    if not cfg.get("enabled", True):
        print("MQTT disabled in config; use the file channel", file=sys.stderr)
        return 2
    key = base64.b64decode(cfg["key"])
    topic = cfg["topic"].strip("/")

    client = Mqtt(cfg)
    client.connect("muse-agent-" + uuid.uuid4().hex[:8])
    try:
        if args.online:
            client.subscribe(topic + "/online")
            msg = client.read_message(10)
            print("online=" + (msg[1] if msg else "unknown"))
            return 0 if msg and msg[1] == "1" else 1

        if args.batch_file:
            batch = open(args.batch_file).read()
        else:
            batch = "\n".join(args.commands)
        batch_id = None
        for line in batch.splitlines():
            if line.strip().startswith("#id "):
                batch_id = line.strip()[4:].strip()
        if not batch_id:
            batch_id = "mqtt-" + uuid.uuid4().hex[:12]
            batch = f"#id {batch_id}\n" + batch
        batch = f"#ts {int(time.time())}\n" + batch

        client.subscribe(topic + "/result")
        # give the subscription a moment to register before publishing
        time.sleep(0.5)
        client.publish(topic + "/cmd", encrypt(batch, key))

        deadline = time.time() + args.timeout
        while time.time() < deadline:
            msg = client.read_message(max(1, deadline - time.time()))
            if not msg:
                break
            if msg[0] != topic + "/result":
                continue
            try:
                plain = decrypt(msg[1], key)
            except Exception:
                continue
            if f"id={batch_id}" not in plain:
                continue
            if "---SHOT-BASE64---" in plain:
                head, shot = plain.split("---SHOT-BASE64---", 1)
                with open(args.shot, "wb") as f:
                    f.write(base64.b64decode(shot.strip()))
                print(head.rstrip())
                print(f"shot saved to {args.shot}")
            else:
                print(plain.rstrip())
            return 0
        print("timeout waiting for result", file=sys.stderr)
        return 1
    finally:
        client.close()


if __name__ == "__main__":
    sys.exit(main())
