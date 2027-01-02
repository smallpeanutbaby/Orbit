# Orbit 开发约定

**简体中文** · [English](CONTRIBUTING.en.md)

目标是让一项需求能从 HTTP 请求一路追踪到用例、事务、测试和文档。先阅读[架构导航](docs/architecture.md)，然后在仓库根目录运行 `python3 tests/verify.py`。验证前端另运行 `node --test tests/*.test.cjs`。

## 改哪一层

| 问题 | 首选位置 | 需要保持的边界 |
| --- | --- | --- |
| 什么实例可以被选中 | [领域规则](src/Orbit.Domain/Naming/Instance.cs) | 只用输入参数和领域模型，时刻由调用方提供 |
| 谁负责比较版本并保存审计 | [配置用例](src/Orbit.Application/Configuration/ConfigurationCenter.cs) | 变更与审计使用同一个写回调，返回本次事务产生的版本 |
| 如何适配不同数据库 | [存储实现](src/Orbit.Infrastructure) | 业务值用 Dapper 参数传入，方言差异留在基础设施 |
| 怎样接收 HTTP 参数 | [端点与请求模型](src/Orbit/Http) | 按功能分目录，公开响应独立于数据库行模型 |
| 如何处理选址与失败 | [SDK 传输层](src/Orbit.Client/Http) | 业务调用只通过类型化方法构造路径和参数，写入不自动重放 |
| 页面如何调用服务 | [控制台请求模块](src/Orbit/wwwroot/api.js) | 将请求构造与 DOM、弹窗、文本差异计算分开测试 |

## 文件与注释

- 每个 C# 手写源文件保留一个同名顶层类型，声明顶格。目录与文件级命名空间一致。入口 `Program.cs` 与 `GlobalUsings.cs` 不放业务类型。
- 按业务模块组织类型。领域层的 Common 仅用于跨模块的基础错误模型。部署参数归应用层，认证和协议归宿主。测试目录按被测模块对应组织，替身放在 Support。
- 用中文 XML 文档解释类型职责、公开成员语义和调用前提。分支注释说明约束、并发时序、单位或恢复行为。不要用注释逐字重复语句。生产项目生成 XML 文档，编译警告按错误处理。
- 项目依赖统一在 [Directory.Packages.props](Directory.Packages.props) 管理。变更版本后执行 `dotnet restore Orbit.slnx --force-evaluate`，核对受影响的 `packages.lock.json` 并一并提交。常规构建使用锁定模式。
- 不提交本地数据库、密钥、连接字符串、运行日志或构建产物。演示和自动化测试使用独立目录、临时凭据与隔离数据库。

## 变更示范

给实例增加可编辑字段时，先约定缺省值及 PATCH 未提供字段时的行为。在领域层决定该字段是否影响可用性和 `stateTag`，再检查注册、更新、发现和心跳的投影。需要持久化时，为四种数据库同时更新结构和读写映射，已有库必须配套升级路径。仅改建表语句不能改变旧表。

同步检查 [接口约定](docs/openapi.yaml)、[调用文档](docs/api.md)、[SDK](src/Orbit.Client)、[控制台](src/Orbit/wwwroot) 和示例。新接口需确定最低角色、目标集群、失败状态以及是否能安全重试。新的失败原因先登记到 [ErrorCode](src/Orbit.Domain/Common/ErrorCode.cs) 或 [ApiErrorCode](src/Orbit/Http/ApiErrorCode.cs)，再同步 SDK 常量和[错误码文档](docs/errors.md)。已发布的错误码不能改名。行为变化写入[升级说明](docs/upgrade.md)。

## 提交前检查

1. 给业务边界写 xUnit 测试。需要数据库锁、真实时间、协议或进程行为时，增加相应的黑盒用例。
2. 跑 [测试与验收](docs/testing.md) 中适用的命令。涉及持久化时分别运行 PostgreSQL、MySQL 和 SQL Server 集群测试。涉及页面时覆盖桌面与窄屏。
3. 使用 `git diff --check` 与 `git diff --cached --check` 检查改动。确保文档链接、版本和命令在干净目录中可用。
4. 提交说明包含用户能观察到的变化、验证范围、升级与回退影响。注明未运行的外部依赖测试。

## 官网

