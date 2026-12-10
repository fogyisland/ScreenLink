#!/usr/bin/env python3
"""
对平板端发一个**畸形帧**，验证它不会把接收线程打死。

背景（2026-12-10 审计发现）：
  parseSessionList / parseDisplayList 以前直接 `ArrayList(count)`，
  count 是对端直给的 u32 → 0x7FFFFFFF 直接 OutOfMemoryError。
  而 OOM 是 Error 不是 Exception → `catch (e: Exception)` 抓不到
  → 异常穿透 accept 线程 → **投屏功能永久失效**。

现在协议层限幅了 count，acceptLoop 也改成了 catch (Throwable)。
这个脚本做端到端验证：
  ① 发畸形帧 → 平板**不能**崩、接收线程**不能**死；
  ② 紧接着发一个正常的 Hello → 平板应当**还能正常握手**（证明线程活着）。

用法: python tools\\malformed-frame-test.py [平板IP]
"""
import socket
import struct
import sys
import time

PORT = 5000

# ⚠️ Windows 控制台默认 GBK 编码，打不出 emoji / 中文 → 全部用 ASCII
OK = "[OK]"
BAD = "[FAIL]"


def build_frame(msg_type: int, payload: bytes) -> bytes:
    return struct.pack("<BI", msg_type, len(payload)) + payload


def hello_frame() -> bytes:
    # HELLO: version:u32 + flags:u32
    return build_frame(0x10, struct.pack("<II", 1, 0))


def session_list_huge_count() -> bytes:
    """SESSION_LIST: current:u32 + count:u32（count = 0x7FFFFFFF）"""
    return build_frame(0x22, struct.pack("<II", 1, 0x7FFFFFFF))


def display_list_huge_count() -> bytes:
    """DISPLAY_LIST: count:u32（count = 0x7FFFFFFF）"""
    return build_frame(0x1D, struct.pack("<I", 0x7FFFFFFF))


def main() -> int:
    host = sys.argv[1] if len(sys.argv) > 1 else "192.168.31.103"
    print(f"target: {host}:{PORT}")

    try:
        sock = socket.create_connection((host, PORT), timeout=10)
    except OSError as e:
        print(f"{BAD} cannot connect: {e}")
        print("   (make sure ScreenLink is running on the tablet and network mode is on)")
        return 1

    print(f"{OK} connected")

    # ① 先正常握手，让平板进入已握手状态
    sock.sendall(hello_frame())
    time.sleep(1.0)

    # ② 发畸形帧（会话列表 + 显示器列表，都是超大 count）
    print("-> sending malformed frames (count = 0x7FFFFFFF)...")
    sock.sendall(session_list_huge_count())
    time.sleep(0.5)
    sock.sendall(display_list_huge_count())
    time.sleep(1.0)

    # ③ 读一下：平板应该还活着（可能回点什么，也可能不回）
    sock.settimeout(3.0)
    try:
        data = sock.recv(4096)
        print(f"  got {len(data)} bytes (peer still alive)")
    except socket.timeout:
        print("  no data (expected: malformed frame was dropped)")
    except OSError as e:
        print(f"  socket error: {e}")

    # ④ 关键验证：再连一次，看平板**还接不接受连接**
    #    （如果 accept 线程死了，这里就会连不上 / 超时）
    print("-> reconnecting to verify the accept thread is still alive...")
    try:
        sock2 = socket.create_connection((host, PORT), timeout=10)
        sock2.sendall(hello_frame())
        time.sleep(1.0)
        sock2.settimeout(3.0)
        try:
            data = sock2.recv(4096)
            print(f"  {OK} second connection OK, got {len(data)} bytes")
            print("  -> accept thread is ALIVE, malformed frame did not kill it")
            sock2.close()
            sock.close()
            return 0
        except socket.timeout:
            print(f"  {OK} second connection OK (no reply, but socket alive = thread alive)")
            sock2.close()
            sock.close()
            return 0
    except OSError as e:
        print(f"  {BAD} second connection failed: {e}")
        print("  -> the accept thread may have been KILLED by the malformed frame")
        return 1


if __name__ == "__main__":
    sys.exit(main())
