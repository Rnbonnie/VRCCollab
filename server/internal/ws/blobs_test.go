package ws_test

import (
	"context"
	"crypto/sha256"
	"fmt"
	"io"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"github.com/vrcnoobb/vrccollab/server/internal/blob"
	"github.com/vrcnoobb/vrccollab/server/internal/room"
	"github.com/vrcnoobb/vrccollab/server/internal/ws"
)

func startBlobRelay(t *testing.T, cfg room.Config, base string) *relay {
	t.Helper()
	h, err := ws.NewWithBlobs(cfg, blob.Config{Dir: base, MaxBlobBytes: 8, MaxRoomBytes: 12})
	if err != nil {
		t.Fatal(err)
	}
	return startHandler(t, h)
}

func digest(data string) string {
	return fmt.Sprintf("%x", sha256.Sum256([]byte(data)))
}

func (c *client) blobRequest(method, hash, data string, status int) (http.Header, string) {
	c.t.Helper()
	url := c.server.URL + "/rooms/" + c.roomID + "/blobs/" + hash
	var body io.Reader
	if method == "PUT" {
		// Force chunked transfer so limits cannot rely on Content-Length.
		body = io.NopCloser(strings.NewReader(data))
	}
	req, err := http.NewRequest(method, url, body)
	if err != nil {
		c.t.Fatal(err)
	}
	if c.id != "" {
		req.Header.Set("X-Peer-Id", c.id)
	}
	if c.token != "" {
		req.Header.Set("X-Resume-Token", c.token)
	}
	res, err := c.server.Client().Do(req)
	if err != nil {
		c.t.Fatal(err)
	}
	defer res.Body.Close()
	b, err := io.ReadAll(res.Body)
	if err != nil || res.StatusCode != status {
		c.t.Fatalf("%s %s got %d %q, err %v, want %d", method, url, res.StatusCode, b, err, status)
	}
	return res.Header, string(b)
}

func TestBlobAuthorizationAndValidation(t *testing.T) {
	r := start(t, room.DefaultConfig())
	h := r.host()
	g := h.join()
	other := r.host()
	hash := digest("abc")
	for _, method := range []string{"HEAD", "GET", "PUT"} {
		bad := *h
		bad.id, bad.token = "", ""
		bad.blobRequest(method, hash, "abc", 401)
		bad.id = h.id
		bad.blobRequest(method, hash, "abc", 401)
		bad.token = g.token
		bad.blobRequest(method, hash, "abc", 401)
		bad.id, bad.token = other.id, other.token
		bad.blobRequest(method, hash, "abc", 401)
		bad.roomID = "missing"
		bad.blobRequest(method, hash, "abc", 404)
		for _, invalid := range []string{"", hash[:63], hash + "0", strings.ToUpper(hash), hash[:63] + "g"} {
			h.blobRequest(method, invalid, "abc", 400)
		}
	}
	g.blobRequest("PUT", hash, "bad", 400)
	h.blobRequest("HEAD", hash, "", 404)
	h.blobRequest("GET", hash, "", 404)
	g.blobRequest("PUT", hash, "abc", 200)
	other.blobRequest("GET", hash, "", 404)
	g.conn.Close()
	r.health(2, 2)
	g.blobRequest("GET", hash, "", 200)
	g = g.resume(h.id, 0, 0, false)
	g.send("leave_room", "", "{}")
	h.want("peer_left")
	g.blobRequest("GET", hash, "", 401)
	h.blobRequest("GET", hash, "", 200)
}

func TestBlobRoundTripAndQuota(t *testing.T) {
	base := t.TempDir()
	r := startBlobRelay(t, room.DefaultConfig(), base)
	h := r.host()
	g := h.join()
	data := "\x00\xff\x01asset"
	hash := digest(data)
	h.blobRequest("PUT", digest(data+"!"), data+"!", 413)
	for range 2 {
		header, body := h.blobRequest("PUT", hash, data, 200)
		want := fmt.Sprintf(`{"sha256":"%s","size":8}`, hash)
		if header.Get("Content-Type") != "application/json" || strings.TrimSpace(body) != want {
			t.Fatalf("PUT response %v %q", header, body)
		}
	}
	header, body := g.blobRequest("HEAD", hash, "", 200)
	if header.Get("Content-Length") != "8" || body != "" {
		t.Fatalf("HEAD response %v %q", header, body)
	}
	g.blobRequest("PUT", digest("12345"), "12345", 413)
	g.blobRequest("PUT", digest("1234"), "1234", 200)
	g.blobRequest("PUT", hash, data, 200)
	g.blobRequest("PUT", hash, "wrong", 400)
	g.blobRequest("PUT", digest("!"), "!", 413)
	g.blobRequest("GET", digest("!"), "", 404)
	header, body = g.blobRequest("GET", hash, "", 200)
	if header.Get("Content-Type") != "application/octet-stream" || header.Get("Content-Length") != "8" || body != data {
		t.Fatalf("GET response %v %q", header, body)
	}
	r.host().blobRequest("PUT", hash, data, 200) // Independent room quota.
}

func TestBlobRoomCleanup(t *testing.T) {
	for _, event := range []string{"leave", "timeout", "shutdown"} {
		t.Run(event, func(t *testing.T) {
			base := t.TempDir()
			keep := filepath.Join(base, "unrelated")
			if err := os.WriteFile(keep, []byte("keep"), 0600); err != nil {
				t.Fatal(err)
			}
			cfg := room.DefaultConfig()
			cfg.Grace = 100 * time.Millisecond
			r := startBlobRelay(t, cfg, base)
			h := r.host()
			g := h.join()
			hash := digest("blob")
			h.blobRequest("PUT", hash, "blob", 200)
			if matches, err := filepath.Glob(filepath.Join(base, "*", hash)); err != nil || len(matches) != 1 {
				t.Fatalf("stored files %v, err %v", matches, err)
			}
			switch event {
			case "leave":
				h.send("leave_room", "", "{}")
				g.want("peer_left")
				h.ping()
			case "timeout":
				h.conn.Close()
				g.hostStatus(false, 1)
				g.wantError("host_timeout")
			case "shutdown":
				if err := r.handler.Shutdown(t.Context()); err != nil {
					t.Fatal(err)
				}
			}
			g.wantClose()
			r.health(0, 0)
			g.blobRequest("GET", hash, "", 404)
			files, err := os.ReadDir(base)
			if err != nil || len(files) != 1 || files[0].Name() != "unrelated" {
				t.Fatalf("after %s: %v, err %v", event, files, err)
			}
		})
	}
}

func TestShutdownRemovesDefaultBlobRoot(t *testing.T) {
	base := t.TempDir()
	t.Setenv("TMPDIR", base)
	r := start(t, room.DefaultConfig())
	for range 2 {
		h := r.host()
		h.blobRequest("PUT", digest("hello"), "hello", 200)
	}
	roots, err := filepath.Glob(filepath.Join(base, "vrccollab-blobs-*"))
	if err != nil || len(roots) != 1 {
		t.Fatalf("temporary roots %v, err %v", roots, err)
	}
	ctx, cancel := context.WithTimeout(t.Context(), 3*time.Second)
	defer cancel()
	if err := r.handler.Shutdown(ctx); err != nil {
		t.Fatal(err)
	}
	if _, err := os.Stat(roots[0]); !os.IsNotExist(err) {
		t.Fatalf("temporary root remains: %v", err)
	}
}
