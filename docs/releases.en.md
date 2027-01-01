# Configuration releases and recovery

[简体中文](releases.md) · **English**

[Cloning and quotas](capacity.en.md) · [Live subscriptions](streams.en.md)

![Canary request and content diff in the console](images/canary.en.png)

Choose how to publish changes. Direct publication works well for a single developer. When changes need review before deployment, set `Orbit__RequireApproval=true`. One person submits and another approves. Both workflows share configuration keys, revision checks, and audit records. Stable and canary versions use the same read and watch endpoints.

## Try a 20% canary

Run this example from the repository root with Bash, the .NET 10 SDK, curl, jq, and OpenSSL. It uses an isolated temporary database. For the walkthrough, you switch between two accounts in one terminal. In a team deployment, create a personal account for each person. Authors need write access to the target configuration, and approvers need [approval access](identity.en.md#set-up-approvers).

```bash
set -euo pipefail
export Orbit__DataDirectory="$(mktemp -d)"
export Orbit__AdminToken="$(openssl rand -hex 32)"
export Orbit__WriterToken="$(openssl rand -hex 32)"
export Orbit__ConfigKeys="$(openssl rand -base64 32)"
export Orbit__RequireApproval=true
base=http://127.0.0.1:18848
api="$base/api/v1/configs"
dotnet build src/Orbit -c Release
dotnet src/Orbit/bin/Release/net10.0/Orbit.dll --contentRoot "$PWD/src/Orbit" --urls "$base" &
pid=$!
trap 'kill "$pid" 2>/dev/null || true' EXIT
curl -fsS --retry 60 --retry-connrefused --retry-delay 1 "$base/health"
writer() { curl -fsS -H "Authorization: Bearer $Orbit__WriterToken" "$@"; }
admin()  { curl -fsS -H "Authorization: Bearer $Orbit__AdminToken" "$@"; }
```

First, create `public / DEFAULT_GROUP / checkout`. The precondition `expectedRevision=0` requires the key to be absent. Omit the canary percentage when creating a key. All clients can read it after approval.

```bash
first=$(writer "$api/releases" --json \
  '{"key":"checkout","format":"json","content":"{\"limit\":10}","expectedRevision":0}' |
  jq -er .id)
admin "$api/releases/$first" | jq .
admin -X POST "$api/releases/$first/approve" | jq .status
revision=$(writer "$api?key=checkout" | jq -er .revision)
```

Next, raise the limit to 20 and try it on 20% of clients. Use a stable application-assigned identifier for `clientId`. Each client should use the same value for reads and watches. Requests without an identifier or labels always read the stable version.

```bash
edit=$(jq -nc --argjson rev "$revision" \
  '{key:"checkout",format:"json",content:"{\"limit\":20}",expectedRevision:$rev,percentage:20}')
id=$(writer "$api/releases" --json "$edit" | jq -er .id)
admin "$api/releases/$id" | jq .
admin -X POST "$api/releases/$id/approve" | jq .status
writer "$api?key=checkout" | jq .
writer "$api?key=checkout&clientId=shop-01" | jq .
writer "$api/watch" --json "$(jq -nc --argjson rev "$revision" \
  '{clientId:"shop-01",items:[{key:"checkout",revision:$rev}],timeoutMs:0}')" | jq .
```

`shop-01` may be assigned to either group. If it still reads 10, the watch returns `{"changes":[]}`. If it reads 20, the watch returns the candidate revision. The percentage applies to hash buckets. With a small number of instances, the observed ratio may differ.

Finally, verify the result and promote the candidate. To abandon it, run `writer -X POST "$api/releases/$id/cancel"` instead of `promote`. To roll back after promotion, submit a new request using a historical version.

```bash
admin -X POST "$api/releases/$id/promote" | jq .status
writer "$api?key=checkout" | jq .
writer "$api/history?key=checkout" | jq '.items[] | {revision, content}'
```

The temporary host stops when Bash exits. Keep the original keys if you need to reopen that database. Use the randomly generated values only for this exercise.

## Target IPs or labels

To let certain machines or a region use the new version first, name them in `targets`. This continues the previous example. The `10.0.3.0/24` range and test clients in region `hz` read 30 first.

```bash
revision=$(writer "$api?key=checkout" | jq -er .revision)
edit=$(jq -nc --argjson rev "$revision" '{key:"checkout",format:"json",content:"{\"limit\":30}",expectedRevision:$rev,
  targets:{ips:["10.0.3.0/24"],labels:{region:["hz"],env:["test"]}}}')
id=$(writer "$api/releases" --json "$edit" | jq -er .id)
admin -X POST "$api/releases/$id/approve" | jq .status
writer "$api?key=checkout&labels=region=hz,env=test" | jq .content
writer "$api?key=checkout&labels=region=sh,env=test" | jq .content
writer -X POST "$api/releases/$id/cancel" | jq .status
```

| Rule | Details |
| --- | --- |
| IPs | `ips` accepts up to 100 IP addresses or CIDR ranges, including IPv6. A range must use its first address, for example `10.0.3.0/24` |
| Labels | In `labels`, each name maps to a list of accepted values. If you list several names, a client must match all of them |
| IPs and labels together | A client that matches either one gets the candidate |
| Together with a percentage | Targeted clients always get the candidate. `percentage` then selects from the remaining clients that send a `clientId`. With `targets`, it defaults to 0 and can be 0 to 99 |
| Who takes part | The request must send a `clientId` or `labels`. Without either, it always reads the stable version, even if its IP matches |

Clients declare their own labels. Set them for an application in `appsettings.json` or an environment variable, for example `OrbitClient__Labels__region=hz`. See [host integration](hosting.en.md#connection-settings). Labels and `clientId` do not restrict access. Use [grants](identity.en.md) for sensitive configuration.

**Before you match by IP, confirm that the server sees the client's real address.** If requests pass through a reverse proxy or load balancer, [register its address](operations.en.md#access-through-an-https-reverse-proxy). Otherwise the server sees the proxy's IP. For clients behind NAT, the server sees the NAT's public address, so use labels instead.

## Run several canaries at once

One configuration can have up to 10 canaries at the same time. For example, test machines can use plan A while 20% of regular clients try plan B. Available from 0.0.5.

Set the checking order with `priority` when you submit a canary, from 1 to 100, default 50. Each client is checked from the highest value down and uses the first version that includes it. If none does, it reads the stable version. For equal values, the newest request is checked first.

Continuing the example above, these two requests have different content and audiences:

```bash
revision=$(writer "$api?key=checkout" | jq -er .revision)
for body in \
  '{"content":"{\"limit\":40}","priority":80,"targets":{"labels":{"env":["test"]}}}' \
  '{"content":"{\"limit\":50}","percentage":20}'; do
  edit=$(jq -nc --argjson rev "$revision" --argjson body "$body" '{key:"checkout",format:"json",expectedRevision:$rev} + $body')
  id=$(writer "$api/releases" --json "$edit" | jq -er .id)
  admin -X POST "$api/releases/$id/approve" | jq '{id, status, priority}'
done
writer "$api?key=checkout&labels=env=test" | jq .content
```

- **Percentages use the same set of clients.** The 10% group is always inside the 30% group. If the 10% canary has the higher priority, it gets 10% and the other gets the remaining 20%. When you end the first one, its clients move to the second, and nobody else changes.
- **A combination that reaches nobody is rejected.** For example, a 20% canary is active and you approve a 10% canary with a lower priority. Approval returns 409 `config_canary_active` and names the conflicting request.
- **Promoting one canary ends the others.** They were based on the previous stable version, so their content may no longer fit. Their status becomes `cancelled`, and the audit log records the person who promoted. To keep testing them, submit new requests based on the new stable version.
- **Cancelling one canary does not affect the others.** While any canary is active, you cannot publish, restore, or delete the configuration directly, or approve a full release.

## Revision and approval rules

- A configuration key consists of `namespaceId`, `group`, and `key`. The first two default to `public` and `DEFAULT_GROUP`. Each server cluster isolates its data.
- The database assigns stable revisions. On writes, a positive value must match the current revision. Zero requires the absence of an active version. Direct publication can omit the precondition. Requests and recovery must supply it explicitly. Direct publication of identical content and format creates no new revision.
- `percentage` accepts integers from 1 to 100 and defaults to 100. Values from 1 to 99 and `targets` apply only to updates to existing configurations. Orbit checks the baseline at submission and rechecks under the namespace write lock at review and promotion. A stale baseline returns 409. Cancel or reject the old request and resubmit against the latest version.
- A key with an active canary can [start more canaries](#run-several-canaries-at-once), but cannot publish directly, restore, or delete. An approved candidate enters stable history only after promotion. Cancelling the canary returns affected clients to the previous revision.
- Every node computes the bucket from the same namespace, group, key, and client identifier. Identifiers must be 1–200 characters after trimming and cannot contain control characters. Client identifiers and labels provide no authorization.
- Compare watch cursors for equality only. A canary cursor is `2^52 + request ID` and may decrease after cancellation or promotion. Fetch the value again after a notification and store the revision returned by the read. A watch revision of `0` means the key has been deleted or never existed.
- Approval is optional by default. With mandatory approval, direct writes, deletions, imports, and restorations return 409. Even administrators must submit requests, which another approver then approves. Enable the setting consistently across all entry nodes using the same business database. Anonymous standalone mode has only one local identity, so it cannot support independent review.

| Initial state | Action | Actor | Result |
| --- | --- | --- | --- |
| None | Submit | Writer for the target key | `pending` |
| `pending` | `approve` | An approver other than the author | `canary` below 100% or with `targets`, otherwise `published` |
| `pending` | `reject` | An approver other than the author | `rejected` |
| `pending` | `cancel` | Author | `cancelled` |
| `canary` | `promote` | An approver other than the author | `published` |
| `canary` | `cancel` | Author or original reviewer | `cancelled` |

An approver is `admin` or an account with [`approve` access](identity.en.md#set-up-approvers) to the configuration.

## Restore a deleted configuration

After deletion, `GET /configs` returns 404. The deleted list shows the deletion marker's revision, which contains no content. Read the history first and choose a source revision with content. Orbit retains the latest 30 stable changes per key. Each deletion marker occupies one of those slots.

Use `writer`, `admin`, and `api` from the earlier example. Delete the key through the approval workflow, then retrieve the most recent content.

```bash
rev=$(writer "$api?key=checkout" | jq -er .revision)
deletion=$(writer "$api/releases" --json "$(jq -nc --argjson rev "$rev" \
  '{key:"checkout",delete:true,expectedRevision:$rev}')" | jq -er .id)
admin -X POST "$api/releases/$deletion/approve" | jq .status
writer "$api/list?deleted=true&key=checkout" | jq .
sourceRow=$(writer "$api/history?key=checkout" | jq -ec '.items[0]')
```

With mandatory approval enabled, submit the source content and format as a new request. If another user recreates the key before approval, the zero revision precondition prevents an overwrite.

```bash
body=$(jq -c '{namespaceId,group,key,format,content,expectedRevision:0}' <<<"$sourceRow")
restore=$(writer "$api/releases" --json "$body" | jq -er .id)
admin -X POST "$api/releases/$restore/approve" | jq .status
```

Where direct writes are allowed, you can instead call `POST /restore` after deletion. A sample body is `{"key":"checkout","revision":7,"expectedRevision":0}`. Replace 7 with the source revision from history. To restore an existing configuration to an earlier value, set `expectedRevision` to its current stable revision.

## Bulk import and export

The console measures the UTF-8 request size including the target namespace, metadata, escaped content, and revision preconditions. Each request can contain up to 100 entries and 1 MiB. The export preview splits oversized pages into multiple JSON files in the original order. A longer destination namespace name may require another split before import. Confirm each file separately. Each request has its own transaction. If a single escaped entry still exceeds the limit, keep the file for backup only.

HTTP clients must manage batch sizes themselves. Imports check quota usage in submission order. When the namespace is near its limit, shrink existing values before expanding others.

`GET /export` returns stable versions for which the caller has content read access, in descending revision order. Each page contains up to 100 entries. Response headers `X-Orbit-Total` and `X-Orbit-Page` indicate the count and page number. Concurrent writes can move entries between pages. Use the database backup procedure for a consistent full backup.

```bash
umask 077
writer "$api/export?namespaceId=public&page=1&pageSize=50" \
  -D export.headers -o checkout.json
jq '.namespaceId="staging"' checkout.json > staging.json
```

In a target environment that allows direct publication, use an account with that access and run `writer "$api/import" --json @staging.json`. Exports include `expectedRevision: 0`. An omitted field also defaults to zero on import, so repeating an import into a namespace with the same keys fails. To replace existing data, set each entry's revision to the latest revision in the target environment. Export files contain plaintext. Restrict file access and remove them promptly.

Each batch accepts 1–100 distinct keys from the same namespace. An invalid format, insufficient access, stale baseline, or active canary on any entry prevents the entire batch from committing. A successful two-entry import returns `{"imported":2}`. The count includes unchanged entries. Each configuration is limited to 256 KiB in UTF-8 and the total request body to 1 MiB, including JSON escapes. For large files, reduce page size and split batches by byte count.

## Endpoint reference

All paths are relative to `/api/v1/configs`. Reading an individual value, reading history, and watching require content access. Listing applies permissions before counting and pagination. Metadata grants do not include values. Request bodies use JSON.

| Method and path | Input | Success |
| --- | --- | --- |
| `GET /list` | `namespaceId`, `group`, `key`, `deleted`, `page`, `pageSize` | `{total,items}` with exact group matching and key substring search. Defaults to active keys only and 50 entries per page, maximum 100 |
| `GET` at the root | Configuration key and optional `clientId` and `labels` | `{namespaceId,group,key,format,content,revision,modifiedAt}` |
| `PUT` at the root | Configuration key, `content`, optional `format` and `expectedRevision` | Published stable version |
| `DELETE` at the root | Configuration key in the query and optional `expectedRevision` | 204 |
| `POST /watch` | `{items:[{key,namespaceId,group,revision}],timeoutMs,clientId,labels}` | `{changes}` for 1–256 entries. Waits up to 30 seconds |
| `GET /history` | Configuration key | `{items}` with content in descending revision order, excluding deletion markers |
| `POST /restore` | Configuration key, `revision`, `expectedRevision` | Restored stable version |
| `POST /releases` | Configuration key, `expectedRevision`, content and format or `delete:true`, optional `percentage` and `targets` | Request details including ID and content |
| `GET /releases` | `namespaceId`, optional `before` set to the last ID on the previous page | `{items}` in descending ID order, up to 50 summaries without content |
| `GET /releases/{id}` | `namespaceId` | Request details including content |
| `POST /releases/{id}/{action}` | Query parameter `namespaceId` and no body. See the approval table for actions | Updated request details |
| `GET /export` | `namespaceId`, `group`, `key`, `page`, `pageSize` | `{namespaceId,items}` with 100 entries per page by default |
| `POST /import` | `{namespaceId,items:[{key,group,format,content,expectedRevision}]}` | `{imported}` |

Content may be an empty string but cannot contain null characters. The `json` parser enforces strict JSON and rejects duplicate properties. The `yaml` parser validates syntax with an event stream and limits collection nesting to 64 levels. An `xml` value must be a complete document with DTDs disabled. The `properties` validator checks Unicode escapes. Orbit treats `text` and `html` as raw text. Parsing preserves original whitespace and line endings. Consumers validate application field types, required fields, and ranges.

## Storage keys and rotation

`Orbit__ConfigKeys` accepts comma-separated Base64 keys. Each must decode to exactly 32 bytes. The first key encrypts new writes. The remaining keys decrypt existing data. Prefer injecting keys from your deployment system's secret manager. New databases store plaintext by default if no key is configured. When encryption is enabled, Orbit stores stable values, history, and approval content using AES-256-GCM. Alongside ciphertext, the database stores the key fingerprint, random nonce, and authentication tag needed for decryption.

1. Back up the database and original keys, pause writes, and stop nodes using the old key configuration. Avoid running with differently ordered key rings at the same time.
2. When enabling encryption for the first time, supply only the new key. When rotating, put the new key first, for example `Orbit__ConfigKeys="$newKey,$oldKey"`. Start one node and wait for `/health` to return 200. Startup migration covers only that node's server cluster. It rewrites entries encrypted with a different key or stored as plaintext in batches of up to 32 within the migration transaction.
   - **With many historical versions, this step takes minutes.** The node does not listen on its port until it finishes. See the [measured times](performance.en.md#large-data-sets). On Kubernetes, raise the `startupProbe` limit first. Otherwise the node is restarted before it finishes and starts over every time.
   - Rewriting happens only when you first enable encryption or change the first key. With an unchanged key, startup does not check the historical versions again.
3. Confirm that older versions, pending requests, and current values are readable and revisions have not changed. Migrate each other cluster sharing the database separately. If you enable cross-cluster administration, make sure every entry node has access to the target cluster's keys.
4. Start the other nodes with the same key ring. After migration, confirm that no writer still uses the old key and remove it from the live configuration. Older backups still require the old key. Keep backups and keys separate. If keys are missing, restore the original key ring before starting the server.

Encryption covers configuration content in the current business tables. Namespaces, groups, key names, reviewers, audit records, and timestamps remain visible. Manage database logs, backups, exported files, and SDK snapshots separately. Enabling encryption leaves those copies intact. Continue to use transport encryption and per-key authorization.

## Regression tests

```bash
dotnet restore Orbit.slnx --locked-mode -m:1
dotnet build Orbit.slnx --no-restore -c Release -m:1
dotnet test tests/Orbit.UnitTests --no-build -c Release --filter FullyQualifiedName~Configuration
python3 -B tests/releases.py
```

[Process tests](../tests/releases.py) cover simultaneous approvals on two nodes, approver accounts, canary assignment by percentage, IP, and label, priority between several canaries, cancellation and promotion, revision conflicts, permission filtering, batch rollback, deleted-key recovery, encryption of existing data, key rotation, and ciphertext integrity. They use temporary SQLite by default. Selecting an external test database skips tests that inspect the SQLite file directly.
