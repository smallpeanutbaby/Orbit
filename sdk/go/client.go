// Package orbit 是 Orbit 服务注册与配置中心的 Go 客户端，只使用标准库。
package orbit

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"log/slog"
	"math/rand"
	"net/url"
	"sort"
	"strconv"
	"strings"
	"time"
)

// Options 是建立客户端的选项，只有 Nodes 必须提供。
type Options struct {
	// Nodes 是同一集群的一个或多个根地址。
	Nodes []string
	// Username 和 Password 是管理员为应用创建的账号和密码。
	Username string
	Password string
	// Namespace 和 Group 是各操作的默认范围，默认为 public 和 DEFAULT_GROUP。
	Namespace string
	Group     string
	// ClientID 和 Labels 决定灰度发布时读到哪个版本。ClientID 应在重启后保持不变。
	ClientID string
	Labels   map[string]string
	// AppID 是所属应用的编码，显示在控制台的订阅列表中。
	AppID string
	// Timeout 是单个节点的请求超时，默认 5 秒。
	Timeout time.Duration
	// SnapshotDir 是本应用独占的目录。设置后保存加密的快照，Orbit 不可用时重启仍能读到最后的配置和实例列表。
	// 快照用 Password 加密，因此必须提供账号和密码。
	SnapshotDir string
	// EmptyProtection 为 true 时，监听到的实例列表突然变空也继续使用最后一份，直到出现新的实例。
	EmptyProtection bool
	// OverrideFile 是本地应急文件的路径，可以暂时不存在。Orbit 不可用时，运维在文件中写入服务地址和配置并打开开关，
	// 读取和监听就改用其中的内容。启动时文件已经存在但内容无效，New 返回错误。
	OverrideFile string
}

// Client 访问一个 Orbit 集群，可以在多个 goroutine 中共用。
type Client struct {
	transport *transport
	options   Options
	labels    string
	snapshots *snapshots
	overrides *overrides
}

// New 校验选项并建立客户端，不会立即连接服务端。
func New(options Options) (*Client, error) {
	if options.Namespace == "" {
		options.Namespace = "public"
	}
	if options.Group == "" {
		options.Group = "DEFAULT_GROUP"
	}
	if options.Timeout <= 0 {
		options.Timeout = 5 * time.Second
	}
	pairs := make([]string, 0, len(options.Labels))
	for name, value := range options.Labels {
		for _, text := range []string{name, value} {
			if text == "" || len([]rune(text)) > 64 || strings.TrimSpace(text) != text || strings.ContainsAny(text, ",=") {
				return nil, fmt.Errorf("orbit: 标签名和值应为 1 到 64 个字符，不能有首尾空白、逗号或等号：%q", text)
			}
		}
		pairs = append(pairs, name+"="+value)
	}
	sort.Strings(pairs)
	transport, err := newTransport(options.Nodes, options.Username, options.Password, options.Timeout)
	if err != nil {
		return nil, err
	}
	client := &Client{transport: transport, options: options, labels: strings.Join(pairs, ",")}
	if options.SnapshotDir != "" {
		if client.snapshots, err = newSnapshots(options.SnapshotDir, transport.nodes, options.Username, options.Password); err != nil {
			return nil, err
		}
	}
	if options.OverrideFile != "" {
		if client.overrides, err = newOverrides(options.OverrideFile); err != nil {
			return nil, err
		}
	}
	return client, nil
}

// ConfigKey 定位一条配置。Group 和 Namespace 省略时使用客户端的默认范围。
type ConfigKey struct {
	Key       string
	Group     string
	Namespace string
}

// PutOptions 是发布配置的可选参数。
type PutOptions struct {
	// Format 默认为 text，另可使用 json、yaml、properties、xml、html。
	Format string
	// ExpectedRevision 为 0 时只允许新建，为正数时要求版本匹配，省略时不检查。
	ExpectedRevision *int64
}

func (c *Client) scope(namespace, group string) url.Values {
	if namespace == "" {
		namespace = c.options.Namespace
	}
	if group == "" {
		group = c.options.Group
	}
	return url.Values{"namespaceId": {namespace}, "group": {group}}
}

func (c *Client) configQuery(key ConfigKey) url.Values {
	query := c.scope(key.Namespace, key.Group)
	query.Set("key", key.Key)
	optional(query, "clientId", c.options.ClientID)
	optional(query, "labels", c.labels)
	return query
}

func optional(query url.Values, name, value string) {
	if value != "" {
		query.Set(name, value)
	}
}

