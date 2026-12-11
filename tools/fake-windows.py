#!/usr/bin/env python3
"""假 Windows 对端：用来在只有一台真机时验证「一条平板上跑两路」的行为。

它做的是真的 Windows 端会做的事（按 docs/PROTOCOL.md 逐字节）：
  1. 连上平板（平板 listen 在 5000）
  2. 收 Ready -> 发 Hello -> 收 HelloAck
  3. 发 StreamConfig / VideoParams / Status / SessionList / DisplayList
  4. 持续推 H.264 帧（Annex-B，直接来自 ffmpeg 产出的文件）

典型用法（验证 M2 两路互不干扰）：

    # 终端 1：假 Windows A，伪装成 1920x1080 的"书房主机"
    python tools/fake-windows.py --port 6001 --title "书房主机" --width 1920 --height 1080

    # 平板侧：adb forward tcp:6001 tcp:5001，然后手动连接 127.0.0.1:6001

    # 终端 2：假 Windows B，1280x720 的"办公机"
    python tools/fake-windows.py --port 6002 --title "办公机" --width 1280 --height 720

两路同时连上后，平板日志里应该能看出：
  * 两路各自 `收到 Hello[#1 ...]` / `收到 Hello[#2 ...]`
  * 两路各自的 `StreamConfig[#1 ...]` / `StreamConfig[#2 ...]`（分辨率不同）
  * 断开其中一路，另一路的帧率/分辨率/状态不受影响

⚠️ 为什么需要这个工具：真机只有一台平板，而 M2 的验收点恰恰是
   「两路状态各自独立、互不覆盖」——不造第二个对端根本测不出来。
"""
import argparse
import socket
import struct
import sys
import threading
import time

# 消息类型（与 Protocol.kt / Protocol.cs 一致）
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
SET_OPTIONS = 0x16
SESSION_LIST = 0x17
SELECT_SESSION = 0x18
STATUS = 0x19
SELECT_DISPLAY = 0x1E
DISPLAY_LIST = 0x1D
REQUEST_DISPLAY_LIST = 0x26
FILE_BEGIN = 0x1F
FILE_CHUNK = 0x20
FILE_END = 0x21
FILE_ACK = 0x22
FILE_LIST_REQ = 0x23
FILE_LIST_RESP = 0x24
FILE_GET_REQ = 0x25

STATUS_INPUT_UNAVAILABLE = 0x01
STATUS_NO_PICTURE = 0x02
STATUS_CTRL_ALT_DEL = 0x04
STATUS_CTRL_ALT_DEL_FAILED = 0x08
STATUS_SECURE_DESKTOP = 0x10

PROTOCOL_VERSION = 1


def build_frame(msg_type: int, payload: bytes) -> bytes:
    return struct.pack('<BI', msg_type, len(payload)) + payload


