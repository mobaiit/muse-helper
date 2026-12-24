#!/usr/bin/env python3
"""Muse side client for the MuseHelper signed file channel.

Usage:
  muse_file.py --config muse-helper-mqtt.json --dir <MuseHelper dir> status
  muse_file.py --config muse-helper-mqtt.json --dir <MuseHelper dir> --batch-file batch.txt
  muse_file.py --config muse-helper-mqtt.json --cmd-file <path> status

The file channel requires an HMAC signature: the first line of a batch is
"#sig <base64>", followed by "#id", "#ts <unix seconds>" and the commands.
The signature covers everything after the #sig line, canonicalized as:
each line stripped, empty lines dropped, joined with "\\n", UTF-8 encoded.
The signing key is derived from the config key with the HMAC label
"muse-helper-file-mac" (same scheme as the MQTT channel, different label).
Unsigned, tampered or stale (>300s) batches are rejected by the helper.

By default the batch is dropped into <dir>/muse-helper-queue/ and the
script waits for the matching .done receipt and prints it.
"""
import argparse
import base64
import hashlib
import hmac
import json
import os
import sys
import time
import uuid


def derive(key: bytes, label: str) -> bytes:
    return hmac.new(key, label.encode(), hashlib.sha256).digest()


def canonical(body: str) -> str:
    kept = [line.strip() for line in body.replace("\r\n", "\n").replace("\r", "\n").split("\n")]
    return "\n".join(line for line in kept if line)


def sign(body: str, key: bytes) -> str:
    mac = hmac.new(derive(key, "muse-helper-file-mac"),
                   canonical(body).encode(), hashlib.sha256).digest()
    return base64.b64encode(mac).decode()


def build_batch(commands, key: bytes) -> str:
    body_lines = ["#id " + uuid.uuid4().hex[:16], "#ts " + str(int(time.time()))]
    body_lines += [c for c in commands if c.strip()]
    body = "\r\n".join(body_lines) + "\r\n"
    return "#sig " + sign(body, key) + "\r\n" + body


def main() -> int:
    ap = argparse.ArgumentParser(description="Send a signed batch via the MuseHelper file channel")
    ap.add_argument("--config", required=True, help="path to muse-helper-mqtt.json (for the key)")
    ap.add_argument("--dir", help="MuseHelper data dir; batch goes to its muse-helper-queue/")
    ap.add_argument("--cmd-file", help="write the batch to this legacy cmd file instead of the queue")
    ap.add_argument("--batch-file", help="read commands from this file, one per line")
    ap.add_argument("--timeout", type=float, default=120, help="seconds to wait for the receipt")
    ap.add_argument("--no-wait", action="store_true", help="do not wait for the receipt")
    ap.add_argument("commands", nargs="*", help="commands, one argument each")
    args = ap.parse_args()

    with open(args.config, encoding="utf-8") as f:
        cfg = json.load(f)
    key = base64.b64decode(cfg["key"])

    commands = list(args.commands)
    if args.batch_file:
        with open(args.batch_file, encoding="utf-8") as f:
            commands += [line.rstrip("\n") for line in f]
    # Caller-supplied #id/#ts/#sig are dropped; this script sets its own.
    commands = [c for c in commands
                if not c.strip().startswith(("#id ", "#ts ", "#sig "))]
    if not any(c.strip() and not c.strip().startswith("#") for c in commands):
        print("no commands given", file=sys.stderr)
        return 2

    batch = build_batch(commands, key)

    if args.cmd_file:
        target = args.cmd_file
        done_path = os.path.join(os.path.dirname(os.path.abspath(target)),
                                 "muse-helper-done.txt")
        before = os.path.getmtime(done_path) if os.path.exists(done_path) else 0
        with open(target, "w", encoding="utf-8", newline="") as f:
            f.write(batch)
    elif args.dir:
        queue = os.path.join(args.dir, "muse-helper-queue")
        os.makedirs(queue, exist_ok=True)
        name = "{}-{}.cmd".format(int(time.time() * 1000), uuid.uuid4().hex[:8])
        tmp = os.path.join(queue, name + ".tmp")
        target = os.path.join(queue, name)
        with open(tmp, "w", encoding="utf-8", newline="") as f:
            f.write(batch)
        os.rename(tmp, target)
        done_path = target[:-4] + ".done"
        before = 0
    else:
        print("need --dir or --cmd-file", file=sys.stderr)
        return 2

    if args.no_wait:
        print("written: " + target)
        return 0

    deadline = time.time() + args.timeout
    while time.time() < deadline:
        if os.path.exists(done_path) and os.path.getmtime(done_path) > before:
            with open(done_path, encoding="utf-8", errors="replace") as f:
                print(f.read(), end="")
            return 0
        time.sleep(0.2)
    print("timeout waiting for receipt: " + done_path, file=sys.stderr)
    return 1


if __name__ == "__main__":
    sys.exit(main())
