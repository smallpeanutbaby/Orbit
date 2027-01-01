# Applications

[简体中文](applications.md) · **English**

[Home](../README.en.md) · [Console](console.en.md) · [.NET integration](client.en.md) · [Accounts & access](identity.en.md) · [OpenAPI](openapi.en.yaml)

When a customer reports a failed order, open **Applications** and search by application code, service name, or configuration key. Open the application card to identify the owner, team, and application version, then inspect instances, configuration, and recent releases. You can open related applications directly from the dependency graph.

![Filter applications by name and team](images/applications.en.png)

## Create application profiles for Orders and Inventory

Select the same cluster and namespace in the console header for both applications. The catalog is empty on first launch. Administrators can declare resources before deploying an application.

1. Open **Applications → New application**. Create Inventory with code `inventory`, enter an owner, and save.
2. Create `orders` and enter the owner, team, and application version for Orders. Select Inventory as a dependency.
3. Select existing services and configurations or enter the service `order-api` and configuration `order.json` under `DEFAULT_GROUP` manually. You can also select existing service accounts.
4. Save the profile. Inventory appears downstream on the Orders details page. Open Inventory to see Orders upstream. If the two applications call each other, the graph shows both directions.
5. Register an `order-api` instance in **Service discovery** and publish `order.json` in **Configuration**. Return to Orders to see the live address and stable revision. Deregistering the instance leaves the application declaration intact.

| View | What it shows |
| --- | --- |
| Dependency graph | Arrows point from consumers to dependencies. The graph shows only declared, direct relationships for the selected application. It does not estimate call counts or latency |
| Services and instances | Endpoints in the current cluster and namespace matching the exact group and service name. Disabled and unhealthy instances remain visible until their leases expire |
| Linked configuration | Metadata for the active stable version. A key stays linked even if unpublished or deleted. Reading the content requires separate access |
| Recent releases | The 50 latest requests in descending ID order after filtering by readable linked keys. Find direct publications in configuration history |
| Service accounts | Administrators can see whether a linked account is enabled and has credentials. Rotate credentials, disable accounts, and update grants under **Accounts & access** |
| Subscriptions | Administrators can search active subscriptions by the client-reported `appId`. Connections that omit the application code are absent from these filtered results |

## Try the HTTP API

Follow the [quick start](quickstart.en.md) to launch a default local node. These commands create resources in a separate `shop-demo` namespace. Run them from the repository root, because they use the generated administrator password.

```bash
api=http://127.0.0.1:8848/api/v1
auth="admin:$(cat src/Orbit/data/admin-password)"
curl -fsS -u "$auth" -X PUT "$api/applications" -H 'Content-Type: application/json' \
  -d '{"namespaceId":"shop-demo","code":"inventory","name":"Inventory","owner":"Lin"}'
curl -fsS -u "$auth" -X PUT "$api/applications" -H 'Content-Type: application/json' \
  -d '{"namespaceId":"shop-demo","code":"orders","name":"Orders","owner":"Min Li","team":"Commerce","version":"1.2.0","dependsOn":["inventory"],"services":[{"group":"DEFAULT_GROUP","service":"order-api"}],"configs":[{"group":"DEFAULT_GROUP","key":"order.json"}]}'
curl -fsS -u "$auth" "$api/applications?namespaceId=shop-demo"
curl -fsS -u "$auth" "$api/applications/orders?namespaceId=shop-demo"
```

The `edges` array in the list response should include `{"source":"orders","target":"inventory"}`. In the details response, `application.services` holds the declarations and `instances` lists the live instances. The latter is empty until an instance registers in the new namespace.

