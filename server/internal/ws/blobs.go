package ws

import (
	"encoding/json"
	"errors"
	"io"
	"log/slog"
	"net/http"
	"os"
	"strconv"

	"github.com/vrcnoobb/vrccollab/server/internal/blob"
)

func (h *Handler) serveBlob(w http.ResponseWriter, req *http.Request) {
	files, canEdit, exists, ok := h.rooms.PeerBlobs(req.PathValue("roomId"),
		req.Header.Get("X-Peer-Id"), req.Header.Get("X-Resume-Token"))
	if !exists {
		http.NotFound(w, req)
		return
	}
	if !ok {
		http.Error(w, "invalid peer credentials", http.StatusUnauthorized)
		return
	}
	hash := req.PathValue("sha256")
	if req.Method == http.MethodPut {
		if !canEdit {
			http.Error(w, "read-only viewer cannot upload blobs", http.StatusForbidden)
			return
		}
		size, err := files.Put(hash, req.Body)
		if err != nil {
			blobError(w, err)
			return
		}
		w.Header().Set("Content-Type", "application/json")
		json.NewEncoder(w).Encode(struct {
			SHA256 string `json:"sha256"`
			Size   int64  `json:"size"`
		}{hash, size})
		return
	}

	f, err := files.Open(hash)
	if err != nil {
		blobError(w, err)
		return
	}
	defer f.Close()
	info, err := f.Stat()
	if err != nil {
		blobError(w, err)
		return
	}
	w.Header().Set("Content-Type", "application/octet-stream")
	w.Header().Set("Content-Length", strconv.FormatInt(info.Size(), 10))
	if req.Method == http.MethodGet {
		if _, err := io.Copy(w, f); err != nil {
			slog.Debug("blob download ended", "error", err)
		}
	}
}

func blobError(w http.ResponseWriter, err error) {
	switch {
	case errors.Is(err, blob.ErrInvalidHash), errors.Is(err, blob.ErrMismatch):
		http.Error(w, err.Error(), http.StatusBadRequest)
	case errors.Is(err, blob.ErrTooLarge):
		http.Error(w, err.Error(), http.StatusRequestEntityTooLarge)
	case errors.Is(err, os.ErrNotExist):
		http.Error(w, "blob not found", http.StatusNotFound)
	default:
		slog.Error("blob storage failed", "error", err)
		http.Error(w, "blob storage failed", http.StatusInternalServerError)
	}
}
