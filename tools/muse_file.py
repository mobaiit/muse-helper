#!/usr/bin/env python3
"""Muse小助手 v2 文件兼容通道客户端（muse_client.py 的薄封装）。

用法：
  muse_file.py --card card.json --dir <%LOCALAPPDATA%\\MuseHelper> status
  muse_file.py --dir <小助手数据目录> --batch-file batch.txt
  muse_file.py --cmd-file <muse-helper-cmd.txt 路径> status

文件通道是兼容/救援通道，默认关闭，需主人在小助手设置里手动开，
且不能用来配对——先走管道 / Tailscale / MQTT 配对拿到令牌。
批次格式：首行 "#brain <brainId>"，次行 "#sig <base64>"，
签名密钥由本智能体令牌派生（见 muse_client.py 头部注释），
旧共享 key 签名一律无效。无签名、签不对、#ts 过期（>300 秒）都会被拒。

本脚本必须和 muse_client.py 放在同一目录。不需要 openssl。
"""
import argparse
import os
import sys
import time
import uuid

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import muse_client


def cmd_file_mode(args) -> int:
    """写单个指令文件（旧 muse-helper-cmd.txt 位置），等 muse-helper-done.txt 更新。"""
    card = muse_client.load_card(args)
    store = muse_client.load_token_store(args.token_file)
    _, entry = muse_client.find_entry(store, card, args.machine)
    if not entry or not entry.get("token"):
        print("还没配对过，文件通道不能配对。先走管道/Tailscale/MQTT 配对：\n"
              "  muse_client.py --card card.json status", file=sys.stderr)
        return 3
    commands = list(args.commands)
    if args.batch_file:
        with open(args.batch_file, encoding="utf-8") as f:
            commands += [line.rstrip("\n") for line in f if line.strip()]
    if not commands:
        commands = ["status"]
    batch_id = "file-" + uuid.uuid4().hex[:12]
    batch = muse_client.build_file_batch(entry["brainId"], entry["token"],
                                         commands, batch_id)
    directory = os.path.dirname(os.path.abspath(args.cmd_file))
    done_path = os.path.join(directory, "muse-helper-done.txt")
    before = os.path.getmtime(done_path) if os.path.exists(done_path) else 0
    with open(args.cmd_file, "w", encoding="utf-8", newline="") as f:
        f.write(batch)
    if args.no_wait:
        print("written: " + args.cmd_file)
        return 0
    deadline = time.time() + args.timeout
    while time.time() < deadline:
        if os.path.exists(done_path) and os.path.getmtime(done_path) > before:
            with open(done_path, encoding="utf-8", errors="replace") as f:
                receipt = f.read()
            payload = {"id": batch_id, "commands": commands}
            try:
                result = muse_client.receipt_to_result(receipt, payload, directory,
                                                       args.shot)
            except muse_client.AuthError as exc:
                print(str(exc), file=sys.stderr)
                return 3
            return muse_client.print_result(result, args.shot)
        time.sleep(0.2)
    print("timeout waiting for receipt: " + done_path, file=sys.stderr)
    return 1


def main(argv=None) -> int:
    argv = list(sys.argv[1:] if argv is None else argv)
    if "--config" in argv:
        print("v2 已停用旧共享 key 配置（--config muse-helper-mqtt.json）。\n"
              "请先用连接卡配对，再用：muse_file.py --dir <小助手数据目录> status",
              file=sys.stderr)
        return 2
    if "--cmd-file" in argv:
        ap = argparse.ArgumentParser(description="Muse小助手 v2 文件通道（单指令文件模式）")
        ap.add_argument("--card")
        ap.add_argument("--card-json")
        ap.add_argument("--token-file", default=muse_client.DEFAULT_TOKEN_FILE)
        ap.add_argument("--machine")
        ap.add_argument("--cmd-file", required=True)
        ap.add_argument("--batch-file")
        ap.add_argument("--timeout", type=float, default=120)
        ap.add_argument("--no-wait", action="store_true")
        ap.add_argument("--shot", default="muse-helper-shot.jpg")
        ap.add_argument("commands", nargs="*")
        return cmd_file_mode(ap.parse_args(argv))
    # 队列目录模式：翻译成 muse_client 的参数，锁死 file 通道
    out = ["--channel", "file"]
    i = 0
    while i < len(argv):
        if argv[i] == "--dir" and i + 1 < len(argv):
            out += ["--file-dir", argv[i + 1]]
            i += 2
        elif argv[i] == "--no-wait":
            print("--no-wait 只支持 --cmd-file 模式", file=sys.stderr)
            return 2
        else:
            out.append(argv[i])
            i += 1
    return muse_client.main(out)


if __name__ == "__main__":
    sys.exit(main())
