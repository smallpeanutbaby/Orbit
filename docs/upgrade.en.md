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
