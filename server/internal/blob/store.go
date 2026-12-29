// Package blob stores verified, content-addressed files for the lifetime of a room.
package blob

import (
	"crypto/sha256"
	"encoding/hex"
	"errors"
	"io"
	"os"
	"path/filepath"
	"regexp"
	"sync"
)

var (
	ErrInvalidHash = errors.New("invalid SHA-256")
	ErrMismatch    = errors.New("SHA-256 mismatch")
	ErrTooLarge    = errors.New("blob or room size limit exceeded")
	validHash      = regexp.MustCompile("^[0-9a-f]{64}$")
)

type Config struct {
	Dir          string
	MaxBlobBytes int64
	MaxRoomBytes int64
}

func DefaultConfig() Config {
	return Config{MaxBlobBytes: 256 << 20, MaxRoomBytes: 2048 << 20}
}

type Store struct {
	cfg       Config
	temporary bool
}

func New(cfg Config) (*Store, error) {
	if cfg.MaxBlobBytes <= 0 || cfg.MaxRoomBytes <= 0 {
		return nil, errors.New("blob and room limits must be positive")
	}
	temporary := cfg.Dir == ""
	if temporary {
		dir, err := os.MkdirTemp("", "vrccollab-blobs-*")
		if err != nil {
			return nil, err
		}
		cfg.Dir = dir
	} else if err := os.MkdirAll(cfg.Dir, 0700); err != nil {
		return nil, err
	}
	return &Store{cfg: cfg, temporary: temporary}, nil
}

// Close removes only a relay-owned base. The manager closes individual rooms first.
func (s *Store) Close() error {
	if s.temporary {
		return os.RemoveAll(s.cfg.Dir)
	}
	return nil
}

// Each room gets a distinct handle, even if a room code is later reused.
// Only the first upload creates a directory. No path includes a client-supplied room ID.
type Room struct {
	cfg    Config
	mu     sync.Mutex
	dir    string
	used   int64
	closed bool
}

func (s *Store) NewRoom() *Room {
	return &Room{cfg: s.cfg}
}

func (r *Room) Close() error {
	r.mu.Lock()
	r.closed = true
	dir := r.dir
	r.mu.Unlock()
	if dir == "" {
		return nil
	}
	return os.RemoveAll(dir)
}

func (r *Room) Open(hash string) (*os.File, error) {
	if !validHash.MatchString(hash) {
		return nil, ErrInvalidHash
	}
	r.mu.Lock()
	defer r.mu.Unlock()
	if r.closed || r.dir == "" {
		return nil, os.ErrNotExist
	}
	return os.Open(filepath.Join(r.dir, hash))
}

func (r *Room) begin(hash string) (*os.File, int64, error) {
	r.mu.Lock()
	defer r.mu.Unlock()
	if r.closed {
		return nil, 0, os.ErrNotExist
	}
	if r.dir == "" {
		dir, err := os.MkdirTemp(r.cfg.Dir, "room-*")
		if err != nil {
			return nil, 0, err
		}
		r.dir = dir
	}
	// A duplicate must still pass verification, even when the room is full.
	limit := r.cfg.MaxBlobBytes
	if _, err := os.Stat(filepath.Join(r.dir, hash)); errors.Is(err, os.ErrNotExist) {
		limit = min(limit, r.cfg.MaxRoomBytes-r.used)
	} else if err != nil {
		return nil, 0, err
	}
	f, err := os.CreateTemp(r.dir, ".upload-*")
	return f, limit, err
}

func (r *Room) Put(hash string, body io.Reader) (int64, error) {
	if !validHash.MatchString(hash) {
		return 0, ErrInvalidHash
	}
	f, limit, err := r.begin(hash)
	if err != nil {
		return 0, err
	}
	defer os.Remove(f.Name())

	// Never hold a room lock while waiting for the client. Probe for one
	// extra byte without writing it to disk, including for chunked bodies.
	digest := sha256.New()
	n, err := io.Copy(io.MultiWriter(f, digest), io.LimitReader(body, limit))
	closeErr := f.Close()
	if err != nil {
		return 0, err
	}
	if closeErr != nil {
		return 0, closeErr
	}
	if n == limit {
		var extra [1]byte
		if _, err := io.ReadFull(body, extra[:]); err == nil {
			return 0, ErrTooLarge
		} else if !errors.Is(err, io.EOF) {
			return 0, err
		}
	}
	if hex.EncodeToString(digest.Sum(nil)) != hash {
		return 0, ErrMismatch
	}

	// Recheck under the lock since another upload or room closure may have
	// completed while we were streaming.
	r.mu.Lock()
	defer r.mu.Unlock()
	if r.closed {
		return 0, os.ErrNotExist
	}
	dest := filepath.Join(r.dir, hash)
	if _, err := os.Stat(dest); err == nil {
		return n, nil
	} else if !errors.Is(err, os.ErrNotExist) {
		return 0, err
	}
	if n > r.cfg.MaxRoomBytes-r.used {
		return 0, ErrTooLarge
	}
	if err := os.Rename(f.Name(), dest); err != nil {
		return 0, err
	}
	r.used += n
	return n, nil
}
