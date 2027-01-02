# Orbit console guide

[简体中文](console.md) · **English**

[Home](../README.en.md) · [Server settings](settings.en.md) · [.NET integration](client.en.md) · [HTTP API](api.en.md) · [Operations](operations.en.md)

After starting Orbit, open its root URL. The default is [http://127.0.0.1:8848](http://127.0.0.1:8848). The server provides the console directly, using local scripts, icons, and native browser forms. You can use the console without installing Node.js.

## First visit

The console defaults to Simplified Chinese. Select **English** on the sign-in page or in the toolbar to switch languages. Select **简体中文** to switch back. The browser remembers your choice when local storage is available. Application names, configuration content, and other user data stay in their original language.

The administrator username is `admin`. To find its password, see [Administrator account](identity.en.md#administrator-account). Everyone else signs in with a personal account. Service accounts are for applications and cannot sign in to the console. The browser uses a session cookie issued by the server. On shared devices, sign out at the bottom of the sidebar before leaving.

The two selectors in the header scope all resource operations. Check the **server cluster** first, then the **namespace**. An instance’s **zone** only filters service endpoints. When an administrator switches clusters, the browser accesses the new cluster’s data through the original entry address. Other users can only work with the cluster they connected to.

The server selects the initial namespace. Dynamic accounts start in the namespace specified by their first grant. The menu omits unauthorized namespaces. The role sets the upper limit on visible pages and actions. Resource grants determine which rows the user can see or edit.

| Page | What you can do | Access |
| --- | --- | --- |
| Overview | Inspect services, instances, configurations, and zones in the current scope | Signed in |
| Applications | Search by owner or linked resource and inspect dependencies, live instances, linked configurations, and approvals | Filtered by resource grants. Administrators can manage applications |
| Service discovery | Inspect instances, change weights, enable or disable instances, and deregister them | Requires service read access. Changes require write access to the target service |
| Configuration | Inspect keys, formats, and revisions. Load content and history on demand | Metadata access lists keys. Reading content requires read access |
| Release approvals, Recycle bin | Inspect release requests and recover retained content | Requires configuration read access. Submitting changes requires write access, and approving them requires approval access |
| Namespaces | Switch among visible namespaces and manage descriptions | Administrators can create and edit namespaces and delete empty ones |
| Subscriptions | Find clients by application, resource, group, or connection type | Administrators |
| Cluster nodes, Audit log | Check members, write consensus, entry node alerts, and changes | Administrators |
| Accounts & access | Manage dynamic users, service credentials, roles, and grants | Administrators |

Orbit loads data when you open a page, switch scope, or complete a write. Select **Refresh now** in the upper right to reload the current page, role, and visible namespaces. After a connection error, wait for recovery and refresh manually before drawing conclusions.

**Auto-refresh is off by default.** Enable it in the toolbar to watch heartbeats or approval status update every five seconds. Polling pauses while the tab is hidden, a refresh is in progress, or you are editing. Signing out turns it off.

- Overview and Service discovery aggregate all visible instances. The application editor also loads a complete overview once to list available resources.
- Other pages initialize identity, grants, namespaces, and visible nodes through `GET /api/v1/overview?compact=true`. The instance, configuration, and audit arrays in this response are empty. Use each resource’s own query for counts.
- With auto-refresh enabled, Configuration, Release approvals, Recycle bin, Audit log, and Accounts & access reload only the current list.

## Themes and quick navigation

Use the moon or sun button in the toolbar to switch themes. **Quick jump** in the sidebar supports page names, English routes, and page descriptions. Press Ctrl+K or ⌘K to open it. Use the arrow keys to select a page, Enter to open it, and Esc to close the search. Results contain only pages visible to your identity. Quick jump stays on the current page while an editing form is open.

![Overview in dark mode](images/dark.en.png)

## Read the overview

**Healthy** means the instance passes its health check. **Available** also requires the instance to be enabled with a positive weight. In this example, 19 of 20 instances are healthy. One healthy instance is disabled, leaving 90% available.

![Service distribution, availability, nodes, and recent activity in Overview](images/overview.en.png)

When the namespace has no visible instances or configurations, Overview shows links to get started. Once services register, the distribution table distinguishes services with the same name by group. Services with unavailable instances appear first. Each column represents a zone. Green indicates available instances, orange indicates disabled or zero-weight instances, and red indicates unhealthy instances. A dash means the zone has no instances. Cells show available and total counts. Select a count to inspect endpoint details. If a zone contains several instances, select an address first.

## Create an application and trace its dependencies

1. As an administrator, open **Applications** and select **New application**. Create a payment application with code `payment`, then an orders application with code `orders`. Give each a name and an owner. The application code is permanent. You can update the business version at any time.
2. Edit the orders application. In the linked services section, choose an existing service or select **Add manually** and enter group `DEFAULT_GROUP` and service name `orders`. Link the configuration `orders.json` the same way. You may declare resources before deploying them.
3. Under **Dependencies**, select the payment application. Save and open the orders application. Its graph points from orders to payment. Select the payment node to see orders under **Callers**. The graph shows visible, explicitly declared direct dependencies. It does not infer traffic volume.
4. Inspect **Services & instances**, **Linked configurations**, and **Recent releases** for runtime status and the 50 most recent related approval requests. Administrators can also link existing service accounts and inspect credential status. Linking an account leaves its access rights unchanged.
5. Remove references from callers before deleting an application. Deletion removes the profile and its associations. Services, configuration, and accounts remain.

Sort the catalog by code, most recent update, or number of linked services. Switch between cards and a list in the upper right without losing search terms or team filters. On desktop, use the button on the left of the toolbar to collapse the sidebar. The browser stores sidebar, catalog view, and theme preferences. With local storage disabled, these controls still work on the current page.

![Applications in list view with the desktop sidebar collapsed](images/application-list.en.png)

Within a namespace, a group and service name together identify a service for ownership. Each service can belong to one application. Several applications can share a configuration. To transfer a service, unlink it from its original application first. The search box matches application names, codes, owners, teams, service names, and configuration keys.

## Inspect service subscribers and configuration watchers

Administrators can open **Subscriptions** from three places.

- Choose **Subscribers** in the service list to prefill the service name and group. Choose **Watchers** in the configuration list to prefill the configuration key and group.
- Choose **Subscriptions** on an application’s details page to filter by the application code clients report. Clients that omit this code do not appear under a specific application.
- Open the page from the sidebar to see the whole namespace. Type, group, resource name, and application code all use exact matching. Each page contains up to 50 entries. Choose **Reset** to clear all filters.

For the watchers of one configuration, the number of clients per version appears above the list, and each row shows the version that client received: **up to date**, **Canary active**, or **outdated**. It updates within about 5 seconds after a publication. See [which configuration version each client has](streams.en.md#see-which-configuration-version-each-client-has) for the rules.

`SSE` identifies a push connection. `WATCH` identifies a request waiting for a configuration change. One batch request can produce several entries. Allow time for the list to update after clients stop, disconnect, or switch nodes. Clients declare their own application and client IDs. Check **Identity** and the **Audit log** when investigating access.

## Verify service discovery with one instance

1. In **Service discovery**, select **Register instance**. Keep group `DEFAULT_GROUP` and enter service name `orders`, address `127.0.0.1`, port `18080`, and zone `east`.
2. Leave **Ephemeral instance** unchecked for now. Select **Register**, expand `orders`, and verify the address and metadata in **Details**. Registration adds a directory entry without starting an application process.
3. Select **Edit** and set the weight to 0. You can still find the instance under **Unavailable**. The healthy count in Overview may stay the same because availability additionally requires the instance to be enabled with a positive weight.
4. Select **Deregister** when done. This affects only the selected group, zone, and address. If a concurrent change causes a conflict, refresh and review the current state before proceeding.

Manual registration creates a persistent instance by default. The operator maintains its health state. Ephemeral instances require periodic renewals from the application process. The console sends no heartbeats on its behalf. Instances managed by the [SDK](client.en.md) continue renewing after changes to weight, enabled state, or application metadata. Before a planned shutdown, stop the managed session to prevent automatic re-registration when the client detects that its lease is gone.

### Change several instances at once

Expand a service and select instances, or use **Select all**. Then choose **Enable**, **Disable**, **Change weight**, or **Deregister**. Each operation covers up to 100 instances, and if one fails, none of them change. A common use is to disable a group of machines before a deployment and enable them again afterwards.

Changes to the weight, enabled state, and metadata of ephemeral instances are saved as [operator settings](api.en.md#operator-settings), so they stay in effect after the application restarts. Such an instance carries an **Operator settings** label. Hover over it to compare with the values of the application. Select **Restore application values** to remove the settings. Addresses that are no longer registered but still have settings appear at the top of the expanded service. Select **Restore** there when you no longer need them.

### Set the protection threshold

Select **Settings** next to a service and enter a protection threshold and a description. When the share of healthy instances falls below the threshold, **Protected** appears next to the service name and callers also receive unhealthy instances, so the few remaining healthy ones do not get all the traffic. If you are not sure what to choose, start with 50%. See [protection threshold](api.en.md#protection-threshold) for the exact rules.

## Publish configuration and verify a canary

Use two browser sessions to practice approval. Sign in as `writer` or a user with configuration write access to submit the request. Use `admin` or [a user with approval access](identity.en.md#set-up-approvers) in the reviewer session. Nobody can approve their own request. Mandatory approval hides direct publication and bulk import controls.

1. **Establish a baseline.** In **Configuration**, select **New configuration**. Enter key `orders.json`, group `DEFAULT_GROUP`, format `json`, and content `{"pageSize":20}`. Publish directly if allowed. Otherwise choose **Full release with approval** and ask an approver to approve it under **Release approvals**.
2. **Submit a canary.** Open the live configuration, change it to `{"pageSize":50}`, choose **Canary with approval**, enter 10, and submit. Only updates to existing configurations support a rollout percentage from 1 through 99. You can also fill in **Target IPs or CIDR blocks** and **Target labels** to give those clients the new version first. The percentage can then be 0. Write labels as `region=hz|sh, env=test`, with a vertical bar between accepted values. If the configuration already has another canary, **Priority** decides which one is checked first. Higher values come first. See [Run several canaries at once](releases.en.md#run-several-canaries-at-once).
3. **Review independently.** In the same cluster and namespace, the approver opens the request in **Release approvals**. Check the request ID, baseline revision, author, candidate content, and diff. Choose **Approve** or **Reject**, then select **Confirm decision**. Authors cannot review their own requests.
4. **Observe the candidate.** Canary assignment uses a stable `clientId`, and [targeted IPs and labels](releases.en.md#target-ips-or-labels) match first. The console shows the live revision when you open a configuration. Verify actual responses with the [SDK](client.en.md) and a client ID. The percentage controls how IDs map to buckets. Small client populations can see a different proportion.
5. **Promote or cancel.** An approver can choose **Promote to all**, which also ends the other canaries of the same configuration. The author or original reviewer can cancel an unfinished request. After cancellation, clients read the stable revision again. If the baseline changed, cancel or reject the old request and submit a new one based on the latest content.

The configuration list loads 15 metadata entries per page. Key names support substring search. Group names require exact matches. About 250 milliseconds after typing stops, the server filters before paginating. It reads content only for viewing, editing, comparing, reviewing, or exporting. Line numbers beside the content help you locate reported syntax errors. If you see **Metadata only**, grant read access to the relevant namespace, group, and key.

### Search, delete in bulk, and describe

- **Search by content**: change **By key** next to the search box to **By content** and enter the text. The search is case-sensitive. The list shows the line number and content of the first hit. Do not use it to search for passwords. [Search by content](api.en.md#search-by-content) explains why.
- **Delete in bulk**: select configurations or **Select this page**, then click **Delete selected**. The selection survives paging, and one operation covers at most 100 entries. If anyone has changed one of them, nothing is deleted. The checkboxes are hidden when approvals are mandatory. Submit a deletion request for each configuration instead.
- **Descriptions**: when creating or editing, you can record the purpose and owner, shown below the key. Editing only the description creates no revision and needs no approval.

### Compare revisions and recover deleted configuration

- In **Configuration**, select **History** and choose an older revision. A red minus indicates a line removed from the current version. A green plus indicates a line added in the target. Restoring republishes the selected content and format as a new revision.
- For a deleted configuration, open **Recycle bin**, select **View history**, and choose a revision with content. Restoration requires the key to remain absent. It cannot overwrite a key that another user recreated.
- When approval is mandatory, use **Request restore**. The recycle bin depends on retained history. An implicitly created namespace may disappear after its last resource is removed. An administrator can recreate the same namespace and check for retained history. Explicitly deleting a namespace also clears its history and recycle bin, so recreating it cannot bring them back. If history has expired, follow the [backup and recovery procedures](operations.en.md).

### Clone configuration and manage quotas

On a configuration row in the source namespace, select **Clone** and choose a target namespace. By default, the group and key stay the same. Within the same namespace, change either the group or the key. Cloning copies only the selected live revision’s format and content. You need read access to the source and write access to the target.

- **Create.** By default, the target key must be absent. If another user creates that key before submission completes, the server refuses to overwrite it.
- **Overwrite.** Select **Check target**, compare the source and target, and confirm that the specified target revision may be overwritten. Changing the target clears confirmation. Check again if either revision changes.
- **Approval.** When approval is mandatory, a writer submits the request and an approver handles it under **Release approvals** in the target namespace. The live revision stays unchanged until approval.

Administrators can open **Configuration → Quotas** to see the number of live keys and UTF-8 content bytes. Set the two limits independently. Use 0 to remove a limit. A limit cannot fall below current usage. Empty content still consumes one key. Deletion frees capacity. Historical revisions do not count toward the current quota.

### Copy a batch of configurations to another namespace

1. In the source namespace, choose **Export**, set the page number and size, and select **Preview export**. Download each JSON file. Keep the same page size across consecutive pages. Each page contains up to 100 items filtered by content read access. Local search filters do not affect the export. Store and dispose of files carefully because they contain plaintext.
2. Switch to the target namespace, choose **Import**, and select the downloaded file. The dialog shows the source, target, total items, overwrites, and actual request size in bytes. For requests over 1 MiB, download the split files first. Confirm each file in order. A failure in a later file leaves earlier commits in place.
3. Exported entries default to `expectedRevision` 0, which permits creation only. To update an existing key, read its current revision in the target namespace and put that positive number in the file. Each batch accepts at most 100 entries. If an import fails, check permissions, revisions, and content size.

## Grant access to people and applications

Sign in as an administrator and open **Accounts & access**. Verify the cluster in the header. Select **New account**, then choose a user or service account. Usernames accept 1 to 64 lowercase ASCII letters, digits, dots, underscores, or hyphens. Start with a letter or digit. Deployment role names are reserved.

Each rule applies to one specific namespace. A single `*` matches every group or name. This example grants only the access needed for each task.

| Namespace | Resource | Group | Name | Access | Purpose |
| --- | --- | --- | --- | --- | --- |
| dev | Service | DEFAULT_GROUP | orders | Read and write | Register and renew orders instances |
| dev | Config | DEFAULT_GROUP | orders.json | Read | Load application configuration |
| dev | Config | shared | * | Metadata only | Browse shared keys without reading their content |
| prod | Config | * | * | Read and approve | Approve other people's requests without changing configurations |

When several accounts need the same access, select **New role** at the bottom of the page, add its rules, then select the role in each account. Changing a role changes every account that uses it. See [Reuse permissions with roles](identity.en.md#reuse-permissions-with-roles).

Each account accepts up to 64 direct rules, and needs at least one if no role is selected. Grants are cumulative, so broad read/write rules can extend the effective access of more specific rules. Approval does not include write access. Someone who both edits and approves needs one rule of each kind for the same configuration. A new account shows its username and password. Save the password in a secret manager immediately. It is shown once, when you create the account or select **Change password**. After closing the dialog, you cannot display it again.

Use **Edit access** to change rules or disable an account. **Revoke password** invalidates the existing password and sessions. After re-enabling a disabled account, change its password and update the application. Manage the administrator password through server settings.

## Verify write consensus

As an administrator, open **Cluster nodes**. Check both the Orbit server nodes and the **Write consensus** panel. The panel shows the selected cluster and separately identifies the current entry node. With consensus enabled, it lists the confirmed database revision, etcd leader, term, quorum, member probe results, and write status returned by the server. The etcd and Orbit node lists represent separate memberships. **Runtime settings** above the node list [changes log levels, traffic limits, and some switches without a restart](operations.en.md#change-settings-without-a-restart).

## Troubleshooting

| Symptom | What to check |
| --- | --- |
| The service list shows an instance but a client cannot find it | Verify the cluster, namespace, group, and zone. Then check health, enabled state, and weight |
| A key is visible but its content is inaccessible | Check whether the account only has metadata access or whether its grants match other groups |
| A submission returns 409 | Preserve local edits, then refresh and check the revision, instance state, active canary, and approval policy |
| Alert origin stays the same after switching clusters | Members in Cluster nodes belong to the target cluster. The alerts panel identifies the entry cluster and node that actually received the request |
| An old node remains offline | Confirm the process has stopped permanently and choose **Retire** in the node list. Online nodes cannot be retired |
| You need to trace a change | Open **Audit log** in the target namespace. Page through events in reverse chronological order. Keyword search filters actions, targets, and actors on the current page only |

## Test the frontend

Run the following command from the repository root with a Node.js version that supports the built-in test runner and Fetch. The tests cover [API requests](../tests/console-api.test.cjs), permissions and approval actions, [application and configuration tools](../tests/frontend-workspace.test.cjs), and [line endings and text diffs](../tests/config-text.test.cjs).

```sh
node --test tests/*.test.cjs
```
