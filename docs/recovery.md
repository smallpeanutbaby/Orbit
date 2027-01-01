# 备份、跨区同步与切主

**简体中文** · [English](recovery.en.md)

这份手册解决两个问题。平时把单个服务端集群的持久数据复制到独立数据库。主库不可恢复时，确认旧主已隔离，再提升备库并验证客户端读写。

**选择恢复目标时，先看最近一次成功应用的快照时间。** Orbit 采用单向、异步的全量快照。文件生成、跨区传输和备库应用都需要时间，周期值不能作为数据损失上限。要求每笔提交都同步到异地时，应在数据库层另外部署同步复制。

## 格式与共识

快照只能由相同或更新版本的 Orbit 恢复，因此先升级备库，再升级主库。主库开启共识之后，不要用开启之前的快照恢复，这类快照没有写入身份的绑定记录。

开启[写入共识](consensus.md)后，目标执行 `promote` 时需要原 etcd 组在线并提供相同的接入设置。目标备库会用本地生成的候选身份申请交接。保留停写与隔离步骤，防止旧入口继续返回过期读结果和已获确认的在途事务延迟提交。若交接后本地提交失败，先隔离两边，再用同一个备库目录或数据库重试提升。

## 数据边界

| 随快照恢复 | 需要重新提供或重建 |
| --- | --- |
| 应用和资源关联、配置配额与计数、服务设置、写入共识绑定 | 订阅连接由 SDK 重建。候选身份由独立目标生成 |
| 一个 `ClusterId` 的命名空间、持久实例、稳定配置、保留的历史和删除标记 | 临时实例由客户端重新注册。节点会话、空间锁和过期时钟由新进程重建 |
| 审批、灰度状态、动态账号资料、密码摘要、保留的审计 | 服务端配置、管理员密码、票据密钥、正文密钥环、快照密钥、采集与探活设置 |

共库多集群要分别导出，**每条接收链使用独立的空数据库**。目标库在提升前只允许备库进程写入。请勿将备库与测试库、其他集群或应用业务表混用。恢复时保留集群 ID，目标可选另一种数据库。若要改名或合并，使用[配置导入导出](releases.md)并重新注册服务。

## 在本机跑一次切换

准备 .NET 10 SDK、Bash、OpenSSL 和 curl。在仓库根目录的新终端执行。命令只在新建的临时目录中写入数据，使用 18871 和 18872 两个本机端口。不要继承现有生产配置。

```bash
set -euo pipefail
dotnet build src/Orbit -c Release
dll="$PWD/src/Orbit/bin/Release/net10.0/Orbit.dll"
lab=$(mktemp -d)
export Orbit__Provider=SQLite Orbit__Mode=Standalone Orbit__ClusterId=demo
export Orbit__ConfigKeys="$(openssl rand -base64 32)"
export Orbit__Recovery__Key="$(openssl rand -base64 32)"
export Orbit__Recovery__Path="$lab/shared/latest.orbit"
export Orbit__DataDirectory="$lab/primary"
export Orbit__AdminToken="$(openssl rand -hex 32)"
base=http://127.0.0.1:18871
dotnet "$dll" --contentRoot "$PWD/src/Orbit" --urls "$base" >"$lab/primary.log" 2>&1 &
pid=$!
trap 'if [ -n "${pid:-}" ]; then kill "$pid" 2>/dev/null || true; fi' EXIT
curl -fsS --retry 20 --retry-connrefused --retry-delay 1 "$base/health"
curl -fsS -u "admin:$Orbit__AdminToken" -X PUT "$base/api/v1/configs" -H 'Content-Type: application/json' \
  -d '{"key":"cutover","content":"before","expectedRevision":0}'
Orbit__Recovery__Action=backup dotnet "$dll"
```

保留该终端。看到 `backup cluster=demo snapshot=…` 后，在同一终端把快照装入备库。备库未提升时，普通服务启动会被拒绝。

```bash
export Orbit__DataDirectory="$lab/standby"
Orbit__Recovery__Action=restore dotnet "$dll"
kill "$pid"
wait "$pid"
pid=
Orbit__Recovery__Action=promote dotnet "$dll"
base=http://127.0.0.1:18872
dotnet "$dll" --contentRoot "$PWD/src/Orbit" --urls "$base" >"$lab/new-primary.log" 2>&1 &
pid=$!
curl -fsS --retry 20 --retry-connrefused --retry-delay 1 "$base/health"
curl -fsS -u "admin:$Orbit__AdminToken" "$base/api/v1/configs?key=cutover"
curl -fsS -u "admin:$Orbit__AdminToken" -X PUT "$base/api/v1/configs" -H 'Content-Type: application/json' \
  -d '{"key":"cutover","content":"after"}'
curl -fsS -u "admin:$Orbit__AdminToken" "$base/api/v1/configs/history?key=cutover"
kill "$pid"
wait "$pid"
pid=
printf '演练数据保存在 %s\n' "$lab"
```