// GetConfig 读取配置，不存在时返回 Status 为 404 的错误。所有节点都连不上数据库时返回服务端保留的副本，
// 连不上任何节点时返回本地快照。
func (c *Client) GetConfig(ctx context.Context, key ConfigKey) (*Config, error) {
	if local := c.localConfigs(c.overrides.current(), key)[strings.TrimSpace(key.Key)]; local != nil {
		return local.clone(), nil
	}
	return c.liveConfig(ctx, key)
}

func (c *Client) liveConfig(ctx context.Context, key ConfigKey) (*Config, error) {
	query, config := c.configQuery(key), &Config{}
	captured, err := c.snapshots.read(ctx, "config", query, config, func() (int64, error) {
		latest, err := c.fetchConfig(ctx, query)
		if err != nil {
			return 0, err
		}
		*config = *latest
		return latest.CapturedAt, nil
	})
	if err != nil {
		return nil, err
	}
	config.CapturedAt = captured
	return config, nil
}

func (c *Client) fetchConfig(ctx context.Context, query url.Values) (*Config, error) {
	var best *Config
	for range c.transport.nodes {
		config := &Config{}
		captured, err := c.transport.request(ctx, "GET", configsPath, query, nil, config)
		if err != nil {
			if best != nil && retryable(err) {
				break
			}
			return nil, err
		}
		if config.CapturedAt = captured; captured == 0 {
			return config, nil
		}
		// 可能只有这个节点连不上数据库，先问其他节点。
		if best == nil || captured > best.CapturedAt {
			best = config
		}
		c.transport.preferNext()
	}
	return best, nil
}

// PutConfig 发布配置，返回发布后的内容和修订号。
func (c *Client) PutConfig(ctx context.Context, key ConfigKey, content string, options PutOptions) (*Config, error) {
	scope := c.scope(key.Namespace, key.Group)
	if options.Format == "" {
		options.Format = "text"
	}
	body := map[string]any{"namespaceId": scope.Get("namespaceId"), "group": scope.Get("group"),
		"key": key.Key, "content": content, "format": options.Format}
	if options.ExpectedRevision != nil {
		body["expectedRevision"] = *options.ExpectedRevision
	}
	config := &Config{}
	if _, err := c.transport.request(ctx, "PUT", configsPath, nil, body, config); err != nil {
		return nil, err
	}
	c.snapshots.drop("config", c.configQuery(key))
	return config, nil
}

// DeleteConfig 删除配置。expectedRevision 不为空时要求版本匹配。
func (c *Client) DeleteConfig(ctx context.Context, key ConfigKey, expectedRevision *int64) error {
	query := c.scope(key.Namespace, key.Group)
	query.Set("key", key.Key)
	if expectedRevision != nil {
		query.Set("expectedRevision", strconv.FormatInt(*expectedRevision, 10))
	}
	if _, err := c.transport.request(ctx, "DELETE", configsPath, query, nil, nil); err != nil {
		return err
	}
	c.snapshots.drop("config", c.configQuery(key))
	return nil
}

// WatchConfig 监听配置，先通知当前内容，之后每次变化通知一次，删除或不存在时传入 nil。
// 它会一直阻塞，断线后自动重连，直到 ctx 取消或权限失效。启动时数据库不可用则先通知服务端保留的副本或本地快照。
func (c *Client) WatchConfig(ctx context.Context, key ConfigKey, handler func(*Config)) error {
	gate := c.configGate(ctx, key, func(_ string, config *Config) { handler(config) })
	defer gate.start(ctx)()
	delivered := int64(-1)
	deliver := func(config *Config) {
		revision := int64(0)
		if config != nil {
			revision = config.Revision
		}
		if revision != delivered && ctx.Err() == nil {
			delivered = revision
			gate.live(strings.TrimSpace(key.Key), config)
		}
	}
	receive := func(name string, data []byte) error {
		var change struct{ Revision int64 }
		if name != "config" {
			return nil
		}
		if err := json.Unmarshal(data, &change); err != nil {
			return err
		}
		if change.Revision == delivered {
			return nil
		}
		config, err := c.announced(ctx, key, change.Revision)
		if err == nil {
			deliver(config)
		}
		return err
	}
	disconnected := func() {
		if delivered < 0 {
			if config, err := c.find(ctx, key); err == nil && config != nil {
				deliver(config)
			}
		}
	}
	query := c.configQuery(key)
	optional(query, "appId", c.options.AppID)
	if c.snapshots != nil {
		// 先读取一次，节点没有响应也能尽快用快照启动，不必等到订阅超时。
		disconnected()
	}
	err := c.subscribe(ctx, configsPath+"/stream", query, receive, disconnected)
	if c.snapshots != nil {
		c.snapshots.dropIfRevoked("config", c.configQuery(key), err)
	}
	return err
}

