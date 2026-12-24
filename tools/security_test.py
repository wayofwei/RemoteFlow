#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
RemoteFlow 协议 v2 安全自测（Windows 被控端 + 中继，复用 smoke_test 的握手与会话辅助函数）

测试内容：
  A. 密文篡改检测：把一帧合法密文翻转 1 个字节再发给被控端 → AES-GCM 校验失败，被控端立即断开
  B. 暴力破解防护：同一连接连续 5 次错误密码 → 被控端断开；随后即使拿到新的连接码、
     用正确密码握手，也会被临时锁定并回复“尝试过于频繁，请稍后再试”

依赖：cryptography（同上，pip install cryptography）
用法：python tools\\security_test.py
"""

import os
import re
import socket
import struct
import subprocess
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import smoke_test as st  # noqa: E402


def latest_code(log_path):
    try:
        with open(log_path, "r", encoding="utf-8", errors="replace") as f:
            text = f.read()
    except OSError:
        return None
    found = re.findall(r"被控端上线：连接码 (\d{6})", text)
    return found[-1] if found else None


def wait_new_code(log_path, prev=None, timeout=25.0):
    deadline = time.time() + timeout
    while time.time() < deadline:
        code = latest_code(log_path)
        if code and code != prev:
            return code
        time.sleep(0.3)
    return None


def wait_closed(sock, seconds=5.0):
    """在被控端持续推流的情况下，等到对端关闭连接返回 True。"""
    deadline = time.time() + seconds
    sock.settimeout(1.0)
    while time.time() < deadline:
        try:
            st.recv_frame(sock)
        except socket.timeout:
            continue
        except (EOFError, ConnectionResetError, OSError):
            return True
    return False


def main():
    port = 9800
    password = "246810"
    exe = os.path.join(st.ROOT, "dist", "RemoteFlow.exe")
    relay = os.path.join(st.ROOT, "relay", "relay_server.py")
    if not os.path.exists(exe):
        print("找不到被测试程序：" + exe)
        return 2

    cfg_path, backup = st.write_test_config(password, port)
    log_path = os.path.join(st.ROOT, "tools", "_relay_security.log")
    log = open(log_path, "w", encoding="utf-8")
    relay_proc = None
    app_proc = None
    try:
        relay_proc = subprocess.Popen(
            [sys.executable, relay, "--host", "127.0.0.1", "--port", str(port)],
            stdout=log, stderr=subprocess.STDOUT)
        print("== 启动被控端 RemoteFlow.exe ==")
        app_proc = subprocess.Popen([exe])
        code1 = wait_new_code(log_path)
        st.check("被控端上线并取得连接码", code1 is not None, f"连接码 {code1}")
        if code1 is None:
            return 1

        # ---------- A. 密文篡改检测 ----------
        print("== A. 篡改密文帧（翻转 1 bit） ==")
        s, msg = st.connect_relay(port, code1)
        st.check("控制端配对成功", msg.get("type") == "connected", str(msg))
        good, sess = st.handshake(s, password)
        st.check("正确密码完成 v2 握手", good.get("ok") is True and sess is not None)
        env = bytearray(st.seal(sess["send_key"], st.PING, struct.pack(">q", 1)))
        env[-1] ^= 0x01
        st.send_frame(s, st.PING, bytes(env))
        st.check("篡改的密文帧导致被控端断开连接", wait_closed(s, 6.0))
        s.close()

        # ---------- B. 连续 5 次错误密码 → 临时锁定 ----------
        print("== B. 连续 5 次错误密码 → 临时锁定 ==")
        code2 = wait_new_code(log_path, prev=code1)
        st.check("被控端断开后自动重连中继（新连接码）", code2 is not None, f"连接码 {code2}")
        if code2 is None:
            return 1
        s2, msg2 = st.connect_relay(port, code2)
        rejected = 0
        for i in range(1, 6):
            try:
                bad, bad_sess = st.handshake(s2, "000000")
                if bad.get("ok") is False and bad_sess is None:
                    rejected += 1
            except (EOFError, OSError):
                break
        st.check("连续 5 次错误密码均被拒绝", rejected == 5, f"{rejected}/5")
        st.check("第 5 次错误后被控端断开连接", wait_closed(s2, 5.0))
        s2.close()

        code3 = wait_new_code(log_path, prev=code2)
        st.check("被控端再次重连中继（新连接码）", code3 is not None, f"连接码 {code3}")
        if code3 is None:
            return 1
        s3, msg3 = st.connect_relay(port, code3)
        locked, sess3 = st.handshake(s3, password)
        st.check("锁定期内即使密码正确也被拒绝",
                 locked.get("ok") is False and "频繁" in locked.get("reason", "") and sess3 is None, str(locked))
        s3.close()

        failed = [r for r in st.results if not r[1]]
        print("\n===== 汇总 =====")
        print(f"共 {len(st.results)} 项，通过 {len(st.results) - len(failed)} 项，失败 {len(failed)} 项")
        return 0 if not failed else 1
    finally:
        log.flush()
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
            log.close()
        except Exception:
            pass
        st.restore_config(cfg_path, backup)


if __name__ == "__main__":
    sys.exit(main())