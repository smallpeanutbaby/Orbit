# Upgrade

[简体中文](upgrade.md) · **English**

Version 0.0.1 is the first public release. For a new deployment, follow the [quick start](quickstart.en.md) and skip this page. Use these steps when you upgrade to a later version. Requirements for specific versions will also appear here.

**Rehearse on a copy of the database first.** After the database is upgraded, you cannot roll back by restoring only the old program.

## Before you upgrade

1. Back up the database, and keep the current program, ticket key directory, and content key ring. With SQLite, stop all nodes first, then copy the entire data directory.
2. Record the number of services and persistent instances and the revisions of a few key configurations, so you can compare them after the upgrade.
3. Start the new version against the database copy. Confirm that the node is ready, configuration history is readable, instances can register, and configurations can be published.

## Upgrade

1. Stop all nodes in the cluster so that old and new versions do not write to the same database. If you use a [standby](recovery.en.md), upgrade it first.
2. Start one node with the new version, using the same cluster ID and settings. It upgrades the database before it accepts requests.
3. Check that `/health` reports ready and compare the data you recorded. Then start the remaining nodes and reload the console.
4. After all nodes are upgraded, update the client packages in your applications.

## Interruption and rollback

- **The database upgrade is interrupted.** Save the original database and the error, then restart the node. SQLite, PostgreSQL, and SQL Server roll back uncommitted steps. MySQL adds any missing tables on restart. If the upgrade still fails, investigate on a copy. Do not edit the step numbers in `orbit_schema`.
- **Your checks fail after the upgrade.** Stop all nodes running the new version. Restore the database backup, program, and keys from before the upgrade together. Writes made after the upgrade are not kept, so review them and enter them again.

## Version notes

### 0.0.2

**This upgrade requires downtime, and you cannot go back by restoring only the 0.0.1 program.** The database gains a table for service settings and a column for canary targets, both added automatically at startup. Version 0.0.1 cannot start with the upgraded database, so follow the steps above: stop all nodes and back up first. The NuGet packages have their own version number and do not need to be updated at the same time.

Check before you upgrade:

- **Clients.** Service discovery responses and subscription events have a new `protected` field. If you wrote a client that rejects unknown fields, relax that check first.
- **SQL Server.** Have an administrator [turn on snapshot isolation](sqlserver.en.md#prepare-the-database) before you start the new version, so that reads and writes wait for each other less. Orbit also runs without it and says so in the startup log.

Behavior that changes after the upgrade:

- **Reading configuration during a database outage.** Nodes now [keep serving from a copy in memory](operations.en.md#keep-reading-configuration-during-a-database-outage) for up to 30 minutes by default. They used to return 503. Meanwhile the content can be out of date, and read access that was just revoked can keep working. Set `Orbit__OutageReadMinutes=0` if you cannot accept this. SQLite is not affected.
- **The database is unreachable at startup.** The server [retries for about a minute](settings.en.md#storage-and-operating-mode) before exiting. It used to exit at once. It does not listen on its port meanwhile, so give startup checks more time.
- **A node restarts after a crash.** It can use its own name again at once. The new process waits for the old record to expire and then takes over, within about 10 seconds by default. It used to exit with an error.
- **Kerberos encryption with PostgreSQL.** The server no longer tries it by default, which avoids slow connections when DNS is unavailable. Set `GSS Encryption Mode` in the connection string if you need it.