// find 读取配置，不存在时返回 nil。
func (c *Client) find(ctx context.Context, key ConfigKey) (*Config, error) {
	config, err := c.liveConfig(ctx, key)
	if IsNotFound(err) {
		return nil, nil
	}
	return config, err
}

// announced 读取刚收到通知的版本，修订号为零表示已经删除。
func (c *Client) announced(ctx context.Context, key ConfigKey, revision int64) (*Config, error) {
	if revision == 0 {
		c.snapshots.drop("config", c.configQuery(key))
		return nil, nil
	}
	config, err := c.find(ctx, key)
	if err == nil && config != nil && config.CapturedAt != 0 && config.Revision != revision {
		return nil, &Error{Message: "只读到了旧副本，稍后重试"}
	}
	return config, err
}

// ServiceQuery 描述要查询或监听的服务。
type ServiceQuery struct {
	// Service 是服务名，用于 WatchServices 时是包含星号的模式。
	Service   string
	Group     string
	Namespace string
	// Zones 是允许的可用区，省略时不限。
	Zones []string
	// IncludeUnavailable 为 true 时也返回停用、权重为零和不健康的实例。
	IncludeUnavailable bool
	// ReconnectGrace 只用于监听。重新连接后，原有实例在此时间内没有重新出现才移除，默认 10 秒。
	ReconnectGrace time.Duration
}

func (q ServiceQuery) grace() time.Duration {
	if q.ReconnectGrace <= 0 {
		return 10 * time.Second
	}
	return q.ReconnectGrace
}

func (c *Client) serviceQuery(query ServiceQuery) url.Values {
	values := c.scope(query.Namespace, query.Group)
	values.Set("service", query.Service)
	values.Set("availableOnly", strconv.FormatBool(!query.IncludeUnavailable))
	optional(values, "zones", strings.Join(query.Zones, ","))
	return values
}

type instanceList struct {
	Items []Instance `json:"items"`
}

// Discover 查询实例，默认只返回可以接收流量的。保护阈值生效时也会包含不健康的实例。
// 启用快照后，Orbit 不可用时返回最后一次查询或监听到的列表。
func (c *Client) Discover(ctx context.Context, query ServiceQuery) ([]Instance, error) {
	if local, found := c.localServices(c.overrides.current(), query)[strings.TrimSpace(query.Service)]; found {
		return local, nil
	}
	var list instanceList
	values := c.serviceQuery(query)
	if _, err := c.snapshots.read(ctx, "service", values, &list, func() (int64, error) {
		return c.transport.request(ctx, "GET", servicesPath+"/instances", values, nil, &list)
	}); err != nil {
		return nil, err
	}
	return list.Items, nil
}

// WatchService 监听实例列表，每次变化都通知完整列表，断线期间保持原来的列表。
// 它会一直阻塞，断线后自动重连，直到 ctx 取消或权限失效。
// 启用快照后，启动时 Orbit 不可用则先通知快照中的列表。
func (c *Client) WatchService(ctx context.Context, query ServiceQuery, handler func([]Instance)) error {
	gate := c.serviceGate(ctx, query, func(_ string, items []Instance) { handler(items) })
	defer gate.start(ctx)()
	view := &serviceView{grace: query.grace(), protect: c.options.EmptyProtection, deliver: func(items []Instance) {
		gate.live(strings.TrimSpace(query.Service), items)
	}}
	address := c.serviceQuery(query)
	var unsaved *instanceList
	receive := func(name string, data []byte) error {
		if name == "service" {
			unsaved = &instanceList{}
			if err := json.Unmarshal(data, unsaved); err != nil {
				return err
			}
			view.receive(unsaved.Items)
		} else {
			view.settle()
		}
		// 注册中心刚恢复时列表可能不完整，等实例重新注册或宽限期结束后再保存。
		if c.snapshots != nil && unsaved != nil && view.settled() {
			c.snapshots.save("service", address, unsaved, c.snapshots.ticket())
			unsaved = nil
		}
		return nil
	}
	disconnected := func() {
		if c.snapshots != nil && !view.known {
			var saved instanceList
			if _, ok := c.snapshots.load("service", address, &saved); ok {
				view.restore(saved.Items)
			}
		}
		view.lose()
	}
	if c.snapshots != nil {
		// 节点没有响应时尽快使用快照，不必等到订阅超时。
		if _, err := c.transport.request(ctx, "GET", identityPath, nil, nil, nil); retryable(err) {
			disconnected()
		}
	}
	values := c.serviceQuery(query)
	optional(values, "appId", c.options.AppID)
	optional(values, "clientId", c.options.ClientID)
	err := c.subscribe(ctx, servicesPath+"/stream", values, receive, disconnected)
	if c.snapshots != nil {
		c.snapshots.dropIfRevoked("service", address, err)
	}
	return err
}

