# Configuration cloning and quotas

[简体中文](capacity.md) · **English**

[Console](console.en.md) · [Release approvals](releases.en.md) · [C# client](client.en.md) · [Request schemas](openapi.en.yaml)

## Copy a configuration from test to staging

Select the source namespace in the same server cluster and open **Configuration**. Find the key, click **Clone**, and choose the target namespace and group. Cloning allows only new keys by default. Before overwriting an existing key, check the version and diff in the target preview. Review the preview again whenever you change the destination.

Each clone copies the confirmed stable version and format of the source key. History, canary candidates, application links, and permissions stay with the original namespace. You can clone within one namespace if the full source and target keys differ. To move configuration between server clusters, use [export and import](releases.en.md).

Try the following Bash commands on a fresh local node with default settings. They use curl, Python 3, and namespaces `lab-a` and `lab-b`. The two Chinese characters in the sample value occupy six bytes in UTF-8.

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

The final response should contain `"usedKeys":1` and `"usedBytes":6`. Adding another key returns 409 even if its content is empty. After testing, delete both keys and then remove the target namespace limits.

```bash
curl -fsS -u "$auth" -X DELETE "$api/configs?namespaceId=lab-b&key=shipping"
curl -fsS -u "$auth" -X DELETE "$api/configs?namespaceId=lab-a&key=shipping"
curl -fsS -u "$auth" -X PUT "$api/configs/quota" -H 'Content-Type: application/json' \
  -d '{"namespaceId":"lab-b","maxKeys":0,"maxBytes":0}'
```

### Handling conflicts

| Condition | Behavior |
| --- | --- |
| The caller can read only source metadata or lacks target write access | Returns 403. Orbit checks grants separately and can copy content without routing it through the browser |
| The source revision differs from `sourceRevision` at read time | Returns 409. Once Orbit reads the source snapshot, the clone uses that snapshot even if the source changes afterward |
| `targetGroup` or `targetKey` omitted | Reuse the source group or key name. `targetNamespaceId` is required |
| The target exists | The default `expectedRevision=0` returns 409. Read the target, confirm the overwrite, and pass its current revision |
| Direct publication allowed | `revision` is the stable revision at the target and `approvalId` is 0. Identical content and format preserve the revision |
| Approval required | `approvalId` is the request ID in the target namespace and `revision` is 0. Another administrator must approve the request. Orbit rejects proposals identical to the target |
| An active canary or insufficient capacity at the target | Returns 409. End the canary or free up capacity, then fetch the new baseline |

## Quota accounting

Administrators can open **Configuration → Quotas** or call `GET /api/v1/configs/quota?namespaceId=lab-b`. To update limits, send both `maxKeys` and `maxBytes` with PUT. Set either to 0 for no limit on that dimension. The 256 KiB per-configuration limit still applies.

- Orbit counts stable keys and UTF-8 plaintext bytes per namespace, including line breaks. Deletion frees capacity. History, the recycle bin, and encryption overhead consume no quota.
- With both limits disabled, Orbit maintains no counters. When you first view usage or enable a quota, Orbit reads and decrypts stable values in batches of 32 rows. The time required grows with data volume. Once enabled, counters, revisions, and audit entries commit in the same write transaction.
- Direct publication, bulk import, cloning, history restoration, approval, and promotion share the same checks. Orbit validates batch entries in submission order. Exceeding a limit on any entry rolls back the entire batch. Submitting a request reserves no capacity. Orbit rechecks usage at approval or promotion.
- Deleting an empty namespace removes its quota. You cannot lower a limit below current usage. Remove unused keys or shrink their content first.

[Regression tests](../tests/quota.py) cover UTF-8 accounting for Chinese content, previously encrypted values, restoration, concurrent writes, mandatory approvals, source and target permissions, and transaction rollback.
