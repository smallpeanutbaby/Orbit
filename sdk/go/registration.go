package orbit

import (
	"context"
	"crypto/rand"
	"encoding/hex"
	"errors"
	"log/slog"
	random "math/rand"
	"net/url"
	"strconv"
	"sync"
	"time"
)

const ownerKey = "orbit.registration"

// InstanceOptions 描述要注册的实例。
type InstanceOptions struct {
	Service   string
	IP        string
	Port      int
	Group     string
	Namespace string
	// Zone 默认为 DEFAULT。
	Zone string
	// Weight 省略时为 1。需要注册暂不接收流量的实例时，注册后在控制台把权重改为 0。
	Weight   float64
	Metadata map[string]string
	// TakeoverTimeout 是进程崩溃后马上重启时，等待旧租约过期的最长时间，默认 60 秒，负数表示不等待。
	TakeoverTimeout time.Duration
	// RemoveOnDisconnect 多保持一条连接，进程崩溃后注册中心在几秒内移除实例，不必等到租约过期。默认关闭，
	// 需要服务端 0.0.7 或更高版本。机器断电或网络中断时没有断开信号，仍按租约过期。
	RemoveOnDisconnect bool
}

// Registration 是已注册的实例，在后台续约。退出前调用 Close 注销。
type Registration struct {
	transport *transport
	address   url.Values
	payload   map[string]any
	stop      context.CancelFunc
	done      chan struct{}
	closing   sync.Once
	lock      sync.Mutex
	current   Instance
	err       error
	// 提前结束心跳的等待。
	wake chan struct{}
	// 断开代表实例的连接，换用新的代次重新连接。没有启用时为空。
	relink    context.CancelFunc
	connected bool
}

// Register 注册实例并在后台续约。ctx 只用于首次注册。
func (c *Client) Register(ctx context.Context, options InstanceOptions) (*Registration, error) {
	if options.Zone == "" {
		options.Zone = "DEFAULT"
	}
	if options.Weight == 0 {
		options.Weight = 1
	}
	if options.TakeoverTimeout == 0 {
		options.TakeoverTimeout = time.Minute
	}
	address := c.scope(options.Namespace, options.Group)
	address.Set("service", options.Service)
	address.Set("zone", options.Zone)
	address.Set("ip", options.IP)
	address.Set("port", strconv.Itoa(options.Port))
	// 服务端用保留键 orbit.registration 为每次注册分配代次，用来区分自己和之后占用同一地址的进程。
	id := make([]byte, 16)
	if _, err := rand.Read(id); err != nil {
		return nil, err
	}
	metadata := map[string]string{}
	for name, value := range options.Metadata {
		if name == ownerKey {
			return nil, errors.New("orbit: " + ownerKey + " 是托管实例的保留字段")
		}
		metadata[name] = value
	}
	metadata[ownerKey] = hex.EncodeToString(id)
	r := &Registration{transport: c.transport, address: address, done: make(chan struct{}), wake: make(chan struct{}, 1)}
	r.payload = r.body(map[string]any{"weight": options.Weight, "ephemeral": true, "metadata": metadata})
	deadline := time.Now().Add(options.TakeoverTimeout)
	for failed := 1; ; {
		err := r.register(ctx)
		if err == nil {
			break
		}
		// 单个节点可能断开了数据库，换一个节点再试。上次注册其实已经生效时会返回 409。
		if ctx.Err() == nil && retryable(err) {
			r.transport.preferNext()
			if failed >= len(r.transport.nodes) {
				return nil, err
			}
			failed++
			continue
		}
		// 上次进程崩溃时留下的租约到期后才能重新注册。持久实例不会过期，不必等待。
		var failure *Error
		if !errors.As(err, &failure) || failure.Code != "instance_exists" {
			return nil, err
		}
		if vacant, waitErr := r.waitVacant(ctx, deadline); waitErr != nil {
			return nil, waitErr
		} else if !vacant {
			return nil, err
		}
	}
	background, stop := context.WithCancel(context.Background())
	r.stop = stop
	go r.run(background)
	if options.RemoveOnDisconnect {
		go r.link(background)
	}
	return r, nil
}

// Connected 表示设置 RemoveOnDisconnect 后，代表实例的连接目前是否正常。没有连接时实例按租约过期。
func (r *Registration) Connected() bool {
	r.lock.Lock()
	defer r.lock.Unlock()
	return r.connected
}

