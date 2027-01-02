package orbit

import (
	"errors"
	"fmt"
	"math/rand"
	"net"
	"strconv"
)

// Error 表示请求失败。Status 为 HTTP 状态码，0 表示没有收到响应。程序按 Code 判断原因，Message 只供阅读。
type Error struct {
	Status  int
	Code    string
	Message string
	cause   error
}

func (e *Error) Error() string {
	if e.Code == "" {
		return fmt.Sprintf("orbit: %s (%d)", e.Message, e.Status)
	}
	return fmt.Sprintf("orbit: %s (%d %s)", e.Message, e.Status, e.Code)
}

func (e *Error) Unwrap() error { return e.cause }

// Retryable 表示网络故障、限流或服务端临时错误，后台任务会继续重试。其余错误需要处理后才能恢复。
func (e *Error) Retryable() bool {
	switch e.Status {
	case 0, 408, 429, 499:
		return true
	}
	return e.Status >= 500
}

// IsNotFound 判断配置或实例是否不存在。
func IsNotFound(err error) bool { return status(err) == 404 }

func status(err error) int {
	var failure *Error
	if errors.As(err, &failure) {
		return failure.Status
	}
	return -1
}

func retryable(err error) bool {
	var failure *Error
	return errors.As(err, &failure) && failure.Retryable()
}

// Config 是一条配置。CapturedAt 不为零时，内容是服务端在数据库中断前保留的副本或本地快照，值为取得内容的 Unix 毫秒时间。
// Local 为 true 时，内容来自本地应急文件，Revision 由内容计算，不能用于更新或删除。
type Config struct {
	Namespace  string `json:"namespaceId"`
	Group      string `json:"group"`
	Key        string `json:"key"`
	Format     string `json:"format"`
	Content    string `json:"content"`
	Revision   int64  `json:"revision"`
	ModifiedAt int64  `json:"modifiedAt"`
	CapturedAt int64  `json:"-"`
	Local      bool   `json:"-"`
}

// clone 避免应用修改内容后影响其他读取方。
func (c *Config) clone() *Config {
	if c == nil {
		return nil
	}
	copied := *c
	return &copied
}

// Instance 是一个服务实例。
type Instance struct {
	Namespace string            `json:"namespaceId"`
	Group     string            `json:"group"`
	Service   string            `json:"service"`
	Zone      string            `json:"zone"`
	IP        string            `json:"ip"`
	Port      int               `json:"port"`
	Weight    float64           `json:"weight"`
	Enabled   bool              `json:"enabled"`
	Healthy   bool              `json:"healthy"`
	Ephemeral bool              `json:"ephemeral"`
	Metadata  map[string]string `json:"metadata"`
	StateTag  string            `json:"stateTag"`
}

// Address 返回可以直接用于拼接 URL 的地址，IPv6 带方括号。
func (i Instance) Address() string { return net.JoinHostPort(i.IP, strconv.Itoa(i.Port)) }

func (i Instance) place() string { return i.Zone + "\n" + i.Address() }

// Pick 按权重随机选择一个实例，没有可选的实例时返回 false。
func Pick(instances []Instance) (Instance, bool) {
	total := 0.0
	last := -1
	for index, item := range instances {
		if item.Enabled && item.Weight > 0 {
			total += item.Weight
			last = index
		}
	}
	if last < 0 {
		return Instance{}, false
	}
	point := rand.Float64() * total
	for _, item := range instances {
		if item.Enabled && item.Weight > 0 {
			if point -= item.Weight; point < 0 {
				return item, true
			}
		}
	}
	return instances[last], true
}
