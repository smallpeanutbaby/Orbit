/**
 * 一条配置。capturedAt 不为空时，内容是服务端在数据库中断前保留的副本或本地快照，值为取得内容的 Unix 毫秒时间。
 * local 为 true 时，内容来自本地应急文件，revision 由内容计算，不能用于更新或删除。
 */
export interface Config {
  readonly namespace: string;
  readonly group: string;
  readonly key: string;
  readonly format: string;
  readonly content: string;
  readonly revision: number;
  readonly modifiedAt: number;
  readonly capturedAt: number | null;
  readonly local: boolean;
}

/** 一个服务实例。address 可以直接用于拼接 URL，IPv6 带方括号。 */
export interface Instance {
  readonly namespace: string;
  readonly group: string;
  readonly service: string;
  readonly zone: string;
  readonly ip: string;
  readonly port: number;
  readonly address: string;
  readonly weight: number;
  readonly enabled: boolean;
  readonly healthy: boolean;
  readonly ephemeral: boolean;
  readonly metadata: Readonly<Record<string, string>>;
  readonly stateTag: string;
}

/** 请求失败。status 为 HTTP 状态码，0 表示没有收到响应。程序按 code 判断原因，message 只供阅读。 */
export class OrbitError extends Error {
  readonly status: number;
  readonly code: string | null;
  readonly retryable: boolean;
}

export interface Scope {
  namespace?: string;
  group?: string;
}

export interface WatchOptions extends Scope {
  /** 订阅因权限等原因结束，或回调抛出异常时调用。省略时写入 console.error。 */
  onError?: (error: Error) => void;
}

export interface ServiceOptions extends Scope {
  /** 允许的可用区，省略时不限。 */
  zones?: string[];
  /** 默认为 true，只返回可以接收流量的实例。保护阈值生效时也会包含不健康的实例。 */
  availableOnly?: boolean;
}

/** 一个后台订阅。error 不为空表示订阅已经结束。 */
export interface Subscription {
  readonly error: OrbitError | null;
  close(): void;
}

/** 已注册的实例。error 不为空表示续约已经停止。 */
export interface Registration {
  readonly instance: Instance;
  readonly error: OrbitError | null;
  /** 设置 removeOnDisconnect 后，代表实例的连接目前是否正常。没有连接时实例按租约过期。 */
  readonly connected: boolean;
  /** 停止续约并注销。实例已被其他进程占用时不会误删。 */
  close(): Promise<void>;
}

export interface OrbitOptions extends Scope {
  /** 同一集群的一个或多个根地址。 */
  nodes: string | string[];
  /** 管理员为应用创建的账号，与 password 同时提供。 */
  username?: string;
  password?: string;
  /** 灰度标识，应在重启后保持不变。 */
  clientId?: string;
  /** 灰度标签，例如 {region: 'hz'}。 */
  labels?: Record<string, string>;
  /** 所属应用的编码，显示在控制台的订阅列表中。 */
  appId?: string;
  /** 单个节点的请求超时，默认 5000 毫秒。 */
  timeoutMs?: number;
  /**
   * 本应用独占的目录。设置后保存加密的快照，Orbit 不可用时重启仍能读到最后的配置和实例列表。
   * 快照用 password 加密，因此必须提供账号和密码。
   */
  snapshotDir?: string;
  /** 为 true 时，监听到的实例列表突然变空也继续使用最后一份，直到出现新的实例。默认为 false。 */
  emptyProtection?: boolean;
  /**
   * 本地应急文件的路径，可以暂时不存在。Orbit 不可用时，运维在文件中写入服务地址和配置并打开开关，
   * 读取和监听就改用其中的内容。启动时文件已经存在但内容无效，构造函数抛出 TypeError。
   */
  overrideFile?: string;
}

export class OrbitClient {
  constructor(options: OrbitOptions);

  /** 读取配置，不存在时抛出 status 为 404 的 OrbitError。所有节点都连不上数据库时返回服务端保留的副本，连不上任何节点时返回本地快照。 */
  getConfig(key: string, options?: Scope): Promise<Config>;

  /** 发布配置。expectedRevision 为 0 时只允许新建，为正数时要求版本匹配，省略时不检查。 */
  putConfig(key: string, content: string, options?: Scope & { format?: string; expectedRevision?: number }): Promise<Config>;

  deleteConfig(key: string, options?: Scope & { expectedRevision?: number }): Promise<void>;

  /** 监听配置，先通知当前内容，之后每次变化通知一次，删除或不存在时传入 null。 */
  watchConfig(key: string, handler: (config: Config | null) => void | Promise<void>, options?: WatchOptions): Subscription;

  /**
   * 监听键名符合模式的全部配置，例如 app-*.json。先逐个通知已有的配置，之后新建、修改和删除时各通知一次，删除时传入 null。
   * 断线重连后补发期间的变化。需要服务端 0.0.6 或更高版本。
   */
  watchConfigs(pattern: string, handler: (key: string, config: Config | null) => void | Promise<void>, options?: WatchOptions): Subscription;

  /** 注册实例并在后台续约。进程崩溃后马上重启时，最多等待 takeoverTimeoutMs，直到旧租约过期，默认 60 秒。 */
  register(options: Scope & {
    service: string;
    ip: string;
    port: number;
    zone?: string;
    weight?: number;
    metadata?: Record<string, string>;
    takeoverTimeoutMs?: number;
    /**
     * 多保持一条连接，进程崩溃后注册中心在几秒内移除实例，不必等到租约过期。默认关闭，需要服务端 0.0.7 或更高版本。
     * 机器断电或网络中断时没有断开信号，仍按租约过期。
     */
    removeOnDisconnect?: boolean;
    /** 地址被其他进程占用、权限失效等原因使续约停止时调用。 */
    onError?: (error: Error) => void;
  }): Promise<Registration>;

  /** 查询实例。启用快照后，Orbit 不可用时返回最后一次查询或监听到的列表。 */
  discover(service: string, options?: ServiceOptions): Promise<Instance[]>;

  /**
   * 监听实例列表，每次变化都通知完整列表。断线期间保持原来的列表，
   * 重新连接后，原有实例在 reconnectGraceMs 内没有重新出现才移除，默认 10 秒。
   * 启用快照后，启动时 Orbit 不可用则先通知快照中的列表。
   */
  watchService(service: string, handler: (instances: Instance[]) => void | Promise<void>,
    options?: ServiceOptions & WatchOptions & { reconnectGraceMs?: number }): Subscription;

  /**
   * 监听名称符合模式的全部服务，例如 order-*，之后新出现的服务也会通知。每次传入服务名和它的完整实例列表，服务消失时列表为空。
   * 断线期间的处理与 watchService 相同，但不使用本地快照。需要服务端 0.0.6 或更高版本。
   */
  watchServices(pattern: string, handler: (service: string, instances: Instance[]) => void | Promise<void>,
    options?: ServiceOptions & WatchOptions & { reconnectGraceMs?: number }): Subscription;

  /** 按权重随机选择一个实例，没有可选的实例时返回 null。 */
  static pick(instances: Instance[]): Instance | null;
}