首页源码在 [site](site)，文档页由 `docs` 中的指南生成。主分支更新后，[发布流程](.github/workflows/pages.yml)自动部署到 [GitHub Pages](https://smallpeanutbaby.github.io/Orbit/)。合并请求只检查能否生成，不部署。

```bash
cd site
npm ci
npm run build
python3 -m http.server 8080 -d dist
```

- **官网对所有人公开。** 公开哪些指南由 [build.mjs](site/build.mjs) 的 `groups` 决定，新指南加入清单后才会发布。
- 本地生成的页面默认不含仓库链接，指向源码的链接只保留文字。设置 `REPOSITORY_URL` 可以预览部署后的链接。
- 站内链接、图片或标题锚点失效时，构建会失败并列出位置。
- 首页截图在 `site/images`，中英文和深浅色各一套，页面按系统的深浅色选用。控制台界面变化或服务端升版本后重新截图。
- [screenshots.mjs](site/screenshots.mjs) 会启动临时的 Orbit，写入演示数据，更新 `docs/images` 和 `site/images` 中的全部截图。它需要 Release 构建、etcd 3.5 以上版本和 Playwright。

```bash
npm install --no-save playwright
npx playwright install chromium
ORBIT_ETCD=/path/to/etcd node screenshots.mjs
```

## 发布 NuGet 包

四个类库以 `OrbitHub` 开头的包名和 MIT 许可证发布，版本号取自 [Directory.Build.props](Directory.Build.props) 的 `OrbitPackageVersion`。nuget.org 上的版本不能覆盖或删除，内容有变化时先提高版本号。

[packaging](packaging) 中的说明随包发布，发布后同样不能修改。说明和包信息中不要放指向仓库的链接。每份说明先中文后英文，两部分的代码保持一致，由 [文档测试](tests/documentation.py)检查。

1. 首次发布前，登录 nuget.org，在用户菜单的 Trusted Publishing 中添加策略。仓库所有者填 `smallpeanutbaby`，仓库填 `Orbit`，流程文件填 `publish.yml`，环境留空。
2. 等待主分支最新提交的验证流程通过。
3. 在 GitHub Actions 中选择 [Publish NuGet packages](.github/workflows/publish.yml)，从 `main` 运行，填写版本号和 nuget.org 用户名。

流程只上传该提交通过验证的原包，不重新编译，也不需要在仓库中保存 API Key。上传后会等待四个包都能下载，最多 20 分钟。中途失败可以重新运行，已经公开的包会跳过。

nuget.org 返回 409 时不一定是版本重复，也可能是包名前缀已被其他人保留。`Orbit.` 开头的名字就因此无法使用。

## 发布 Python 和 Node.js SDK

两个 SDK 的包名都是 `orbithub-client`，版本号分别写在 [pyproject.toml](sdk/python/pyproject.toml) 和 [package.json](sdk/node/package.json) 中。已发布的版本不能覆盖，内容有变化时先提高版本号。两份 README 随包发布，格式要求与 NuGet 包的说明相同。

Python 由 GitHub Actions 发布，仓库不保存密钥。

1. 首次发布前，登录 PyPI，在[账号的发布设置](https://pypi.org/manage/account/publishing/)中添加 GitHub 发布者。项目名填 `orbithub-client`，所有者填 `smallpeanutbaby`，仓库填 `Orbit`，流程文件填 `publish-pypi.yml`，环境留空。
2. 等待主分支最新提交的验证流程通过。
3. 选择 [Publish Python package](.github/workflows/publish-pypi.yml)，从 `main` 运行，填写版本号。

npm 要求包已经存在，才能为它设置自动发布，因此首个版本用 npm 账号手动发布。目前还没有发布，[README](sdk/node/README.md) 和[使用说明](docs/sdks.md)写的是从源码安装，发布前先把安装命令改为 `npm install orbithub-client`。在主分支最新且通过验证的提交上执行以下命令，按提示在浏览器中登录并完成两步验证。

```bash
npm login
```

```bash
npm publish ./sdk/node
```

## 发布服务端镜像

服务端镜像发布到 `ghcr.io/smallpeanutbaby/orbit`，版本号取自 [Directory.Build.props](Directory.Build.props) 的 `Version`，与 NuGet 包的版本无关。流程不会覆盖已发布的版本，内容有变化时先提高版本号。

1. 等待主分支最新提交的验证流程通过。
2. 在 GitHub Actions 中选择 [Publish server image](.github/workflows/publish-image.yml)，从 `main` 运行，无须填写参数。
3. 再运行 [Release server image](.github/workflows/release-image.yml)，填写刚发布的版本号。
4. 运行 [Publish server image to Docker Hub](.github/workflows/publish-dockerhub.yml)，填写同一个版本号。首次运行前先完成下面的准备。
5. 更新[部署手册](docs/deployment.md#准备镜像)中的下载版本号。

发布流程重新构建该提交的 linux/amd64 镜像，启动并通过健康检查后推送版本标签，再更新 `latest`。推送到 `ghcr.io` 使用本次运行的临时令牌，不需要另外保存密钥。

第 3 步把已发布的镜像原样导出，作为 GitHub Release 的附件，任何人不登录就能下载。标签 `v<版本号>` 指向构建镜像的提交。

第 4 步把同一个镜像复制到 Docker Hub，两处的摘要相同，其他人可以直接 `docker pull`。首次运行前需要准备：

- 在 Docker Hub 创建名为 `orbit` 的公开仓库。
- 在 Docker 账号设置的 Personal access tokens 中创建令牌，权限选 Repo Read & Write。
- 在 GitHub 仓库的 Settings → Secrets and variables → Actions 中添加密钥 `DOCKERHUB_USERNAME` 和 `DOCKERHUB_TOKEN`。

流程最后会退出登录再读取镜像，仓库不是公开的就会报错。

首次发布的镜像默认私有。拉取前用具有 `read:packages` 权限的 GitHub 个人访问令牌（classic）登录，密码处填写令牌。

```sh
docker login ghcr.io -u smallpeanutbaby
docker pull ghcr.io/smallpeanutbaby/orbit:latest
```

## 修改发布与恢复流程

- 只读路径使用 `IReleaseQueries`。追加和更新申请只能经写会话的 `ReleaseCommands`。配置基线、审批状态与审计需要同一笔事务。
- 调整持久列时同步核对 [启动结构检查](src/Orbit.Infrastructure/Schema/SchemaCheck.cs) 和 [快照格式](src/Orbit.Infrastructure/Recovery/SnapshotTable.cs)。跨库快照保留表和字段顺序，格式变更应提供版本判定及回退方案。
- 修改控制台路由、字段和分页时更新 OpenAPI 及前端请求测试。更换截图请运行 [screenshots.mjs](site/screenshots.mjs)，避免拍入密码、真实用户和业务配置。
- 新增控制台文案时同步维护 [英文词表](src/Orbit/wwwroot/messages.en.js)，运行 [语言测试](tests/frontend-language.test.cjs)。改动指南或接口说明时同步更新同名 `.en.md` 或 `docs/openapi.en.yaml`，保持双向语言链接和字段定义一致。