首次读取应得到 `before`，新写入的修订号更大，历史按 `after`、`before` 的顺序返回。演练保留两个临时数据库和快照，退出该终端前按需归档。切主默认只接受 300 秒内的快照。如果演练中途暂停超过 5 分钟，重新运行整套演练。

## 接入跨区文件通道

1. **主区**选一个节点启用周期备份。设置 `Orbit__Recovery__IntervalSeconds=60`、`Orbit__Recovery__Path=/mnt/ship/orders.orbit` 和独立的 `Orbit__Recovery__Key`。其余节点保持周期为 0。每次导出先写同目录临时文件，刷盘后替换目标。
2. **传输**使用运维团队提供的跨区共享卷，或把完整文件复制到目标目录的临时文件后原子改名。Orbit 负责生成和消费文件，跨区存储、带宽、路径权限和历史归档由部署方管理。只保留 latest 无法找回更早的误操作。
3. **备区**配置独立空库、相同的集群 ID、租约、密钥环、快照密钥和本地接收路径。先用 `restore` 验证一次，再运行以下常驻命令。它不开放 HTTP 端口。

```bash
Orbit__Recovery__Action=follow Orbit__Recovery__IntervalSeconds=10 dotnet Orbit.dll
```

4. **监控**检查备区日志中的 `snapshot` 与 `ageMs`。前者是源库 Unix 毫秒时间，后者依赖两地时钟同步。监控文件时间、进程退出、同步失败、快照持续滞后和剩余磁盘。主区成功导出无法证明备区已应用。
5. **恢复验证**在另一套空库执行 `restore` 和隔离的提升演练。核对配置中的中文、多行、删除、历史、审批及授权，测试修订号和事件号仍可递增。

单份快照以一致的数据库读事务生成。接收端校验文件、帧顺序、来源、模式和租约，应用前后核对配置密钥。未完整接收或事务失败时保留上次成功的业务数据。相同时间戳重复投递会跳过，旧时间戳被拒绝。文件大时需要为读快照、事务日志、接收文件和临时文件留足空间。

每份快照都包含全部数据，备库收到后整体替换。数据很多时，导出和导入各需要[几十秒到几分钟](performance.md#大数据量)。备份周期建议大于两者之和，`MaxAgeSeconds` 应大于备份周期、传输和导入时间的总和，否则备库刚导入完就超过时效，不能提升。

## 主库中断时的操作顺序

1. 停止新写入。通过数据库权限、网络或停机隔离原主库和旧节点，核实不能再接受写入。**无法确认隔离时不要提升**，Orbit 没有跨库仲裁。
2. 在备区查最近一次成功应用的时间，判断未复制的写入是否可接受。核查快照之后的账号撤销、禁用、密钥轮换、配置紧急回退。必要时先从旧主补一份快照。停止 `follow`。
3. 在备区运行 `Orbit__Recovery__Action=promote dotnet Orbit.dll`。超过 `MaxAgeSeconds`、时钟倒退、密钥或策略不一致时先排查原因。提升后备库转为主库，旧接收进程不能再覆盖它。
4. 使用原有审批和认证约束启动一个节点，确认 `/health` 成功且 `/api/v1/identity` 返回正确的集群。核对审计、重新落实未同步的权限撤销，再开放客户端流量。检查持久实例探活、新配置读写及临时实例重注册。
5. 逐个加入其余节点。切换后若已产生新写入，不要直接切回旧库。归档旧现场，使用新主导出的快照初始化全新的备库，重新建立同步。

[参数清单](settings.md) · [故障与告警](operations.md) · [恢复回归测试](../tests/recovery.py) · [跨库验证](../tests/portable.py)

## 如何解释本地演练结果

同一个 SQLite 故障用例分别测得 **2.95 秒**和 **16.36 秒**。计时从确认旧主进程已停止开始，包含提升命令、新进程启动、读取核对和新写入，第二次与其他构建和数据库测试同时运行。两次都已预先应用了最新快照。这个样本没有计入发现故障、确认隔离、人工决策、异地传输和流量切换时间，不能作为生产恢复时间承诺。

持续接收另由 [replication.py](../tests/replication.py) 验证。先启动接收端，再让源端连续发布两个版本。确认备库分别应用后，停止旧主、提升备库、写入第三个版本。重启旧接收进程必须失败，且第三个版本仍可读取。