class FakeWindows:
    def __init__(self, args):
        self.args = args
        self.sock = None
        self.sent_frames = 0
        self.done = False
        self.got_stats = 0
        self.last_stats = (0, 0.0, 0)
        self.got_input = 0
        self.lock = threading.Lock()
        self.access_units = []
        self.listener = None

    # ---------------- 服务端模式（平板主动拨进来） ----------------

    def run_server(self):
        """监听端口，等平板**主动拨进来**。

        这是"平板端接入"那条路：平板当客户端，Windows 当服务端。
        用法：

            python tools/fake-windows.py --listen --port 6101 ...
            # 平板侧：adb reverse tcp:6101 tcp:6101，然后在抽屉里填 127.0.0.1:6101
        """
        self.access_units = split_annexb(load_h264(self.args.h264))
        print(f'[fake] 码流: {len(self.access_units)} 个访问单元', flush=True)

        srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        srv.bind((self.args.host, self.args.port))
        srv.listen(1)
        self.listener = srv
        print(f'[fake] 监听 {self.args.host}:{self.args.port}（等平板拨进来）', flush=True)

        srv.settimeout(30)
        try:
            conn, addr = srv.accept()
        except socket.timeout:
            print('[fake] 等待超时，没有人来连', flush=True)
            return
        conn.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        self.sock = conn
        print(f'[fake] 平板已拨入: {addr}', flush=True)

        # ⚠️ 协议是**平板先发 Ready、Windows 回 Hello**（两个方向都这样，
        #    见 docs/PROTOCOL.md）。所以这里**不要**主动发 Ready ——
        #    等着收平板的 Ready，收到后回 Hello 即可。
        #    （handle() 里的 READY 分支已经做了这件事。）

        t = threading.Thread(target=self.recv_loop, daemon=True)
        t.start()
        try:
            while not self.done:
                time.sleep(0.2)
        except KeyboardInterrupt:
            pass
        finally:
            try:
                self.sock.close()
            except OSError:
                pass
            print(f'[fake] 结束：推了 {self.sent_frames} 帧，'
                  f'收到 {self.got_stats} 条 Stats、{self.got_input} 个输入', flush=True)

    # ---------------- 发 ----------------

    def send(self, msg_type: int, payload: bytes = b''):
        with self.lock:
            if self.sock is None:
                return
            try:
                self.sock.sendall(build_frame(msg_type, payload))
            except OSError as e:
                print(f'[fake] 发送失败: {e}', flush=True)

    def send_hello(self):
        # version:u32, flags:u32（bit0 = 触摸回传已开）
        self.send(HELLO, struct.pack('<II', PROTOCOL_VERSION, 0x1))

    def send_stream_config(self):
        a = self.args
        title = a.title.encode('utf-8')
        payload = struct.pack('<III', a.width, a.height, a.fps)
        payload += struct.pack('<B', 1)             # sourceKind = Monitor
        payload += struct.pack('<ii', 0, 0)         # originX/Y
        payload += struct.pack('<II', a.width, a.height)  # regionW/H
        payload += struct.pack('<H', len(title)) + title
        payload += struct.pack('<i', a.display_index)     # 末尾 displayIndex
        self.send(STREAM_CONFIG, payload)
        self.send(VIDEO_PARAMS, struct.pack('<III', a.bitrate, a.fps, 2))

    def send_status(self):
        flags = 0
        if self.args.secure:
            flags |= STATUS_SECURE_DESKTOP
        if self.args.input_unavailable:
            flags |= STATUS_INPUT_UNAVAILABLE
        if self.args.no_picture:
            flags |= STATUS_NO_PICTURE
        self.send(STATUS, struct.pack('<I', flags))

    def send_session_list(self):
        # current:u32, count:u32, 每项 { id:u32, kind:u8, userLen:u16, user:utf8 }
        user = self.args.title.encode('utf-8')
        payload = struct.pack('<II', 2, 1)
        payload += struct.pack('<I', 2) + struct.pack('<B', 1)
        payload += struct.pack('<H', len(user)) + user
        self.send(SESSION_LIST, payload)

    def send_display_list(self):
        # 布局（与 Protocol.kt parseDisplayList 一致）：
        #   count:u32, 每项 { index:u32, left:i32, top:i32, width:u32, height:u32,
        #                    flags:u8(bit0=isPrimary), nameLen:u16, name:utf8 }
        name = b'\\\\.\\DISPLAY1'
        payload = struct.pack('<I', 1)
        payload += struct.pack('<I', self.args.display_index)
        payload += struct.pack('<ii', 0, 0)
        payload += struct.pack('<II', self.args.width, self.args.height)
        payload += struct.pack('<B', 1)
        payload += struct.pack('<H', len(name)) + name
        self.send(DISPLAY_LIST, payload)

    # ---------------- 收 ----------------

    def recv_loop(self):
        buf = b''
        self.sock.settimeout(None)
        while not self.done:
            try:
                data = self.sock.recv(65536)
            except OSError:
                break
            if not data:
                break
            buf += data
            while len(buf) >= 5:
                msg_type = buf[0]
                length = struct.unpack_from('<I', buf, 1)[0]
                if len(buf) < 5 + length:
                    break
                payload = buf[5:5 + length]
                buf = buf[5 + length:]
                self.handle(msg_type, payload)
        print('[fake] 接收循环结束', flush=True)
        self.done = True

    def handle(self, msg_type: int, payload: bytes):
        if msg_type == READY:
            # version:u32, nameLen:u16, name:utf8, screenW:u32, screenH:u32
            ver = struct.unpack_from('<I', payload, 0)[0]
            name_len = struct.unpack_from('<H', payload, 4)[0]
            name = payload[6:6 + name_len].decode('utf-8', 'replace')
            sw, sh = struct.unpack_from('<II', payload, 6 + name_len)
            print(f'[fake] 收到 Ready: v{ver} 设备={name} 屏幕={sw}x{sh}', flush=True)
            # Windows 端收到 Ready 后就发 Hello
            threading.Timer(0.1, self.send_hello).start()
        elif msg_type == HELLO:
            # 平板主动拨进来时，它先发 Hello（不是 Ready）
            ver = struct.unpack_from('<I', payload, 0)[0]
            flags = struct.unpack_from('<I', payload, 4)[0]
            print(f'[fake] 收到 Hello: v{ver} flags={flags}', flush=True)
            self.send(HELLO_ACK, struct.pack('<I', PROTOCOL_VERSION))
            self.send_stream_config()
            self.send_session_list()
            self.send_display_list()
            self.send_status()
            threading.Thread(target=self.stream_loop, daemon=True).start()
        elif msg_type == HELLO_ACK:
            print('[fake] 收到 HelloAck -> 开始推流', flush=True)
            self.send_stream_config()
            self.send_session_list()
            self.send_display_list()
            self.send_status()
            threading.Thread(target=self.stream_loop, daemon=True).start()
        elif msg_type == STATS:
            fps, decode_ms, pending = struct.unpack_from('<IfI', payload, 0)
            with self.lock:
                self.got_stats += 1
                self.last_stats = (fps, decode_ms, pending)
            if self.got_stats % 20 == 0:
                print(f'[fake] Stats x{self.got_stats}: fps={fps} '
                      f'decodeMs={decode_ms:.1f} pending={pending}', flush=True)
        elif msg_type == INPUT:
            kind = payload[0]
            x, y, p = struct.unpack_from('<fff', payload, 1)
            with self.lock:
                self.got_input += 1
                n = self.got_input
            if n % 10 == 1:
                print(f'[fake] 收到输入 #{n}: kind={kind} x={x:.3f} y={y:.3f}', flush=True)
        elif msg_type == PING:
            ping_id = struct.unpack_from('<I', payload, 0)[0] if len(payload) >= 4 else 0
            self.send(PONG, struct.pack('<I', ping_id))
        elif msg_type == BYE:
            print('[fake] 收到 Bye（对端主动断开）', flush=True)
            self.done = True
        elif msg_type == SET_OPTIONS:
            flags = struct.unpack_from('<I', payload, 0)[0]
            print(f'[fake] 收到 SetOptions flags=0x{flags:x}', flush=True)
        elif msg_type == SELECT_SESSION:
            sid = struct.unpack_from('<I', payload, 0)[0]
            print(f'[fake] 收到 SelectSession: {sid}（这里不真的切会话）', flush=True)
        elif msg_type == SELECT_DISPLAY:
            idx = struct.unpack_from('<i', payload, 0)[0]
            print(f'[fake] 收到 SelectDisplay: {idx} -> 回一条新的 StreamConfig', flush=True)
            self.send_stream_config()
            self.send_display_list()
        elif msg_type == REQUEST_DISPLAY_LIST:
            print('[fake] 收到 RequestDisplayList（扫描）', flush=True)
            self.send_display_list()
        elif msg_type == FILE_LIST_REQ:
            # reqIdLen:u16, reqId:utf8, relPathLen:u16, relPath:utf8
            req_id_len = struct.unpack_from('<H', payload, 0)[0]
            req_id = payload[2:2 + req_id_len].decode('utf-8', 'replace')
            print(f'[fake] 收到 FileListReq reqId={req_id}', flush=True)
        else:
            print(f'[fake] 收到消息 0x{msg_type:02X} len={len(payload)}（未处理）', flush=True)

    # ---------------- 推流 ----------------

    def stream_loop(self):
        """按 fps 把 Annex-B 访问单元一帧一帧推出去。"""
        if not self.access_units:
            print('[fake] 没有码流可推（--h264 没给或解析失败）', flush=True)
            return
        interval = 1.0 / max(1, self.args.fps)
        i = 0
        n = len(self.access_units)
        while not self.done:
            au = self.access_units[i % n]
            self.send(VIDEO_FRAME, au)
            with self.lock:
                self.sent_frames += 1
                sent = self.sent_frames
            if sent % 150 == 0:
                print(f'[fake] 已推 {sent} 帧', flush=True)
            i += 1
            time.sleep(interval)

    # ---------------- 连接 ----------------

    def run(self):
        self.access_units = split_annexb(load_h264(self.args.h264))
        print(f'[fake] 码流: {len(self.access_units)} 个访问单元', flush=True)

        self.sock = socket.create_connection((self.args.host, self.args.port), timeout=10)
        self.sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        print(f'[fake] 已连接 {self.args.host}:{self.args.port}'
              f'（伪装成「{self.args.title}」{self.args.width}x{self.args.height}）', flush=True)

        t = threading.Thread(target=self.recv_loop, daemon=True)
        t.start()
        try:
            while not self.done:
                time.sleep(0.2)
        except KeyboardInterrupt:
            pass
        finally:
            try:
                self.sock.close()
            except OSError:
                pass
            print(f'[fake] 结束：推了 {self.sent_frames} 帧，'
                  f'收到 {self.got_stats} 条 Stats、{self.got_input} 个输入', flush=True)


