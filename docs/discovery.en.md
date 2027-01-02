# Service discovery

[简体中文](discovery.md) · **English**

[Core concepts](concepts.en.md) · [C# client](client.en.md) · [Other SDKs](sdks.en.md) · [HTTP API](api.en.md#registration-and-discovery)

This page follows an instance from registration to removal and shows how to control traffic during releases, scaling, and failures. The commands use Bash and curl. Run them in order against [Orbit on your own machine](quickstart.en.md#start-orbit).

```bash
api=http://127.0.0.1:8848/api/v1
auth="admin:$(cat src/Orbit/data/admin-password)"
json='Content-Type: application/json'
```

## Register instances

Use an SDK for business applications. It renews the lease, reconnects after a network failure, and deregisters on exit. An ASP.NET Core application needs one line:

```csharp
builder.AddOrbit().AddRegistration("orders", port: 8080);
```

For targets that cannot run an SDK, such as third-party endpoints, register persistent instances in the console or over HTTP:

```bash
curl -fsS -u "$auth" "$api/instances" -H "$json" \
  -d '{"service":"guide-orders","ip":"10.0.0.1","port":8080,"zone":"east","ephemeral":false}'
curl -fsS -u "$auth" "$api/instances" -H "$json" \
  -d '{"service":"guide-orders","ip":"10.0.0.2","port":8080,"zone":"west","ephemeral":false}'
```

| | Ephemeral instance | Persistent instance |
| --- | --- | --- |
| Maintained by | The application, through automatic renewal in the SDK | A person, a script, or a deployment platform |
| After the target stops | Removed 30 seconds after the last renewal | Kept until someone deletes it |
| Health | Set by renewal. Unhealthy after 15 seconds without one | Set by hand or by [active health checks](operations.en.md#active-health-checks-for-persistent-instances) |
| Suitable for | Business applications | Databases, third-party endpoints, and legacy systems you cannot change |

## Instance states

```mermaid
stateDiagram-v2
  [*] --> Healthy: register
  Healthy --> Healthy: renew, every 5 s by default
  Healthy --> Unhealthy: no renewal for 15 s
  Unhealthy --> Healthy: renew again
  Unhealthy --> Removed: no renewal for 30 s
  Healthy --> Removed: deregister on normal exit
  Removed --> [*]
```

These are the default times for ephemeral instances. Change them for [the whole cluster](settings.en.md#two-types-of-leases) with `Orbit__UnhealthyAfterMs` and `Orbit__ExpireAfterMs`. Shorter times detect failures sooner but are more likely to misjudge a brief network problem.

While the database is down, nodes [register and look up instances in memory](operations.en.md#keep-working-during-a-database-outage). If they cannot do that either, applications cannot renew. That time does not count against leases, so the service list does not suddenly become empty after recovery.

## Query and subscribe

Callers usually need only the instances that can receive traffic. Add `availableOnly=true`:

```bash
curl -fsS -u "$auth" "$api/services/instances?service=guide-orders&availableOnly=true"
curl -fsS -u "$auth" "$api/services/instances?service=guide-orders&zones=east&availableOnly=true"
```

It returns instances that are **enabled**, **healthy**, and have a **weight above 0**. Without it, the result also includes disabled and unhealthy instances, which helps with administration and troubleshooting.

The SDKs [subscribe](streams.en.md) instead of polling and receive changes as they happen. While disconnected, they keep using the last list they received and catch up after reconnecting.

## Control traffic

You can change the weight and enabled state of an instance in the console or through the API. The application keeps renewing as usual.

| Action | Effect | Suitable for |
| --- | --- | --- |
| Change `weight` | Changes the share of traffic. Two instances with weights 1 and 9 receive about 10% and 90% | Warming up new machines, or machines of different sizes |
| Set `weight` to 0 | Receives no new requests but still shows as enabled | Taking traffic away for a short time |
| Set `enabled` to false | Receives no new requests and shows as disabled in the console | Maintenance and troubleshooting |

```bash
curl -fsS -u "$auth" -X PATCH "$api/instances" -H "$json" \
  -d '{"service":"guide-orders","ip":"10.0.0.1","port":8080,"zone":"east","weight":9}'
curl -fsS -u "$auth" -X PATCH "$api/instances" -H "$json" \
  -d '{"service":"guide-orders","ip":"10.0.0.2","port":8080,"zone":"west","enabled":false}'
curl -fsS -u "$auth" "$api/services/instances?service=guide-orders&availableOnly=true"
```

The last command returns only `10.0.0.1`. The SDKs and [gateways](gateways.en.md) apply weights when they pick an instance. A program that calls the HTTP API directly has to apply them itself.

### Release without dropping requests

1. Disable the instance you want to update. Subscribers learn about it quickly and stop sending it new requests.
2. Wait for requests in progress to finish. This usually takes as long as your slowest request.
3. Stop the old process and start the new version. A normal exit deregisters the instance. The new process registers again, and a new registration is enabled by default.
4. Check in the console that the new instance is healthy, then update the next one.

If there is only one instance, start the new one before you stop the old one.

## Call instances by zone

Set `zone` when you register, and select one or more zones with `zones` when you query. Separate multiple values with commas. For example, prefer instances in the same data center and query all zones when none is available:

```bash
curl -fsS -u "$auth" "$api/services/instances?service=guide-orders&zones=west&availableOnly=true"
curl -fsS -u "$auth" "$api/services/instances?service=guide-orders&availableOnly=true"
```

The previous section disabled the `west` instance, so the first command returns an empty list and the second returns the `east` instance. Orbit does not switch zones by itself. The caller decides.

## Protect the remaining instances from overload

A network failure can make most instances unhealthy at the same time, which sends all traffic to the few that remain. Set a [protection threshold](api.en.md#protection-threshold) for critical services. When the share of healthy instances falls below it, queries also return the unhealthy ones.

```bash
curl -fsS -u "$auth" -X PUT "$api/services/settings" -H "$json" \
  -d '{"service":"guide-orders","protectThreshold":0.5,"description":"Order service"}'
curl -fsS -u "$auth" "$api/services/settings?service=guide-orders"
```

The default is 0, which turns protection off. Start with 0.5, and make sure callers retry a failed request on another instance. This setting assumes that most unhealthy instances still work. If they are usually down for real, keep the threshold low.

## Manage instances in bulk

When you scale or do maintenance, one request can change up to 100 instances. Either all changes apply or none do. In the console, you can also select several instances of a service and change them together.

```bash
curl -fsS -u "$auth" "$api/instances/batch" -H "$json" -d '{"action":"update","items":[
  {"service":"guide-orders","ip":"10.0.0.1","port":8080,"zone":"east","weight":1},
  {"service":"guide-orders","ip":"10.0.0.2","port":8080,"zone":"west","enabled":true}]}'
```

## Clean up the example

```bash
curl -fsS -u "$auth" "$api/instances/batch" -H "$json" -d '{"action":"remove","items":[
  {"service":"guide-orders","ip":"10.0.0.1","port":8080,"zone":"east"},
  {"service":"guide-orders","ip":"10.0.0.2","port":8080,"zone":"west"}]}'
curl -fsS -u "$auth" -X DELETE "$api/services/settings?service=guide-orders"
```

## When an instance cannot be found

Check the namespace, group, zone, and account permissions in that order, then compare the results with and without `availableOnly`. If the instance appears only without it, it is disabled, unhealthy, or has a weight of 0. For more cases, see [Troubleshooting](troubleshooting.en.md#service-discovery).
