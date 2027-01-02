'use strict';

// 只处理服务端 ProblemDetails 和节点告警。用户配置、描述和业务标识不经过此词表。
const orbitEnglishProblems = Object.freeze({
  // 请求边界、通用状态与输入
  "请求的资源不存在。": "The requested resource does not exist.",
  "该资源不支持此请求方法。": "This resource does not support that HTTP method.",
  "登录请求过于频繁，请稍后重试。": "Too many sign-in attempts. Try again later.",
  "节点尚未就绪。": "This node is not ready yet.",
  "请求未完成。": "The request could not be completed.",
  "集群与节点 ID 只能包含字母、数字、点、下划线和连字符，最长 100 字符。": "Cluster and node IDs allow up to 100 letters, digits, periods, underscores, or hyphens.",
  "仅允许本机访问。": "This server accepts local requests only.",
  "不接受跨站请求。": "Cross-site requests are not allowed.",
  "浏览器使用 HTTPS，但服务端收到的是 HTTP。请在服务端设置 Orbit__TrustedProxies，并让代理传递 X-Forwarded-Proto。": "The browser used HTTPS but the server received HTTP. Set Orbit__TrustedProxies on the server and have the proxy send X-Forwarded-Proto.",
  "请直接打开控制台。": "Open the console directly.",
  "请求格式或大小不符合要求。": "Check the request format and size.",
  "JSON 格式不正确。": "Invalid JSON.",
  "数据存储暂不可用，请稍后重试。": "Storage is temporarily unavailable. Try again later.",
  "内部错误，请检查服务端日志。": "Internal error. Check the server logs.",
  "请使用 UTF-8 编码的 application/json 请求体。": "Send an application/json request body encoded as UTF-8.",
  "缺少 JSON 请求体。": "A JSON request body is required.",
  "before 须为正整数。": "before must be a positive integer.",
  "compact 只能为 true 或 false。": "compact must be true or false.",
  "before 必须为正整数。": "before must be a positive integer.",

  // 会话、账号与授权
  "服务端已关闭认证，无须登录。": "Authentication is turned off on this server. Sign-in is unnecessary.",
  "用户名或密码不正确。": "Incorrect username or password.",
  "账号或密码不正确，或账号已停用。": "The username or password is incorrect, or the account is disabled.",
  "请先登录。应用接入须提供账号和密码。": "Sign in to continue. Applications must send a username and password.",
  "当前操作需要管理员角色。": "This action requires administrator access.",
  "只读用户不能执行此操作。": "Read-only users cannot perform this action.",
  "跨集群管理需要管理员登录。": "Sign in as an administrator to manage another cluster.",
  "控制台请求缺少必要的标识。": "The required console request header is missing.",
  "服务端已关闭认证，启用后才能管理账号。": "Authentication is turned off on this server. Turn it on to manage accounts.",
  "须明确指定 enabled。": "Specify enabled explicitly.",
  "没有该资源的访问权限。": "You do not have access to this resource.",
  "没有审批此配置的权限。": "You do not have approval access to this configuration.",
  "该账号已存在。": "This account already exists.",
  "账号已更新，请刷新后再操作。": "This account has changed. Refresh before continuing.",
  "账号须以小写字母或数字开头，限 1 到 64 个小写字母、数字、点、下划线或连字符，不能使用部署角色名。": "Use 1–64 lowercase letters, digits, periods, underscores, or hyphens. Start with a letter or digit and avoid reserved deployment role names.",
  "kind 须为 person 或 service。": "kind must be person or service.",
  "请先启用账号，再更换密码。": "Enable the account before changing its password.",
  "未知的部署角色。": "Unknown deployment role.",
  "grants 必须含有 1 到 64 条授权。": "grants must contain 1–64 entries.",
  "授权条目不能为 null。": "Grant entries cannot be null.",
  "同一空间、分组、类型和资源名只能授权一次，审批权限可以另加一条。": "Each namespace, group, resource type, and name combination can appear only once, plus one more entry for approve access.",
  "须指定具体命名空间。分组和资源名可填 *。名称长度为 1 到 200，不能含控制字符或首尾空白。": "Specify a namespace. Use * for any group or resource name. Names must contain 1–200 characters with no control characters or surrounding whitespace.",
  "resource 须为 config 或 service。": "resource must be config or service.",
  "access 须为 read 或 write，配置另支持 metadata 和 approve。": "access must be read or write. Configuration also supports metadata and approve.",
  "角色名须以小写字母或数字开头，限 1 到 64 个小写字母、数字、点、下划线或连字符，不能使用部署角色名。": "Use 1–64 lowercase letters, digits, periods, underscores, or hyphens for the role name. Start with a letter or digit and avoid reserved deployment role names.",
  "角色说明最长 400 个字符，不能包含空字符。": "Role descriptions allow up to 400 characters and no null characters.",
  "一个账号最多绑定 16 个角色，不能重复。": "An account can have up to 16 different roles.",
  "角色不存在。": "Role not found.",
  "该角色已存在。": "This role already exists.",
  "角色已更新，请刷新后再操作。": "This role has changed. Refresh before continuing.",
  "须提交角色当前的 version。": "Supply the current role version.",
  "须提交账号当前的 version。": "Supply the current account version.",
  "账号不存在。": "Account not found.",

  // 应用与服务
  "请使用独立的 group 与 service 字段。": "Supply group and service separately.",
  "可用区名称不能含逗号。": "Zone names cannot contain commas.",
  "请填写有效的 IPv4 或 IPv6 地址。": "Enter a valid IPv4 or IPv6 address.",
  "port 必须在 1 到 65535 之间。": "port must be between 1 and 65535.",
  "缺少有效端口。": "Enter a valid port.",
  "保护阈值须在 0 到 1 之间。": "The protection threshold must be between 0 and 1.",
  "服务描述最长 400 个字符，不能包含空字符。": "Service descriptions allow up to 400 characters and cannot contain null characters.",
  "请提供 protectThreshold。": "Specify protectThreshold.",
  "请提供 items。": "Specify items.",
  "items 不能包含 null。": "items cannot contain null.",
  "action 须为 register、update、remove、override 或 restore。": "action must be register, update, remove, override, or restore.",
  "运维设置只能覆盖 weight、enabled 和 metadata。": "Operator settings can override only weight, enabled, and metadata.",
  "请至少填写 weight、enabled 和 metadata 中的一项。": "Provide at least one of weight, enabled, and metadata.",
  "运维设置的元数据不能超过 4 KiB。": "Metadata in operator settings cannot exceed 4 KiB.",
  "同一批实例须属于同一命名空间。": "All instances in a batch must belong to the same namespace.",
  "本批实例重复。": "The batch contains duplicate instances.",
  "实例已过期或不存在，请重新注册。": "The instance has expired or does not exist. Register it again.",
  "应用编码须以小写字母或数字开头，限 1 到 64 个小写字母、数字、点、下划线或连字符。": "Application codes must contain 1–64 lowercase letters, digits, periods, underscores, or hyphens and start with a letter or digit.",
  "应用说明最长 500 个字符，不能包含空字符。": "Application descriptions allow up to 500 characters and cannot contain null characters.",
  "应用不能依赖自身。": "An application cannot depend on itself.",
  "依赖的应用不在当前命名空间，请先创建或刷新。": "A dependency is missing from this namespace. Create it or refresh the list.",
  "权重必须在 0 到 10000 之间。": "Weight must be between 0 and 10000.",
  "metadata 的值必须为字符串。": "Values in metadata must be strings.",
  "持久实例不使用托管租约。": "Persistent instances do not use managed leases.",
  "不能修改实例的托管租约代次。": "The managed lease ID cannot be changed.",
  "元数据不能超过 16 KiB。": "Metadata cannot exceed 16 KiB.",
  "未找到可见应用。": "No matching application is visible.",
  "应用已存在、已更新或已删除，请刷新后再保存。": "The application already exists, has changed, or was deleted. Refresh before saving.",
  "只允许绑定当前集群已有的服务账号。": "Link only existing service accounts in the current cluster.",
  "应用不存在。": "Application not found.",
  "应用已变更，请刷新后再删除。": "This application has changed. Refresh before deleting it.",
  "请先解除其他应用对此应用的依赖。": "Remove references to this application from other applications first.",
  "实例不存在。": "Instance not found.",
  "该实例已存在，请直接编辑。": "This instance already exists. Edit it instead.",
  "实例不存在或已过期。": "This instance is missing or has expired.",
  "实例设置已变化，请刷新后再提交。": "The instance settings have changed. Refresh before submitting again.",

  // 配置、容量与发布
  "deleted 仅可在列表中指定 true 或 false。": "Only list requests accept deleted. Set it to true or false.",
  "必须同时指定 maxKeys 和 maxBytes。": "Supply both maxKeys and maxBytes.",
  "每批需包含 1 至 100 项。": "A batch must contain 1–100 entries.",
  "配置说明最长 400 个字符，不能包含空字符。": "Config descriptions allow up to 400 characters and cannot contain null characters.",
  "批量导入不能删除配置。": "A batch import cannot delete configs.",
  "一批配置须属于同一个命名空间。": "All configs in a batch must belong to the same namespace.",
  "批量删除的每一项都需要当前修订号。": "Every entry in a batch delete needs its current revision.",
  "批量删除的每一项都需要大于 0 的 expectedRevision。": "Every entry in a batch delete needs an expectedRevision greater than 0.",
  "已删除的配置没有正文，不能按 content 查找。": "Deleted configs have no content to search.",
  "content 长度应为 1 到 200，不能全是空白，也不能换行。": "content must contain 1–200 characters on one line and cannot be blank.",
  "缺少 description。清除说明时请传空字符串。": "description is required. Send an empty string to clear it.",
  "导入项不能为 null。": "Import entries cannot be null.",
  "导入项的命名空间与批次不一致。": "The imported entry belongs to a different namespace than the batch.",
  "删除申请不能带正文。": "A deletion request cannot include content.",
  "缺少 content。": "The content field is required.",
  "expectedRevision 须为非负整数。": "expectedRevision must be a non-negative integer.",
  "恢复时需要 expectedRevision。": "Restoring a configuration requires expectedRevision.",
  "配额须为非负安全整数，0 表示不限。": "Quota limits must be non-negative safe integers. Use 0 for unlimited.",
  "配置数量超过命名空间配额。": "The number of keys exceeds the namespace quota.",
  "配置正文总字节数超过命名空间配额。": "The total configuration size exceeds the namespace byte quota.",
  "提交申请需要 expectedRevision。": "Submitting a release request requires expectedRevision.",
  "percentage 范围为 1 至 100。": "percentage must be between 1 and 100.",
  "priority 范围为 1 至 100。": "priority must be between 1 and 100.",
  "只有灰度申请可以设置 priority。": "Only a canary request can set priority.",
  "指定客户端灰度时，percentage 范围为 0 至 99。": "percentage must be between 0 and 99 when targets are specified.",
  "指定的地址须为 IP 或 CIDR 网段，例如 10.0.1.8 或 10.0.3.0/24。": "Targets must be IP addresses or CIDR blocks, such as 10.0.1.8 or 10.0.3.0/24.",
  "最多指定 100 个地址和 16 个标签名，每个标签名最多 100 个值。": "Specify up to 100 addresses and 16 label names, with up to 100 values per name.",
  "灰度指定的地址和标签过多。": "Too many target addresses and labels.",
  "每个标签名至少需要一个值。": "Each label name needs at least one value.",
  "标签名不能重复。": "Label names must be unique.",
  "标签最多 16 个。": "Up to 16 labels are allowed.",
  "标签写法为 名称=值，多个标签用逗号分隔。": "Write labels as name=value and separate them with commas.",
  "标签名和值应为 1 到 64 个字符，不能含逗号、等号或控制字符。": "Label names and values must contain 1–64 characters without commas, equals signs, or control characters.",
  "配置没有变化。": "The configuration has not changed.",
  "仅可对已存在的配置灰度更新。": "A canary can only update an existing configuration.",
  "该申请已结束。": "This release request is already closed.",
  "仅提交者或原审核者可以撤销。": "Only the author or original reviewer can cancel this request.",
  "提交人不能审核或放量自己的申请。": "You cannot review or promote your own request.",
  "当前申请状态不支持此操作。": "This action is unavailable in the current request state.",
  "不支持此配置类型。": "Unsupported configuration format.",
  "YAML 嵌套超过 64 层。": "YAML nesting exceeds 64 levels.",
  "XML 嵌套超过 64 层。": "XML nesting exceeds 64 levels.",
  "配置已变化，请刷新后再提交。": "The configuration has changed. Refresh before submitting again.",
  "配置不能含空字符。": "Configuration content cannot contain null characters.",
  "配置不能超过 256 KiB。": "Configuration content cannot exceed 256 KiB.",
  "克隆目标不能与来源相同。": "Choose a clone target different from the source.",
  "请核对源和目标修订号。": "Check the source and target revisions.",
  "源配置不存在。": "Source configuration not found.",
  "源配置已变化，请刷新后再克隆。": "The source configuration has changed. Refresh before cloning.",
  "申请不存在。": "Release request not found.",
  "配置不存在。": "Configuration not found.",
  "请选择正整数历史修订号。": "Choose a positive integer for the historical revision.",
  "历史版本不存在或已清理。": "The historical revision is missing or has been removed.",
  "批量导入不能跨命名空间或删除配置。": "Imports cannot span namespaces or delete configurations.",
  "本批配置键重复。": "This batch contains duplicate configuration keys.",
  "请先结束灰度发布。": "End the active canary first.",
  "已开启强制审批，请提交发布申请。": "Approval is required. Submit a release request.",

  // 订阅与监听
  "items 须有 1 至 256 项。": "items must contain 1–256 entries.",
  "监听项不能为 null。": "Watch entries cannot be null.",
  "timeoutMs 须在 0 到 30000 之间，revision 不能为负。": "timeoutMs must be between 0 and 30000. revision cannot be negative.",
  "监听授权已失效。": "Access to this watch has expired.",
  "订阅授权已失效。": "Access to this subscription has expired.",
  "availableOnly 只能为 true 或 false。": "availableOnly must be true or false.",
  "kind 须为 service 或 config。": "kind must be service or config.",
  "clientId 须为 1 到 200 个非控制字符。": "clientId must contain 1–200 characters without control characters.",
  "一次可监听 1 到 256 条配置。": "Watch 1–256 configuration keys per request.",
  "revision 不能为负。": "revision cannot be negative.",
  "timeoutMs 必须在 0 到 30000 之间。": "timeoutMs must be between 0 and 30000.",

  // 命名空间、集群与节点告警
  "节点续约失败，请检查数据库连接": "Node lease renewal failed. Check the database connection.",
  "部分请求超出流量上限，已被拒绝": "Some requests exceeded the traffic limits and were rejected.",
  "当前节点的请求过多，请稍后重试。": "This node is receiving too many requests. Try again later.",
  "当前节点的长连接数量已达上限，请稍后重试。": "This node has reached its limit of long-lived connections. Try again later.",
  "disconnectGraceMs 须为 1000 到 60000，或者为 0 表示不提前移除。": "disconnectGraceMs must be 1000 to 60000, or 0 to keep instances after a disconnect.",
  "logLevels 最多 50 个类别，类别名称只能包含字母、数字、点和下划线，最长 200 字符。": "logLevels accepts up to 50 categories. Category names may contain only letters, digits, dots, and underscores, up to 200 characters.",
  "日志级别须为 Debug、Information、Warning 或 Error。": "The log level must be Debug, Information, Warning, or Error.",
  "logMinutes 须为 1 到 1440。": "logMinutes must be 1 to 1440.",
  "设置 logMinutes 时须同时设置 logLevels。": "logMinutes requires logLevels.",
  "限流方式须为 Off、Observe 或 Enforce，各项上限须为 0 到 1000000。": "The limit mode must be Off, Observe, or Enforce. Each limit must be 0 to 1000000.",
  "数据库暂不可用，配置读取使用内存副本": "The database is unavailable. Configuration reads are served from the in-memory copy.",
  "数据库暂不可用，没有可用的内存副本": "The database is unavailable and there is no in-memory copy to serve.",
  "数据库暂不可用，临时实例登记在内存中": "The database is unavailable. Ephemeral instances are registered in memory.",
  "数据库暂不可用，服务查询和注册已停止": "The database is unavailable. Service lookups and registration have stopped.",
  "无法直接访问部分节点，数据库中断时可能不能继续注册。请检查 Orbit__PeerAddress": "Some nodes cannot be reached directly. Registration may stop during a database outage. Check Orbit__PeerAddress.",
  "数据库暂不可用，持久实例要等恢复后才能修改。": "The database is unavailable. Persistent instances can be changed after it recovers.",
  "备份失败，保留上次完整快照": "Backup failed. The last complete snapshot is still available.",
  "无法读取或写回探活状态": "Failed to read or update health check status.",
  "无法连接": "cannot connect",
  "超时": "timed out",
  "证书无效或 TLS 握手失败": "invalid certificate or failed TLS handshake",
  "查询结果表示未就绪": "the query result means not ready",
  "服务端集群不存在。": "Server cluster not found.",
  "目标集群尚未登记发布策略。": "The target cluster has no registered release policy.",
  "目标集群的发布策略或活动密钥不同，请通过匹配的节点操作。": "The target cluster has a different release policy or active key. Use a matching node.",
  "写入权已变化，请刷新后再操作。": "Database write ownership has changed. Refresh before continuing.",
  "请通过连接目标共识组的入口查询。": "Use an entry node connected to the target consensus group.",
  "未取得多数派写入确认，请检查投票成员及主库身份。": "No write quorum. Check the voting members and primary database identity.",
  "写入确认已过期或来自其他共识组。": "Write confirmation expired or came from a different consensus group.",
  "命名空间描述最长 400 个字符，不能包含空字符。": "Namespace descriptions allow up to 400 characters and cannot contain null characters.",
  "不能删除默认命名空间。": "The default namespace cannot be deleted.",
  "命名空间不存在。": "Namespace not found.",
  "请先清空该命名空间中的应用、服务、配置与活动申请。": "Remove applications, services, configurations, and active requests from this namespace first.",
  "节点不存在。": "Node not found.",
  "请先停止节点，等待其离线。": "Stop the node and wait until it is offline."
});