def load_h264(path: str) -> bytes:
    with open(path, 'rb') as f:
        return f.read()


def split_annexb(data: bytes):
    """按 00 00 01 / 00 00 00 01 切访问单元（以 AUD(9) 或 SPS(7) 开界）。

    简化处理：以「SPS 或 AUD」作为一帧的开头，其余 NAL 归到当前帧。
    ffmpeg 的 `-x264-params aud=1` 会在每帧前插入 AUD，这里就靠它分帧。
    """
    # 先找出所有 (start, type)
    nals = []
    i = 0
    n = len(data)
    while i < n - 3:
        if data[i] == 0 and data[i + 1] == 0 and data[i + 2] == 1:
            start = i + 3
        elif i < n - 4 and data[i] == 0 and data[i + 1] == 0 and data[i + 2] == 0 and data[i + 3] == 1:
            start = i + 4
        else:
            i += 1
            continue
        if start < n:
            nal_type = data[start] & 0x1F
            nals.append((i, nal_type))
        i = start
    if not nals:
        return []

    # 以 AUD(9) 开界；没有 AUD 就以 SPS(7)/PPS(8) 之后的第一帧开界
    units = []
    cur_start = nals[0][0]
    for idx in range(1, len(nals)):
        start, nal_type = nals[idx]
        if nal_type == 9:  # AUD = 新一帧
            units.append(data[cur_start:start])
            cur_start = start
    units.append(data[cur_start:])
    return [u for u in units if len(u) > 0]


