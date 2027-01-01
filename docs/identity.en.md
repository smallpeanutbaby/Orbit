# Grant access to users and services

[简体中文](identity.md) · **English**

[Home](../README.en.md) · [HTTP API](api.en.md) · [Deployment settings](settings.en.md) · [OpenAPI](openapi.en.yaml)

Suppose the orders service needs to renew its own instances in the `shop` namespace and read the `limits` configuration. Two rules give it precisely those permissions. The service cannot change configuration or see other services in the group. To attribute each action to a person, create a separate `person` account for each user.

## Verify grants and revocation in one terminal

Run this example from the repository root with Bash, Python 3, curl, and the .NET 10 SDK. The test node listens only on local port 18848 and uses a temporary SQLite directory. Start in a terminal with no other `Orbit__*` variables set and complete a Release build first. Orbit returns an account password only once, when the account is created or its password is changed. It is in the `token` field of the response. The demo holds it in process memory and removes test data on exit.

```bash
dotnet build src/Orbit/Orbit.csproj -c Release
(
  set -eu
  work=$(mktemp -d)
  export Orbit__AdminToken=$(python3 -c 'import secrets; print(secrets.token_hex(32))')
  export Orbit__DataDirectory="$work/data"
  export ASPNETCORE_URLS=http://127.0.0.1:18848
  dotnet src/Orbit/bin/Release/net10.0/Orbit.dll >"$work/server.log" 2>&1 &
  server=$!
  trap 'kill "$server" 2>/dev/null || true; wait "$server" || true; rm -rf "$work"' EXIT
  curl -fs --retry 30 --retry-connrefused --retry-delay 1 "$ASPNETCORE_URLS/health"
  python3 - <<'PY'
import base64, json, os
from urllib.error import HTTPError
from urllib.request import Request, urlopen

admin = os.environ["Orbit__AdminToken"]
base = os.environ["ASPNETCORE_URLS"] + "/api/v1"

def call(method, path, body=None, account=("admin", admin), expected=200):
    payload = None if body is None else json.dumps(body).encode()
    basic = base64.b64encode(":".join(account).encode()).decode()
    headers = {"Authorization": "Basic " + basic, "Content-Type": "application/json"}
    try:
        response = urlopen(Request(base + path, payload, headers, method=method), timeout=5)
    except HTTPError as error:
        response = error
    with response:
        assert response.status == expected, (path, response.status)
        print(method, path, response.status)
        return json.load(response)

scope = {"namespaceId": "shop", "group": "production"}
limits = dict(scope, key="limits", content="50", expectedRevision=0)
call("PUT", "/configs", limits)
issued = call("POST", "/accounts", {
    "username": "order-worker",
    "kind": "service",
    "grants": [
        dict(scope, resource="service", name="orders", access="write"),
        dict(scope, resource="config", name="limits", access="read")
    ]
}, expected=201)
worker = ("order-worker", issued["token"])
host = dict(scope, service="orders", ip="127.0.0.1", port=9000)
call("POST", "/instances", host, worker, 201)
call("POST", "/instances/heartbeat", host, worker)
value = call("GET", "/configs?namespaceId=shop&group=production&key=limits", account=worker)
assert value["content"] == "50"
call("PUT", "/configs", limits, worker, 403)
call("POST", "/instances", dict(host, service="billing"), worker, 403)
call("POST", "/accounts/order-worker/revoke", {"version": issued["account"]["version"]})
call("GET", "/overview", account=worker, expected=401)
PY
)
```

The first 403 shows that the account has only read access to configuration. The second 403 indicates that the service name does not match. After revocation, the next call returns 401. If you change the account to `kind: person`, you can sign in to the console with the username and password. Service accounts can only call the API.

## Define grants

