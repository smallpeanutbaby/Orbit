# Deploy Orbit

[简体中文](deployment.md) · **English**

[Choose a database](databases.en.md) · [Server settings](settings.en.md) · [Operations guide](operations.en.md) · [Troubleshooting](troubleshooting.en.md)

Orbit is a single process with the console built in, so there is no separate front end to deploy. Choose a method first, then follow its steps.

| Method | Suitable for | Database | When one node stops |
| --- | --- | --- | --- |
| [Single Docker container](#single-docker-container) | Trials, development, and test environments | SQLite | Orbit is unavailable. Applications keep their current configuration and instance lists |
| [Docker with an external database](#docker-with-an-external-database) | One server that uses a database your team already runs | PostgreSQL, MySQL, or SQL Server | Orbit is unavailable. Applications keep their current configuration and instance lists |
| [systemd](#systemd) | Linux servers without containers | SQLite or an external database | Depends on the number of nodes |
| [Multiple nodes with Docker Compose](../deploy/README.en.md) | Trying several nodes and clusters on one machine | The included PostgreSQL | The other nodes keep serving |
| [Kubernetes](#kubernetes) | Production, if you already run Kubernetes | External database | The other nodes keep serving, and the node is replaced automatically |

For production, run at least two nodes with an external database, and set up [automatic database failover](operations.en.md#fail-over-the-database-automatically).

## Get the image

For container deployments, use the ready-made image or build one from source. It runs as an unprivileged user with user ID 1654.

Pull it from [Docker Hub](https://hub.docker.com/r/hzt07240038/orbit) without signing in. Only linux/amd64 is available for now:

```bash
docker pull hzt07240038/orbit:0.0.6
docker tag hzt07240038/orbit:0.0.6 orbit
```

If you cannot reach Docker Hub, download the same image from [GitHub Releases](https://github.com/smallpeanutbaby/Orbit/releases) and import it:

```bash
version=0.0.6
file="orbit-server-$version-linux-amd64.tar.gz"
url="https://github.com/smallpeanutbaby/Orbit/releases/download/v$version/$file"
curl -fL -O "$url" -O "$url.sha256"
sha256sum -c "$file.sha256"
docker load -i "$file"
docker tag "ghcr.io/smallpeanutbaby/orbit:$version" orbit
```

For other architectures, or to change the source, build it yourself:

```bash
git clone https://github.com/smallpeanutbaby/Orbit.git
cd Orbit
docker build -t orbit .
```

To use it on several machines or in Kubernetes, change the image name in the examples below to `hzt07240038/orbit:0.0.6`, or push it to your own registry and use that address.

## Single Docker container

The container receives requests from the host, so `Orbit__AllowRemote` is required. This example also sets the administrator password with `Orbit__AdminToken`. The port is bound to the local machine only. [Set up HTTPS](operations.en.md#access-through-an-https-reverse-proxy) before you open it to others.

```bash
umask 077
printf 'Orbit__AdminToken=%s\nOrbit__AllowRemote=true\n' "$(openssl rand -hex 32)" > orbit.env
docker run -d --name orbit --restart unless-stopped \
  -p 127.0.0.1:8848:8848 --env-file orbit.env \
  -v orbit-data:/var/lib/orbit orbit
curl -fsS --retry 20 --retry-all-errors --retry-delay 1 http://127.0.0.1:8848/health
```

Once it returns `"status":"UP"`, open <http://127.0.0.1:8848> and sign in as `admin` with the value of `Orbit__AdminToken` from `orbit.env`. With SQLite you can leave it out and let Orbit generate a password. Read it with `docker logs orbit`. Data is stored in the `orbit-data` volume and survives removing and recreating the container.

This setup uses SQLite. For PostgreSQL, MySQL, or SQL Server, follow the next section.

## Docker with an external database

Two settings decide which database Orbit uses. `Orbit__Provider` selects the kind, and `Orbit__ConnectionString` holds the connection string. Without them, Orbit uses SQLite.

### Connect to an existing database

First create an empty database and a dedicated account. See [PostgreSQL](postgresql.en.md#prepare-the-database), [MySQL](mysql.en.md#prepare-the-database), or [SQL Server](sqlserver.en.md#prepare-the-database). Orbit creates the tables itself.

Save the following as `orbit.env` with your own address and passwords. Do not put quotes around the values, because Docker treats them as part of the value. Generate passwords with `openssl rand -hex 32` to avoid semicolons and other special characters.

```text
Orbit__AllowRemote=true
Orbit__AdminToken=replace-with-at-least-24-random-characters
Orbit__NodeId=orbit-1
Orbit__Provider=PostgreSQL
Orbit__ConnectionString=Host=host.docker.internal;Port=5432;Database=orbit;Username=orbit;Password=replace-with-database-password;Maximum Pool Size=30
```

For MySQL, replace the last two lines with:

```text
Orbit__Provider=MySQL
Orbit__ConnectionString=Server=host.docker.internal;Port=3306;Database=orbit;User ID=orbit;Password=replace-with-database-password;SSL Mode=Required;Maximum Pool Size=30
```

For SQL Server, use these two lines instead. `TrustServerCertificate=true` skips certificate verification and is only suitable for a database on the same machine.

```text
Orbit__Provider=SqlServer
Orbit__ConnectionString=Server=host.docker.internal,1433;Database=orbit;User ID=orbit;Password=replace-with-database-password;Encrypt=true;TrustServerCertificate=true;Max Pool Size=30
```

Then start Orbit:

```bash
chmod 600 orbit.env
docker run -d --name orbit --restart unless-stopped \
  --add-host host.docker.internal:host-gateway \
  -p 127.0.0.1:8848:8848 --env-file orbit.env \
  -v orbit-data:/var/lib/orbit orbit
curl -fsS --retry 20 --retry-all-errors --retry-delay 1 http://127.0.0.1:8848/health
```

Choosing the database address:

- **The database runs on the same machine.** Use `host.docker.internal`, not `127.0.0.1` or `localhost`. Inside a container, those two point to the container itself. The database must also listen on an address that containers can reach and let the account sign in from the container network.
- **The database runs in another container.** Put both containers on the same Docker network. Use the name of the database container as the address and the port inside that container.
- **The database runs on another machine.** Use its host name and verify its certificate. Mount the CA certificate into the container, for example with `-v "$PWD/ca.pem:/etc/orbit/ca.pem:ro"`, and set `SSL Mode` as described for [PostgreSQL](postgresql.en.md#connection-string) or [MySQL](mysql.en.md#connection-string). For SQL Server, remove `TrustServerCertificate=true`.

Keep `Orbit__NodeId` fixed. Without it, Orbit uses the container's machine name, which changes whenever the container is recreated and leaves old offline nodes in the console.

### Start the database together with Orbit

If you do not have a database yet, start MySQL and Orbit together with Docker Compose. Create a directory and save the following as `compose.yaml`.

```yaml
services:
  mysql:
    image: mysql:8.4
    restart: unless-stopped
    command: --character-set-server=utf8mb4 --collation-server=utf8mb4_bin
    environment:
      MYSQL_DATABASE: orbit
      MYSQL_USER: orbit
      MYSQL_PASSWORD: ${DB_PASSWORD:?Set DB_PASSWORD in .env}
      MYSQL_RANDOM_ROOT_PASSWORD: "yes"
    volumes:
      - mysql-data:/var/lib/mysql
    healthcheck:
      test: ["CMD-SHELL", "mysqladmin ping -h 127.0.0.1 -uorbit -p$$MYSQL_PASSWORD"]
      interval: 5s
      retries: 20

  orbit:
    image: orbit
    restart: unless-stopped
    depends_on:
      mysql:
        condition: service_healthy
    environment:
      Orbit__AllowRemote: "true"
      Orbit__AdminToken: ${ADMIN_PASSWORD:?Set ADMIN_PASSWORD in .env}
      Orbit__NodeId: orbit-1
      Orbit__Provider: MySQL
      Orbit__ConnectionString: "Server=mysql;Port=3306;Database=orbit;User ID=orbit;Password=${DB_PASSWORD};SSL Mode=Required;Maximum Pool Size=30"
    ports:
      - "127.0.0.1:8848:8848"
    volumes:
      - orbit-keys:/var/lib/orbit/keys

volumes:
  mysql-data:
  orbit-keys:
```

Generate the passwords in the same directory and start both:

```bash
umask 077
printf 'DB_PASSWORD=%s\nADMIN_PASSWORD=%s\n' "$(openssl rand -hex 32)" "$(openssl rand -hex 32)" > .env
docker compose up -d --wait
curl -fsS --retry 20 --retry-all-errors --retry-delay 1 http://127.0.0.1:8848/health
```

Data is stored in the `mysql-data` volume. `docker compose down` keeps it, and adding `-v` deletes it. The password is written to the database on the first start only. Changing `DB_PASSWORD` in `.env` later does not change the password in the database.

For PostgreSQL or several nodes, see the [multi-node example](../deploy/README.en.md).

### Check it and change databases

Sign in as `admin` with the administrator password you set. In the Compose example it is `ADMIN_PASSWORD` in `.env`. The kind of database in use is shown at the bottom left of the console. If Orbit does not start, look for the reason with `docker logs orbit` or `docker compose logs orbit` and compare it with [Troubleshooting](troubleshooting.en.md#the-server-does-not-start).

After changing `orbit.env`, remove the container with `docker rm -f orbit` and repeat `docker run`. Restarting the container does not read the new values. The `orbit-data` volume is not affected.

Changing databases does not move existing data. If you already have content in SQLite, [export and import it](databases.en.md#move-to-another-database) first.

## systemd

The server needs the [ASP.NET Core 10 runtime](https://dotnet.microsoft.com/download/dotnet/10.0). Build the program files on a machine with the .NET 10 SDK, then copy them to the server.

```bash
dotnet publish src/Orbit -c Release -p:UseAppHost=false -o publish
sudo useradd --system --home-dir /var/lib/orbit --shell /usr/sbin/nologin orbit
sudo mkdir -p /opt/orbit /etc/orbit
sudo cp -r publish/. /opt/orbit/
```

Write the settings to `/etc/orbit/orbit.env`, readable by root only:

```text
ASPNETCORE_URLS=http://127.0.0.1:8848
Orbit__DataDirectory=/var/lib/orbit/data
Orbit__KeyDirectory=/var/lib/orbit/keys
Orbit__AdminToken=replace-with-at-least-24-random-characters
```

Create `/etc/systemd/system/orbit.service`:

```ini
[Unit]
Description=Orbit
After=network-online.target
Wants=network-online.target

[Service]
User=orbit
WorkingDirectory=/opt/orbit
EnvironmentFile=/etc/orbit/orbit.env
ExecStart=/usr/bin/dotnet /opt/orbit/Orbit.dll
StateDirectory=orbit
StateDirectoryMode=0700
Restart=always
RestartSec=3
TimeoutStopSec=30
NoNewPrivileges=true
ProtectSystem=strict
ProtectHome=true
PrivateTmp=true

[Install]
WantedBy=multi-user.target
```

```bash
sudo chmod 600 /etc/orbit/orbit.env
sudo systemctl daemon-reload
sudo systemctl enable --now orbit
curl -fsS --retry 20 --retry-all-errors --retry-delay 1 http://127.0.0.1:8848/health
journalctl -u orbit -n 50 --no-pager
```

To form a cluster, install Orbit this way on every server, point them all at one external database, and set the parameters in the [next section](#settings-for-multiple-nodes).

## Settings for multiple nodes

| Setting | Same or different on each node | Notes |
| --- | --- | --- |
| `Orbit__Provider`, `Orbit__ConnectionString` | Same | All nodes connect to one database. [Limit connections](operations.en.md#set-the-database-connection-pool) with `Maximum Pool Size` |
| `Orbit__ClusterId` | Same | Decides which cluster a node belongs to |
| `Orbit__NodeId` | Different | Use a fixed name such as `orbit-1` |
| `Orbit__AdvertisedAddress` | Different | The address shown in the node list of the console |
| `Orbit__PeerAddress` | Different | The address that other nodes use to reach this node. Defaults to the value above. Nodes [talk to each other directly](operations.en.md#how-nodes-stay-consistent) during a database outage, so the firewall must allow traffic between them |
| `Orbit__AdminToken`, `Orbit__ConfigKeys`, `Orbit__RequireApproval` | Same | If the administrator password, encryption keys, or approval setting differ, nodes refuse to start or return different results |
| `Orbit__UnhealthyAfterMs`, `Orbit__ExpireAfterMs` | Same | The whole cluster shares one set of instance lease times |
| `Orbit__KeyDirectory` | One shared directory | Holds the sign-in keys. If you cannot share it, make the load balancer keep each user on one node |

List the addresses of all nodes in `Endpoints` in your applications. The SDK switches between them, so no load balancer is needed. You can open the console on any node.

If you do use a load balancer, make `/health/read` its health check, so that nodes keep handling configuration reads, registration, and discovery during a database outage. Service subscriptions and configuration watches hold connections open for a long time. Turn off response buffering and set the idle timeout to more than 60 seconds.

## Kubernetes

The repository includes an [example manifest](../deploy/kubernetes.yaml) with two nodes and a service in front of them, using an external PostgreSQL database. Change `image` in the manifest to an [image address](#get-the-image) that the cluster can reach.

```bash
kubectl create namespace orbit
kubectl -n orbit create secret generic orbit \
  --from-literal=connection="${ORBIT_DATABASE:?Set the database connection string}" \
  --from-literal=admin-token="$(openssl rand -hex 32)"
kubectl -n orbit apply -f deploy/kubernetes.yaml
kubectl -n orbit rollout status statefulset/orbit
```

Print the administrator password and open the console on your machine:

```bash
kubectl -n orbit get secret orbit -o jsonpath='{.data.admin-token}' | base64 -d; echo
kubectl -n orbit port-forward service/orbit 8848:8848
```

Applications in the cluster use `http://orbit.orbit:8848`. Keep these settings in the manifest:

- **A StatefulSet.** Node names stay the same after a restart, so the console does not fill up with offline nodes.
- **`/health/live` for liveness.** It does not touch the database. With `/health`, Kubernetes would keep restarting nodes during a database outage and lose the configuration they hold in memory.
- **`/health/read` for readiness.** Nodes can still return configuration during a database outage and should stay in the service.
- **Session affinity on the service.** Each node has its own sign-in keys, so requests from one source must reach the same node.
- **No extra privileges for the container.** The program directory is read-only. Only `/tmp` and `/var/lib/orbit` are writable. The latter holds the sign-in keys, so users have to sign in to the console again after a pod is replaced.

If an Ingress provides HTTPS, add the network of the Ingress controller to [`Orbit__TrustedProxies`](operations.en.md#access-through-an-https-reverse-proxy). Otherwise, signing in to the console returns 403.

## Before you go live

1. **Use separate accounts.** Do not share the administrator password. Create a [separate account](identity.en.md) for each person and application.
2. **Use HTTPS.** Usernames and passwords travel in request headers. Do not use plain HTTP over public networks.
3. **Encrypt sensitive configuration.** Content is stored in plain text by default. Set [`Orbit__ConfigKeys`](releases.en.md#storage-keys-and-rotation) to encrypt it, and back up the keys separately.
4. **Schedule backups.** Export snapshots as described in [Backups and failover](recovery.en.md), and practice a restore.
5. **Set up monitoring.** Collect `/metrics` and [configure alerts](operations.en.md#prometheus-and-request-tracing).
6. **Practice failures.** Stop a node, then disconnect the database briefly, and check that your applications behave as you expect.

## Upgrade and stop

A normal stop ends long-lived connections and marks the node offline at once. Docker, systemd, and Kubernetes all stop Orbit this way by default. With `Orbit__DrainSeconds`, a node first [moves its long-lived connections](operations.en.md#move-long-lived-connections) to other nodes and then exits. The Kubernetes file in the repository sets it to 15 seconds.

To upgrade, back up the database, stop all nodes in the cluster, and then start the new version. For the full steps, see [Upgrade](upgrade.en.md). By default, Kubernetes updates nodes one at a time, which runs both versions together. Stop all nodes first:

```bash
kubectl -n orbit scale statefulset/orbit --replicas=0
kubectl -n orbit wait --for=delete pod -l app=orbit --timeout=60s
kubectl -n orbit set image statefulset/orbit orbit="${ORBIT_IMAGE:?Set the new image}"
kubectl -n orbit scale statefulset/orbit --replicas=2
kubectl -n orbit rollout status statefulset/orbit
```
