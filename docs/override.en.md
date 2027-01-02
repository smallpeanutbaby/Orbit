# Local override file

[简体中文](override.md) · **English**

[Service discovery](discovery.en.md) · [C# client](client.en.md) · [SDKs for other languages](sdks.en.md) · [Operations guide](operations.en.md)

When Orbit is completely unavailable, or holds a wrong address or configuration that cannot be corrected right away, an operator can write service addresses and configuration to a JSON file. Turn on the switch in the file and applications use its content within a second or two, with no restart and no code change. Turn the switch off and they go back to Orbit.

You do not need it day to day. An application that loses its connection to Orbit already keeps what it last received. The file helps in these cases:

- Orbit is down for a long time and some instances get new addresses.
- A new application has to start while Orbit is down and has no [offline snapshot](#how-it-relates-to-other-protection).
- One application has to use specific addresses or configuration now, without affecting the others.

## Set the file path

| Integration | Setting |
| --- | --- |
| `AddOrbit` | `"OrbitClient": { "OverrideFile": "/etc/orders/orbit-override.json" }` in configuration |
| C# client | `new OrbitClient(...) { Overrides = new OverrideFile("/etc/orders/orbit-override.json") }` |
| Java | `OrbitClient.builder(...).overrideFile(Path.of("/etc/orders/orbit-override.json"))` |
| Go | `orbit.Options{OverrideFile: "/etc/orders/orbit-override.json"}` |
| Python | `OrbitClient(..., override_file="/etc/orders/orbit-override.json")` |
| Node.js | `new OrbitClient({..., overrideFile: '/etc/orders/orbit-override.json'})` |

Without a path the feature is off. The file does not have to exist yet. It is read as soon as it appears. .NET needs OrbitHub.Client 0.0.3 or later.

## File format

Every language uses the same format.

```json
{
  "enabled": true,
  "services": [
    {
      "namespaceId": "public",
      "group": "DEFAULT_GROUP",
      "service": "orders-api",
      "instances": [
        { "ip": "10.0.0.11", "port": 8080 },
        { "ip": "10.0.0.12", "port": 8080, "weight": 2, "zone": "hz", "metadata": { "version": "2" } }
      ]
    }
  ],
  "configs": [
    { "key": "payment.json", "content": { "timeoutSeconds": 5 } },
    { "key": "orders.yaml", "format": "yaml", "content": "pageSize: 20\n" }
  ]
}
```

| Field | If omitted | Meaning |
| --- | --- | --- |
| `enabled` | `false` | The switch. When it is `false`, nothing in the file is used |
| `namespaceId`, `group` | `public`, `DEFAULT_GROUP` | Where the service or configuration belongs. **The client's own default namespace does not apply here**, so write it out for anything outside `public` |
| `service` | Required | Service name |
| `instances` | Required | All instances. An empty array means no instance is available |
| `ip`, `port` | Required | Instance address |
| `weight`, `zone`, `metadata` | `1`, `DEFAULT`, empty | Same meaning as when registering an instance. An instance with weight 0 receives no traffic |
| `key` | Required | Configuration key |
| `content` | Required | Configuration content. JSON can be written directly as an object or array |
| `format` | See meaning | Required when the content is a string, and must match the format in Orbit. Always `json` when the content is an object or array |

The file is UTF-8 and at most 16 MiB. Unknown fields are ignored, so you can use them for notes.

## Steps

**1. Prepare in advance.** Deploy the file with the application and set `enabled` to `false`. The application checks the whole file when it starts. An error stops the startup and names its position, so you do not discover it during an incident.

This script creates the file while Orbit is healthy. It needs `curl` and `jq`. Run it on a schedule to keep the file current. The account only needs read access.

```bash
base=http://127.0.0.1:8848
auth="username:password"
ns=public
group=DEFAULT_GROUP

service() {
  curl -fsS -u "$auth" -G "$base/api/v1/services/instances" -d availableOnly=true \
    --data-urlencode "namespaceId=$ns" --data-urlencode "group=$group" --data-urlencode "service=$1" |
    jq --arg ns "$ns" --arg group "$group" --arg name "$1" '{namespaceId: $ns, group: $group, service: $name,
      instances: [.items[] | {ip, port, weight, zone, metadata: (.metadata | del(."orbit.registration"))}]}'
}

config() {
  curl -fsS -u "$auth" -G "$base/api/v1/configs" \
    --data-urlencode "namespaceId=$ns" --data-urlencode "group=$group" --data-urlencode "key=$1" |
    jq '{namespaceId, group, key, format, content}'
}

# List what this application uses. If anything cannot be read, the existing file stays as it is.
set -e -o pipefail
services=$(service orders-api; service payment-api)
configs=$(config payment.json)
jq -n --argjson services "$(jq -s . <<<"$services")" --argjson configs "$(jq -s . <<<"$configs")" \
  '{enabled: false, services: $services, configs: $configs}' > orbit-override.json.new
mv orbit-override.json.new orbit-override.json
```

Configuration in the file is plain text. If it contains passwords, let only the application's account read the file.

**2. Turn it on.** If a scheduled job creates the file, stop it first. Its next run would turn the switch off. Check the addresses in the file and change `enabled` to `true`. Write to a temporary file first and replace the old one with `mv`, as the script does.

**3. Confirm that it took effect.** The application log says 「正在使用本地应急文件」 (using the local override file) with the number of services and configurations. Check every application instance.

**4. Go back.** Once Orbit has recovered, confirm in the console that **instances have registered again and their number looks right**. Then change `enabled` to `false`. The application log says 「本地应急文件已经关闭」 (the local override file is off).

In Kubernetes you can mount a ConfigMap into the pod as a directory. The file updates by itself after you change the ConfigMap, usually within a minute or two. **A file mounted with `subPath` never updates.**

## Behavior while it is on

- **Only listed items are replaced.** Services and configuration that are not in the file still come from Orbit.
- **Reads and watches both follow it.** This includes instance queries, pattern watches, the `HttpClient` integration, `IConfiguration`, YARP, and Ocelot.
- **Writes are unaffected.** Registration, publishing, deletion, long polling, and the management APIs still go to Orbit.
- **The application can tell the source.** Configuration from the file is marked: `IsLocal` in C#, `local` in Java, Python, and Node.js, and `Local` in Go. Its revision is computed from the content and cannot be used to update or delete.
- **Turning it off takes effect at once.** Watches stay connected to Orbit in the background and deliver the latest content as soon as the switch is off. If Orbit is still down, running applications use what they had before the disconnection. An application that has never reached Orbit keeps the content of the file instead of switching to an empty list.
- **A broken file changes nothing.** An error is logged only after the same invalid content is read twice in a row. A half-written file never takes effect. Deleting the file has the same effect as turning the switch off.

## How it relates to other protection

| Protection | When it applies | Where the content comes from |
| --- | --- | --- |
| Keeping the last content | Automatic, while the application runs | What it last received |
| Offline snapshots, [C#](client.en.md#optional-offline-snapshots) and [other languages](sdks.en.md#offline-snapshots) | Automatic, when Orbit is unreachable at startup | Content saved earlier in encrypted form |
| Empty-list protection, [C#](client.en.md#empty-list-protection) and [other languages](sdks.en.md#empty-list-protection) | Automatic, when an instance list suddenly becomes empty | The last list that was not empty |
| Local override file | **Manual**, turned on by an operator | What the operator wrote. It takes precedence over the three above |
