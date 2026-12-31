"""构建 Release 后运行 python3 tests/startup.py，检查数据库晚于服务就绪时的启动过程。

默认用本机的模拟应答，不需要数据库。设置 ORBIT_TEST_PROVIDER 和 ORBIT_TEST_CONNECTION_STRING 后，
另外通过转发端口验证真实数据库，请仅指向测试数据库。
"""

import os
import re
import secrets
import socket
import subprocess
import tempfile
import threading
import time
import unittest

from cluster import DLL, Node, PROJECT


WAITING = "暂时无法连接数据库"
STARTING, BAD_PASSWORD = "57P03", "28P01"


def free_port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


class Listener:
    """在指定端口逐个接受连接，每个连接由独立线程处理。"""

    def __init__(self, port, handle):
        self.port, self.handle, self.sock = port, handle, None

    def open(self):
        self.sock = socket.create_server(("127.0.0.1", self.port))
        threading.Thread(target=self._accept, daemon=True).start()

    def close(self):
        if self.sock is not None:
            self.sock.close()

    def _accept(self):
        while True:
            try:
                client, _ = self.sock.accept()
            except OSError:
                return
            threading.Thread(target=self.handle, args=(client,), daemon=True).start()


def refuse(state):
    """按 PostgreSQL 协议拒绝连接，返回 state 中当前的错误码。驱动每次连接可能尝试两遍。"""
    def handle(client):
        with client:
            client.recv(4096)
            fields = "".join(kind + text + "\0" for kind, text in
                             (("S", "FATAL"), ("V", "FATAL"), ("C", state["code"]), ("M", "refused by test"))).encode() + b"\0"
            client.sendall(b"E" + (len(fields) + 4).to_bytes(4, "big") + fields)
    return handle


def forward(host, port):
    """把连接原样转给真实数据库。"""
    def pump(source, target):
        try:
            while data := source.recv(65536):
                target.sendall(data)
        except OSError:
            pass
        finally:
            for sock in (source, target):
                try:
                    sock.shutdown(socket.SHUT_RDWR)
                except OSError:
                    pass

    def handle(client):
        with client, socket.create_connection((host, port)) as server:
            back = threading.Thread(target=pump, args=(server, client), daemon=True)
            back.start()
            pump(client, server)
            back.join()
    return handle


class Startup(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.data = folder.name

    # 启动连接指定端口的服务进程，日志写入文件供断言。
    def launch(self, port):
        env = {k: v for k, v in os.environ.items() if not k.lower().startswith("orbit__")}
        env.update(ASPNETCORE_URLS=f"http://127.0.0.1:{free_port()}", Orbit__Provider="PostgreSQL",
                   Orbit__AdminToken=secrets.token_hex(32),
                   Orbit__ConnectionString=f"Host=127.0.0.1;Port={port};Username=orbit;Password=x;Database=orbit;SSL Mode=Disable")
        log = open(os.path.join(self.data, "server.log"), "w+", encoding="utf-8", errors="replace")
        self.addCleanup(log.close)
        process = subprocess.Popen([os.environ.get("DOTNET", "dotnet"), str(DLL)],
                                   cwd=PROJECT, env=env, stdout=log, stderr=subprocess.STDOUT)
        self.addCleanup(process.wait)
        self.addCleanup(process.kill)

        def output():
            with open(log.name, encoding="utf-8", errors="replace") as file:
                return file.read()
        return process, output

    def test_waits_until_the_database_answers(self):
        state = dict(code=STARTING)
        database = Listener(free_port(), refuse(state))
        self.addCleanup(database.close)
        process, output = self.launch(database.port)

        def waits(message, check):
            deadline = time.monotonic() + 20
            while not check():
                self.assertIsNone(process.poll(), message + "时，服务不应退出\n" + output())
                self.assertLess(time.monotonic(), deadline, message + "时，服务没有重试\n" + output())
                time.sleep(0.1)

        waits("数据库端口尚未监听", lambda: output().count(WAITING) >= 2)
        database.open()
        waits("数据库正在启动", lambda: STARTING in output())
        # 同一个进程能区分两类错误，密码被拒绝后立即结束，不会等满时限。
        state["code"] = BAD_PASSWORD
        self.assertNotEqual(process.wait(20), 0)
        self.assertIn(BAD_PASSWORD, output())
        self.assertNotIn("Password=", output())

    def test_wrong_password_fails_without_waiting(self):
        database = Listener(free_port(), refuse(dict(code=BAD_PASSWORD)))
        self.addCleanup(database.close)
        database.open()
        process, output = self.launch(database.port)
        self.assertNotEqual(process.wait(20), 0)
        self.assertIn(BAD_PASSWORD, output())
        self.assertNotIn(WAITING, output())

    def test_becomes_ready_after_the_real_database_comes_online(self):
        text = os.environ.get("ORBIT_TEST_CONNECTION_STRING", "")
        # LocalDB 使用命名管道，没有可以转发的端口。
        port = re.search(r"(?i)\bPort=(\d+)|\bServer=[\w.]+,(\d+)", text)
        if port is None:
            self.skipTest("需要通过 TCP 访问的测试数据库")
        real = port[1] or port[2]
        database = Listener(free_port(), forward("127.0.0.1", int(real)))
        self.addCleanup(database.close)
        delay = threading.Timer(3, database.open)
        self.addCleanup(delay.cancel)
        node = Node(self.data, "startup-" + secrets.token_hex(6), "startup")
        self.addCleanup(node.stop)
        started = time.monotonic()
        delay.start()
        node.start(Orbit__ConnectionString=text.replace(port[0], port[0].replace(real, str(database.port))))
        self.assertGreaterEqual(time.monotonic() - started, 3)
        self.assertEqual(node.get("/health")["status"], "UP")


if __name__ == "__main__":
    unittest.main(verbosity=2)
