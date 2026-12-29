package room

import (
	"sync"
	"testing"

	p "github.com/vrcnoobb/vrccollab/server/internal/protocol"
)

func TestHistoryConcurrentAppendAndReplay(t *testing.T) {
	const workers, writes = 8, 100
	h := history{capacity: workers * writes}
	var wg sync.WaitGroup
	for range workers {
		wg.Go(func() {
			for range writes {
				e := h.append(p.Envelope{Type: p.GoDestroy})
				ops, gap := h.since(e.Seq - 1)
				if gap || len(ops) == 0 || ops[0] != e {
					t.Errorf("missing operation %d", e.Seq)
					return
				}
			}
		})
	}
	wg.Wait()
	ops, gap := h.since(0)
	if gap || len(ops) != workers*writes {
		t.Fatalf("got %d operations, gap = %t", len(ops), gap)
	}
	for i, e := range ops {
		if e.Seq != int64(i+1) {
			t.Fatalf("operation %d has seq %d", i, e.Seq)
		}
	}
}

func TestSlowReaderAborted(t *testing.T) {
	m := New(DefaultConfig())
	defer m.Close()
	slow := m.Open()
	defer slow.Disconnect()
	ping := []byte(`{"v":1,"type":"ping","payload":"{\"clientTime\":42}"}`)
	for i := 0; i <= cap(slow.Outgoing()); i++ {
		slow.Handle(ping)
	}
	select {
	case <-slow.Abort():
	default:
		t.Fatal("overflow did not abort stalled session")
	}
	other := m.Open()
	defer other.Disconnect()
	other.Handle(ping)
	select {
	case batch := <-other.Outgoing():
		if len(batch) != 1 || batch[0].Type != p.Pong {
			t.Fatal(batch)
		}
	default:
		t.Fatal("other session was blocked")
	}
}
