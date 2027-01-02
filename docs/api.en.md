# Orbit HTTP API

[简体中文](api.md) · **English**

[Home](../README.en.md) · [OpenAPI 3.0](openapi.en.yaml) · [Accounts & access](identity.en.md) · [Configuration releases](releases.en.md) · [C# client](client.en.md) · [Upgrade guide](upgrade.en.md)

Each request selects a server cluster first, then identifies resources by namespace and group. Use `service` for services and `key` for configuration. The paths below omit the `/api/v1` prefix. Only `/health`, `/health/live`, `/health/read`, and `/metrics` are relative to the site root.

| Task | Start here |
| --- | --- |
| Create applications, link resources, and query dependencies | [Applications API and SDK](applications.en.md) |
| Identify subscribers and stream service and configuration changes over SSE | [Live subscriptions](streams.en.md) |
| Clone configuration and inspect or adjust namespace capacity | [Cloning and quotas](capacity.en.md) |
| Check database write ownership, the Raft term, and voting members | [Write consensus](consensus.en.md) |
| Register an instance, send heartbeats, and track endpoint changes | [Registration and discovery](#registration-and-discovery) |
| Save, read, or restore a configuration | [Configuration and revisions](#configuration-and-revisions) |
| Copy a batch of configurations between namespaces | [Listing and bulk transfers](#listing-and-bulk-transfers) |
| Review a change before rolling it out gradually | [Approvals and canaries](#approvals-and-canaries) |
| Grant or revoke team access | [Sessions and accounts](#sessions-and-accounts) |
| Check readiness, retire old nodes, or inspect activity | [Operations and administration](#operations-and-administration) |

## Request conventions

- GET and DELETE accept query parameters. For requests with a body, send a UTF-8 `application/json` object with native JSON numbers and booleans. The server rejects unknown and repeated fields. Send only the fields the command accepts.
- Request bodies are limited to 1 MiB. Timestamps are Unix milliseconds. Resource identifiers must be 1–200 characters after trimming and cannot contain control characters. Encode each query value separately, including spaces and plus signs. For example, use `curl -G --data-urlencode`.
- Programs send a username and password with HTTP Basic authentication. In curl, use `-u "username:password"`. The password alone also works as `Authorization: Bearer <password>`. An explicit authorization header takes precedence over a browser session even if the header is invalid. Browsers use an HttpOnly cookie and must also send `X-Orbit: console` on protected requests other than GET.
- Server clusters and availability zones are independent. Changing the target cluster leaves the request on the same entry node.

| Field | Default | Purpose |
| --- | --- | --- |
| `X-Orbit-Cluster` header | Entry node's cluster | Authenticated administrators can target another cluster in the same database |
| `Cache-Control` header | Always the current content | Send `max-age=1` when reading a configuration or querying a service to accept content up to 1 second old, served from [node memory](architecture.en.md#reads-from-node-memory). Use it for frequent reads, and leave it out when you need to see the result of a write at once or have just been notified of a change. `lastBeat` of an instance can be up to 10 seconds old, which does not affect its health |
| `namespaceId` | `public` | Namespaces can be created explicitly or appear when resources are written. The overview defaults to the first authorized namespace for restricted accounts |
| `group` | `DEFAULT_GROUP` | Omitting this parameter when listing or exporting configurations selects all authorized groups |
| `zone` | `DEFAULT` | Instance availability zone. Names cannot contain commas |

Run the following Bash examples in order with curl, Python 3, and a local node using its default settings. Run them from the repository root, because they read the generated administrator password from `src/Orbit/data/admin-password`. They use a unique namespace to avoid overwriting existing keys.

```bash
set -e
base=http://127.0.0.1:8848/api/v1
auth="admin:$(cat src/Orbit/data/admin-password)"
ns="api-$(date +%s)-$$"
json='Content-Type: application/json'
curl -fsS -u "$auth" "$base/identity"
```

## Registration and discovery

The instance key consists of `namespaceId`, `group`, `service`, `zone`, `ip`, and `port`. Supply the IPv4 or IPv6 address and port separately. Service names cannot contain `@@`. The example registers an instance, renews its lease, discovers instances by zone, and conditionally deregisters the instance. The `stateTag` in the registration response represents the instance settings and lets administrators detect stale edits.

```bash
body="{\"namespaceId\":\"$ns\",\"service\":\"orders\",\"zone\":\"east\",\"ip\":\"127.0.0.1\",\"port\":18081}"
target="namespaceId=$ns&service=orders&zone=east&ip=127.0.0.1&port=18081"
created=$(curl -fsS -u "$auth" "$base/instances" -H "$json" -d "$body")
tag=$(printf '%s' "$created" | python3 -c 'import json,sys; print(json.load(sys.stdin)["stateTag"])')
curl -fsS -u "$auth" "$base/instances/heartbeat" -H "$json" -d "$body"
curl -fsS -u "$auth" "$base/services/instances?namespaceId=$ns&service=orders&zones=east,west&availableOnly=true"
curl -fsS -u "$auth" -X DELETE "$base/instances?$target&expectedState=$tag"
```

| Method and path | Input | Result |
| --- | --- | --- |
| POST `/instances` | Instance key and settings | 201 with the full instance. Duplicate keys return 409 |
| GET `/instances` | Instance key | 200 with the instance. Expired or missing instances return 404 |
| PATCH `/instances` | Instance key, fields to change, and optional `expectedState` | 200 with the new settings. Supplying `metadata` replaces all user metadata |
| DELETE `/instances` | Instance key and optional `expectedState` | 204 with no body |
| POST `/instances/batch` | `action` set to `register`, `update`, or `remove`, and 1–100 instance keys with settings in `items` | 200 with `count` and the resulting `items`. If any entry fails, nothing changes |
| POST `/instances/heartbeat` | Instance key and optional `expectedState` | 200 with `intervalMs`. Expired instances return 404 and mismatched settings return 409 |
| GET `/services/instances` | Service name, namespace, group, and optional `zones` and `availableOnly` | 200 with an `items` array, empty if nothing matches, and `protected`, which shows whether protection is in effect |
| GET `/services` | Namespace, group, `page`, and `pageSize` | 200 with the visible service count in `total` and service names in `items`. Defaults to page 1 with 20 entries per page, maximum 1,000 |
| GET, PUT, DELETE `/services/settings` | Namespace, group, and `service`. When saving, also `protectThreshold` and `description` | Read, save, or reset the service settings. DELETE returns 204 |

**Availability.** `weight` ranges from 0 to 10000 and defaults to 1. `enabled`, `healthy`, and `ephemeral` default to true. `metadata` is a string dictionary limited to 16 KiB of normalized JSON. Use `availableOnly=true` to select enabled, healthy instances with a positive weight. By default, discovery excludes expired instances but includes unhealthy instances until they expire. Separate multiple zones with commas.

**Lease renewal.** Schedule the next heartbeat for an ephemeral instance using the returned `intervalMs`. By default, renew every 5 seconds. After 15 seconds without a heartbeat, the instance becomes unhealthy. After 30 seconds, it expires. If you receive 404, check the entry cluster and instance key before deciding whether to register again. Set `ephemeral:false` for a persistent instance. Administrators can configure [active health checks](settings.en.md). Heartbeat timestamps and temporary health changes leave `stateTag` unchanged. Deleting and manually recreating an instance with identical settings may produce the same tag.

**Removal on disconnect.** GET `/instances/connection` keeps an SSE connection that represents an ephemeral instance. Its query parameters are the instance key and `registration`, the `orbit.registration` value in the `metadata` of the registration response. Opening the connection renews the lease once. The server then sends `ping` every 5 seconds, and the client still has to send heartbeats as usual. If the connection breaks and neither a heartbeat nor a new connection arrives within 2 seconds, the instance is removed. See the [rules and limits](discovery.en.md#remove-an-instance-right-after-a-crash). A missing instance returns 404, and a different registration returns 409.

**Managed instances** use the reserved `orbit.registration` key in `metadata`. The server assigns a new registration ID when an ephemeral registration request contains this key. The server chooses its final value. The 16 KiB limit includes both business fields and the reserved key. PATCH preserves the ID of the same ephemeral instance when you omit, clear, or replace user metadata. Attempting to change the ID returns 409. Converting an instance to persistent removes it. Use [MaintainAsync](client.en.md) and keep this key out of custom metadata.

### Manage instances in bulk

One request can handle 1–100 instances in the same namespace. Either all changes take effect or none do. The error message starts with the position of the entry that failed. A batch cannot contain the same instance twice.

```bash
curl -fsS -u "$auth" "$base/instances/batch" -H "$json" -d "{\"action\":\"register\",\"items\":[
  {\"namespaceId\":\"$ns\",\"service\":\"orders\",\"ip\":\"10.0.0.1\",\"port\":8080,\"ephemeral\":false},
  {\"namespaceId\":\"$ns\",\"service\":\"orders\",\"ip\":\"10.0.0.2\",\"port\":8080,\"ephemeral\":false}]}"
curl -fsS -u "$auth" "$base/instances/batch" -H "$json" -d "{\"action\":\"update\",\"items\":[
  {\"namespaceId\":\"$ns\",\"service\":\"orders\",\"ip\":\"10.0.0.1\",\"port\":8080,\"weight\":5},
  {\"namespaceId\":\"$ns\",\"service\":\"orders\",\"ip\":\"10.0.0.2\",\"port\":8080,\"healthy\":false}]}"
```

`update` changes only the fields you supply for each entry. `remove` skips instances that no longer exist, and `count` is the number actually removed. Every entry accepts `expectedState`, which prevents overwriting a change someone else has just made.

### Operator settings

An application registers again every time it starts and submits its own weight, enabled state, and metadata. To keep an operator's change in effect after a restart, save it with `override`. These settings take precedence over the values the application submits until you remove them with `restore`.

```bash
curl -fsS -u "$auth" "$base/instances/batch" -H "$json" -d "{\"action\":\"override\",\"items\":[
  {\"namespaceId\":\"$ns\",\"service\":\"orders\",\"ip\":\"10.0.0.1\",\"port\":8080,\"weight\":0}]}"
curl -fsS -u "$auth" "$base/instances/overrides?namespaceId=$ns&service=orders"
curl -fsS -u "$auth" "$base/instances/batch" -H "$json" -d "{\"action\":\"restore\",\"items\":[
  {\"namespaceId\":\"$ns\",\"service\":\"orders\",\"ip\":\"10.0.0.1\",\"port\":8080}]}"
```

- You can set only `weight`, `enabled`, and `metadata`. When you save again, fields you leave out keep their earlier settings. Metadata is merged with the metadata of the application, and the operator's value wins for a key that appears in both. The limit is 4 KiB.
- Saving and restoring take effect at once and notify subscribers. Renewals are not affected. When the application itself calls PATCH, it changes only the values that come back after a restore.
- Settings are stored by namespace, group, service, zone, IP, and port. They remain after the instance deregisters or expires, and you can save them before the instance registers. Where an IP address can be assigned to another application, as in Kubernetes, do not keep them for long. Restore them when you are done.
- In the list, `own` holds the values the application submitted. It is `null` if the instance has never registered. Omit `service` to list the whole namespace.
- Saving and restoring require write access to the service. The audit log records `instance.override` and `instance.restore`.
- During a rolling upgrade, nodes on the old version do not know about operator settings. Use them only after every node runs 0.0.7.

### Protection threshold

When many instances turn unhealthy at once, the cause is often the network or the registry, and the applications still work. Returning only the few healthy instances would send them all the traffic and overload them. Set a protection threshold for the service to avoid this. When the share of healthy instances falls below the threshold, queries and subscriptions with `availableOnly=true` also return unhealthy instances and set `protected: true`.

```bash
curl -fsS -u "$auth" -X PUT "$base/services/settings" -H "$json" \
  -d "{\"namespaceId\":\"$ns\",\"service\":\"orders\",\"protectThreshold\":0.6,\"description\":\"Order service\"}"
curl -fsS -u "$auth" "$base/services/instances?namespaceId=$ns&service=orders&availableOnly=true"
curl -fsS -u "$auth" -X DELETE "$base/services/settings?namespaceId=$ns&service=orders"
curl -fsS -u "$auth" "$base/instances/batch" -H "$json" -d "{\"action\":\"remove\",\"items\":[
  {\"namespaceId\":\"$ns\",\"service\":\"orders\",\"ip\":\"10.0.0.1\",\"port\":8080},
  {\"namespaceId\":\"$ns\",\"service\":\"orders\",\"ip\":\"10.0.0.2\",\"port\":8080}]}"
```

- `protectThreshold` ranges from 0 to 1. The default of 0 turns protection off. In the example, one of two instances is healthy. That is 50%, which is below 60%, so both are returned.
- The share is calculated within the zones that the request selects. It counts instances that are enabled and have a positive weight.
- Disabled, zero-weight, and expired instances are never returned. Ephemeral instances are still removed once they have been silent for longer than the expiry time, so protection helps only until then.
- You can save settings for a service that has no instances yet. It then appears in the service list.

## Configuration and revisions

A configuration key consists of `namespaceId`, `group`, and `key`. A snapshot contains the key, `format`, `content`, `revision`, and `modifiedAt`. Content can be an empty string and must fit in 256 KiB of UTF-8 without any null characters. Publication validates JSON, YAML, XML, and properties files. Orbit stores text and HTML as plain strings. JSON rejects duplicate properties, XML forbids DTDs, JSON, YAML, and XML allow at most 64 nested levels, and properties validation checks Unicode escapes.

| Method and path | Input | Result |
| --- | --- | --- |
| PUT `/configs` | Configuration key, `content`, optional `format` and `expectedRevision` | 200 with the snapshot committed by this request |
| GET `/configs` | Configuration key and optional `clientId` and `labels` | 200 with the effective snapshot. Deleted or missing keys return 404 |
| DELETE `/configs` | Configuration key and optional `expectedRevision` | 204 with no body |
| GET `/configs/history` | Configuration key | 200 with `items` in descending revision order, excluding deletion records |
| POST `/configs/restore` | Configuration key, source `revision`, and current `expectedRevision` | 200 with the effective snapshot after copying the historical content and format |
| POST `/configs/watch` | Each entry in `items` contains a configuration key and its last observed `revision`. Optional `timeoutMs`, `clientId`, and `labels` | 200 with a `changes` array |

`expectedRevision=0` requires the key to be absent. A positive value must match the current stable revision exactly. Direct publication and deletion skip this check if you omit the field. Publishing identical content and format keeps the existing revision. A format change alone creates a revision. The database allocates stable revision numbers globally, so a single key can have gaps. Orbit retains the latest 30 changes per key, counting deletions.

The example watches a newly created key from revision 0. It supplies the returned revision when deleting the key and uses that same historical revision as the restore source. Setting `expectedRevision` to 0 on restore prevents overwriting a key that someone has already recreated.

```bash
created=$(curl -fsS -u "$auth" -X PUT "$base/configs" -H "$json" \
  -d "{\"namespaceId\":\"$ns\",\"key\":\"color\",\"content\":\"blue\",\"expectedRevision\":0}")
rev=$(printf '%s' "$created" | python3 -c 'import json,sys; print(json.load(sys.stdin)["revision"])')
curl -fsS -u "$auth" "$base/configs/watch" -H "$json" \
  -d "{\"items\":[{\"namespaceId\":\"$ns\",\"key\":\"color\",\"revision\":0}],\"timeoutMs\":0}"
curl -fsS -u "$auth" -X DELETE "$base/configs?namespaceId=$ns&key=color&expectedRevision=$rev"
curl -fsS -u "$auth" "$base/configs/list?namespaceId=$ns&deleted=true"
curl -fsS -u "$auth" "$base/configs/restore" -H "$json" \
  -d "{\"namespaceId\":\"$ns\",\"key\":\"color\",\"revision\":$rev,\"expectedRevision\":0}"
```

Watch 1–256 entries per request. The wait time is 0–30000 milliseconds, defaulting to 30000. With no changes, the response is `{"changes":[]}`. A deleted key has `revision: 0, deleted: true`. Update your local revision only after successfully fetching and applying the new snapshot. Long polling reports current differences and cannot replay every intermediate change.

`labels` is used by [canaries that target labels](releases.en.md#target-ips-or-labels). In a query string, write `labels=region=hz,env=test`. In the watch body, use an object such as `{"region":"hz","env":"test"}`. Send at most 16 labels. Names and values are 1–64 characters each and cannot contain commas or equals signs.

The `X-Orbit-Captured-At` response header appears only while the database is unavailable. It means that the content comes from a copy in the node's memory, and its value is the time when that copy was last checked against the database. See [Keep reading configuration during a database outage](operations.en.md#keep-working-during-a-database-outage).

## Listing and bulk transfers

| Method and path | Parameters | Result |
| --- | --- | --- |
| GET `/configs/list` | `namespaceId`, exact `group`, key substring `key`, text in the content `content`, `page`, `pageSize`, and `deleted` | Defaults to 50 entries per page. Returns `total` and metadata in `items`. `deleted=true` selects only keys that remain deleted |
| GET `/configs/export` | Same as listing, except deleted entries cannot be queried | Defaults to 100 entries per page. Returns `namespaceId` and `items` with content. Headers `X-Orbit-Total` and `X-Orbit-Page` identify the total readable count and current page |
| POST `/configs/import` | One `namespaceId` and 1–100 entries in `items` | Returns `imported`. A duplicate key, missing write access, or invalid entry rolls back the entire batch |
| POST `/configs/delete` | One `namespaceId` and 1–100 entries in `items`, each with `key` and its current `expectedRevision` | Returns `deleted`. If any entry has changed, has an active canary, or is not writable, everything is kept |
| PUT `/configs/description` | `namespaceId`, `group`, `key`, `description` | Returns the saved description. Send an empty string to remove it |

Listing and export start at page 1 and accept at most 100 entries per page. Export skips keys for which you can read only metadata. It uses stable versions and sets `expectedRevision` to 0 on every entry. Omitting this field on import also allows only new keys. To overwrite a key, explicitly supply its current revision in the target database. If writes occur during a multi-page transfer, compare the source and target inventories. Large values can make a single export page exceed 1 MiB. Split it before importing. The example copies the restored configuration to a new namespace and passes the content through a pipeline.

```bash
set -o pipefail
curl -fsS -u "$auth" "$base/configs/export?namespaceId=$ns&pageSize=10" |
  python3 -c 'import json,sys; d=json.load(sys.stdin); d["namespaceId"]+="-copy"; print(json.dumps(d))' |
  curl -fsS -u "$auth" "$base/configs/import" -H "$json" --data-binary @-
curl -fsS -u "$auth" "$base/configs?namespaceId=$ns-copy&key=color"
```

### Search by content

Use `content` to find configurations whose content includes a piece of text. `match` on each entry gives the line number and the line of the first hit. Long lines keep only 160 characters around it.

```bash
curl -fsS -u "$auth" -G "$base/configs/list" --data-urlencode "namespaceId=$ns" --data-urlencode "content=blue"
```

- The search is case-sensitive, allows up to 200 characters, and stays within one line. It combines with `group` and `key`, but not with `deleted`.
- It covers only configurations you can read. Entries you can see only as metadata are left out of both the list and the total.
- With [content encryption](releases.en.md#storage-keys-and-rotation), the server decrypts entries one by one to compare them. One search covers at most 5000 entries. Beyond that, specify a group or key first.
- The text appears in the request URL, and proxies may write it to access logs. Do not use it to search for passwords.

### Configuration descriptions

A description records what a configuration is for and who owns it, in up to 400 characters. It is not part of the content. Editing it creates no revision and notifies no watchers. Mandatory approvals apply only to content, so descriptions can be edited directly, and each edit is audited.

`PUT /configs` and imports also accept `description`. Omit it to keep the current one. Exports, clones, and backups carry descriptions, and a restored configuration still has its description.

Descriptions stay in plain text even when content is encrypted, and accounts with metadata access can read them. Do not put passwords in them.

## Approvals and canaries

`GET /identity` reports the entry cluster's `requireApproval` setting. When approvals are mandatory, direct publication, deletion, import, and restoration return 409. An account with write access to the target key submits a request, and another approver handles it. An approver is `admin` or an account with [`approve` access](identity.en.md#set-up-approvers) to the key. Nobody can approve their own request.

| Method and path | Input and constraints |
| --- | --- |
| POST `/configs/releases` | Supply the content to publish and the required `expectedRevision`. To delete, set `delete:true` and omit `content`. `percentage` defaults to 100. Values from 1 to 99 are valid only for updates to existing keys. `targets` names [IPs and labels that get the candidate first](releases.en.md#target-ips-or-labels). `percentage` can then be 0 to 99 and defaults to 0. A canary can set its [checking order](releases.en.md#run-several-canaries-at-once) with `priority`, from 1 to 100, default 50 |
| GET `/configs/releases` | Supply `namespaceId`. Returns readable request summaries in `items`, newest ID first. For the next page of up to 50 entries, pass `before=<last ID on the previous page>` |
| GET `/configs/releases/{id}` | Supply `namespaceId` to get request details and candidate content |
| POST `/configs/releases/{id}/approve` | An approver approves a pending request. A full release takes effect immediately. A gradual release enters `canary` |
| POST `/configs/releases/{id}/reject` | An approver rejects a pending request |
| POST `/configs/releases/{id}/promote` | An approver makes the canary version stable. Other canaries of the same key end |
| POST `/configs/releases/{id}/cancel` | The original author or reviewer can cancel a pending request or active canary while they still have write or approve access. The stable value remains unchanged during the canary |

For all four state transitions, pass `namespaceId` in the query string and omit the body. Approval and promotion recheck the stable version. If the baseline is stale, review the changes and submit a new request. A key can have [up to 10 canaries at once](releases.en.md#run-several-canaries-at-once). Use the same `clientId` and `labels` for reads and watches to get the same canary assignment. Omitting both selects the stable version. Compare canary revision numbers only for equality. The value can decrease after cancellation or promotion.

This example needs two accounts. Set `ORBIT_WRITER` to the password of a non-administrator that can write to the default group in `public`, and `ORBIT_ADMIN` to the administrator password. The example approves a new key, approves and cancels a 10% canary, then approves deletion of the example key.

```bash
set -e
base=http://127.0.0.1:8848/api/v1
key="sample-$(date +%s)-$$"
writer="Authorization: Bearer ${ORBIT_WRITER:?Set the writer password}"
admin="Authorization: Bearer ${ORBIT_ADMIN:?Set the administrator password}"
submit_release() {
  curl -fsS "$base/configs/releases" -H "$writer" -H 'Content-Type: application/json' \
    -d "{\"key\":\"$key\",$1}" |
    python3 -c 'import json,sys; print(json.load(sys.stdin)["id"])'
}
first=$(submit_release '"expectedRevision":0,"content":"blue"')
curl -fsS -X POST "$base/configs/releases/$first/approve" -H "$admin"
rev=$(curl -fsS "$base/configs?key=$key" -H "$writer" |
  python3 -c 'import json,sys; print(json.load(sys.stdin)["revision"])')
trial=$(submit_release "\"expectedRevision\":$rev,\"content\":\"green\",\"percentage\":10")
curl -fsS -X POST "$base/configs/releases/$trial/approve" -H "$admin"
curl -fsS "$base/configs?key=$key&clientId=worker-7" -H "$writer"
curl -fsS -X POST "$base/configs/releases/$trial/cancel" -H "$writer"
cleanup=$(submit_release "\"expectedRevision\":$rev,\"delete\":true")
curl -fsS -X POST "$base/configs/releases/$cleanup/approve" -H "$admin"
```

## Sessions and accounts

| Method and path | Behavior |
| --- | --- |
| POST `/session` | Personal and deployment accounts submit `username` and `password`. Returns the username and role and sets a four-hour cookie. Limited to 12 attempts per source IP per minute |
| DELETE `/session` | Clears the current browser cookie and returns 204 |
| GET, POST `/accounts` | Authenticated administrators list accounts or create personal and service accounts. Creation returns 201 with the new password |
| PUT `/accounts/{username}` | Replace all grants and the enabled state using the account `version` |
| POST `/accounts/{username}/rotate` | Change the password and revoke old sessions using `version` |
| POST `/accounts/{username}/revoke` | Revoke the password and all sessions using `version` |

Grants combine namespace, group, resource type, and name. Service accounts can only call the API and cannot sign in to the console. See [Accounts & access](identity.en.md) for complete request examples and instructions for reactivating a disabled account.

## Operations and administration

| Method and path | Visibility and result |
| --- | --- |
| GET `/health` (site root) | Public readiness check covering node renewal, database session ownership, and lease validity. Returns 200 when ready and 503 otherwise |
| GET `/health/live` (site root) | Public liveness check that never uses the database. Returns 200 as long as the process responds |
| GET `/health/read` (site root) | Public read check. Returns 200 when the node is ready or can serve configuration from its in-memory copy, and 503 otherwise. `status` is `UP` or `DEGRADED` |
| GET `/metrics` (site root) | Administrators read Prometheus text metrics from the entry process |
| GET `/identity` | Entry node's `clusterId`, `nodeId`, `version`, and `requireApproval`, independent of the cluster selection header |
| GET `/overview` | Returns authorized instances and configuration metadata for `namespaceId`, the namespace list, identity, and grants. Only administrators receive node details and the 100 latest audit entries. Read configuration content by key |
| GET `/clusters` | Returns an array containing `clusterId`, `onlineNodes`, and `totalNodes`. Authenticated administrators can list clusters with node records in the same database |
| PUT, DELETE `/namespaces` | Administrators create a namespace or update its description, or delete an empty namespace by `namespaceId`. Success returns 204. Deletion permanently removes the namespace's quota, configuration history, and finished release requests, and keeps audit entries. The default namespace cannot be deleted |
| GET `/audit` | Administrators page through audit entries for a namespace, newest first. Defaults to 50 entries per page, with a maximum `pageSize` of 200. Pass the previous `nextBefore` as `before` and stop when it is null |
| GET `/alerts` | Administrators read the local `nodeId`, renewal status `ready`, and current alerts in `items` |
| DELETE `/nodes` | Administrators retire an offline node by `nodeId`. Returns 204 on success or 409 if the node is still online |
| POST `/nodes/drain`, `/nodes/balance` | Administrators [move the long-lived connections of a node, or balance them across nodes](operations.en.md#move-long-lived-connections) |
| GET, PUT, DELETE `/runtime-settings` | Administrators [change log levels, traffic limits, and some switches without a restart](operations.en.md#change-settings-without-a-restart). PUT replaces the settings, DELETE restores the startup settings, and `nodeId` selects one node |

## Error handling

Use the `X-Trace-Id` response header to correlate requests with server logs. Errors use `application/problem+json`. Branch on `code`, listed in [error codes](errors.en.md), and fall back to the HTTP status for unfamiliar values. The `detail` field is for operators. Successful 204 responses have no JSON body. After a write timeout, check server state before retrying to avoid duplicate submissions.

| Status | Next step |
| --- | --- |
| 400, 413, 415 | Check parameters and syntax, byte limits, and Content-Type |
| 401, 403 | For 401, check the username and password. For 403, check resource grants, the target cluster, request origin, and console header. Behind an HTTPS proxy, also [register the proxy](operations.en.md#access-through-an-https-reverse-proxy) |
| 404, 405 | Confirm that the resource exists, the ephemeral instance has not expired, and the method is correct |
| 409 | Read the latest revision, instance settings, account version, or request state again. Check the approval policy and whether a namespace must be empty |
| 429, 503 | Wait for the next login window after rate limiting. Check readiness and alerts for an unavailable node or storage failure |
