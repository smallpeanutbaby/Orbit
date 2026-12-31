# 配置克隆与容量

**简体中文** · [English](capacity.en.md)

[控制台](console.md) · [发布审批](releases.md) · [C# 调用](client.md) · [请求结构](openapi.yaml)

## 从测试环境复制到预发布环境

在同一服务端集群中选择源空间，进入 **配置中心**。找到要复制的键，点击 **克隆**，选择目标命名空间和分组。首次写入默认只允许新建。覆盖已有配置前，在目标预览中核对版本和差异。切换目标后须重新核对。

每次克隆只取源键已确认的正式版本和格式。历史、灰度候选、应用关联和访问权限仍归原空间所有。源、目标可以同属一个空间，但完整资源键必须不同。跨服务端集群迁移使用[导出和导入](releases.md)。

在刚启动的本机默认节点上复现一次。下面使用 Bash、curl 和 Python 3，演示空间为 `lab-a` 和 `lab-b`。

```bash
api=http://127.0.0.1:8848/api/v1
auth="admin:$(cat src/Orbit/data/admin-password)"
rev=$(curl -fsS -u "$auth" -X PUT "$api/configs" -H 'Content-Type: application/json' \
  -d '{"namespaceId":"lab-a","key":"shipping","content":"启用","expectedRevision":0}' |
  python3 -c 'import json,sys; print(json.load(sys.stdin)["revision"])')
curl -fsS -u "$auth" -X PUT "$api/configs/quota" -H 'Content-Type: application/json' \
  -d '{"namespaceId":"lab-b","maxKeys":1,"maxBytes":6}'
curl -fsS -u "$auth" -X POST "$api/configs/clone" -H 'Content-Type: application/json' \
  -d "{\"namespaceId\":\"lab-a\",\"key\":\"shipping\",\"sourceRevision\":$rev,\"targetNamespaceId\":\"lab-b\"}"
curl -fsS -u "$auth" "$api/configs/quota?namespaceId=lab-b"
```

最后一条响应应包含 `"usedKeys":1` 和 `"usedBytes":6`。再新增一个键会得到 409，即使内容为空。测试后依次删除两个配置，最后解除目标空间限额。

```bash
curl -fsS -u "$auth" -X DELETE "$api/configs?namespaceId=lab-b&key=shipping"
curl -fsS -u "$auth" -X DELETE "$api/configs?namespaceId=lab-a&key=shipping"
curl -fsS -u "$auth" -X PUT "$api/configs/quota" -H 'Content-Type: application/json' \
  -d '{"namespaceId":"lab-b","maxKeys":0,"maxBytes":0}'
```

### 复制时如何处理冲突

| 条件 | 处理 |
| --- | --- |
| 源只有元数据权限、目标没有写权限 | 返回 403。授权逐项检查，配置内容不经浏览器中转即可克隆 |
| 源读取时与 `sourceRevision` 不同 | 返回 409。源快照一经取得，本次克隆使用该版，后续源修改不改变已提取的内容 |
| 未填 `targetGroup` 或 `targetKey` | 沿用源分组或源键名。必须指定 `targetNamespaceId` |
| 目标已经存在 | 默认 `expectedRevision=0` 会返回 409。先读目标，确认覆盖后传入目标当前修订号 |
| 允许直发 | `revision` 为目标正式版编号，`approvalId` 为 0。相同正文和格式复用原版本 |
| 强制审批 | `approvalId` 为目标空间的申请编号，`revision` 为 0。需另一名管理员审阅才能生效。与目标相同的提案会被拒绝 |
| 目标有活动灰度或容量不足 | 返回 409。先结束灰度或释放容量，再读取新基线 |

## 容量计算

管理员进入 **配置中心 → 配置容量**，或调用 `GET /api/v1/configs/quota?namespaceId=lab-b`。修改时用 PUT 同时提供 `maxKeys` 和 `maxBytes`，各自填 0 表示不限。每份配置原有的 256 KiB 上限仍然有效。

- 以命名空间为单位，按正式版键数和 UTF-8 明文字节数计量。换行也计入。删除释放容量，历史、回收站和加密封装不计入。
- 不设限时不维护计数。首次查看或启用时按 32 行分批读取和解密正式版，耗时随数据量增长。启用后计数、版本和审计在同一写事务里提交。
- 直发、批量导入、克隆、历史恢复和审批放量共用校验。批量操作按提交顺序逐条检查，任何一项越界会回滚整批。提交申请不预占容量，审批或放量时重新检查。
- 删除空命名空间会删除它的配额。限额不允许下调至已用量以下。如需缩容，先移除不用的键或缩小正文。

[回归用例](../tests/quota.py)覆盖中文计量、已加密存量、恢复、并发争用、强制审批、源和目标授权以及事务回滚。
