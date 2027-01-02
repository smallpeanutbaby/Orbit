# Run two Orbit clusters locally

[简体中文](README.md) · **English**

This Docker Compose example starts three Orbit nodes and one PostgreSQL 17 instance. Both clusters share the database. Cluster IDs isolate service registrations and configuration. Stopping the single database instance affects both clusters.

| Cluster | Node | Console on the host |
| --- | --- | --- |
| alpha | alpha-1 | <http://127.0.0.1:8848> |
| alpha | alpha-2 | <http://127.0.0.1:8849> |
| beta | beta-1 | <http://127.0.0.1:8850> |

## First startup

Install Docker with Linux container support, Docker Compose with the `--wait` option, OpenSSL, and curl. Run the following commands from the repository root to create `.env` in the format shown in `.env.example`. This generates a separate 32-byte random value for each entry and preserves an existing file.

```sh
cd deploy
(
  set -euC
  umask 077
  {
    for name in POSTGRES_PASSWORD ORBIT_DB_PASSWORD ORBIT_ADMIN_TOKEN
    do
      value=$(openssl rand -hex 32)
      printf '%s=%s\n' "$name" "$value"
    done
  } > .env
)
```

`POSTGRES_PASSWORD` is for the PostgreSQL administrator only. Orbit uses the `orbit` application account and `ORBIT_DB_PASSWORD`. Hexadecimal database passwords avoid connection string delimiters. All three nodes share `ORBIT_ADMIN_TOKEN`, which must be at least 24 characters long. Restrict read and write access to `.env` to your account. Keep the file and expanded Compose configuration private. Unset any shell variables with the same names before continuing, as they take precedence over the file.

Continue in the `deploy` directory.

```sh
chmod 600 .env
docker compose config -q
docker compose up -d --build --wait
docker compose ps
for port in 8848 8849 8850
do
  curl -fsS "http://127.0.0.1:$port/health"
  printf '\n'
done
```

On first startup, PostgreSQL runs `init.sql` to create the application role and grant permission to create tables. Once the database is ready, `alpha-1` initializes the schema. The other two nodes start after `alpha-1` passes its health check. Each node uses up to 30 database connections. [Divide the connections again](../docs/operations.en.md#set-the-database-connection-pool) before adding nodes.

Sign in as `admin` using `ORBIT_ADMIN_TOKEN` from `.env`. Publish a test configuration in the default namespace on port 8848. Open the consoles on ports 8849 and 8850. The configuration should appear on 8849 and remain absent on 8850. Delete the test configuration from either alpha node when finished.

## Network access and persistence

Inside each container, the HTTP server listens on `0.0.0.0:8848` with `Orbit__AllowRemote` enabled to accept requests from the container network. The host publishes the three ports only on `127.0.0.1`. The database port stays inside the container network. `Orbit__AdvertisedAddress` uses the host addresses in the table above, which the console displays. `Orbit__PeerAddress` uses names inside the container network, so that nodes of the same cluster can reach each other. Keep the loopback bindings to avoid sending passwords over plain HTTP on public networks.

The image runs as the unprivileged .NET user identified by `APP_UID`. PostgreSQL stores its data in the `postgres-data` volume. The two alpha nodes share `alpha-keys` and beta uses its own `beta-keys` volume. These keys protect sign-in credentials. Restrict access to the volumes and their backups.

If you mount host directories for the keys, first check the image’s user ID with the command below. Set that ID as the owner of each key directory, use permissions `0700`, and verify read and write access from the container. Also confirm that the PostgreSQL container user can read the mounted `init.sql`.

```sh
docker compose run --rm --no-deps --entrypoint id alpha-1 -u
```

Run `docker compose logs --tail 100` from `deploy` to investigate startup problems. Use `docker compose down` to stop the services while retaining named volumes. Restart them with `docker compose up -d --wait`. Keep the original `.env`. The initialization script runs only when creating an empty database. Editing `.env` leaves existing database passwords unchanged. To rotate a password, update both the database role and the configuration, then recreate the containers.

## Use an existing MySQL 8.4 instance

On a MySQL 8.4 instance reachable from the container network, create an `orbit` database using `utf8mb4`. Grant a dedicated account permission to create tables and indexes and to read and write the database. Set `ORBIT_MYSQL_PASSWORD` in `.env` to that account’s hexadecimal password. Replace the following two entries under `x-orbit-environment` in `compose.yaml`, leaving the other environment variables unchanged.

```yaml
Orbit__Provider: MySQL
Orbit__ConnectionString: "Server=mysql.internal.example;Port=3306;Database=orbit;User ID=orbit;Password=${ORBIT_MYSQL_PASSWORD:?Set ORBIT_MYSQL_PASSWORD in .env};SSL Mode=VerifyFull;Maximum Pool Size=30"
```

Replace the example hostname with an address that matches the server certificate. Ensure that the containers trust the issuer. Remove the `postgres` service and the corresponding `depends_on` entry on `alpha-1`. Restart once MySQL is ready. Changing the connection leaves existing PostgreSQL data in place. Migrate it separately if needed.
