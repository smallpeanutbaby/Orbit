package orbit

import (
	"bufio"
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"math/rand"
	"net"
	"net/http"
	"net/url"
	"strconv"
	"strings"
	"sync/atomic"
	"time"
)

const (
	api            = "/api/v1"
	configsPath    = api + "/configs"
	servicesPath   = api + "/services"
	instancesPath  = api + "/instances"
	heartbeatPath  = instancesPath + "/heartbeat"
	connectionPath = instancesPath + "/connection"
	identityPath   = api + "/identity"
	// 服务端每隔几秒发送一次 ping，超过这个时间没有任何数据说明连接已经失效。
	streamTimeout = 18 * time.Second
	// 节点可以用内存中 1 秒内核对过的内容响应读取。刚写入或收到通知后，其他节点可能还没有发现这次变更，
	// 这段时间内要求当前内容，否则可能读到旧内容后不再收到通知。
	settle = 2 * time.Second
)

// transport 按顺序尝试各节点，并记住最近成功的一个。
type transport struct {
	nodes     []string
	username  string
	password  string
	timeout   time.Duration
	client    *http.Client
	preferred atomic.Int64
	changed   atomic.Pointer[time.Time]
}

func newTransport(nodes []string, username, password string, timeout time.Duration) (*transport, error) {
	if (username == "") != (password == "") {
		return nil, errors.New("orbit: 账号和密码须同时提供")
	}
	t := &transport{username: username, password: password, timeout: timeout}
	seen := map[string]bool{}
	for _, node := range nodes {
		parsed, err := url.Parse(node)
		if err != nil || (parsed.Scheme != "http" && parsed.Scheme != "https") || parsed.Host == "" ||
			strings.Trim(parsed.Path, "/") != "" || parsed.RawQuery != "" || parsed.User != nil {
			return nil, fmt.Errorf("orbit: 节点地址须为 HTTP(S) 根地址：%s", node)
		}
		root := parsed.Scheme + "://" + parsed.Host
		if !seen[root] {
			seen[root] = true
			t.nodes = append(t.nodes, root)
		}
	}
	if len(t.nodes) == 0 {
		return nil, errors.New("orbit: 至少需要一个节点地址")
	}
	// 不跟随重定向，避免把密码带到其他地址。
	t.client = &http.Client{CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }}
	return t, nil
}

func (t *transport) preferNext() {
	index := t.preferred.Load()
	t.preferred.CompareAndSwap(index, (index+1)%int64(len(t.nodes)))
}

// requireCurrent 在得知服务端内容变化后调用，之后短时间内的读取都要求当前内容。
func (t *transport) requireCurrent() {
	now := time.Now()
	t.changed.Store(&now)
}

func (t *transport) acceptsRecent(method, path string) bool {
	changed := t.changed.Load()
	return method == http.MethodGet && (path == configsPath || path == servicesPath+"/instances") &&
		(changed == nil || time.Since(*changed) >= settle)
}

// request 把响应正文解析到 result，返回服务端副本的时间，取自数据库时为零。
func (t *transport) request(ctx context.Context, method, path string, query url.Values, body, result any) (int64, error) {
	var captured int64
	// 结果不明的写入也可能已经生效。
	if method != http.MethodGet && path != heartbeatPath {
		defer t.requireCurrent()
	}
	err := t.open(ctx, method, path, query, body, t.timeout, func(response *http.Response) error {
		data, err := io.ReadAll(response.Body)
		if err != nil {
			return err
		}
		captured, _ = strconv.ParseInt(response.Header.Get("X-Orbit-Captured-At"), 10, 64)
		if result == nil || len(data) == 0 {
			return nil
		}
		return json.Unmarshal(data, result)
	})
	return captured, err
}

// events 逐个处理事件，包括 ping。连接断开时返回可以重试的错误。
func (t *transport) events(ctx context.Context, path string, query url.Values, receive func(name string, data []byte) error) error {
	ctx, cancel := context.WithCancel(ctx)
	defer cancel()
	idle := time.AfterFunc(streamTimeout, cancel)
	defer idle.Stop()
	return t.open(ctx, http.MethodGet, path, query, nil, 0, func(response *http.Response) error {
		reader := bufio.NewReader(response.Body)
		name, data := "", []string{}
		move := time.Duration(-1)
		for {
			line, err := reader.ReadString('\n')
			if err != nil {
				return &Error{Message: "订阅连接已断开", cause: err}
			}
			line = strings.TrimRight(line, "\r\n")
			switch {
			case strings.HasPrefix(line, "event:"):
				name = strings.TrimSpace(line[6:])
			case strings.HasPrefix(line, "data:"):
				data = append(data, strings.TrimPrefix(line[5:], " "))
			case strings.HasPrefix(line, "retry:"):
				if value, err := strconv.ParseUint(strings.TrimSpace(line[6:]), 10, 31); err == nil {
					move = time.Duration(value) * time.Millisecond
				}
			case line == "" && len(data) > 0:
				if name == "denied" {
					return &Error{Status: 403, Code: "permission_denied", Message: "订阅授权已失效"}
				}
				// 处理通知的时间不计入网络超时。
				idle.Stop()
				if name != "ping" {
					t.requireCurrent()
				}
				if err := receive(name, []byte(strings.Join(data, "\n"))); err != nil {
					return err
				}
				if move >= 0 {
					t.leave(response.Request.URL.Scheme + "://" + response.Request.URL.Host)
					return moved{move}
				}
				idle.Reset(streamTimeout)
				name, data = "", data[:0]
			}
		}
	})
}

