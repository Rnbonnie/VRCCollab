package main

import (
	"context"
	"errors"
	"flag"
	"log/slog"
	"math"
	"net/http"
	"os"
	"os/signal"
	"syscall"
	"time"

	"github.com/vrcnoobb/vrccollab/server/internal/blob"
	"github.com/vrcnoobb/vrccollab/server/internal/room"
	"github.com/vrcnoobb/vrccollab/server/internal/ws"
)

func main() {
	slog.SetDefault(slog.New(slog.NewJSONHandler(os.Stderr, nil)))
	cfg := room.DefaultConfig()
	addr := flag.String("addr", ":8765", "HTTP listen address")
	flag.DurationVar(&cfg.Grace, "grace", cfg.Grace, "disconnect grace period")
	flag.IntVar(&cfg.History, "history", cfg.History, "mutations retained per room")
	flag.IntVar(&cfg.MaxPeers, "max-peers", cfg.MaxPeers, "peer slots per room, including host")
	flag.IntVar(&cfg.MaxRooms, "max-rooms", cfg.MaxRooms, "maximum concurrent rooms")
	storage := blob.DefaultConfig()
	flag.StringVar(&storage.Dir, "blob-dir", "", "base directory for room blobs (default: temporary directory)")
	blobMB := flag.Int64("max-blob-mb", storage.MaxBlobBytes>>20, "maximum size of a blob in MiB")
	roomMB := flag.Int64("max-room-mb", storage.MaxRoomBytes>>20, "maximum total size of blobs per room in MiB")
	flag.Parse()
	if *blobMB <= 0 || *roomMB <= 0 || *blobMB > math.MaxInt64>>20 || *roomMB > math.MaxInt64>>20 {
		slog.Error("blob and room limits must be positive and fit in int64 bytes")
		os.Exit(2)
	}
	storage.MaxBlobBytes = *blobMB << 20
	storage.MaxRoomBytes = *roomMB << 20
	if !cfg.Valid() {
		slog.Error("grace must be nonnegative and all capacities must be positive")
		os.Exit(2)
	}
	if err := run(*addr, cfg, storage); err != nil {
		slog.Error("relay stopped", "error", err)
		os.Exit(1)
	}
}

func run(addr string, cfg room.Config, storage blob.Config) error {
	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()
	handler, err := ws.NewWithBlobs(cfg, storage)
	if err != nil {
		return err
	}
	server := &http.Server{Addr: addr, Handler: handler, ReadHeaderTimeout: 5 * time.Second, IdleTimeout: 60 * time.Second}
	result := make(chan error, 1)
	go func() { result <- server.ListenAndServe() }()
	slog.Info("relay starting", "addr", addr, "grace", cfg.Grace, "history", cfg.History,
		"max_peers", cfg.MaxPeers, "max_rooms", cfg.MaxRooms)
	var serveErr error
	select {
	case <-ctx.Done():
		stop()
	case serveErr = <-result:
		if errors.Is(serveErr, http.ErrServerClosed) {
			serveErr = nil
		}
	}
	slog.Info("relay shutting down")
	deadline, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()
	return errors.Join(serveErr, server.Shutdown(deadline), handler.Shutdown(deadline))
}
