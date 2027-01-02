// 由 tests/sdks.py 启动。逐行读取 JSON 命令，把结果和通知逐行写到标准输出。
package main

import (
	"bufio"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"sync"
	"time"

	orbit "github.com/smallpeanutbaby/Orbit/sdk/go"
)

type fields = map[string]any

var output sync.Mutex

func write(row fields) {
	data, err := json.Marshal(row)
	if err != nil {
		panic(err)
	}
	output.Lock()
	defer output.Unlock()
	fmt.Println(string(data))
}

func config(value *orbit.Config) any {
	if value == nil {
		return nil
	}
	return fields{"content": value.Content, "revision": value.Revision, "format": value.Format, "copied": value.CapturedAt != 0, "local": value.Local}
}

func instances(items []orbit.Instance) any {
	rows := make([]fields, 0, len(items))
	for _, item := range items {
		rows = append(rows, fields{"address": item.Address(), "zone": item.Zone, "weight": item.Weight, "healthy": item.Healthy})
	}
	return rows
}

func failure(err error) fields {
	var problem *orbit.Error
	if !errors.As(err, &problem) {
		return fields{"status": -1, "code": err.Error()}
	}
	if problem.Code == "" {
		return fields{"status": problem.Status, "code": nil}
	}
	return fields{"status": problem.Status, "code": problem.Code}
}

type command struct {
	ID                                      int
	Op, Name, Key, Content, Format, Service string
	IP, Zone, Path                          string
	Expected                                *int64
	Port, Times                             int
	Weight, Grace, Takeover                 float64
	Linked                                  bool
	Metadata                                map[string]string
	Zones                                   []string
}

func main() {
	input := bufio.NewScanner(os.Stdin)
	input.Buffer(nil, 1<<20)
	input.Scan()
	var options orbit.Options
	if err := json.Unmarshal(input.Bytes(), &options); err != nil {
		panic(err)
	}
	options.Timeout = 2 * time.Second
	client, err := orbit.New(options)
	if err != nil {
		panic(err)
	}
	ctx := context.Background()
	closers := map[string]func() error{}
	watch := func(name string, run func(context.Context) error) {
		scope, cancel := context.WithCancel(ctx)
		closers[name] = func() error { cancel(); return nil }
		go func() {
			if err := run(scope); scope.Err() == nil {
				row := failure(err)
				row["event"], row["name"] = "error", name
				write(row)
			}
		}()
	}
	run := func(c command) (any, error) {
		key := orbit.ConfigKey{Key: c.Key}
		switch c.Op {
		case "get":
			value, err := client.GetConfig(ctx, key)
			return config(value), err
		case "put":
			value, err := client.PutConfig(ctx, key, c.Content, orbit.PutOptions{Format: c.Format, ExpectedRevision: c.Expected})
			return config(value), err
		case "delete":
			return nil, client.DeleteConfig(ctx, key, nil)
		case "discover":
			items, err := client.Discover(ctx, orbit.ServiceQuery{Service: c.Service, Zones: c.Zones})
			return instances(items), err
		case "pick":
			items, err := client.Discover(ctx, orbit.ServiceQuery{Service: c.Service})
			counts := map[string]int{}
			for i := 0; err == nil && i < c.Times; i++ {
				item, _ := orbit.Pick(items)
				counts[item.Address()]++
			}
			return counts, err
		case "watch":
			watch(c.Name, func(scope context.Context) error {
				return client.WatchConfig(scope, key, func(value *orbit.Config) {
					write(fields{"event": "config", "name": c.Name, "value": config(value)})
				})
			})
		case "follow":
			query := orbit.ServiceQuery{Service: c.Service, ReconnectGrace: time.Duration(c.Grace * float64(time.Second))}
			watch(c.Name, func(scope context.Context) error {
				return client.WatchService(scope, query, func(items []orbit.Instance) {
					write(fields{"event": "service", "name": c.Name, "value": instances(items)})
				})
			})
		case "watchAll":
			watch(c.Name, func(scope context.Context) error {
				return client.WatchConfigs(scope, key, func(key string, value *orbit.Config) {
					write(fields{"event": "config", "name": c.Name, "value": []any{key, config(value)}})
				})
			})
		case "followAll":
			query := orbit.ServiceQuery{Service: c.Service, ReconnectGrace: time.Duration(c.Grace * float64(time.Second))}
			watch(c.Name, func(scope context.Context) error {
				return client.WatchServices(scope, query, func(service string, items []orbit.Instance) {
					write(fields{"event": "service", "name": c.Name, "value": []any{service, instances(items)}})
				})
			})
		case "register":
			takeover := time.Duration(c.Takeover * float64(time.Second))
			if takeover == 0 {
				takeover = -1
			}
			registration, err := client.Register(ctx, orbit.InstanceOptions{Service: c.Service, IP: c.IP, Port: c.Port, Zone: c.Zone,
				Weight: c.Weight, Metadata: c.Metadata, TakeoverTimeout: takeover, RemoveOnDisconnect: c.Linked})
			if err != nil {
				return nil, err
			}
			closers[c.Name] = func() error { return registration.Close(ctx) }
			go func() {
				<-registration.Done()
				if err := registration.Err(); err != nil {
					row := failure(err)
					row["event"], row["name"] = "error", c.Name
					write(row)
				}
			}()
		case "check":
			_, err := orbit.New(orbit.Options{Nodes: []string{"http://127.0.0.1"}, OverrideFile: c.Path})
			if err == nil {
				return nil, nil
			}
			return err.Error(), nil
		case "close":
			return nil, closers[c.Name]()
		default:
			panic(c.Op)
		}
		return nil, nil
	}
	write(fields{"event": "ready"})
	for input.Scan() {
		var c command
		if err := json.Unmarshal(input.Bytes(), &c); err != nil {
			panic(err)
		}
		if result, err := run(c); err != nil {
			write(fields{"id": c.ID, "error": failure(err)})
		} else {
			write(fields{"id": c.ID, "result": result})
		}
	}
}
