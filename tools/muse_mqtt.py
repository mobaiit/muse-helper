#!/usr/bin/env python3
"""Muse小助手 v2 MQTT 通道客户端（muse_client.py 的薄封装，锁死 MQTT）。

用法：
  muse_mqtt.py --card card.json status
  muse_mqtt.py --batch-file batch.txt        # 已配对过可不带连接卡
  muse_mqtt.py --online                      # 等价于发 status 查在不在线

v2 不再用旧 muse-helper-mqtt.json 里的共享 key：先在小助手复制连接卡，
带配对码配对一次，令牌存到 ~/.muse-helper-token.json，之后直接发指令。
协议细节（v2 加密帧、令牌派生密钥、topic 规则）见 muse_client.py 头部
注释和 AGENT.md。本脚本必须和 muse_client.py 放在同一目录。

依赖：MQTT 通道需要系统装有 openssl（做 AES 加密），缺失时明确报错。
"""
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import muse_client


def main(argv=None) -> int:
    argv = list(sys.argv[1:] if argv is None else argv)
    if "--config" in argv:
        print("v2 已停用旧共享 key 配置（--config muse-helper-mqtt.json）。\n"
              "请在小助手里复制连接卡，改用：muse_mqtt.py --card card.json status",
              file=sys.stderr)
        return 2
    if "--online" in argv:
        argv.remove("--online")
        if not any(not a.startswith("-") for a in argv):
            argv.append("status")
    return muse_client.main(["--channel", "mqtt"] + argv)


if __name__ == "__main__":
    sys.exit(main())
