package room

import (
	"sync"

	"github.com/vrcnoobb/vrccollab/server/internal/protocol"
)

// history assigns sequence numbers and stores the most recent mutations.
// Grow on demand so idle rooms don't allocate a full ring.
type history struct {
	mu       sync.Mutex
	capacity int
	current  int64
	ops      []protocol.Envelope
}

func (h *history) append(e protocol.Envelope) protocol.Envelope {
	h.mu.Lock()
	defer h.mu.Unlock()
	h.current++
	e.Seq = h.current
	if len(h.ops) < h.capacity {
		h.ops = append(h.ops, e)
	} else {
		h.ops[(e.Seq-1)%int64(h.capacity)] = e
	}
	return e
}

func (h *history) sequence() int64 {
	h.mu.Lock()
	defer h.mu.Unlock()
	return h.current
}

// since returns a stable, ordered copy. The sequence immediately before the
// oldest retained operation can still be resumed without a snapshot.
func (h *history) since(last int64) (ops []protocol.Envelope, needSnapshot bool) {
	h.mu.Lock()
	defer h.mu.Unlock()
	if last < h.current-int64(len(h.ops)) {
		return nil, true
	}
	ops = make([]protocol.Envelope, 0, h.current-last)
	for i := last; i < h.current; i++ {
		ops = append(ops, h.ops[i%int64(h.capacity)])
	}
	return ops, false
}
