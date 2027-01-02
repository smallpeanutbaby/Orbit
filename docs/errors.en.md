# Error codes

[中文](errors.md) · [HTTP API](api.en.md) · [C# SDK](client.en.md)

Every error response uses `application/problem+json`, and `code` identifies the cause. For example, updating a configuration with an outdated revision returns:

```json
{
  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.10",
  "title": "Conflict",
  "status": 409,
  "detail": "配置已变化，请刷新后再提交。",
  "code": "config_changed"
}
```

- Branch on `code` in programs. `detail` is for people to read, is written in Chinese, and may be reworded.
- Once released, a code keeps its name and HTTP status.
- New versions may add codes. If a value is unfamiliar or `code` is missing, fall back to the HTTP status. Errors from older servers and intermediate proxies have no `code`.

The C# SDK exposes the code as `OrbitException.Code`. [OrbitErrorCodes](../src/Orbit.Client/OrbitErrorCodes.cs) defines a constant for each code below:

```csharp
try
{
    await client.Configs.PutAsync(key, content, "json", expectedRevision: revision);
}
catch (OrbitException ex) when (ex.Code == OrbitErrorCodes.ConfigChanged)
{
    // Read the current version, merge, and submit again.
}
catch (OrbitException ex) when (ex.Code == OrbitErrorCodes.ApprovalRequired)
{
    // Submit a release request instead.
}
```

## Requests and access

| Code | Status | Cause and next step |
| --- | --- | --- |
| `invalid_request` | 400 | A parameter is missing, malformed, or out of range. Fix the request based on `detail`. Do not retry it unchanged |
| `authentication_disabled` | 400 | Authentication is off on this server, so sign-in is unnecessary |
| `authentication_required` | 401 | The username and password are missing or wrong, or the session has ended. Check the account the application uses, or sign in to the console again |
| `invalid_credentials` | 401 | The sign-in username or password is wrong |
| `permission_denied` | 403 | The account lacks the required access to this resource. Ask an administrator to update its grants |
| `admin_required` | 403 | Only administrators can do this. Account and cross-cluster management also return this code when authentication is off |
| `local_access_only` | 403 | The server accepts local requests only. Set [`Orbit__AllowRemote`](settings.en.md) before connecting remotely |
| `cross_site_request` | 403 | The request came from another site, or a write using a cookie lacks `X-Orbit: console` |
| `proxy_not_trusted` | 403 | The browser used HTTPS but the server received HTTP. [Register the trusted proxy](operations.en.md#access-through-an-https-reverse-proxy) |
| `endpoint_not_found` | 404 | No endpoint matches this address. Check the path and server version |
| `method_not_allowed` | 405 | The endpoint does not support this HTTP method |
| `request_timeout` | 408 | The request body did not arrive in time |
| `request_too_large` | 413 | The request body exceeds the server limit. Split it into batches |
| `unsupported_media_type` | 415 | Writes require `application/json` encoded as UTF-8 |
| `rate_limited` | 429 | For sign-in, wait a minute and try again. On other endpoints, the node exceeded its [traffic limits](operations.en.md#limit-the-traffic-of-a-node). The request was not executed, so use another node or retry later |

## Configuration and releases

| Code | Status | Cause and next step |
| --- | --- | --- |
| `config_content_invalid` | 400 | The content does not parse in the selected format or contains a null character. `detail` gives the line number for syntax errors |
| `config_not_found` | 404 | The configuration does not exist |
| `config_revision_not_found` | 404 | The historical revision does not exist or has been removed |
| `release_not_found` | 404 | The release request does not exist |
| `config_changed` | 409 | The supplied revision is out of date. On creation, the key already exists. Read it again and compare before resubmitting |
| `config_unchanged` | 409 | The candidate matches the current configuration, so no request is needed |
| `config_canary_active` | 409 | A canary is active, so the configuration cannot be changed directly. Promote or cancel it first. When you approve a canary, this means it conflicts with [another canary](releases.en.md#run-several-canaries-at-once) or the limit is reached. Follow the message |
| `approval_required` | 409 | This cluster requires approval. [Submit a release request](releases.en.md) instead |
| `quota_exceeded` | 409 | The key count or total size exceeds the [namespace quota](capacity.en.md) |
| `release_state_conflict` | 409 | The request is closed or its state does not allow this action. Read it again |
| `release_actor_not_allowed` | 409 | This account cannot act on the request, for example to approve its own submission. Use another account |
| `config_too_large` | 413 | A configuration exceeds 256 KiB |

## Service instances

| Code | Status | Cause and next step |
| --- | --- | --- |
| `instance_not_found` | 404 | The instance does not exist or its lease has expired. If a heartbeat returns this code, register again |
| `instance_exists` | 409 | An instance is already registered at this address. Edit it or wait for the old lease to expire |
| `instance_changed` | 409 | `expectedState` is out of date. Read the instance again |
| `instance_registration_locked` | 409 | `orbit.registration` cannot be changed on an instance managed by the SDK |
| `metadata_too_large` | 413 | Instance metadata exceeds 16 KiB, or metadata in operator settings exceeds 4 KiB |

## Applications

| Code | Status | Cause and next step |
| --- | --- | --- |
| `application_not_found` | 404 | The application does not exist or is not visible to this account |
| `application_changed` | 409 | `expectedState` is out of date. On creation, the application already exists. Read it again |
| `application_in_use` | 409 | Other applications still depend on this one. Remove those dependencies before deleting it |
| `application_dependency_missing` | 409 | A dependency is missing from the namespace. Create it first |
| `application_service_taken` | 409 | The service belongs to another application. Unlink it there first |

## Accounts

| Code | Status | Cause and next step |
| --- | --- | --- |
| `account_not_found` | 404 | The account does not exist |
| `account_exists` | 409 | The username is taken |
| `account_changed` | 409 | The supplied `version` is out of date. Read the account again |
| `account_disabled` | 409 | The account is disabled. Enable it before changing its password |
| `role_not_found` | 404 | The custom role does not exist. Create it before assigning it |
| `role_exists` | 409 | The role name is already taken |
| `role_changed` | 409 | The submitted `version` is out of date. Read the role again |
| `role_in_use` | 409 | Accounts still use this role. Remove it from them before deleting it |

## Namespaces and clusters

| Code | Status | Cause and next step |
| --- | --- | --- |
| `namespace_not_found` | 404 | The namespace does not exist |
| `namespace_not_empty` | 409 | The namespace still has applications, services, configurations, or active requests. Remove them before deleting it |
| `namespace_protected` | 409 | The default namespace cannot be deleted |
| `node_not_found` | 404 | The server node does not exist |
| `node_not_movable` | 409 | The node is offline or too old, or no other online node can take its long-lived connections. Start another node before moving them |
| `node_online` | 409 | The node is online. Stop it and wait until it is offline before retiring it |
| `cluster_not_found` | 404 | The target cluster is not registered |
| `cluster_mismatch` | 409 | The entry node has a different release policy, key, or consensus group than the target cluster. Use a node in that cluster |

## Server state

| Code | Status | Cause and next step |
| --- | --- | --- |
| `internal_error` | 500 | An unexpected error. Use `X-Trace-Id` to find it in the server logs |
| `node_not_ready` | 503 | The node has not joined the cluster yet, or is moving its connections out before it stops. Use another node |
| `storage_unavailable` | 503 | The database is temporarily unavailable. Try again later. For writes, first check whether the change was applied |
| `write_not_confirmed` | 503 | Database write ownership could not be confirmed, so the write was rolled back. Check the [consensus group](consensus.en.md) |
