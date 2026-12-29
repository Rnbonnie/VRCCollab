package blob

import (
	"crypto/sha256"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func hashOf(data string) string {
	return fmt.Sprintf("%x", sha256.Sum256([]byte(data)))
}

func testRoom(t *testing.T, maxBlob, maxRoom int64) *Room {
	t.Helper()
	s, err := New(Config{Dir: t.TempDir(), MaxBlobBytes: maxBlob, MaxRoomBytes: maxRoom})
	if err != nil {
		t.Fatal(err)
	}
	r := s.NewRoom()
	t.Cleanup(func() {
		if err := errors.Join(r.Close(), s.Close()); err != nil {
			t.Error(err)
		}
	})
	return r
}

func TestPutVerifiesAndDeduplicates(t *testing.T) {
	r := testRoom(t, 4, 6)
	put := func(hash, body string, want error) {
		t.Helper()
		n, err := r.Put(hash, strings.NewReader(body))
		if !errors.Is(err, want) || err == nil && n != int64(len(body)) {
			t.Fatalf("put %q = %d, %v, want %v", body, n, err, want)
		}
	}
	put("../invalid", "bad", ErrInvalidHash)
	put(hashOf("abcd"), "bad", ErrMismatch)
	put(hashOf("abcde"), "abcde", ErrTooLarge)
	put(hashOf("abcd"), "abcd", nil)
	put(hashOf("abcd"), "abcd", nil)
	put(hashOf("xyz"), "xyz", ErrTooLarge)
	put(hashOf("xy"), "xy", nil)
	put(hashOf("abcd"), "abcd", nil)
	put(hashOf("abcd"), "fake", ErrMismatch)
	put(hashOf(""), "", nil)
	files, err := os.ReadDir(r.dir)
	if err != nil || len(files) != 3 || r.used != 6 {
		t.Fatalf("files %v, bytes %d, err %v", files, r.used, err)
	}
	for _, data := range []string{"abcd", "xy", ""} {
		got, err := os.ReadFile(filepath.Join(r.dir, hashOf(data)))
		if err != nil || string(got) != data {
			t.Fatalf("stored %q, want %q, err %v", got, data, err)
		}
	}
}

// Stall just before EOF so another operation can run before commit.
func beginUpload(t *testing.T, r *Room, data string) (*io.PipeWriter, <-chan error) {
	t.Helper()
	reader, writer := io.Pipe()
	done := make(chan error, 1)
	go func() {
		defer reader.Close()
		_, err := r.Put(hashOf(data), reader)
		done <- err
	}()
	t.Cleanup(func() { writer.Close() })
	if _, err := io.WriteString(writer, data); err != nil {
		t.Fatal(err)
	}
	return writer, done
}

func TestConcurrentCommit(t *testing.T) {
	r := testRoom(t, 4, 4)
	duplicate, first := beginUpload(t, r, "same")
	other, second := beginUpload(t, r, "diff")
	if _, err := r.Open(hashOf("same")); !errors.Is(err, os.ErrNotExist) {
		t.Fatalf("unverified upload visible: %v", err)
	}
	if _, err := r.Put(hashOf("same"), strings.NewReader("same")); err != nil {
		t.Fatal(err)
	}
	duplicate.Close()
	other.Close()
	if err := <-first; err != nil {
		t.Fatal(err)
	}
	if err := <-second; !errors.Is(err, ErrTooLarge) {
		t.Fatalf("expected quota rejection, got %v", err)
	}
	if r.used != 4 {
		t.Fatalf("used = %d", r.used)
	}
}

func TestCloseDuringUpload(t *testing.T) {
	r := testRoom(t, 8, 8)
	w, done := beginUpload(t, r, "hello")
	if err := r.Close(); err != nil {
		t.Fatal(err)
	}
	w.Close()
	if err := <-done; !errors.Is(err, os.ErrNotExist) {
		t.Fatalf("late commit: %v", err)
	}
	if _, err := r.Put(hashOf("new"), strings.NewReader("new")); !errors.Is(err, os.ErrNotExist) {
		t.Fatalf("upload after close: %v", err)
	}
	if _, err := os.Stat(r.dir); !errors.Is(err, os.ErrNotExist) {
		t.Fatalf("room directory after close: %v", err)
	}
}

func TestInterruptedUpload(t *testing.T) {
	r := testRoom(t, 8, 8)
	w, done := beginUpload(t, r, "hello")
	w.CloseWithError(io.ErrUnexpectedEOF)
	if err := <-done; !errors.Is(err, io.ErrUnexpectedEOF) {
		t.Fatal(err)
	}
	if files, err := os.ReadDir(r.dir); err != nil || len(files) != 0 || r.used != 0 {
		t.Fatalf("files %v, bytes %d, err %v", files, r.used, err)
	}
}
