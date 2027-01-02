package orbit

import (
	"bytes"
	"context"
	"crypto/sha256"
	"encoding/binary"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"io/fs"
	"log/slog"
	"math"
	"os"
	"path/filepath"
	"regexp"
	"strings"
	"sync"
	"time"
)

const (
	overrideInterval = time.Second
	overrideLimit    = 16 << 20
	// 修订号由内容计算，内容改变时随之改变。取值大于服务端分配的修订号。
	firstLocalRevision = int64(1) << 52
)

// overridePlace 定位文件中的一个服务或一条配置。
type overridePlace struct{ namespace, group, name string }

// overrideContent 是本地应急文件的内容。各语言的 SDK 使用相同的格式和默认值。
type overrideContent struct {
	active   bool
	services map[overridePlace][]Instance
	configs  map[overridePlace]*Config
}

// 文件不存在，或者没有打开开关。
var noOverrides = &overrideContent{}

func overrideError(at, rule string) error {
	return fmt.Errorf("orbit: 本地应急文件的 %s %s", at, rule)
}

type overrideItem map[string]json.RawMessage

func (item overrideItem) has(name string) bool {
	value, found := item[name]
	return found && string(value) != "null"
}

func (item overrideItem) text(name, at, missing string) (string, error) {
	if !item.has(name) && missing != "" {
		return missing, nil
	}
	var value string
	if !item.has(name) || json.Unmarshal(item[name], &value) != nil || strings.TrimSpace(value) == "" {
		return "", overrideError(at+"."+name, "必须是非空字符串")
	}
	return strings.TrimSpace(value), nil
}

// list 逐个处理数组中的对象。
func (item overrideItem) list(name, prefix string, accept func(item overrideItem, at string) error) error {
	if !item.has(name) {
		return nil
	}
	var rows []json.RawMessage
	if json.Unmarshal(item[name], &rows) != nil {
		return overrideError(prefix+name, "必须是数组")
	}
	for index, data := range rows {
		at := fmt.Sprintf("%s%s[%d]", prefix, name, index)
		var row overrideItem
		if data[0] != '{' || json.Unmarshal(data, &row) != nil {
			return overrideError(at, "必须是对象")
		}
		if err := accept(row, at); err != nil {
			return err
		}
	}
	return nil
}

func (item overrideItem) place(name, at string) (place overridePlace, err error) {
	if place.namespace, err = item.text("namespaceId", at, "public"); err != nil {
		return
	}
	if place.group, err = item.text("group", at, "DEFAULT_GROUP"); err != nil {
		return
	}
	place.name, err = item.text(name, at, "")
	return
}

func parseOverrides(data []byte) (*overrideContent, error) {
	data = bytes.TrimPrefix(data, []byte("\xef\xbb\xbf"))
	if !json.Valid(data) {
		line := 1
		var problem *json.SyntaxError
		if errors.As(json.Unmarshal(data, new(any)), &problem) {
			line += bytes.Count(data[:min(len(data), int(problem.Offset))], []byte("\n"))
		}
		return nil, fmt.Errorf("orbit: 本地应急文件不是有效的 JSON，第 %d 行附近有误", line)
	}
	var root overrideItem
	if bytes.TrimSpace(data)[0] != '{' || json.Unmarshal(data, &root) != nil {
		return nil, overrideError("根节点", "必须是对象")
	}
	content := &overrideContent{services: map[overridePlace][]Instance{}, configs: map[overridePlace]*Config{}}
	if root.has("enabled") && json.Unmarshal(root["enabled"], &content.active) != nil {
		return nil, overrideError("enabled", "必须是 true 或 false")
	}
	// 开关关闭时也检查全部内容，提前发现错误，不必等到故障时才知道文件不能使用。
	if err := root.list("services", "", content.addService); err != nil {
		return nil, err
	}
	if err := root.list("configs", "", content.addConfig); err != nil {
		return nil, err
	}
	if !content.active {
		return noOverrides, nil
	}
	return content, nil
}