Every condition within a rule must match. Multiple rules grant the union of their permissions. An exact rule cannot narrow the scope of a broader wildcard rule. Grant up to 64 rules directly to an account. At least one is required unless the account uses [roles](#reuse-permissions-with-roles). Each target can appear once, plus one more `approve` rule. Names are case-sensitive.

| Field | Accepted values | Example |
| --- | --- | --- |
| `namespaceId` | A specific namespace. The wildcard `*` is invalid | `shop` covers only that namespace |
| `group` | An exact group or a standalone `*` | `DEFAULT_GROUP` covers only the default group |
| `resource` | `config` or `service` | A service and a configuration with the same name require separate grants |
| `name` | An exact key name, a service name, or a standalone `*` | `orders` covers every zone and endpoint of that service. `orders-*` matches only the literal name |
| `access` | `metadata`, `read`, `approve`, or `write` | See the next table |

| Access | Configuration | Services |
| --- | --- | --- |
| `metadata` | View key name, format, revision, and modification time in lists or the overview | Unsupported |
| `read` | Includes metadata, content, history, watches, exports, and release requests | List services by page, read endpoints, and discover instances |
| `approve` | Includes read access. Approve, reject, and promote other people's requests, without changing configuration | Unsupported |
| `write` | Includes read access, publication, deletion, restoration, import, and request submission. Direct changes still follow the approval policy | Includes read access, registration, editing, renewal, and deregistration |

`overview.role` reflects the highest permission granted. If any rule allows writes, the console displays `writer`. An account that can approve but not write is shown as `approver`. Orbit still checks each operation against the specific resource. Imports and batch watches check every key and reject the entire request if any key falls outside the caller's grants. The overview and lists filter by permission. The service catalog applies filters before counting. For dynamic accounts, omitting `namespaceId` on the overview selects the first granted namespace. Other business APIs still default to `public`. Grants refer to namespace names, so recreating a deleted namespace with the same name also restores a match for old rules. Remove associated grants when retiring a namespace.

## Reuse permissions with roles

When several people or applications need the same access, put the rules in a role and assign the role to each account. Later, change the role and every account that uses it follows. Available from 0.0.5.

In the console, open **Accounts & access** and select **New role** at the bottom of the page. Enter a role name and its grants. When you create or edit an account, select the roles it needs. You can also call the API:

```json
POST /api/v1/roles
{
  "name": "order-editor",
  "description": "Order team configuration changes",
  "grants": [
    {"namespaceId": "shop", "group": "*", "resource": "config", "name": "*", "access": "write"}
  ]
}
```

```json
POST /api/v1/accounts
{"username": "lin.chen", "kind": "person", "roles": ["order-editor"]}
```

- **Rules add up.** An account can use up to 16 roles and still have rules of its own. For the same resource, the higher access applies. Roles and direct grants can total 256 rules.
- **Changes apply immediately.** Accounts with the role follow the new access on every node, for queries, writes, and open long-lived connections. A connection that still has enough access stays open.
- **Passwords stay the same, but browsers must sign in again.** Applications keep their password. People who are signed in to the console are signed out, and see the new access after signing in.
- **A role in use cannot be deleted.** The server returns 409 `role_in_use`. Remove the role from its accounts first.
- **Roles cannot grant administrator access.** Only `admin` can manage accounts, roles, and clusters.

Roles belong to a cluster and do not affect other clusters. Creating, changing, and deleting a role is recorded in the audit log of the target cluster's `public` namespace.

## Set up approvers

Give each approver their own account. They no longer share the `admin` password, and requests and audit records show who approved each change. Available from 0.0.4.

In the console, open **Accounts & access**, create a user, and choose **Read and approve**. You can also call `POST /accounts`:

```json
{
  "username": "lin.chen",
  "kind": "person",
  "grants": [
    {"namespaceId": "shop", "group": "*", "resource": "config", "name": "*", "access": "approve"}
  ]
}
```

- **People who only approve** need just `approve`. They can view configurations and requests, but cannot change configurations or submit requests.
- **People who both edit and approve** need one `write` rule and one `approve` rule for the same target. Team members can then approve each other's changes.
- **Nobody can approve their own request**, including `admin`.
- `admin` can approve every configuration. `writer` and accounts with only `write` cannot approve.

To require approval for every change, also set [`Orbit__RequireApproval=true`](settings.en.md#authentication-authorization-and-approval).

## Administrator account

The administrator username is always `admin`. The password comes from the first of these that applies:

1. If `Orbit__AdminToken` is set, its value is the password. Nodes that use an external database must set it, with the same value on each node.
2. Otherwise, with SQLite, the server generates a password on first start, writes it to the startup log, and saves it in the `admin-password` file in the data directory. Later starts keep using the file and do not print the password.

To change the administrator password, change `Orbit__AdminToken` or the contents of `admin-password`, then restart the node. The password must be 24 to 512 non-whitespace ASCII characters. If you delete the file, the next start generates a new password. Anyone who can read this file has administrator access. Keep it readable only by the server's user, and protect backups of the data directory in the same way.

## Supply the username and password in an application

Create a service account for each application, then give the application its username and password:

| Integration | Where to set them |
| --- | --- |
| `OrbitHub.Extensions` | The `OrbitClient__Username` and `OrbitClient__Password` environment variables |
| Other .NET code, Java, Go, Python, or Node.js | Pass them when you create the client. See the [C# client](client.en.md) and [other SDKs](sdks.en.md) |
| Direct HTTP calls | Standard HTTP Basic authentication, for example `curl -u "username:password"` |
| Tools that accept a single value, such as Prometheus | `Authorization: Bearer <password>`, without a username |

The username and password must belong to the same account. Otherwise the server returns 401.

## Manage passwords and sessions

To manage accounts, sign in as `admin`. Account management is unavailable when [authentication is turned off](settings.en.md#authentication-authorization-and-approval). Dynamic accounts belong to the target cluster. Authentication looks them up only in the entry cluster that receives the request. An authenticated administrator can use `X-Orbit-Cluster` to manage another cluster in the same database. A dynamic account works only in its own cluster.

| Path (prefix `/api/v1`) | Input | Result |
| --- | --- | --- |
| GET `/accounts` | None | `items` lists accounts and their current `version` without passwords or digests |
| POST `/accounts` | `username`, `kind`, and `grants` or `roles` | 201 with `account` and the password in `token` |
| PUT `/accounts/{username}` | `version`, `enabled`, the complete `grants` list, optional `roles` | Replaces grants, keeps the current roles if `roles` is omitted, and returns the updated account. Existing browser tickets expire immediately |
| POST `/accounts/{username}/rotate` | `version` | Returns `account` and the new password in `token`. Invalidates the old password and tickets |
| POST `/accounts/{username}/revoke` | `version` | Returns the account profile and invalidates the password and all tickets. Grants remain intact |
| GET `/roles` | None | `items` lists roles, their current `version`, and the accounts that use them |
| POST `/roles` | `name`, `grants`, optional `description` | 201 with the new role |
| PUT `/roles/{name}` | `version`, the complete `grants` list, optional `description` | Replaces the description and grants, and updates every account with the role |
| DELETE `/roles/{name}` | Query parameter `version` | 204, or 409 while an account still uses the role |

Usernames must contain 1–64 lowercase ASCII letters, digits, periods, underscores, or hyphens, starting with a letter or digit. The deployment reserves `admin`, `writer`, and `reader`. Account names and types are immutable. Keeping disabled accounts prevents name reuse from making audit history ambiguous. Account changes check the version. On 409, read the account again and compare grants.

- **Grant changes only.** The current password remains valid. Orbit applies the new permissions to the next request. In-flight requests that already passed authorization may complete.
- **Disabling an account** clears its password digest. After reactivation, `hasCredential` remains false. Call `rotate` before using the account again.
- **Browser sessions** have a fixed four-hour lifetime. Signing out clears the current browser's cookie only. To share sessions across nodes, use the same cluster name and administrator password, and share `Orbit__KeyDirectory`. Every request rechecks the account version. When changing the administrator password, update and restart all nodes together. Updated nodes reject older tickets.
- **Audit records** identify business operations by username. Orbit records account management actions in the target cluster's `public` namespace. Query them with `GET /api/v1/audit?namespaceId=public`. Requests made with a deployment role can be traced only to that role. The optional `Orbit__WriterToken` and `Orbit__ReaderToken` cover the entire entry cluster. Remove those shared roles when isolating teams.
- **Password delivery.** The password is shown once. Send it over a protected channel. The server generates it from 32 random bytes, and you cannot choose it yourself. The database stores only a SHA-256 digest. Account profiles and audit records contain no passwords. Restoring an older database backup also restores the grants and digests from that point in time. Review account deactivations and rotate affected credentials before reopening traffic.

## Implementation and regression tests

[Resource matching](../src/Orbit.Domain/Identity/Permissions.cs) defines permission semantics. The [identity service](../src/Orbit.Application/Identity/IdentityService.cs) handles issuance and session versions. The [Dapper store](../src/Orbit.Infrastructure/Identity/IdentityStore.cs) updates accounts and roles and records audit entries in one transaction. [Request middleware](../src/Orbit/Security/ScopeMiddleware.cs) resolves identity and cluster selection. After a Release build, run `python3 tests/identity.py`. Three test processes verify permission changes across nodes, the effect of role changes on queries, writes, and long-lived connections, cluster isolation, concurrent version conflicts, and pagination totals after authorization.
