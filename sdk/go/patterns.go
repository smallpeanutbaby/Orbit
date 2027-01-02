package orbit

import (
	"context"
	"encoding/json"
)

// WatchConfigs 监听键名符合模式的全部配置，pattern.Key 例如 app-*.json。先逐个通知已有的配置，之后新建、修改和删除时各通知一次，
// 删除时 config 为 nil。它会一直阻塞，断线重连后补发期间的变化，直到 ctx 取消或权限失效。需要服务端 0.0.6 或更高版本。
func (c *Client) WatchConfigs(ctx context.Context, pattern ConfigKey, handler func(key string, config *Config)) error {
	type item struct {
		Key      string
		Revision int64
	}
	gate := c.configGate(ctx, pattern, handler)
	defer gate.start(ctx)()
	delivered := map[string]int64{}
	address := func(key string) ConfigKey {
		return ConfigKey{Key: key, Group: pattern.Group, Namespace: pattern.Namespace}
	}
	update := func(change item) error {
		if change.Revision == delivered[change.Key] {
			return nil
		}
		config, err := c.announced(ctx, address(change.Key), change.Revision)
		// 403 只表示这个配置不再允许读取，按删除通知，其余配置继续监听。
		if err != nil && status(err) != 403 {
			return err
		}
		_, known := delivered[change.Key]
		delete(delivered, change.Key)
		if config != nil {
			delivered[change.Key] = config.Revision
		}
		if config != nil || known {
			gate.live(change.Key, config)
		}
		return nil
	}
	receive := func(name string, data []byte) error {
		if name == "config" {
			var change item
			if err := json.Unmarshal(data, &change); err != nil {
				return err
			}
			return update(change)
		}
		if name != "configs" {
			return nil
		}
		var list struct{ Items []item }
		if err := json.Unmarshal(data, &list); err != nil {
			return err
		}
		current := make(map[string]bool, len(list.Items))
		for _, change := range list.Items {
			current[change.Key] = true
		}
		// 断线期间删除的配置不在列表中。
		for key := range delivered {
			if !current[key] {
				if err := update(item{Key: key}); err != nil {
					return err
				}
			}
		}
		var failure error
		for _, change := range list.Items {
			if err := update(change); err != nil {
				// 一个配置损坏时先通知其余配置，再重新连接。服务端不可用时不必逐个尝试。
				if status(err) != 500 {
					return err
				}
				failure = err
			}
		}
		gate.synced(current)
		return failure
	}
	query := c.configQuery(pattern)
	query.Del("key")
	query.Set("pattern", pattern.Key)
	optional(query, "appId", c.options.AppID)
	err := c.subscribe(ctx, configsPath+"/stream", query, receive, func() {})
	if c.snapshots != nil {
		for key := range delivered {
			c.snapshots.dropIfRevoked("config", c.configQuery(address(key)), err)
		}
	}
	return err
}

// WatchServices 监听名称符合模式的全部服务，query.Service 例如 order-*，之后新出现的服务也会通知。
// 每次传入服务名和它的完整实例列表，服务消失时列表为空。它会一直阻塞，直到 ctx 取消或权限失效。
// 断线期间的处理与 WatchService 相同，但不使用本地快照。需要服务端 0.0.6 或更高版本。
func (c *Client) WatchServices(ctx context.Context, query ServiceQuery, handler func(service string, instances []Instance)) error {
	gate := c.serviceGate(ctx, query, handler)
	defer gate.start(ctx)()
	family := &serviceFamily{views: map[string]*serviceView{}, create: func(service string) *serviceView {
		return &serviceView{grace: query.grace(), protect: c.options.EmptyProtection, deliver: func(items []Instance) {
			gate.live(service, items)
		}}
	}}
	receive := func(name string, data []byte) error {
		switch name {
		case "service":
			var list struct {
				Service string
				Items   []Instance
			}
			if err := json.Unmarshal(data, &list); err != nil {
				return err
			}
			family.receive(list.Service, list.Items)
		case "services":
			var list struct{ Names []string }
			if err := json.Unmarshal(data, &list); err != nil {
				return err
			}
			family.keep(list.Names)
			gate.synced(family.names)
		case "ping":
			family.settle()
		}
		return nil
	}
	values := c.serviceQuery(query)
	values.Del("service")
	values.Set("pattern", query.Service)
	optional(values, "appId", c.options.AppID)
	optional(values, "clientId", c.options.ClientID)
	return c.subscribe(ctx, servicesPath+"/stream", values, receive, family.lose)
}

// serviceFamily 是按模式订阅的全部服务，每个服务各有一份列表。
type serviceFamily struct {
	create func(string) *serviceView
	views  map[string]*serviceView
	names  map[string]bool
}

func (f *serviceFamily) receive(service string, live []Instance) {
	view := f.views[service]
	if view == nil {
		view = f.create(service)
		f.views[service] = view
	}
	view.receive(live)
}

// keep 处理名称列表，列表之外的服务已经没有实例。刚重新连接时，它们可能只是尚未重新注册。
func (f *serviceFamily) keep(names []string) {
	f.names = make(map[string]bool, len(names))
	for _, name := range names {
		f.names[name] = true
	}
	for service, view := range f.views {
		if !f.names[service] {
			view.receive(nil)
		}
	}
	f.settle()
}

func (f *serviceFamily) settle() {
	for service, view := range f.views {
		view.settle()
		// 断线后尚未收到新列表时，还不知道服务是否存在。
		if view.settled() && !f.names[service] {
			delete(f.views, service)
		}
	}
}

func (f *serviceFamily) lose() {
	for _, view := range f.views {
		view.lose()
	}
}