func (c *overrideContent) addService(item overrideItem, at string) error {
	place, err := item.place("service", at)
	if err != nil {
		return err
	}
	if !item.has("instances") {
		return overrideError(at+".instances", "不能省略，没有可用的实例时写空数组")
	}
	instances := []Instance{}
	if err := item.list("instances", at+".", func(row overrideItem, at string) error {
		instance, err := row.instance(at, place)
		instances = append(instances, instance)
		return err
	}); err != nil {
		return err
	}
	if _, found := c.services[place]; found {
		return overrideError(at, "与前面的服务 "+place.name+" 重复")
	}
	c.services[place] = instances
	return nil
}

func (item overrideItem) instance(at string, place overridePlace) (Instance, error) {
	instance := Instance{Namespace: place.namespace, Group: place.group, Service: place.name, Weight: 1,
		Enabled: true, Healthy: true, Metadata: map[string]string{}}
	var err error
	if instance.IP, err = item.text("ip", at, ""); err != nil {
		return instance, err
	}
	if instance.Zone, err = item.text("zone", at, "DEFAULT"); err != nil {
		return instance, err
	}
	if !item.has("port") || json.Unmarshal(item["port"], &instance.Port) != nil || instance.Port < 1 || instance.Port > 65535 {
		return instance, overrideError(at+".port", "必须是 1 到 65535 的整数")
	}
	if item.has("weight") && (json.Unmarshal(item["weight"], &instance.Weight) != nil || !(instance.Weight >= 0) || math.IsInf(instance.Weight, 0)) {
		return instance, overrideError(at+".weight", "必须是不小于零的数字")
	}
	if item.has("metadata") {
		values := map[string]*string{}
		if json.Unmarshal(item["metadata"], &values) != nil {
			return instance, overrideError(at+".metadata", "必须是值为字符串的对象")
		}
		for name, value := range values {
			if value == nil {
				return instance, overrideError(at+".metadata", "必须是值为字符串的对象")
			}
			instance.Metadata[name] = *value
		}
	}
	// 键在序列化时已经排序。
	identity, err := json.Marshal([]any{instance.Zone, instance.IP, instance.Port, instance.Weight, instance.Metadata})
	instance.StateTag = fmt.Sprintf("local-%x", sha256.Sum256(identity))
	return instance, err
}

func (c *overrideContent) addConfig(item overrideItem, at string) error {
	place, err := item.place("key", at)
	if err != nil {
		return err
	}
	if !item.has("content") {
		return overrideError(at+".content", "不能省略")
	}
	// JSON 配置可以直接写成对象或数组，不必转义成字符串。
	text, nested := string(item["content"]), item["content"][0] == '{' || item["content"][0] == '['
	if !nested && json.Unmarshal(item["content"], &text) != nil {
		return overrideError(at+".content", "必须是字符串、对象或数组")
	}
	if !nested && !item.has("format") {
		return overrideError(at+".format", "不能省略，须与 Orbit 中的格式相同")
	}
	format, err := item.text("format", at, "json")
	if err != nil {
		return err
	}
	if nested && format != "json" {
		return overrideError(at+".format", "在 content 为对象或数组时只能是 json")
	}
	if _, found := c.configs[place]; found {
		return overrideError(at, "与前面的配置 "+place.name+" 重复")
	}
	hash := sha256.Sum256([]byte(format + "\n" + text))
	c.configs[place] = &Config{Namespace: place.namespace, Group: place.group, Key: place.name, Format: format, Content: text,
		Revision: firstLocalRevision + int64(binary.BigEndian.Uint64(hash[:8])>>16), Local: true}
	return nil
}

// matching 返回名称符合模式的内容，只有星号有特殊含义。没有星号时只匹配这一个名称。
func matching[T any](table map[overridePlace]T, namespace, group, name string) map[string]T {
	found := map[string]T{}
	if len(table) == 0 {
		return found
	}
	parts := strings.Split(strings.TrimSpace(name), "*")
	for index, part := range parts {
		parts[index] = regexp.QuoteMeta(part)
	}
	pattern := regexp.MustCompile(`(?s)\A` + strings.Join(parts, ".*") + `\z`)
	for place, value := range table {
		if place.namespace == namespace && place.group == group && pattern.MatchString(place.name) {
			found[place.name] = value
		}
	}
	return found
}

