// Package ws exposes the relay over HTTP and WebSocket.
package ws

import (
	"context"
	"encoding/json"
	"errors"
	"log/slog"
	"net/http"
	"sync"
	"time"

	"github.com/gorilla/websocket"
	"github.com/vrcnoobb/vrccollab/server/internal/blob"
	"github.com/vrcnoobb/vrccollab/server/internal/room"
)

const (
	maxMessageSize = 16 << 20
	pongWait       = 60 * time.Second
	pingPeriod     = 25 * time.Second
	writeWait      = 10 * time.Second
)

type Handler struct {
	mux      *http.ServeMux
	rooms    *room.Manager
	blobs    *blob.Store
	upgrader websocket.Upgrader
	mu       sync.Mutex
	active   sync.WaitGroup
}

func New(cfg room.Config) *Handler {
	h, err := NewWithBlobs(cfg, blob.DefaultConfig())
	if err != nil {
		panic(err)
	}
	return h
}

func NewWithBlobs(cfg room.Config, storage blob.Config) (*Handler, error) {
	if !cfg.Valid() {
		return nil, errors.New("invalid relay configuration")
	}
	store, err := blob.New(storage)
	if err != nil {
		return nil, err
	}
	h := &Handler{
		blobs:    store,
		mux:      http.NewServeMux(),
		rooms:    room.NewWithBlobs(cfg, store),
		upgrader: websocket.Upgrader{HandshakeTimeout: 5 * time.Second},
	}
	h.mux.HandleFunc("GET /healthz", h.health)
	h.mux.HandleFunc("GET /ws", h.connect)
	// Go's GET pattern also matches HEAD.
	h.mux.HandleFunc("GET /rooms/{roomId}/blobs/{sha256...}", h.serveBlob)
	h.mux.HandleFunc("PUT /rooms/{roomId}/blobs/{sha256...}", h.serveBlob)
	return h, nil
}

func (h *Handler) ServeHTTP(w http.ResponseWriter, r *http.Request) {
	h.mux.ServeHTTP(w, r)
}

func (h *Handler) health(w http.ResponseWriter, _ *http.Request) {
	rooms, peers := h.rooms.Counts()
	w.Header().Set("Content-Type", "application/json")
	json.NewEncoder(w).Encode(struct {
		Status  string `json:"status"`
		Version string `json:"version"`
		Rooms   int    `json:"rooms"`
		Peers   int    `json:"peers"`
	}{"ok", "0.3.5", rooms, peers})
}

func (h *Handler) connect(w http.ResponseWriter, req *http.Request) {
	conn, err := h.upgrader.Upgrade(w, req, nil)
	if err != nil {
		return
	}

	h.mu.Lock()
	session := h.rooms.Open()
	if session == nil {
		h.mu.Unlock()
		conn.Close()
		return
	}
	h.active.Add(1)
	h.mu.Unlock()
	defer h.active.Done()

	done := make(chan struct{})
	go func() {
		defer close(done)
		defer conn.Close()
		if err := writePump(conn, session); err != nil {
			slog.Debug("WebSocket write ended", "error", err)
		}
	}()
	err = readPump(conn, session)
	session.Disconnect()
	conn.Close()
	<-done
	if err != nil && !websocket.IsCloseError(err, websocket.CloseNormalClosure, websocket.CloseGoingAway) {
		slog.Debug("WebSocket read ended", "error", err)
	}
}

// Shutdown also waits for upgraded connections, which http.Server.Shutdown
// does not track. Gate new registrations before waiting on active.
func (h *Handler) Shutdown(ctx context.Context) error {
	h.mu.Lock()
	h.rooms.Close()
	err := h.blobs.Close()
	h.mu.Unlock()
	done := make(chan struct{})
	go func() { h.active.Wait(); close(done) }()
	select {
	case <-done:
		return err
	case <-ctx.Done():
		return errors.Join(err, ctx.Err())
	}
}

func readPump(conn *websocket.Conn, s *room.Session) error {
	conn.SetReadLimit(maxMessageSize)
	refresh := func(string) error {
		return conn.SetReadDeadline(time.Now().Add(pongWait))
	}
	if err := refresh(""); err != nil {
		return err
	}
	conn.SetPongHandler(refresh)
	for {
		kind, data, err := conn.ReadMessage()
		if err != nil {
			return err
		}
		if kind != websocket.TextMessage {
			data = nil
		}
		s.Handle(data)
	}
}

func writePump(conn *websocket.Conn, s *room.Session) error {
	ticker := time.NewTicker(pingPeriod)
	defer ticker.Stop()
	ping := func() error {
		return conn.WriteControl(websocket.PingMessage, nil, time.Now().Add(writeWait))
	}
	for {
		select {
		case <-s.Abort():
			return nil
		case batch, ok := <-s.Outgoing():
			if !ok {
				return conn.WriteControl(websocket.CloseMessage,
					websocket.FormatCloseMessage(websocket.CloseNormalClosure, ""), time.Now().Add(writeWait))
			}
			// A large replay can span multiple keepalive intervals.
			for _, e := range batch {
				select {
				case <-s.Abort():
					return nil
				case <-ticker.C:
					if err := ping(); err != nil {
						return err
					}
				default:
				}
				if err := conn.SetWriteDeadline(time.Now().Add(writeWait)); err != nil {
					return err
				}
				if err := conn.WriteJSON(e); err != nil {
					return err
				}
			}
		case <-ticker.C:
			if err := ping(); err != nil {
				return err
			}
		}
	}
}