def main() -> int:
    ap = argparse.ArgumentParser(description='假 Windows 对端（验证平板多实例）')
    ap.add_argument('--host', default='127.0.0.1', help='平板地址（通常是 adb forward 的 127.0.0.1）')
    ap.add_argument('--port', type=int, default=6001, help='平板端口（adb forward 之后的本地端口）')
    ap.add_argument('--title', default='书房主机', help='伪装成哪台电脑（显示在平板上）')
    ap.add_argument('--width', type=int, default=1920)
    ap.add_argument('--height', type=int, default=1080)
    ap.add_argument('--fps', type=int, default=30)
    ap.add_argument('--bitrate', type=int, default=6_000_000)
    ap.add_argument('--display-index', type=int, default=0)
    ap.add_argument('--h264', default='test.h264', help='Annex-B 码流文件')
    ap.add_argument('--listen', action='store_true',
                    help='服务端模式：监听端口等平板主动拨进来（验证"平板端接入"）')
    ap.add_argument('--secure', action='store_true', help='上报"停在登录界面"')
    ap.add_argument('--input-unavailable', action='store_true', help='上报"无法注入输入"')
    ap.add_argument('--no-picture', action='store_true', help='上报"采集不到画面"')
    args = ap.parse_args()

    fake = FakeWindows(args)
    if args.listen:
        fake.run_server()
    else:
        fake.run()
    return 0


if __name__ == '__main__':
    sys.exit(main())