// overrides 读取应急文件，最多每秒检查一次。文件不存在表示没有开启，之后出现时自动读取。
type overrides struct {
	path     string
	mutex    sync.Mutex
	content  *overrideContent
	accepted *overrideData
	// 文件可能正在写入，连续两次读到相同的内容才认定它确实无效或已经删除。
	suspect  *overrideData
	rejected *overrideData
	checked  time.Time
}

// overrideData 是一次读取的结果，data 为空表示文件不存在或无法读取。
type overrideData struct{ data []byte }

func (d *overrideData) same(data []byte) bool {
	return d != nil && (d.data == nil) == (data == nil) && bytes.Equal(d.data, data)
}

func newOverrides(path string) (*overrides, error) {
	full, err := filepath.Abs(path)
	if err != nil {
		return nil, err
	}
	o := &overrides{path: full, content: noOverrides, checked: time.Now()}
	data, err := o.load()
	if err != nil {
		return nil, err
	}
	if o.accepted = (&overrideData{data}); data != nil {
		if o.content, err = parseOverrides(data); err != nil {
			return nil, err
		}
	}
	if o.content.active {
		o.report()
	}
	return o, nil
}

// current 返回现在的内容，没有设置应急文件时为空内容。
func (o *overrides) current() *overrideContent {
	if o == nil {
		return noOverrides
	}
	o.mutex.Lock()
	defer o.mutex.Unlock()
	if time.Since(o.checked) >= overrideInterval {
		o.checked = time.Now()
		o.check()
	}
	return o.content
}

// load 返回文件内容，文件不存在时为空。
func (o *overrides) load() ([]byte, error) {
	file, err := os.Open(o.path)
	if errors.Is(err, fs.ErrNotExist) {
		return nil, nil
	}
	if err != nil {
		return nil, err
	}
	defer file.Close()
	data, err := io.ReadAll(io.LimitReader(file, overrideLimit+1))
	if err == nil && len(data) > overrideLimit {
		err = overrideError("大小", "不能超过 16 MiB")
	}
	if err != nil {
		return nil, err
	}
	return data, nil
}

func (o *overrides) check() {
	data, err := o.load()
	if err == nil && o.accepted.same(data) {
		o.suspect, o.rejected = nil, nil
		return
	}
	content := noOverrides
	if err == nil && data != nil {
		content, err = parseOverrides(data)
	}
	if data == nil || err != nil {
		settled := o.suspect.same(data)
		if o.suspect = (&overrideData{data}); !settled {
			return
		}
	}
	if err != nil {
		// 同样的错误只报告一次。
		if !o.rejected.same(data) {
			slog.Error("本地应急文件无法使用，保持原来的状态", "path", o.path, "error", err)
		}
		o.rejected = &overrideData{data}
		return
	}
	previous := o.content
	o.content, o.accepted, o.suspect, o.rejected = content, &overrideData{data}, nil, nil
	if previous.active || content.active {
		o.report()
	}
}

func (o *overrides) report() {
	if o.content.active {
		slog.Warn("正在使用本地应急文件", "path", o.path, "services", len(o.content.services), "configs", len(o.content.configs))
	} else {
		slog.Warn("本地应急文件已经关闭，恢复使用 Orbit 中的内容")
	}
}

// gate 是一个订阅的出口。文件中有内容时通知文件中的内容，同时记住 Orbit 的最新内容，关闭开关后立即恢复。
// 按模式订阅时各个名称互不影响。没有设置应急文件时直接通知。
type gate[T any] struct {
	overrides *overrides
	find      func(*overrideContent) map[string]T
	deliver   func(string, T)
	// version 用于比较两次内容是否相同，配置不存在或列表为空时返回空字符串。
	version func(T) string

	mutex   sync.Mutex
	content *overrideContent
	local   map[string]T
	remote  map[string]T
	// Orbit 中存在的名称，只用于按模式订阅，收到列表之前为空值。
	names map[string]bool
	// 已经从文件中移除，还没有收到 Orbit 的内容，此前继续使用文件中的内容。
	waiting map[string]bool
}

