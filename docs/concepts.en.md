# Core concepts

[简体中文](concepts.md) · **English**

[Quick start](quickstart.en.md) · [Service discovery](discovery.en.md) · [Configuration releases](releases.en.md) · [Deployment](deployment.en.md)

Orbit does two things: it lets applications find each other, and it delivers new configuration to them without a restart. This page explains the terms used throughout the guides and the console, and how to apply them in practice.

```mermaid
flowchart TB
  C["Cluster<br/>Orbit nodes that share a database"] --> N1["Namespace public"]
  C --> N2["Namespace test"]
  N1 --> G["Group DEFAULT_GROUP"]
  G --> S["Service orders"]
  G --> K["Configuration orders.json"]
  S --> I1["Instance 10.0.0.1:8080"]
  S --> I2["Instance 10.0.0.2:8080"]
  A["Application orders-api"] -. linked to .-> S
  A -. linked to .-> K
```

## Clusters and nodes

A **node** is one running Orbit process. A **cluster** is a set of nodes that use the same database and the same cluster ID, and they all serve the same data. Nodes do not talk to each other directly. They coordinate through the database, so an application gets the same result from any node.

- `Orbit__ClusterId` sets the cluster ID. The default is `default`. One database can hold several clusters, and they cannot see each other's data.
- `Orbit__NodeId` sets the node ID, which must be unique within the cluster.
- Applications can list the addresses of all nodes. The SDK moves to the next one when a node is unavailable.
- Set the cluster ID in your applications too. If an address points to the wrong cluster, the SDK then reports an error instead of reading someone else's data.

## Namespaces, groups, and names

Every service and configuration is identified by a **namespace**, a **group**, and its service name or configuration key. If you omit the first two, Orbit uses `public` and `DEFAULT_GROUP`.

| Level | Use it to separate | Notes |
| --- | --- | --- |
| Cluster | Production and non-production environments | Give production its own servers and database so that failures and mistakes elsewhere cannot affect it |
| Namespace | Development, test, and staging, or different business lines | You can grant access and set [configuration quotas](capacity.en.md) per namespace. An application switches environments by changing one setting |
| Group | Modules or teams within one environment | Two teams can each have a `common.yaml` without a conflict. Keep the default if you do not need it |

By default, an application only discovers services in its own namespace. To call a service in another one, name that namespace in the query. The account also needs access to it.

To copy a set of configurations from test to staging, use [configuration cloning](capacity.en.md).

## Services and instances

A **service** is a name, such as `orders`. An **instance** is one address where that service can be reached, identified by its zone, IP, and port. A caller looks up the service name, receives a list of instances, and picks one.

- **Ephemeral instances** are registered by the application, which keeps renewing them. They are removed automatically when renewal stops. Most business applications use this type.
- **Persistent instances** are registered by a person or a script and are never removed automatically. Use them for targets that cannot run an SDK, such as databases and third-party endpoints.
- A **zone** marks the data center or region of an instance. Callers can ask for specific zones only.
- A **weight** sets the share of traffic. A weight of 0 receives none.

For renewal, unhealthy, and removal times, and how to take an instance out of service safely, see [Service discovery](discovery.en.md).

## Leases

A registration expires unless the application keeps **renewing** it to show that it is still running. The SDK does this automatically, every 5 seconds by default. When an application crashes or loses its network, it is marked unhealthy after 15 seconds and removed after 30 seconds.

An application that exits normally deregisters itself, so nobody has to wait for the lease to expire. A crashed process can also be [removed within seconds](discovery.en.md#remove-an-instance-right-after-a-crash) if you enable it. Orbit nodes prove that they are online in the same way, with [separate settings](settings.en.md#two-types-of-leases).

## Configuration and revisions

A **configuration** is a piece of text of up to 256 KiB: JSON, YAML, XML, Properties, or plain text. Each publication gets a new **revision**, and earlier content stays in the history. Orbit keeps the latest 30 changes for each key.

- When you change a configuration, send the revision you read. If someone else changed it first, your change is rejected, so nobody overwrites another person's work.
- Use a revision only to tell whether the content has changed. Revisions increase across the whole database, so two consecutive revisions of one key can be far apart.
- Applications **watch** configuration and receive new content almost immediately after it is published, without a restart.

## Canary releases

A **canary release** gives new content to some clients first. Once it works, publish it to everyone. Choose clients by percentage, or [target IPs or labels](releases.en.md#target-ips-or-labels).

- The **client ID** (`ClientId`) decides whether a client is included in a percentage. The same ID always gives the same result, so use a stable instance name.
- **Labels** (`Labels`) are properties that the application declares, such as `region=hz`. A release can start with clients that carry certain labels.
- An application that sets neither always reads the published version.
- One configuration can have [several canaries at once](releases.en.md#run-several-canaries-at-once). Priority decides which one is checked first.

## Applications

An **application** is a record in the [application center](applications.en.md) that lists owners, version, upstream and downstream applications, and the services and configurations it uses. It does not affect discovery or configuration reads. It helps you find out quickly whom to contact and what is affected when something goes wrong. Registering a service does not create an application.

## Accounts and passwords

The console and the API require a username and password:

- The administrator username is `admin`. With SQLite, the password is generated on first start.
- People sign in to the console with **personal accounts**.
- Applications connect with the username and password of a **service account**. Give each application its own account with only the permissions it needs.
- Grants can cover a namespace, a group, or a name, with separate read and write permissions. See [Accounts and access](identity.en.md).

## Next steps

- New to Orbit? Follow the [quick start](quickstart.en.md).
- Connecting an application? For C#, see [.NET host integration](hosting.en.md). For other languages, see [Other SDKs](sdks.en.md).
- Ready to deploy? Choose a [deployment method](deployment.en.md) and a [database](databases.en.md).
