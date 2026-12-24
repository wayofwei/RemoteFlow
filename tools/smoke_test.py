#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
RemoteFlow 端到端冒烟测试（Windows 被控端 + 中继 + 协议 v2 控制端模拟）

测试内容：
  1. 启动中继服务器和 dist\\RemoteFlow.exe（本机被控端自动上线）
  2. 中继模式（协议 v2：挑战应答握手，密码不上线；AES-256-GCM 端到端加密）：
     错误密码被拒 → 正确密码通过并校验被控端回执暗号 → 解密收到合法 JPEG 画面 → PING/PONG
  3. 同一连接码第二个控制端被拒绝（忙）
  4. 控制端断开后重新连接（同连接码、无需换码）
  5. 局域网直连模式（127.0.0.1:9900）：鉴权 + 收画面
  6. 全程只发送一次无害的 F24 按键事件，不点击鼠标，不干扰桌面

依赖：Pillow（JPEG 解码校验）、cryptography（AES-GCM）
  pip install pillow cryptography

用法：
  python tools\\smoke_test.py
  python tools\\smoke_test.py --exe dist\\RemoteFlow.exe --port 9800
"""

import argparse
import base64
import hashlib
import hmac
import io
import json
import os
import re
import socket
import struct
import subprocess
import sys
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

try:
    from cryptography.hazmat.primitives.ciphers.aead import AESGCM
except ImportError:  # pragma: no cover
    print("缺少依赖 cryptography：请先执行  pip install cryptography")
    sys.exit(2)

AUTH = 0x01
AUTH_RESULT = 0x02
CHALLENGE = 0x03
VIDEO_FRAME = 0x10
KEY_EVENT = 0x23
PING = 0x40
PONG = 0x41

PBKDF2_ITERATIONS = 120_000
NONCE_SIZE = 12          # AES-GCM 随机数长度
MAX_AUTH_FAILURES = 5    # 与被控端一致

results = []


def check(name, ok, detail=""):
    results.append((name, bool(ok), detail))
    mark = "PASS" if ok else "FAIL"
    print(f"[{mark}] {name}" + (f" — {detail}" if detail else ""), flush=True)


# ================= 帧收发 =================
def send_frame(sock, ftype, payload=b""):
    sock.sendall(struct.pack(">BI", ftype, len(payload)) + payload)


def recv_exact(sock, n):
    buf = bytearray()
    while len(buf) < n:
        chunk = sock.recv(n - len(buf))
        if not chunk:
            raise EOFError("socket closed")
        buf.extend(chunk)
    return bytes(buf)


def recv_frame(sock):
    ftype = recv_exact(sock, 1)[0]
    (length,) = struct.unpack(">I", recv_exact(sock, 4))
    payload = recv_exact(sock, length) if length else b""
    return ftype, payload


def read_line(sock, timeout=6.0):
    sock.settimeout(timeout)
    buf = bytearray()
    while True:
        b = sock.recv(1)
        if not b:
            break
        if b == b"\n":
            break
        buf.extend(b)
    return buf.decode("utf-8", errors="replace")


def connect_relay(port, code):
    s = socket.create_connection(("127.0.0.1", port), timeout=6)
    s.sendall((json.dumps({"type": "connect", "code": code}) + "\n").encode("utf-8"))
    line = read_line(s)
    return s, json.loads(line)


# ================= 协议 v2 加密（与 Windows Crypto.cs / Android Crypto.kt 逐字节一致） =================
def b64e(b: bytes) -> str:
    return base64.b64encode(b).decode("ascii")


def b64d(s: str) -> bytes:
    if not s:
        return b""
    try:
        return base64.b64decode(s)
    except Exception:
        return b""


def derive_master(password: str, salt: bytes) -> bytes:
    return hashlib.pbkdf2_hmac("sha256", password.encode("utf-8"), salt, PBKDF2_ITERATIONS, 32)


def proof(master: bytes, label: str, viewer_nonce: bytes, host_nonce: bytes) -> bytes:
    data = b"RF2-" + label.encode("ascii") + b"|" + viewer_nonce + b"|" + host_nonce
    return hmac.new(master, data, hashlib.sha256).digest()


def derive_session_keys(master: bytes):
    c2h = hmac.new(master, b"RF2-c2h", hashlib.sha256).digest()   # 控制端 → 被控端
    h2c = hmac.new(master, b"RF2-h2c", hashlib.sha256).digest()   # 被控端 → 控制端
    return c2h, h2c


def seal(key: bytes, ftype: int, plaintext: bytes) -> bytes:
    """AES-256-GCM 加密：nonce(12) || 密文 || 标签(16)，AAD = 帧类型字节。"""
    nonce = os.urandom(NONCE_SIZE)
    return nonce + AESGCM(key).encrypt(nonce, plaintext, bytes([ftype]))


def open_frame(key: bytes, ftype: int, envelope: bytes) -> bytes:
    if len(envelope) < NONCE_SIZE + 16:
        raise ValueError("密文帧过短")
    return AESGCM(key).decrypt(envelope[:NONCE_SIZE], envelope[NONCE_SIZE:], bytes([ftype]))


def send_enc(sess, ftype, payload=b""):
    send_frame(sess["sock"], ftype, seal(sess["send_key"], ftype, payload))


def handshake(sock, password):
    """
    协议 v2 挑战应答握手：
      AUTH{v:2, nonce} → CHALLENGE{salt, nonce} → AUTH{v:2, proof} → AUTH_RESULT{ok, …, proof}
    返回 (AUTH_RESULT 字典, 会话字典或 None)。会话字典含 send_key / recv_key / sock。
    """
    viewer_nonce = os.urandom(16)
    sock.settimeout(8)
    send_frame(sock, AUTH, json.dumps({"v": 2, "nonce": b64e(viewer_nonce)}).encode("utf-8"))

    salt = b""
    host_nonce = b""
    while True:
        ftype, payload = recv_frame(sock)
        if ftype == AUTH_RESULT:
            # 被控端直接拒绝了 hello（如协议错误）
            return json.loads(payload.decode("utf-8")), None
        if ftype == CHALLENGE:
            j = json.loads(payload.decode("utf-8"))
            salt = b64d(j.get("salt", ""))
            host_nonce = b64d(j.get("nonce", ""))
            break

    master = derive_master(password, salt)
    vproof = proof(master, "viewer", viewer_nonce, host_nonce)
    send_frame(sock, AUTH, json.dumps({"v": 2, "proof": b64e(vproof)}).encode("utf-8"))

    while True:
        ftype, payload = recv_frame(sock)
        if ftype != AUTH_RESULT:
            continue
        res = json.loads(payload.decode("utf-8"))
        if not res.get("ok"):
            return res, None
        expected = proof(master, "host", viewer_nonce, host_nonce)
        if not hmac.compare_digest(expected, b64d(res.get("proof", ""))):
            res["hostProofValid"] = False
            return res, None
        res["hostProofValid"] = True
        c2h, h2c = derive_session_keys(master)
        return res, {"sock": sock, "send_key": c2h, "recv_key": h2c}


def collect_video(sess, seconds=2.6):
    """解密并收集视频帧，返回 (帧数, 首帧宽, 首帧高, 首帧字节, 是否全部为合法 JPEG 且解密校验通过)。"""
    sock = sess["sock"]
    frames = 0
    w = h = 0
    first = b""
    valid = True
    deadline = time.time() + seconds
    sock.settimeout(0.5)
    while time.time() < deadline:
        try:
            ftype, envelope = recv_frame(sock)
        except socket.timeout:
            continue
        try:
            payload = open_frame(sess["recv_key"], ftype, envelope)
        except Exception:
            valid = False
            continue
        if ftype != VIDEO_FRAME:
            continue
        frames += 1
        if len(payload) < 10:
            valid = False
            continue
        fw, fh = struct.unpack(">II", payload[:8])
        codec = payload[8]
        data = payload[9:]
        if frames == 1:
            w, h, first = fw, fh, data
        if codec != 1 or not (data[:2] == b"\xff\xd8" and data[-2:] == b"\xff\xd9"):
            valid = False
    return frames, w, h, first, valid


def ping_rtt(sess):
    t0 = time.time()
    sock = sess["sock"]
    send_enc(sess, PING, struct.pack(">q", int(time.time() * 1000)))
    sock.settimeout(6)
    while True:
        ftype, envelope = recv_frame(sock)
        payload = open_frame(sess["recv_key"], ftype, envelope)
        if ftype == PONG:
            return (time.time() - t0) * 1000.0


def wait_port(port, timeout=10.0):
    deadline = time.time() + timeout
    while time.time() < deadline:
        try:
            with socket.create_connection(("127.0.0.1", port), timeout=0.5):
                return True
        except OSError:
            time.sleep(0.2)
    return False


def write_test_config(password, relay_port):
    appdata = os.environ.get("APPDATA", "")
    cfg_dir = os.path.join(appdata, "RemoteFlow")
    cfg_path = os.path.join(cfg_dir, "config.ini")
    backup = None
    if os.path.exists(cfg_path):
        with open(cfg_path, "rb") as f:
            backup = f.read()
    os.makedirs(cfg_dir, exist_ok=True)
    with open(cfg_path, "w", encoding="utf-8") as f:
        f.write("# RemoteFlow test config\n")
        f.write("RelayHost=127.0.0.1\n")
        f.write(f"RelayPort={relay_port}\n")
        f.write(f"Password={password}\n")
        f.write("DirectPort=9900\n")
        f.write("MaxWidth=1280\n")
        f.write("Quality=60\n")
        f.write("Fps=15\n")
    return cfg_path, backup


def restore_config(cfg_path, backup):
    try:
        if backup is None:
            if os.path.exists(cfg_path):
                os.remove(cfg_path)
        else:
            with open(cfg_path, "wb") as f:
                f.write(backup)
    except OSError:
        pass


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--exe", default=os.path.join(ROOT, "dist", "RemoteFlow.exe"))
    parser.add_argument("--relay", default=os.path.join(ROOT, "relay", "relay_server.py"))
    parser.add_argument("--port", type=int, default=9800)
    parser.add_argument("--password", default="246810")
    parser.add_argument("--keep-open", action="store_true", help="测试结束不关闭程序（人工检查界面用）")
    args = parser.parse_args()

    if not os.path.exists(args.exe):
        print("找不到被测试程序：" + args.exe)
        return 2

    cfg_path, backup = write_test_config(args.password, args.port)
    relay_log_path = os.path.join(ROOT, "tools", "_relay_test.log")
    relay_log = open(relay_log_path, "w", encoding="utf-8")
    relay_proc = None
    app_proc = None
    try:
        print("== 启动中继服务器 ==")
        relay_proc = subprocess.Popen(
            [sys.executable, args.relay, "--host", "127.0.0.1", "--port", str(args.port)],
            stdout=relay_log, stderr=subprocess.STDOUT)
        check("中继端口监听", wait_port(args.port), f"127.0.0.1:{args.port}")

        print("== 启动被控端 RemoteFlow.exe ==")
        app_proc = subprocess.Popen([args.exe])
        code = None
        deadline = time.time() + 20
        while time.time() < deadline:
            try:
                with open(relay_log_path, "r", encoding="utf-8", errors="replace") as f:
                    text = f.read()
                m = re.search(r"被控端上线：连接码 (\d{6})", text)
                if m:
                    code = m.group(1)
                    break
            except OSError:
                pass
            time.sleep(0.3)
        check("被控端自动连接中继并取得连接码", code is not None, f"连接码 {code}")
        if code is None:
            print(open(relay_log_path, "r", encoding="utf-8", errors="replace").read()[-2000:])
            return 1

        # ---------- 1. 中继模式（协议 v2 加密） ----------
        print("== 测试中继模式（协议 v2 挑战应答 + AES-256-GCM） ==")
        s, msg = connect_relay(args.port, code)
        check("控制端凭连接码配对成功", msg.get("type") == "connected", str(msg))

        bad, bad_sess = handshake(s, "000000")
        check("错误密码被拒绝", bad.get("ok") is False and bad_sess is None, str(bad))

        good, sess = handshake(s, args.password)
        check("正确密码通过鉴权", good.get("ok") is True and sess is not None, str(good))
        check("被控端回执暗号校验通过（hostProof）", good.get("hostProofValid") is True)
        check("鉴权结果带回屏幕尺寸", int(good.get("width", 0)) > 0 and int(good.get("height", 0)) > 0,
              f'{good.get("width")}x{good.get("height")}')

        frames, w, h, first, valid = collect_video(sess, 2.8)
        check("收到视频帧（>=2 帧）", frames >= 2, f"{frames} 帧, {w}x{h}")
        check("视频帧为合法 JPEG 且与声明尺寸一致", valid and w > 0 and h > 0, f"{len(first)} 字节")

        # 用 Pillow 再校验一次可解码
        try:
            from PIL import Image
            im = Image.open(io.BytesIO(first))
            im.load()
            check("JPEG 可被正常解码", im.size == (w, h), f"{im.size[0]}x{im.size[1]}")
        except ImportError:
            print("[SKIP] 未安装 Pillow，跳过 JPEG 解码校验")
        except Exception as exc:
            check("JPEG 可被正常解码", False, str(exc))

        rtt = ping_rtt(sess)
        check("PING/PONG 心跳正常", 0 <= rtt < 3000, f"{rtt:.1f} ms")

        # 发送一个无害按键 F24，验证输入通道不会中断会话
        send_enc(sess, KEY_EVENT, struct.pack(">HHB", 0x87, 0x76, 0x01))
        send_enc(sess, KEY_EVENT, struct.pack(">HHB", 0x87, 0x76, 0x00))
        frames2, _, _, _, valid2 = collect_video(sess, 2.0)
        check("发送按键事件后会话正常、继续收帧", valid2, f"{frames2} 帧")

        # 第二个控制端（忙）
        s_busy, msg_busy = connect_relay(args.port, code)
        check("同一连接码第二个控制端被拒绝", msg_busy.get("type") == "error" and "已有" in msg_busy.get("message", ""),
              str(msg_busy))
        s_busy.close()

        s.close()
        time.sleep(0.6)

        print("== 测试控制端断开后重新连接 ==")
        s2, msg2 = connect_relay(args.port, code)
        check("同连接码重新配对成功", msg2.get("type") == "connected", str(msg2))
        good2, sess2 = handshake(s2, args.password)
        check("重新连接鉴权通过（无需换码）", good2.get("ok") is True and sess2 is not None, str(good2))
        frames3, _, _, _, valid3 = collect_video(sess2, 2.0)
        check("重新连接后收到画面", frames3 >= 1 and valid3, f"{frames3} 帧")
        s2.close()
        time.sleep(0.5)

        # ---------- 2. 直连模式 ----------
        print("== 测试局域网直连模式（等待旧会话心跳超时） ==")
        time.sleep(10.5)
        sd = socket.create_connection(("127.0.0.1", 9900), timeout=6)
        bad_d, bad_dsess = handshake(sd, "111111")
        check("直连模式：错误密码被拒绝", bad_d.get("ok") is False and bad_dsess is None, str(bad_d))
        good_d, sessd = handshake(sd, args.password)
        check("直连模式：正确密码通过鉴权", good_d.get("ok") is True and sessd is not None, str(good_d))
        framesd, wd, hd, _, validd = collect_video(sessd, 2.2)
        check("直连模式：收到合法画面", framesd >= 2 and validd, f"{framesd} 帧, {wd}x{hd}")
        sd.close()

        failed = [r for r in results if not r[1]]
        print("\n===== 汇总 =====")
        print(f"共 {len(results)} 项，通过 {len(results) - len(failed)} 项，失败 {len(failed)} 项")
        return 0 if not failed else 1
    finally:
        relay_log.flush()
        if args.keep_open:
            print("--keep-open：保留进程，按回车结束并清理")
            try:
                input()
            except EOFError:
                pass
        for proc in (app_proc, relay_proc):
            if proc is not None and proc.poll() is None:
                try:
                    proc.terminate()
                    proc.wait(timeout=4)
                except Exception:
                    try:
                        proc.kill()
                    except Exception:
                        pass
        try:
            relay_log.close()
        except Exception:
            pass
        restore_config(cfg_path, backup)


if __name__ == "__main__":
    sys.exit(main())