// start 先通知文件中的内容，之后跟随文件变化。返回的函数结束跟随，并等待正在进行的通知完成。
func (g *gate[T]) start(ctx context.Context) func() {
	if g.overrides == nil {
		return func() {}
	}
	g.content, g.remote, g.waiting = noOverrides, map[string]T{}, map[string]bool{}
	g.refresh(g.overrides.current())
	ctx, cancel := context.WithCancel(ctx)
	done := make(chan struct{})
	go func() {
		defer close(done)
		for sleep(ctx, overrideInterval) == nil {
			g.refresh(g.overrides.current())
		}
	}()
	return func() {
		cancel()
		<-done
	}
}

func (g *gate[T]) refresh(content *overrideContent) {
	g.mutex.Lock()
	defer g.mutex.Unlock()
	if content == g.content {
		return
	}
	previous := g.local
	g.content, g.local = content, g.find(content)
	for key := range previous {
		g.waiting[key] = true
	}
	for key, value := range g.local {
		delete(g.waiting, key)
		if old, found := previous[key]; !found || g.version(old) != g.version(value) {
			g.deliver(key, value)
		}
	}
	g.settle()
}

// live 处理 Orbit 中的内容变化。
func (g *gate[T]) live(key string, value T) {
	if g.overrides == nil {
		g.deliver(key, value)
		return
	}
	g.mutex.Lock()
	defer g.mutex.Unlock()
	g.remote[key] = value
	if g.names != nil {
		if g.version(value) != "" {
			g.names[key] = true
		} else {
			delete(g.names, key)
			delete(g.remote, key)
		}
	}
	if _, found := g.local[key]; !found {
		delete(g.waiting, key)
		g.deliver(key, value)
	}
}

// synced 在收到 Orbit 中全部的名称后调用。
func (g *gate[T]) synced(names map[string]bool) {
	if g.overrides == nil {
		return
	}
	g.mutex.Lock()
	defer g.mutex.Unlock()
	g.names = make(map[string]bool, len(names))
	for name := range names {
		g.names[name] = true
	}
	g.settle()
}

func (g *gate[T]) settle() {
	for key := range g.waiting {
		value, found := g.remote[key]
		if found || g.names != nil && !g.names[key] {
			delete(g.waiting, key)
			g.deliver(key, value)
		}
	}
}

func (c *Client) configGate(ctx context.Context, key ConfigKey, handler func(string, *Config)) *gate[*Config] {
	return &gate[*Config]{overrides: c.overrides,
		find: func(content *overrideContent) map[string]*Config { return c.localConfigs(content, key) },
		deliver: func(name string, config *Config) {
			if ctx.Err() == nil {
				handler(name, config.clone())
			}
		},
		version: func(config *Config) string {
			if config == nil {
				return ""
			}
			return fmt.Sprint(config.Revision)
		}}
}

func (c *Client) serviceGate(ctx context.Context, query ServiceQuery, handler func(string, []Instance)) *gate[[]Instance] {
	return &gate[[]Instance]{overrides: c.overrides,
		find: func(content *overrideContent) map[string][]Instance { return c.localServices(content, query) },
		deliver: func(name string, items []Instance) {
			if ctx.Err() == nil {
				handler(name, append([]Instance(nil), items...))
			}
		},
		version: func(items []Instance) string {
			tags := make([]string, len(items))
			for index, item := range items {
				tags[index] = item.StateTag
			}
			return strings.Join(tags, ",")
		}}
}

func (c *Client) localConfigs(content *overrideContent, key ConfigKey) map[string]*Config {
	scope := c.scope(key.Namespace, key.Group)
	return matching(content.configs, scope.Get("namespaceId"), scope.Get("group"), key.Key)
}

// localServices 与服务端查询使用相同的条件。
func (c *Client) localServices(content *overrideContent, query ServiceQuery) map[string][]Instance {
	scope := c.scope(query.Namespace, query.Group)
	found := matching(content.services, scope.Get("namespaceId"), scope.Get("group"), query.Service)
	zones := map[string]bool{}
	for _, zone := range query.Zones {
		zones[zone] = true
	}
	for name, items := range found {
		selected := []Instance{}
		for _, item := range items {
			if (len(zones) == 0 || zones[item.Zone]) && (item.Weight > 0 || query.IncludeUnavailable) {
				selected = append(selected, item)
			}
		}
		found[name] = selected
	}
	return found
}