// Instance 返回最近一次注册或核对时的实例。
func (r *Registration) Instance() Instance {
	r.lock.Lock()
	defer r.lock.Unlock()
	return r.current
}

// Done 在续约停止后关闭。没有调用 Close 却已关闭时，用 Err 查看原因。
func (r *Registration) Done() <-chan struct{} { return r.done }

// Err 返回使续约停止的错误，例如地址已被其他进程占用或权限失效。
func (r *Registration) Err() error {
	r.lock.Lock()
	defer r.lock.Unlock()
	return r.err
}

func (r *Registration) body(fields map[string]any) map[string]any {
	for name := range r.address {
		fields[name] = r.address.Get(name)
	}
	fields["port"], _ = strconv.Atoi(r.address.Get("port"))
	return fields
}

func (r *Registration) set(instance Instance) {
	r.lock.Lock()
	r.current = instance
	r.lock.Unlock()
}

func (r *Registration) register(ctx context.Context) error {
	var instance Instance
	if _, err := r.transport.request(ctx, "POST", instancesPath, nil, r.payload, &instance); err != nil {
		return err
	}
	r.set(instance)
	return nil
}

func (r *Registration) read(ctx context.Context) (Instance, error) {
	var instance Instance
	_, err := r.transport.request(ctx, "GET", instancesPath, r.address, nil, &instance)
	return instance, err
}

func (r *Registration) waitVacant(ctx context.Context, deadline time.Time) (bool, error) {
	for time.Now().Before(deadline) {
		if err := sleep(ctx, min(time.Second, max(50*time.Millisecond, time.Until(deadline)))); err != nil {
			return false, err
		}
		instance, err := r.read(ctx)
		switch {
		case err == nil && !instance.Ephemeral:
			return false, nil
		case IsNotFound(err):
			return true, nil
		case err != nil && !retryable(err):
			return false, err
		case err != nil:
			r.transport.preferNext()
		}
	}
	return false, nil
}

func (r *Registration) run(ctx context.Context) {
	defer close(r.done)
	// 租约较短时，恢复后也要赶在失联之前续约，因此重试间隔不超过正常的续约间隔。
	delay, retry, longest := time.Duration(0), 250*time.Millisecond, 5*time.Second
	for r.wait(ctx, delay) {
		next, err := r.renew(ctx)
		if ctx.Err() != nil {
			return
		}
		if err == nil {
			delay, retry = next, 250*time.Millisecond
			longest = min(5*time.Second, max(time.Second, next))
			continue
		}
		if !retryable(err) {
			r.lock.Lock()
			r.err = err
			r.lock.Unlock()
			return
		}
		r.transport.preferNext()
		delay = retry/2 + time.Duration(random.Int63n(int64(retry)/2))
		retry = min(longest, retry*2)
	}
}

// wait 等到应当续约的时刻，停止时返回 false。
func (r *Registration) wait(ctx context.Context, delay time.Duration) bool {
	timer := time.NewTimer(delay)
	defer timer.Stop()
	select {
	case <-ctx.Done():
		return false
	case <-r.wake:
	case <-timer.C:
	}
	return ctx.Err() == nil
}