| Request | Requirements |
| --- | --- |
| `GET /api/v1/applications` | Select the namespace with `namespaceId`. The default is `public` |
| `GET /api/v1/applications/{code}` | Uses the same namespace and resource permissions as the list |
| `PUT /api/v1/applications` | Administrators submit the complete profile. Omit `expectedState` on creation. For updates, set it to the last `stateTag` you read. Omit the read-only fields `stateTag` and `updatedAt` from the body |
| `DELETE /api/v1/applications/{code}` | Administrators supply `namespaceId` and `expectedState` in the query string. First remove the upstream applications or unlink their references to this application |

Every update replaces the entire profile. Omitted optional arrays become empty lists. If you receive 409, read the profile again, review the differences, and check that dependencies exist and another application has not claimed the service. To clean up, delete `orders` first and then `inventory` in the console. Linked services, configurations, and accounts remain.

## Manage applications in C#

Reference [OrbitHub.Client](../src/Orbit.Client) in a .NET 10 console application. First run the two HTTP write commands above. The following example targets the default local node. Supply the administrator username and password through the `ORBIT_USERNAME` and `ORBIT_PASSWORD` environment variables.

```csharp
using Orbit.Client;

using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
var client = new OrbitClient(http, [new Uri("http://127.0.0.1:8848")],
    Environment.GetEnvironmentVariable("ORBIT_USERNAME"), Environment.GetEnvironmentVariable("ORBIT_PASSWORD"),
    expectedClusterId: "default", appId: "orders");
var detail = await client.Applications.GetAsync("orders", "shop-demo");
var updated = await client.Applications.SaveAsync(detail.Application with { Version = "1.2.1" });
var graph = await client.Applications.ListAsync("shop-demo");
Console.WriteLine($"{updated.Name} {updated.Version}, {graph.Edges.Count} dependencies");
```

To create an application, pass `new Orbit.Client.Applications.ApplicationInfo("portal", "Storefront", "Alex", "shop-demo")`. After saving, use the latest tag in the returned object. Calling `client.Applications.DeleteAsync(updated)` checks that tag before deletion. By default, the client retries only reads. If a write times out, fetch the profile again first.

## Linking rules and visibility

- Cluster, namespace, and application code identify an application. Codes are 1–64 characters long. Start with a lowercase English letter or digit. Subsequent characters can also include periods, underscores, and hyphens. Name and owner are required. Name, owner, team, and application version each allow up to 120 characters. Descriptions allow 500.
- Each application can list up to 64 services, 64 configuration keys, 64 dependencies, and 64 service accounts. Each list must contain unique entries. A service name in a given namespace and group can belong to only one application. Applications can share configurations and accounts. Dependencies must be in the same namespace. An application cannot depend directly on itself.
- Deployment roles can view all application profiles. Dynamic accounts see only applications linked to at least one visible resource. Orbit filters services and configuration keys individually and excludes hidden applications and their edges. Anyone who can view an application can see its version, team, owner, and description. Keep credentials out of these fields.
- Linking an account leaves its grants unchanged. The client-reported `appId` helps with filtering and diagnostics. It cannot prove caller identity or automatically create an application. [Account and resource grants](identity.en.md) determine access.
- Profile changes, service ownership checks, and audit entries commit together under the namespace lock. A namespace containing any application cannot be deleted. Find the actor and application code in `application.create`, `application.update`, and `application.delete` audit entries.
- The catalog and dependency graph load all application profiles in the current namespace at once. The details view fetches linked resources in batches. Configuration content always requires separate authorization. Divide large namespaces along business boundaries and test with realistic deployment sizes.

## Regression tests

```bash
dotnet build Orbit.slnx -c Release
dotnet test tests/Orbit.UnitTests -c Release --no-build --filter 'FullyQualifiedName~Applications|FullyQualifiedName~ApplicationClient'
python3 tests/applications.py
```

[Multi-node tests](../tests/applications.py) cover concurrent claims on a service, stale form submissions, disabled credentials, restricted views, and namespace deletion protection. [Cross-database migration tests](../tests/portable.py) verify that applications, instances, configuration, release records, and quotas survive the transfer.