// moved 表示节点请客户端改连其他节点，应在 within 内重新连接。
type moved struct{ within time.Duration }

func (moved) Error() string { return "节点请客户端改连其他节点" }

// leave 离开 used 节点。随机选择另一个，避免全部集中到列表中的下一个。同一客户端的其他连接已经换过时跟随它。
func (t *transport) leave(used string) {
	index, count := t.preferred.Load(), int64(len(t.nodes))
	if count > 1 && t.nodes[index] == used {
		t.preferred.CompareAndSwap(index, (index+1+rand.Int63n(count-1))%count)
	}
}

func (t *transport) open(ctx context.Context, method, path string, query url.Values, body any, timeout time.Duration,
	read func(*http.Response) error) error {
	var payload []byte
	if body != nil {
		var err error
		if payload, err = json.Marshal(body); err != nil {
			return err
		}
	}
	// 只重发读取和续约。其他写入可能已经生效，由调用方核对后再决定。
	repeat := method == http.MethodGet || path == heartbeatPath
	recent := t.acceptsRecent(method, path)
	if len(query) > 0 {
		path += "?" + query.Encode()
	}
	start := t.preferred.Load()
	var failure error
	for attempt := range t.nodes {
		index := (start + int64(attempt)) % int64(len(t.nodes))
		done, err := t.try(ctx, method, t.nodes[index]+path, payload, timeout, repeat, recent, read)
		if err == nil {
			t.preferred.Store(index)
			return nil
		}
		if done {
			return err
		}
		failure = err
	}
	return failure
}

// try 请求一个节点。返回 true 表示结果已经确定，不再尝试其他节点。
func (t *transport) try(ctx context.Context, method, target string, payload []byte, timeout time.Duration, repeat, recent bool,
	read func(*http.Response) error) (bool, error) {
	call := ctx
	if timeout > 0 {
		var cancel context.CancelFunc
		call, cancel = context.WithTimeout(ctx, timeout)
		defer cancel()
	}
	request, err := http.NewRequestWithContext(call, method, target, bytes.NewReader(payload))
	if err != nil {
		return true, err
	}
	if t.username != "" {
		request.SetBasicAuth(t.username, t.password)
	}
	if payload != nil {
		request.Header.Set("Content-Type", "application/json")
	}
	if recent {
		request.Header.Set("Cache-Control", "max-age=1")
	}
	response, err := t.client.Do(request)
	if err != nil {
		if ctx.Err() != nil {
			return true, &Error{Message: "请求已取消", cause: err}
		}
		// 连接都没有建立时，写入一定没有生效，可以换一个节点。
		var dial *net.OpError
		return !repeat && !(errors.As(err, &dial) && dial.Op == "dial"), &Error{Message: "无法连接节点", cause: err}
	}
	defer response.Body.Close()
	if response.StatusCode >= 200 && response.StatusCode < 300 {
		err = read(response)
		var failure *Error
		var move moved
		if err == nil || errors.As(err, &failure) || errors.As(err, &move) {
			return true, err
		}
		// 代理可能用 200 返回登录页，内容不是 JSON 时同样换一个节点。
		return !repeat, &Error{Message: "节点没有返回有效响应", cause: err}
	}
	var problem struct{ Code, Detail string }
	data, _ := io.ReadAll(io.LimitReader(response.Body, 64<<10))
	if json.Unmarshal(data, &problem) != nil || problem.Detail == "" {
		problem.Detail = "请求未完成"
	}
	outage := response.StatusCode == 502 || response.StatusCode == 503 || response.StatusCode == 504
	// 被限流的请求没有执行，写入也可以换一个节点。
	limited := response.StatusCode == http.StatusTooManyRequests
	return !limited && (!repeat || !outage), &Error{Status: response.StatusCode, Code: problem.Code, Message: problem.Detail}
}
