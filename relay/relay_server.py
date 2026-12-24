#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
RemoteFlow 中继服务器（relay_server.py）

作用：
  1. 被控端连上来 register，中继分配一个 6 位连接码；
  2. 控制端凭连接码 connect，中继把两个 TCP 连接配对；
  3. 配对成功后只做原始字节双向透传，不解析画面，也不保存任何数据。

依赖：仅 Python 3.8+ 标准库。
运行：
  python relay_server.py                  # 监听 0.0.0.0:9800
  python relay_server.py --port 9800
  python relay_server.py --host 127.0.0.1 --port 9800   # 只允许本机测试
"""

import argparse
import asyncio
import json
import secrets
import socket
import sys
import time
from collections import defaultdict, deque

MAX_HANDSHAKE_LINE = 4096          # 握手 JSON 行最大长度
HANDSHAKE_TIMEOUT = 10.0           # 握手超时（秒）
RATE_LIMIT_WINDOW = 60.0           # 连接尝试限速窗口（秒）
RATE_LIMIT_MAX = 60                # 每 IP 每窗口最多连接次数
BUFFER_SIZE = 65536


def now_str():
    return time.strftime("%Y-%m-%d %H:%M:%S")


def log(msg):
    print(f"[{now_str()}] {msg}", flush=True)


class HostConn:
    __slots__ = ("code", "reader", "writer", "peer", "viewer", "viewer_peer", "closed")

    def __init__(self, code, reader, writer, peer):
        self.code = code
        self.reader = reader
        self.writer = writer
        self.peer = peer
        self.viewer = None
        self.viewer_peer = None
        self.closed = False


class RelayServer:
    def __init__(self, host, port, verbose=False):
        self.host = host
        self.port = port
        self.verbose = verbose
        self.hosts = {}                       # code -> HostConn
        self.attempts = defaultdict(deque)    # ip -> deque[timestamp]

    # ---------- 工具 ----------
    def _rate_limited(self, ip):
        q = self.attempts[ip]
        t = time.monotonic()
        while q and t - q[0] > RATE_LIMIT_WINDOW:
            q.popleft()
        if len(q) >= RATE_LIMIT_MAX:
            return True
        q.append(t)
        return False

    def _new_code(self):
        for _ in range(200):
            code = str(100000 + secrets.randbelow(900000))
            if code not in self.hosts:
                return code
        raise RuntimeError("连接码空间耗尽")

    @staticmethod
    async def _send_line(writer, obj):
        data = (json.dumps(obj, ensure_ascii=False) + "\n").encode("utf-8")
        writer.write(data)
        await writer.drain()

    @staticmethod
    async def _close(writer):
        try:
            writer.close()
            await writer.wait_closed()
        except Exception:
            pass

    # ---------- 连接处理 ----------
    async def handle(self, reader, writer):
        peer = writer.get_extra_info("peername")
        ip = peer[0] if peer else "?"
        sock = writer.get_extra_info("socket")
        if sock is not None:
            try:
                sock.setsockopt(socket.SOL_SOCKET, socket.SO_KEEPALIVE, 1)
            except OSError:
                pass

        try:
            if self._rate_limited(ip):
                await self._send_line(writer, {"type": "error", "message": "连接过于频繁，请稍后再试"})
                return

            try:
                line = await asyncio.wait_for(reader.readline(), HANDSHAKE_TIMEOUT)
            except asyncio.TimeoutError:
                return
            if not line or len(line) > MAX_HANDSHAKE_LINE or not line.endswith(b"\n"):
                return

            try:
                msg = json.loads(line.decode("utf-8", errors="strict").strip())
            except Exception:
                await self._send_line(writer, {"type": "error", "message": "握手格式错误"})
                return

            mtype = msg.get("type")
            if mtype == "register":
                await self._handle_host(reader, writer, peer, ip)
            elif mtype == "connect":
                await self._handle_viewer(reader, writer, peer, ip, str(msg.get("code", "")).strip())
            else:
                await self._send_line(writer, {"type": "error", "message": "未知握手类型"})
        except (ConnectionError, asyncio.IncompleteReadError, OSError):
            pass
        except Exception as exc:  # 防御：单连接异常不影响服务器
            log(f"连接处理异常 {ip}: {exc!r}")
        finally:
            await self._close(writer)

    async def _handle_host(self, reader, writer, peer, ip):
        code = self._new_code()
        host = HostConn(code, reader, writer, peer)
        self.hosts[code] = host
        try:
            await self._send_line(writer, {"type": "registered", "code": code})
        except Exception:
            self.hosts.pop(code, None)
            return
        log(f"被控端上线：连接码 {code}  来自 {ip}:{peer[1] if peer else 0}  当前在线 {len(self.hosts)}")

        try:
            # 没有控制端时，丢弃被控端偶尔发来的数据（如心跳），保持连接
            while True:
                data = await reader.read(BUFFER_SIZE)
                if not data:
                    break
                viewer = host.viewer
                if viewer is not None and not viewer.is_closing():
                    try:
                        viewer.write(data)
                        await viewer.drain()
                    except Exception:
                        # 控制端已失效：清掉配对，等下一个控制端
                        host.viewer = None
                        host.viewer_peer = None
                        await self._close(viewer)
        finally:
            host.closed = True
            self.hosts.pop(code, None)
            viewer = host.viewer
            host.viewer = None
            if viewer is not None:
                await self._close(viewer)
            log(f"被控端下线：连接码 {code}  当前在线 {len(self.hosts)}")

    async def _handle_viewer(self, reader, writer, peer, ip, code):
        host = self.hosts.get(code)
        if host is None or host.closed:
            await self._send_line(writer, {"type": "error", "message": "连接码不存在或设备已离线"})
            log(f"控制端 {ip} 连接失败：连接码 {code} 不存在")
            return
        if host.viewer is not None and not host.viewer.is_closing():
            await self._send_line(writer, {"type": "error", "message": "该设备已有控制端正在连接"})
            log(f"控制端 {ip} 连接失败：{code} 忙")
            return

        # 必须先发完 connected 再挂到 host 上，保证字节顺序
        await self._send_line(writer, {"type": "connected"})
        host.viewer = writer
        host.viewer_peer = peer
        log(f"控制端 {ip} 已配对连接码 {code}")

        try:
            while True:
                data = await reader.read(BUFFER_SIZE)
                if not data:
                    break
                if host.closed or host.writer.is_closing():
                    break
                try:
                    host.writer.write(data)
                    await host.writer.drain()
                except Exception:
                    break
        finally:
            if host.viewer is writer:
                host.viewer = None
                host.viewer_peer = None
            log(f"控制端 {ip} 断开连接码 {code}")

    async def serve(self):
        server = await asyncio.start_server(self.handle, self.host, self.port, reuse_address=True)
        addrs = ", ".join(str(s.getsockname()) for s in server.sockets or [])
        log(f"RemoteFlow Relay 已启动，监听 {addrs}")
        async with server:
            await server.serve_forever()


def main():
    parser = argparse.ArgumentParser(description="RemoteFlow 中继服务器")
    parser.add_argument("--host", default="0.0.0.0", help="监听地址（默认 0.0.0.0）")
    parser.add_argument("--port", type=int, default=9800, help="监听端口（默认 9800）")
    args = parser.parse_args()

    relay = RelayServer(args.host, args.port)
    try:
        asyncio.run(relay.serve())
    except KeyboardInterrupt:
        log("收到中断，退出")
    except OSError as exc:
        log(f"启动失败：{exc}")
        sys.exit(1)


if __name__ == "__main__":
    main()