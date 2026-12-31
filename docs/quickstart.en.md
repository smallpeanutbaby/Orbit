# Local quick start

[简体中文](quickstart.md) · **English**

[Home](../README.en.md) · [Console](console.en.md) · [C# client](client.en.md) · [HTTP API](api.en.md)

Register an orders service in the default `public` namespace, watch a configuration change, and link both resources to one application. Start with an empty local database.

## Start Orbit

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and Git. Run the following Bash commands on macOS or Linux. The server includes the console, so there is no separate frontend build.

```bash
git clone https://github.com/smallpeanutbaby/Orbit.git
cd Orbit
dotnet restore Orbit.slnx --locked-mode
dotnet run --project src/Orbit -c Release --no-restore
```

Open the [local console](http://127.0.0.1:8848). Orbit uses SQLite by default and stores data in `src/Orbit/data/orbit.db`. The username is `admin`. The password is generated on first start. You can find it in the startup log and in `src/Orbit/data/admin-password`. A fresh installation accepts only local requests. Before other people use it, [create an account for each of them](identity.en.md).

## Register and discover an instance

Leave the server running. Open another terminal in the repository directory and run the following commands. Every request needs a username and password. These use the administrator account. This example registers a persistent instance so you can inspect it in the console. It does not start an orders server or bind port 9080.

```bash
base=http://127.0.0.1:8848
api=$base/api/v1
auth="admin:$(cat src/Orbit/data/admin-password)"
curl -fsS "$base/health"
curl -fsS -u "$auth" -X POST "$api/instances" -H 'Content-Type: application/json' \
  -d '{"service":"orders-demo","ip":"127.0.0.1","port":9080,"zone":"east","ephemeral":false}'
curl -fsS -u "$auth" "$api/services/instances?service=orders-demo&zones=east&availableOnly=true"
```

The first request returns `"status":"UP"`. Registration returns HTTP 201. The final response contains one address, `127.0.0.1:9080`, in `items`. Open **Service discovery → orders-demo**, disable the instance, and repeat the final request. It now returns `{"items":[],"protected":false}`. Enable the instance to make it appear again.

![Service discovery showing groups, availability zones, instance counts, and health](images/services.en.png)

## Publish and watch configuration

In the same terminal, publish the first configuration. Orbit uses `public` and `DEFAULT_GROUP` when you omit the namespace and group.

```bash
curl -fsS -u "$auth" -X PUT "$api/configs" -H 'Content-Type: application/json' \
  -d '{"key":"orders-demo.yaml","format":"yaml","content":"timeoutMs: 1500","expectedRevision":0}'
curl -fsS -u "$auth" "$api/configs?key=orders-demo.yaml"
```

Note the `revision` in the response. Revision numbers increase across the entire database, so the first version of this key may have a revision greater than 1. The next command prompts for that number, then waits up to 30 seconds.

```bash
read -r -p 'Enter the revision number and press Enter to start watching ' rev
curl -fsS -u "$auth" -X POST "$api/configs/watch" -H 'Content-Type: application/json' \
  -d "{\"items\":[{\"key\":\"orders-demo.yaml\",\"revision\":$rev}],\"timeoutMs\":30000}"
```

While the request waits, open **Configuration → orders-demo.yaml**, change `1500` to `2500`, and submit. The watch returns the changed key and its new revision. Repeat the GET above to fetch the new content. If the watch times out, start it again with the original revision.

![Configuration keys, groups, formats, and revisions, with content loaded on demand](images/configs.en.png)

## Link an application

Open **Applications → New application**. Enter code `orders-demo`, name the application “Orders demo,” and supply an owner. Under services and configuration, select or enter `orders-demo` and `orders-demo.yaml` respectively in `DEFAULT_GROUP`. Save the profile and open its card to see the details. Create profiles explicitly when setting up the catalog. Registering an instance alone does not create an application.

The [complete example](applications.en.md) includes two linked applications, HTTP requests, and C# code. When you finish, delete the demo application first. Its services and configurations remain available for separate management.

## Clean up demo data

Delete only the two resources you created here. If you repeat registration or initial publication and see HTTP 409, verify that the existing resource belongs to this demo first.

```bash
curl -fsS -u "$auth" -X DELETE "$api/instances?service=orders-demo&ip=127.0.0.1&port=9080&zone=east"
curl -fsS -u "$auth" -X DELETE "$api/configs?key=orders-demo.yaml"
```

Both successful deletions return HTTP 204 with no response body. After deleting the configuration, you can still view retained history in the recycle bin. Press Ctrl+C in the server terminal to stop Orbit.

## Next steps

- Run the [C# demo](../examples/DemoClient) to try heartbeats and subscriptions.
- Follow the [release workflow](releases.en.md) for approvals, canaries, and rollback.
- Learn about namespaces, leases, and canaries in [Core concepts](concepts.en.md), then see how to control traffic in [Service discovery](discovery.en.md).
- When you are ready to deploy, choose a [deployment method](deployment.en.md) and a [database](databases.en.md).