// link 保持一条代表实例的连接，让注册中心尽快发现进程退出。连接断开只是提示，续约是否继续仍由心跳决定。
func (r *Registration) link(ctx context.Context) {
	// 服务端默认在断开 2 秒后移除实例，首次重连必须在此之前完成。服务端版本较旧时不必频繁尝试，升级后会自动连上。
	const first, limit, unsupported = 500 * time.Millisecond, 10 * time.Second, 30 * time.Second
	ctx, cancel := context.WithCancel(ctx)
	defer cancel()
	go func() {
		// 续约停止后不再保持连接。
		<-r.done
		cancel()
	}()
	delay, warned := first, false
	for ctx.Err() == nil {
		attempt, stop := context.WithCancel(ctx)
		r.lock.Lock()
		r.relink = stop
		generation := r.current.Metadata[ownerKey]
		r.lock.Unlock()
		query := url.Values{"registration": {generation}}
		for name, values := range r.address {
			query[name] = values
		}
		opened := false
		err := r.transport.events(attempt, connectionPath, query, func(string, []byte) error {
			if !opened {
				opened, warned, delay = true, false, first
				r.setConnected(true)
			}
			return nil
		})
		r.setConnected(false)
		var pause time.Duration
		move := moved{}
		planned := errors.As(err, &move)
		switch {
		case planned:
			pause = time.Duration(random.Int63n(int64(min(limit, move.within)) + 1))
		case opened:
			pause = time.Duration(random.Int63n(int64(first)))
		default:
			// 权限错误和地址冲突由心跳报告，这里只需隔一段时间再试。
			pause = time.Duration(random.Int63n(int64(delay)))
			delay = min(limit, delay*2)
			var failure *Error
			if attempt.Err() == nil {
				r.transport.preferNext()
				if errors.As(err, &failure) && failure.Status == 404 && failure.Code != "instance_not_found" {
					pause = unsupported
					if !warned {
						slog.Warn("服务端版本较旧，不支持连接断开后立即移除实例，进程崩溃后仍按租约过期")
					}
					warned = true
				}
			}
		}
		// 重新注册后代次已经改变，立即重新连接。其他情况先续约一次，表明进程仍在运行。
		if sleep(attempt, pause) == nil && !planned {
			select {
			case r.wake <- struct{}{}:
			default:
			}
		}
		stop()
	}
}

func (r *Registration) setConnected(value bool) {
	r.lock.Lock()
	r.connected = value
	r.lock.Unlock()
}

func (r *Registration) renew(ctx context.Context) (time.Duration, error) {
	var reply struct{ IntervalMs int64 }
	body := r.body(map[string]any{"expectedState": r.Instance().StateTag})
	_, err := r.transport.request(ctx, "POST", heartbeatPath, nil, body, &reply)
	switch status(err) {
	case 404:
		// 租约确实不存在时才重新注册。地址已被其他进程占用时返回 409，续约随之停止。
		err := r.register(ctx)
		if err == nil {
			r.lock.Lock()
			if r.relink != nil {
				r.relink()
			}
			r.lock.Unlock()
		} else if status(err) == 409 {
			if owned, failure := r.stillOwned(ctx); owned || failure != nil {
				return 500 * time.Millisecond, failure
			}
		}
		return 100 * time.Millisecond, err
	case 409:
		if refreshed, failure := r.refresh(ctx); refreshed || failure != nil {
			return 50 * time.Millisecond, failure
		}
	}
	return time.Duration(reply.IntervalMs) * time.Millisecond, err
}

// stillOwned 在收到 404 之后又因地址已占用而不能注册时核对，多半是回答 404 的节点登记落后。仍是自己的注册时继续续约。
func (r *Registration) stillOwned(ctx context.Context) (bool, error) {
	latest, err := r.read(ctx)
	if status(err) == 404 {
		return true, nil
	}
	if err != nil || latest.Metadata[ownerKey] != r.Instance().Metadata[ownerKey] {
		return false, err
	}
	r.set(latest)
	return true, nil
}

// refresh 在设置被管理员修改后换用新的状态标记。代次不同说明地址已被其他进程占用。
func (r *Registration) refresh(ctx context.Context) (bool, error) {
	latest, err := r.read(ctx)
	if err != nil {
		return false, err
	}
	current := r.Instance()
	if latest.Metadata[ownerKey] != current.Metadata[ownerKey] || latest.StateTag == current.StateTag {
		return false, nil
	}
	r.set(latest)
	return true, nil
}

// Close 停止续约并注销。实例已被其他进程占用时不会误删。注销失败时，实例在租约到期后自动移除。
func (r *Registration) Close(ctx context.Context) (err error) {
	r.closing.Do(func() {
		r.stop()
		<-r.done
		var removed, refreshed bool
		if removed, err = r.remove(ctx); err == nil && !removed {
			if refreshed, err = r.refresh(ctx); err == nil && refreshed {
				_, err = r.remove(ctx)
			}
		}
		// 实例已经过期或被移除。
		if IsNotFound(err) {
			err = nil
		}
	})
	return err
}

// remove 按最近的状态标记注销，设置刚被修改时返回 false。
func (r *Registration) remove(ctx context.Context) (bool, error) {
	query := url.Values{"expectedState": {r.Instance().StateTag}}
	for name, values := range r.address {
		query[name] = values
	}
	_, err := r.transport.request(ctx, "DELETE", instancesPath, query, nil, nil)
	if status(err) == 409 {
		return false, nil
	}
	return err == nil, err
}
