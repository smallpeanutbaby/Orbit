"""服务设置、保护阈值和批量管理实例的真实进程测试。先构建 Release，再运行 python3 tests/services.py。"""

import secrets
import tempfile
import unittest
from urllib.request import build_opener, ProxyHandler, Request
from urllib.parse import urlencode
import json

from cluster import ADMIN, READER, RUN, WRITER, Node
from orbit_http import API, DISCOVERY, INSTANCES, NAMESPACES, SERVICES


BATCH = INSTANCES + "/batch"
SETTINGS = SERVICES + "/settings"


class ServiceTests(unittest.TestCase):
    """两个节点共用数据库，写入一个节点后从另一个节点查询。"""

    def setUp(self):
        data = tempfile.TemporaryDirectory()
        self.addCleanup(data.cleanup)
        cluster = "services-" + secrets.token_hex(8)
        self.first = Node(data.name, cluster, "first")
        self.second = Node(data.name, cluster, "second")
        for node in (self.first, self.second):
            self.addCleanup(node.stop)
            node.start()
        self.service = dict(namespaceId="orders-" + RUN, group="shop", service="orders")

    def host(self, number, **fields):
        return dict(self.service, zone="east", ip=f"10.0.0.{number}", port=8080, ephemeral=False, **fields)

    def batch(self, action, items, token=WRITER, **options):
        return self.first.call("POST", BATCH, dict(action=action, items=items), token=token, **options)

    def found(self, available="true"):
        return self.second.get(DISCOVERY, dict(self.service, availableOnly=available), token=READER)

    def ips(self, available="true"):
        return [item["ip"] for item in self.found(available)["items"]]

    def test_batches_are_atomic(self):
        """一批中任何一项失败时全部不生效，错误指出是第几项。"""
        rows = self.batch("register", [self.host(n) for n in range(1, 4)])
        self.assertEqual(rows["count"], 3)
        self.assertEqual([row["ip"] for row in rows["items"]], self.ips())

        # 第三项已经存在，前两项也不能写入。
        error = self.batch("register", [self.host(4), self.host(5), self.host(1)], status=409, code="instance_exists")
        self.assertIn("第 3 项", error["detail"])
        self.assertEqual(len(self.ips()), 3)

        self.batch("update", [self.host(1, enabled=False), self.host(9, enabled=False)], status=404, code="instance_not_found")
        stale = dict(self.host(2, weight=5), expectedState="0" * 64)
        self.batch("update", [self.host(1, enabled=False), stale], status=409, code="instance_changed")
        self.assertEqual(len(self.ips()), 3)
        current = dict(self.host(2, weight=5), expectedState=rows["items"][1]["stateTag"])
        changed = self.batch("update", [self.host(1, enabled=False), current])["items"]
        self.assertEqual([(row["enabled"], row["weight"]) for row in changed], [(False, 1), (True, 5)])
        self.assertEqual(self.ips(), ["10.0.0.2", "10.0.0.3"])

        for action, items in (("register", []), ("register", [self.host(6), self.host(6)]), ("start", [self.host(6)]),
                              ("register", [self.host(6), None]), ("register", [self.host(n) for n in range(1, 102)]),
                              ("register", [self.host(6), dict(self.host(7), namespaceId="other")])):
            self.batch(action, items, token=ADMIN, status=400)
        self.batch("remove", [self.host(1)], token=READER, status=403)
        # 重复提交注销不报错，只计算实际移除的数量。
        self.assertEqual(self.batch("remove", [self.host(1), self.host(2), self.host(9)])["count"], 2)
        self.assertEqual(self.ips("false"), ["10.0.0.3"])

    def test_threshold_keeps_unhealthy_instances(self):
        """健康实例过少时返回失联的实例，查询和订阅在两个节点上一致，恢复后重新只返回健康的。"""
        self.batch("register", [self.host(n) for n in range(1, 5)])
        saved = self.first.call("PUT", SETTINGS, dict(self.service, protectThreshold=0.5, description="订单"), token=WRITER)
        self.assertEqual(self.second.get(SETTINGS, self.service, token=READER), saved)
        self.first.call("PUT", SETTINGS, dict(self.service, protectThreshold=0), token=READER, status=403)
        for threshold in (-0.1, 1.5, None):
            self.first.call("PUT", SETTINGS, dict(self.service, protectThreshold=threshold), token=WRITER, status=400)

        url = f"{self.second.base}{SERVICES}/stream?" + urlencode(dict(self.service, availableOnly="true", incremental="true"))
        opener = build_opener(ProxyHandler({}))
        with opener.open(Request(url, headers={"Authorization": f"Bearer {READER}"}), timeout=20) as stream:
            def read():
                kind = None
                while True:
                    line = stream.readline().decode().rstrip("\n")
                    self.assertTrue(line or kind is None or stream.fp, "订阅连接意外结束。")
                    if line.startswith("event:"):
                        kind = line[6:].strip()
                    elif line.startswith("data:") and kind in ("service", "service-changes"):
                        # 变化较多时服务端改发完整列表，两种事件对订阅者等价。
                        data = json.loads(line[5:])
                        return dict(data, total=data.get("total", len(data.get("items", []))))

            first = read()
            self.assertEqual((len(first["items"]), first["protected"]), (4, False))
            self.batch("update", [self.host(1, healthy=False), self.host(2, healthy=False)])
            change = read()
            self.assertEqual((change["total"], change["protected"]), (2, False))
            self.assertEqual(self.ips(), ["10.0.0.3", "10.0.0.4"])

            # 停用的实例不计入总数，也不会因为保护而返回。
            self.batch("update", [self.host(3, healthy=False)])
            change = read()
            self.assertEqual((change["total"], change["protected"]), (4, True))
            self.assertEqual(self.found()["protected"], True)
            self.assertEqual(len(self.ips()), 4)
            self.batch("update", [self.host(2, enabled=False)])
            self.assertEqual((read()["total"], len(self.ips())), (3, 3))

            # 只修改设置也会立即推送。
            self.first.call("DELETE", SETTINGS + "?" + urlencode(self.service), token=WRITER, status=204)
            change = read()
            self.assertEqual((change["total"], change["protected"]), (1, False))
        self.assertEqual(self.found(), dict(self.found(), protected=False))
        self.assertEqual(self.second.get(SETTINGS, self.service, token=READER)["protectThreshold"], 0)

    def test_services_can_be_saved_before_registration(self):
        """只有设置、没有实例的服务也会列出，删除命名空间时一起移除。"""
        self.first.call("PUT", SETTINGS, dict(self.service, protectThreshold=0.3, description="待上线"), token=WRITER)
        listed = {key: self.service[key] for key in ("namespaceId", "group")}
        self.assertEqual(self.second.get(SERVICES, listed, token=READER), {"total": 1, "items": ["orders"]})
        self.batch("register", [self.host(1), dict(self.host(2), service="billing")])
        self.assertEqual(self.second.get(SERVICES, listed, token=READER), {"total": 2, "items": ["billing", "orders"]})
        overview = self.second.get(API + "/overview", dict(namespaceId=self.service["namespaceId"]), token=ADMIN)
        self.assertEqual([(row["service"], row["protectThreshold"]) for row in overview["services"]], [("orders", 0.3)])

        self.batch("remove", [self.host(1), dict(self.host(2), service="billing")])
        self.first.call("DELETE", NAMESPACES, dict(namespaceId=self.service["namespaceId"]), token=ADMIN, status=204)
        self.assertEqual(self.second.get(SERVICES, listed, token=READER)["total"], 0)


if __name__ == "__main__":
    unittest.main()
