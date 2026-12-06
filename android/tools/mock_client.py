#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
ScreenLink 协议自检脚本（模拟 Windows 端客户端）

用途：在 Windows 端还没写好之前，先验证平板端的 TCP 服务端 + 协议握手是否正常。

用法：
    # 1) 建立 USB 隧道（Windows 上执行）
    adb forward tcp:5000 tcp:5000
    # 2) 运行本脚本
    python mock_client.py --host 127.0.0.1 --port 5000

说明：
    - 会完整走一遍握手：Hello -> HelloAck / Ready -> StreamConfig -> VideoParams -> Ping -> Pong
    - 会打印服务端发来的所有消息（Ready / HelloAck / Stats / Pong / Input）
    - VideoFrame 里带的是一个"合成"的 Annex-B 访问单元（SPS/PPS/IDR 的 NAL 头是构造出来的，
      不是真正可解码的码流），因此平板端解码器会报解码错误，这属于预期；
      真实码流必须由 Windows 端的 Media Foundation 编码器产生。
"""

import argparse
import socket
import struct
import sys
import time

# ---------------- 消息类型 ----------------
HELLO = 0x01
STREAM_CONFIG = 0x02
VIDEO_FRAME = 0x03
VIDEO_PARAMS = 0x04
PING = 0x05
BYE = 0x06
READY = 0x11
INPUT = 0x12
PONG = 0x13
STATS = 0x14
HELLO_ACK = 0x15

NAMES = {
    HELLO: "Hello", STREAM_CONFIG: "StreamConfig", VIDEO_FRAME: "VideoFrame",
    VIDEO_PARAMS: "VideoParams", PING: "Ping", BYE: "Bye", READY: "Ready",
    INPUT: "Input", PONG: "Pong", STATS: "Stats", HELLO_ACK: "HelloAck",
}


def build_frame(msg_type: int, payload: bytes = b"") -> bytes:
    """type(1) + length(u32 LE) + payload"""
    return struct.pack("<BI", msg_type, len(payload)) + payload


def read_exact(sock: socket.socket, n: int):
    buf = b""
    while len(buf) < n:
        chunk = sock.recv(n - len(buf))
        if not chunk:
            return None
        buf += chunk
    return buf


def read_frame(sock: socket.socket):
    header = read_exact(sock, 5)
    if header is None:
        return None
    msg_type = header[0]
    length = struct.unpack("<I", header[1:5])[0]
    payload = read_exact(sock, length) if length else b""
    if payload is None:
        return None
    return msg_type, payload


def parse_payload(msg_type: int, payload: bytes) -> str:
    """把 payload 解成可读文本，方便排查协议问题"""
    try:
        if msg_type == HELLO_ACK:
            return "version=%d" % struct.unpack("<I", payload[:4])[0]
        if msg_type == READY:
            version = struct.unpack("<I", payload[:4])[0]
            name_len = struct.unpack("<H", payload[4:6])[0]
            name = payload[6:6 + name_len].decode("utf-8", "replace")
            return "version=%d name=%s" % (version, name)
        if msg_type == PONG:
            return "id=%d" % struct.unpack("<I", payload[:4])[0]
        if msg_type == STATS:
            fps, decode_ms = struct.unpack("<If", payload[:8])
            return "fps=%d decodeMs=%.2f" % (fps, decode_ms)
        if msg_type == INPUT:
            kind, x, y, pressure = struct.unpack("<Bfff", payload[:13])
            kinds = {0: "Down", 1: "Move", 2: "Up", 3: "Cancel", 4: "Scroll"}
            return "kind=%s x=%.4f y=%.4f pressure=%.2f" % (
                kinds.get(kind, kind), x, y, pressure)
    except Exception as exc:  # pragma: no cover - 仅用于调试
        return "解析失败: %s" % exc
    return ""


def make_stream_config(width, height, fps, title):
    title_bytes = title.encode("utf-8")
    return struct.pack("<IIIBiiIIH", width, height, fps, 0, 0, 0, width, height,
                       len(title_bytes)) + title_bytes


def make_video_params(bitrate, fps, gop):
    return struct.pack("<III", bitrate, fps, gop)


def make_synthetic_access_unit():
    """构造一个 Annex-B 访问单元（NAL 头合法，但内容不是可解码码流）"""
    sc = b"\x00\x00\x00\x01"
    sps = bytes([0x67, 0x42, 0x00, 0x1E, 0xED, 0x01, 0x40, 0x7B, 0x40])
    pps = bytes([0x68, 0xCE, 0x3C, 0x80])
    idr = bytes([0x65, 0x88, 0x84, 0x00, 0x10, 0x00, 0x00, 0x03])
    return sc + sps + sc + pps + sc + idr


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=5000)
    parser.add_argument("--width", type=int, default=1280)
    parser.add_argument("--height", type=int, default=720)
    parser.add_argument("--fps", type=int, default=30)
    parser.add_argument("--seconds", type=float, default=10.0,
                        help="保持连接并接收消息的时长")
    args = parser.parse_args()

    print("连接 %s:%d ..." % (args.host, args.port))
    sock = socket.create_connection((args.host, args.port), timeout=5)
    sock.settimeout(1.0)
    print("已连接\n")

    # Hello: version=1, flags=1 (bit0 = 需要触摸回传)
    sock.sendall(build_frame(HELLO, struct.pack("<II", 1, 1)))
    print("-> Hello(version=1, flags=1)")

    time.sleep(0.2)
    # StreamConfig
    sock.sendall(build_frame(
        STREAM_CONFIG,
        make_stream_config(args.width, args.height, args.fps, "Mock 桌面")))
    print("-> StreamConfig(%dx%d@%d)" % (args.width, args.height, args.fps))

    # VideoParams
    sock.sendall(build_frame(VIDEO_PARAMS, make_video_params(8_000_000, args.fps, 2)))
    print("-> VideoParams(bitrate=8Mbps, fps=%d, gop=2s)" % args.fps)

    time.sleep(0.3)
    # VideoFrame（合成码流，仅用于验证协议链路）
    for i in range(3):
        sock.sendall(build_frame(VIDEO_FRAME, make_synthetic_access_unit()))
        time.sleep(0.05)
    print("-> VideoFrame x3 (合成码流)")

    # Ping
    sock.sendall(build_frame(PING, struct.pack("<I", 12345)))
    print("-> Ping(id=12345)\n")

    deadline = time.time() + args.seconds
    while time.time() < deadline:
        try:
            frame = read_frame(sock)
        except socket.timeout:
            continue
        except OSError as exc:
            print("连接异常: %s" % exc)
            break
        if frame is None:
            print("服务端关闭了连接")
            break
        msg_type, payload = frame
        print("<- %-12s %s" % (NAMES.get(msg_type, hex(msg_type)),
                               parse_payload(msg_type, payload)))

    # Bye：正常断开
    sock.sendall(build_frame(BYE))
    sock.close()
    print("\n已发送 Bye 并断开")


if __name__ == "__main__":
    sys.exit(main())
