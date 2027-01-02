package orbit

import (
	"context"
	"crypto/aes"
	"crypto/cipher"
	"crypto/hmac"
	"crypto/rand"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"io/fs"
	"log/slog"
	"net/url"
	"os"
	"path/filepath"
	"sort"
	"sync"
	"time"
)

// 内容没有变化时，每分钟最多更新一次快照的时间。
const snapshotRefresh = time.Minute

// snapshots 是加密的本地快照，Orbit 完全不可用时，应用重启后仍能使用最后读到的内容。
// 每个查询保存为一个文件，文件名和内容都不能看出配置键、服务名和值。为 nil 时表示没有启用。
type snapshots struct {
	folder string
	key    []byte
	cipher cipher.AEAD
	owner  []string
	mutex  sync.Mutex
	last   int64
	// 每个文件最后一次变更的序号、内容摘要和写入时间。
	written map[string]snapshotState
}

type snapshotState struct {
	ticket int64
	digest [sha256.Size]byte
	at     time.Time
}

type snapshotContent struct {
	CapturedAt int64           `json:"capturedAt"`
	Value      json.RawMessage `json:"value"`
}

func newSnapshots(folder string, nodes []string, username, password string) (*snapshots, error) {
	if password == "" {
		return nil, errors.New("orbit: 离线快照用账号的密码加密，请提供账号和密码")
	}
	folder, err := filepath.Abs(folder)
	if err != nil {
		return nil, err
	}
	if err := os.MkdirAll(folder, 0o700); err != nil {
		return nil, err
	}
	key := sign([]byte(password), []byte("orbit-snapshot"))
	block, err := aes.NewCipher(key)
	if err != nil {
		return nil, err
	}
	aead, err := cipher.NewGCM(block)
	if err != nil {
		return nil, err
	}
	owner := append([]string(nil), nodes...)
	sort.Strings(owner)
	return &snapshots{folder: folder, key: key, cipher: aead, owner: append(owner, username), written: map[string]snapshotState{}}, nil
}

func sign(key, data []byte) []byte {
	mac := hmac.New(sha256.New, key)
	mac.Write(data)
	return mac.Sum(nil)
}

// read 执行一次读取并保存结果，value 指向读取到的内容。
// 连不上 Orbit 时改为读取快照并返回其时间，无权访问或已不存在时删除快照。
func (s *snapshots) read(ctx context.Context, kind string, query url.Values, value any, fetch func() (int64, error)) (int64, error) {
	if s == nil {
		return fetch()
	}
	ticket := s.ticket()
	captured, err := fetch()
	if err != nil {
		s.dropIfRevoked(kind, query, err)
		switch status(err) {
		case 0, 429, 502, 503, 504:
			if ctx.Err() == nil {
				if saved, ok := s.load(kind, query, value); ok {
					return saved, nil
				}
			}
		}
		return 0, err
	}
	// 服务端的副本可能比本地快照旧，不保存。
	if captured == 0 {
		s.save(kind, query, value, ticket)
	}
	return captured, nil
}

// ticket 在读取之前取得，用于避免较慢的旧结果覆盖后来的内容。
func (s *snapshots) ticket() int64 {
	s.mutex.Lock()
	defer s.mutex.Unlock()
	s.last++
	return s.last
}

func (s *snapshots) save(kind string, query url.Values, value any, ticket int64) {
	name := s.name(kind, query)
	content, err := json.Marshal(value)
	if err != nil {
		slog.Warn("无法保存 Orbit 离线快照", "error", err)
		return
	}
	digest := sha256.Sum256(content)
	s.mutex.Lock()
	defer s.mutex.Unlock()
	last := s.written[name]
	if last.ticket > ticket || (last.digest == digest && time.Since(last.at) < snapshotRefresh) {
		return
	}
	plain, err := json.Marshal(snapshotContent{CapturedAt: time.Now().UnixMilli(), Value: content})
	if err == nil {
		err = s.replace(name, plain)
	}
	if err != nil {
		// 磁盘故障不影响已经成功的读取。
		slog.Warn("无法保存 Orbit 离线快照", "error", err)
		return
	}
	s.written[name] = snapshotState{ticket: ticket, digest: digest, at: time.Now()}
}

func (s *snapshots) replace(name string, plain []byte) error {
	nonce := make([]byte, s.cipher.NonceSize())
	if _, err := rand.Read(nonce); err != nil {
		return err
	}
	// 临时文件只有当前用户可以读写。写完后整体替换，进程中断不会留下半份快照。
	file, err := os.CreateTemp(s.folder, "")
	if err != nil {
		return err
	}
	defer os.Remove(file.Name())
	_, err = file.Write(s.cipher.Seal(nonce, nonce, plain, []byte(name)))
	if closed := file.Close(); err == nil {
		err = closed
	}
	if err != nil {
		return err
	}
	return os.Rename(file.Name(), filepath.Join(s.folder, name))
}

// load 把快照读到 value，返回取得内容的时间。文件不存在、已损坏或由其他账号写入时返回 false。
func (s *snapshots) load(kind string, query url.Values, value any) (int64, bool) {
	name := s.name(kind, query)
	data, err := os.ReadFile(filepath.Join(s.folder, name))
	if errors.Is(err, fs.ErrNotExist) {
		return 0, false
	}
	var content snapshotContent
	if size := s.cipher.NonceSize(); err == nil && len(data) > size {
		if data, err = s.cipher.Open(nil, data[:size], data[size:], []byte(name)); err == nil {
			err = json.Unmarshal(data, &content)
		}
	}
	if err == nil {
		err = json.Unmarshal(content.Value, value)
	}
	if err != nil {
		slog.Warn("无法读取 Orbit 离线快照", "error", err)
		return 0, false
	}
	return content.CapturedAt, true
}

// drop 删除快照，用于内容已经改变或不再允许访问。
func (s *snapshots) drop(kind string, query url.Values) {
	if s == nil {
		return
	}
	name := s.name(kind, query)
	s.mutex.Lock()
	defer s.mutex.Unlock()
	s.last++
	s.written[name] = snapshotState{ticket: s.last}
	if err := os.Remove(filepath.Join(s.folder, name)); err != nil && !errors.Is(err, fs.ErrNotExist) {
		slog.Warn("无法删除 Orbit 离线快照", "error", err)
	}
}

func (s *snapshots) dropIfRevoked(kind string, query url.Values, err error) {
	switch status(err) {
	case 401, 403, 404:
		s.drop(kind, query)
	}
}

func (s *snapshots) name(kind string, query url.Values) string {
	// 字符串总能编码为 JSON。
	address, _ := json.Marshal(append(append([]string(nil), s.owner...), kind, query.Encode()))
	return hex.EncodeToString(sign(s.key, address)) + ".orbit"
}
