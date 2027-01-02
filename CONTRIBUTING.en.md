# Contributing to Orbit

[简体中文](CONTRIBUTING.md) · **English**

Keep each change traceable from the HTTP request through the use case and transaction to its tests and documentation. Start with the [architecture guide](docs/architecture.en.md). From the repository root, run `python3 tests/verify.py`. For frontend changes, also run `node --test tests/*.test.cjs`.

## Where to make a change

| Question | Start here | Boundary to preserve |
| --- | --- | --- |
| Which instances are eligible? | [Domain rules](src/Orbit.Domain/Naming/Instance.cs) | Use only inputs and domain models. The caller supplies the current time |
| Who checks revisions and records audit events? | [Configuration use case](src/Orbit.Application/Configuration/ConfigurationCenter.cs) | Use one write callback for the change and its audit event. Return the revision produced by that transaction |
| How do we support different databases? | [Storage implementation](src/Orbit.Infrastructure) | Pass business values as Dapper parameters. Keep SQL dialect differences in the infrastructure layer |
| How do we accept HTTP inputs? | [Endpoints and request models](src/Orbit/Http) | Group files by feature. Keep public responses independent of database row models |
| How does the client choose an endpoint and handle failures? | [SDK transport](src/Orbit.Client/Http) | Construct paths and parameters through typed methods. Never replay writes automatically |
| How does the console call the server? | [Console API module](src/Orbit/wwwroot/api.js) | Test request construction separately from the DOM, dialogs, and text diffs |

## Files and comments

- Use one top-level type per handwritten C# file. Match the file name to the type, start declarations at the left margin, and align file-scoped namespaces with directories. Keep business types out of `Program.cs` and `GlobalUsings.cs`.
- Organize types by feature. Reserve the domain layer’s `Common` directory for basic error models shared across modules. Deployment parameters belong in the application layer. Authentication and protocol handling belong in the host. Mirror the modules under test in the test tree and put test doubles in `Support`.
- Write XML documentation in Chinese to explain each type’s responsibility, public member semantics, and preconditions. Use inline comments to explain constraints, concurrency, units, or recovery behavior. Avoid restating the code. Production projects generate XML documentation and treat compiler warnings as errors.
- Manage dependency versions centrally in [Directory.Packages.props](Directory.Packages.props). After changing a version, run `dotnet restore Orbit.slnx --force-evaluate`, review the affected `packages.lock.json` files, and commit them with the change. Use locked mode for normal builds.
- Keep local databases, keys, connection strings, logs, and build output out of version control. Use separate directories, temporary credentials, and isolated databases for demos and automated tests.

## Example change

When adding an editable instance field, define its default value and what happens when a PATCH request omits it. In the domain layer, decide whether the field affects availability and `stateTag`. Check how registration, updates, discovery, and heartbeats project the field. For persistent fields, update the schema and read/write mappings for all four databases. Provide an upgrade path for existing installations. Changes to table creation statements only affect new tables.

Review the [API contract](docs/openapi.en.yaml), [HTTP guide](docs/api.en.md), [SDK](src/Orbit.Client), [console](src/Orbit/wwwroot), and examples together. For each new endpoint, document the minimum role, target cluster, failure responses, and whether a retry is safe. Register each new failure cause in [ErrorCode](src/Orbit.Domain/Common/ErrorCode.cs) or [ApiErrorCode](src/Orbit/Http/ApiErrorCode.cs), then update the SDK constants and [error code guide](docs/errors.en.md). Never rename a released code. Record behavior changes in the [upgrade guide](docs/upgrade.en.md).

## Before committing

1. Add xUnit tests for business rules and boundary conditions. Add black-box tests for behavior involving database locks, real time, protocols, or processes.
2. Run the relevant commands from the [testing guide](docs/testing.en.md). For persistence changes, run the PostgreSQL, MySQL, and SQL Server cluster suites. For UI changes, cover desktop and narrow screens.
3. Run `git diff --check` and `git diff --cached --check`. Check documentation links, versions, and commands from a clean directory.
4. Describe user-visible changes, test coverage, and upgrade and rollback implications in the commit message. Mention any external dependency tests you skipped.

## Website