// 参数化校验保留原字段、限制、行号和端点。未识别的服务端中文提示按 HTTP 状态降级。
function englishProblem(message, status) {
  if (typeof message !== 'string' || !/[\u3400-\u9fff]/u.test(message)) return message;
  if (Object.hasOwn(orbitEnglishProblems, message)) return orbitEnglishProblems[message];

  // 批量操作在原因前注明是第几项。
  const item = /^第 (\d+) 项：(.+)$/s.exec(message);
  if (item) return 'Item ' + item[1] + ': ' + englishProblem(item[2],status);

  const probe = /^持久实例探活失败 · (.+) · (.+)$/.exec(message);
  if (probe) return 'Persistent instance health check failed · ' + probe[1] + ' · ' + englishProblem(probe[2],status);

  const patterns = [
    [/^正文已加密，一次最多查找 (\d+) 条配置，请先指定分组或配置键缩小范围。$/,
      'Content is encrypted, so one search covers at most $1 configs. Narrow it down by group or key first.'],
    [/^每批需包含 1 至 (\d+) 个实例。$/, 'A batch must contain 1–$1 instances.'],
    [/^请只提供一个 (.+)。$/, 'Supply $1 only once.'],
    [/^(.+) 长度应为 1 到 200，不能含控制字符。$/, '$1 must contain 1–200 characters without control characters.'],
    [/^(.+) 必须在 1 到 (\d+) 之间。$/, '$1 must be between 1 and $2.'],
    [/^(.+) 长度应为 (\d+) 到 (\d+)，不能包含首尾空白或控制字符。$/,
      '$1 must contain $2–$3 characters with no surrounding whitespace or control characters.'],
    [/^(.+) 最多允许 64 项，不能包含 null 或重复项。$/, '$1 allows up to 64 entries, with no nulls or duplicates.'],
    [/^一个配置最多同时有 (\d+) 个灰度，请先结束其中一个。$/, 'A configuration can have at most $1 canaries at once. End one of them first.'],
    [/^灰度 #(\d+) 会先命中这些客户端，此申请不会生效。请先结束 #\1，或调整比例、范围和优先级。$/,
      'Canary #$1 is checked first and already covers these clients, so this request would reach nobody. End #$1, or change the percentage, targets, or priority.'],
    [/^批准后灰度 #(\d+) 不再命中任何客户端。请先结束 #\1，或调整比例、范围和优先级。$/,
      'After approval, canary #$1 would reach nobody. End #$1, or change the percentage, targets, or priority.'],
    [/^角色 (.+) 不存在。$/, 'Role $1 does not exist.'],
    [/^还有 (\d+) 个账号使用此角色，请先解除，例如 (.+)。$/, 'Accounts still use this role ($1 in total, for example $2). Remove it from them first.'],
    [/^账号 (.+) 的授权和角色合计不能超过 (\d+) 条规则。$/, 'Account $1 cannot have more than $2 rules, including those from its roles.'],
    [/^服务已归属应用 (.+)，请先解除原有关联。$/, 'This service belongs to application $1. Unlink it there first.'],
    [/^(JSON|XML|YAML) 格式错误，行 (\d+)。$/, 'Invalid $1 at line $2.'],
    [/^YAML 引用了未定义的锚点，行 (\d+)。$/, 'YAML refers to an undefined anchor at line $1.'],
    [/^Properties Unicode 转义错误，行 (\d+)。$/, 'Invalid Unicode escape in properties at line $1.']
  ];
  for (const [pattern, translation] of patterns) {
    if (pattern.test(message)) return message.replace(pattern, translation);
  }

  switch (Number(status)) {
    case 400: return 'Check your input and try again.';
    case 401: return 'Sign in to continue.';
    case 403: return 'You do not have permission to perform this action.';
    case 404: return 'The requested resource was not found.';
    case 405: return 'This request method is not allowed.';
    case 409: return 'The request conflicts with the current state. Refresh and review your changes.';
    case 413: return 'The request exceeds the size limit.';
    case 415: return 'Unsupported request content type.';
    case 429: return 'Too many requests. Try again later.';
    case 500: return 'Internal error. Check the server logs.';
    case 503: return 'The service is temporarily unavailable. Try again later.';
    default: return status ? 'Request failed · HTTP ' + status : 'Check the server logs for details.';
  }
}

if (typeof module !== 'undefined' && module.exports) module.exports = {englishProblem};