// subscribe 在断线后按退避时间重连，期间保持最后收到的内容不变。
func (c *Client) subscribe(ctx context.Context, path string, query url.Values, receive func(string, []byte) error, disconnected func()) error {
	// 节点重启时所有订阅者同时断开，首次重连就要在较长的范围内错开，避免同时取回完整列表。
	const least, first, limit = 100 * time.Millisecond, 2 * time.Second, 10 * time.Second
	delay := first
	for {
		err := c.transport.events(ctx, path, query, func(name string, data []byte) error {
			delay = first
			return receive(name, data)
		})
		if ctx.Err() != nil {
			return ctx.Err()
		}
		if move := (moved{}); errors.As(err, &move) {
			disconnected()
			if sleep(ctx, time.Duration(rand.Int63n(int64(min(limit, move.within))+1))) != nil {
				return ctx.Err()
			}
			continue
		}
		if !retryable(err) {
			return err
		}
		c.transport.preferNext()
		disconnected()
		if sleep(ctx, least+time.Duration(rand.Int63n(int64(delay-least)))) != nil {
			return ctx.Err()
		}
		delay = min(limit, delay*2)
	}
}

func sleep(ctx context.Context, delay time.Duration) error {
	timer := time.NewTimer(delay)
	defer timer.Stop()
	select {
	case <-ctx.Done():
		return ctx.Err()
	case <-timer.C:
		return nil
	}
}

// serviceView 把事件流转换为可以持续用于转发的实例列表。
type serviceView struct {
	deliver    func([]Instance)
	grace      time.Duration
	protect    bool
	protecting bool
	known      bool
	lost       bool
	deadline   time.Time
	shown      []Instance
	live       []Instance
	retained   []Instance
}

// settled 表示列表与注册中心一致，连接没有断开，没有等待重新注册的实例，也没有启用推空保护。
func (v *serviceView) settled() bool { return !v.lost && len(v.retained) == 0 && !v.protecting }

// restore 在启动时使用快照中的列表，效果与断线前收到过它相同。
func (v *serviceView) restore(items []Instance) {
	v.known = true
	v.shown = items
	v.deliver(append([]Instance(nil), items...))
}

func (v *serviceView) lose() { v.lost = v.known }

func (v *serviceView) receive(live []Instance) {
	if v.lost {
		// 注册中心停机期间无法续约，恢复后的第一份列表会缺少仍在运行、尚未重新注册的实例。
		v.lost = false
		v.retained = v.shown
		v.deadline = time.Now().Add(v.grace)
	}
	v.live = live
	places := make(map[string]bool, len(live))
	for _, item := range live {
		places[item.place()] = true
	}
	var retained []Instance
	for _, item := range v.retained {
		if !places[item.place()] {
			retained = append(retained, item)
		}
	}
	v.retained = retained
	v.settle()
}

// settle 移除宽限期内没有重新出现的实例，它们确实已经下线。每次收到事件时检查，包括 ping。
func (v *serviceView) settle() {
	if len(v.retained) > 0 && !time.Now().Before(v.deadline) {
		v.retained = nil
	}
	current := append(append(make([]Instance, 0, len(v.live)+len(v.retained)), v.live...), v.retained...)
	// 推空保护：全部实例同时消失时，多半是注册中心或网络的问题，继续使用最后一份列表。
	protecting := v.protect && len(current) == 0 && len(v.shown) > 0
	if protecting && !v.protecting {
		slog.Warn("收到空的实例列表，推空保护继续使用最后的实例", "count", len(v.shown))
	}
	if v.protecting = protecting; protecting {
		return
	}
	same := v.known && len(current) == len(v.shown)
	for index := 0; same && index < len(current); index++ {
		// 状态标记包含地址和全部设置，健康状态会随时间变化，单独比较。
		same = current[index].StateTag == v.shown[index].StateTag && current[index].Healthy == v.shown[index].Healthy
	}
	if same {
		return
	}
	v.known = true
	v.shown = current
	v.deliver(append([]Instance(nil), current...))
}