The home page source is in [site](site). Documentation pages are generated from the guides in `docs`. When the main branch changes, the [website workflow](.github/workflows/pages.yml) deploys to [GitHub Pages](https://smallpeanutbaby.github.io/Orbit/). Pull requests only check that the site builds.

```bash
cd site
npm ci
npm run build
python3 -m http.server 8080 -d dist
```

- **The website is public.** The `groups` list in [build.mjs](site/build.mjs) decides which guides are published. A new guide stays off the site until you add it there.
- Local builds omit repository links by default and show links to source files as plain text. Set `REPOSITORY_URL` to preview the deployed links.
- The build fails and lists each location if a site link, image, or heading anchor is broken.
- Home page screenshots are in `site/images`, one set for each language in both light and dark. The page picks one to match the system theme. Retake them when the console or the server version changes.
- [screenshots.mjs](site/screenshots.mjs) starts a temporary Orbit server, adds demo data, and updates every screenshot in `docs/images` and `site/images`. It needs a Release build, etcd 3.5 or later, and Playwright.

```bash
npm install --no-save playwright
npx playwright install chromium
ORBIT_ETCD=/path/to/etcd node screenshots.mjs
```

## Publishing NuGet packages

The four libraries are published under the MIT license, with package names that start with `OrbitHub`. Their version comes from `OrbitPackageVersion` in [Directory.Build.props](Directory.Build.props). A version on nuget.org cannot be replaced or deleted, so raise the version whenever the contents change.

The readmes in [packaging](packaging) ship inside the packages and cannot be changed after publication either. Keep links to this repository out of the readmes and package metadata. Each readme has the full Chinese guide first and the English one second. Their code samples must match, which the [documentation tests](tests/documentation.py) check.

1. Before the first release, sign in to nuget.org and add a policy under Trusted Publishing in the user menu. Use `smallpeanutbaby` as the repository owner, `Orbit` as the repository, and `publish.yml` as the workflow file. Leave the environment empty.
2. Wait for verification to pass on the latest commit to `main`.
3. In GitHub Actions, run [Publish NuGet packages](.github/workflows/publish.yml) from `main` with the version and your nuget.org username.

The workflow uploads the exact packages verified for that commit. It does not rebuild them, and the repository stores no API key. After the upload, it waits up to 20 minutes until all four packages can be downloaded. If a run fails partway, run it again. Packages that are already public are skipped.

A 409 from nuget.org does not always mean a duplicate version. It can also mean that the name prefix is reserved for someone else, which is why names that start with `Orbit.` cannot be used.

## Publishing the Python and Node.js SDKs

Both SDKs are published as `orbithub-client`. Their versions are in [pyproject.toml](sdk/python/pyproject.toml) and [package.json](sdk/node/package.json). A published version cannot be replaced, so raise the version whenever the contents change. Both readmes ship inside the packages and follow the same rules as the NuGet package readmes.

GitHub Actions publishes the Python package, and the repository stores no key.

1. Before the first release, sign in to PyPI and add a GitHub publisher in your [account's publishing settings](https://pypi.org/manage/account/publishing/). Use `orbithub-client` as the project name, `smallpeanutbaby` as the owner, `Orbit` as the repository, and `publish-pypi.yml` as the workflow. Leave the environment empty.
2. Wait for verification to pass on the latest commit to `main`.
3. Run [Publish Python package](.github/workflows/publish-pypi.yml) from `main` with the version.

npm can set up automated publishing only for a package that already exists, so publish the first version by hand with an npm account. That has not happened yet, and the [readme](sdk/node/README.md) and the [guide](docs/sdks.en.md) describe installation from source. Before publishing, change the install command in both to `npm install orbithub-client`. Check out the latest verified commit on `main`, run these commands, then sign in and complete two-factor authentication in the browser when prompted.

```bash
npm login
```

```bash
npm publish ./sdk/node
```

## Publishing the server image

The server image is published to `ghcr.io/smallpeanutbaby/orbit`. Its version comes from `Version` in [Directory.Build.props](Directory.Build.props) and is independent of the NuGet package version. The workflow never overwrites a published version, so raise the version whenever the contents change.

1. Wait for verification to pass on the latest commit to `main`.
2. In GitHub Actions, run [Publish server image](.github/workflows/publish-image.yml) from `main`. It takes no parameters.
3. Then run [Release server image](.github/workflows/release-image.yml) with the version you just published.
4. Run [Publish server image to Docker Hub](.github/workflows/publish-dockerhub.yml) with the same version. Complete the setup below before the first run.
5. Update the download version in the [deployment guide](docs/deployment.en.md#get-the-image).

The publishing workflow rebuilds the linux/amd64 image for that commit, starts it, and checks its health. It then pushes the version tag and updates `latest`. It signs in to `ghcr.io` with the temporary token of the run, so no extra secret is needed.

Step 3 exports the published image unchanged and attaches it to a GitHub release, where anyone can download it without signing in. The tag `v<version>` points to the commit the image was built from.

Step 4 copies the same image to Docker Hub with an identical digest, so that others can use `docker pull` directly. Before the first run:

- Create a public repository named `orbit` on Docker Hub.
- Create a token under Personal access tokens in your Docker account settings, with the Repo Read & Write permission.
- In the GitHub repository, add the secrets `DOCKERHUB_USERNAME` and `DOCKERHUB_TOKEN` under Settings → Secrets and variables → Actions.

At the end, the workflow signs out and reads the image again. It reports an error if the repository is not public.

The image is private when first published. Before pulling it, sign in with a GitHub personal access token (classic) that has the `read:packages` scope. Enter the token as the password.

```sh
docker login ghcr.io -u smallpeanutbaby
docker pull ghcr.io/smallpeanutbaby/orbit:latest
```

## Changing release and recovery workflows

- Use `IReleaseQueries` on read-only paths. Create and update requests only through the write session’s `ReleaseCommands`. Keep the configuration baseline, approval state, and audit event in one transaction.
- When changing persisted columns, review both [startup schema checks](src/Orbit.Infrastructure/Schema/SchemaCheck.cs) and the [snapshot format](src/Orbit.Infrastructure/Recovery/SnapshotTable.cs). Cross-database snapshots preserve table and field order. Include version detection and a rollback plan for format changes.
- Update OpenAPI and frontend request tests when changing console routes, fields, or pagination. Take screenshots with [screenshots.mjs](site/screenshots.mjs) to keep passwords, actual users, and business configuration out of them.
- When adding console text, update the [English catalog](src/Orbit/wwwroot/messages.en.js) and run the [language tests](tests/frontend-language.test.cjs). Change both versions of a guide or API reference together. Keep language links reciprocal and match the field definitions in both OpenAPI files.
