#!/usr/bin/env python3
"""
模拟跨网段：在**非 5000 端口**上开一个 TCP 中继，转发到平板真实的 5000。

用途：验证「地址允许写成 host:port」这条 —— 以前端口写死 5000，
用户把端口转发到 6000 时怎么填都连不上。

用法: python tools\\port-forward-test.py <平板IP> [中继端口]

中继起来之后，把 screenlink.json 里的 WifiHost 改成 `127.0.0.1:<中继端口>`，
重启服务，观察 Agent 日志里是否出现「已连接平板端」。
"""
import socket
import sys
import threading

TABLET_PORT = 5000


def relay(client: socket.socket, upstream_host: str, upstream_port: int) -> None:
    try:
        upstream = socket.create_connection((upstream_host, upstream_port), timeout=10)
    except OSError as e:
        print(f"[relay] upstream connect failed: {e}", flush=True)
        client.close()
        return

    def pump(src: socket.socket, dst: socket.socket) -> None:
        try:
            while True:
                data = src.recv(65536)
                if not data:
                    break
                dst.sendall(data)
        except OSError:
            pass
        finally:
            try:
                dst.shutdown(socket.SHUT_WR)
            except OSError:
                pass

    t = threading.Thread(target=pump, args=(client, upstream), daemon=True)
    t.start()
    pump(upstream, client)
    t.join(timeout=5)
    for s in (client, upstream):
        try:
            s.close()
        except OSError:
            pass


def main() -> int:
    if len(sys.argv) < 2:
        print("usage: port-forward-test.py <tablet-ip> [relay-port]")
        return 2

    host = sys.argv[1]
    relay_port = int(sys.argv[2]) if len(sys.argv) > 2 else 6000

    srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    srv.bind(("127.0.0.1", relay_port))
    srv.listen(8)
    print(f"[relay] listening 127.0.0.1:{relay_port} -> {host}:{TABLET_PORT}", flush=True)

    try:
        while True:
            client, addr = srv.accept()
            print(f"[relay] connection from {addr}", flush=True)
            threading.Thread(
                target=relay, args=(client, host, TABLET_PORT), daemon=True
            ).start()
    except KeyboardInterrupt:
        print("[relay] stopped", flush=True)
    finally:
        srv.close()
    return 0


if __name__ == "__main__":
    sys.exit(main())
