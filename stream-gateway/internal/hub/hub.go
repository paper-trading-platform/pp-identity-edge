// Package hub routes ticks to the connections subscribed to their symbol (docs/wp/E5.3.md, E5.4.md). It knows nothing about HTTP or Kafka.
//
// Conflation (E5.4): each client holds at most one pending tick per symbol it follows, the newest. Publish overwrites that slot and
// never blocks and never writes to a socket; the connection's writer takes the slots on its own 250 ms timer (Take). Memory per client
// is therefore bounded by its number of symbols (at most 20), and a client that stops reading cannot back anything up: the writer's
// write deadline (internal/sse) is what drops a stalled socket, and it reports it with NoteSlow. The routing table is copy-on-write, so
// Publish holds the lock only to read a slice and never while it works.
package hub

import (
	"sort"
	"sync"
	"sync/atomic"
)

// SeqWindow is how far behind its newest tick a tick of the same symbol may be and still count as a redelivery to drop. A tick further
// back (or from another dataset) means the replay started again: it is accepted and the guard starts over, so that a long-lived
// connection is not silenced for up to an hour by a restart.
const SeqWindow = 1000

// Tick is the part of a Tick event the stream sends: the symbol, the price as the 8-decimal string it came as, and the ordering fields.
// Dataset says which replay it belongs to (it is not sent to browsers).
type Tick struct {
	Symbol  string
	Price   string
	TsUs    int64
	Seq     int64
	Dataset string
}

// Hub is the routing table.
type Hub struct {
	mu       sync.RWMutex
	bySymbol map[string][]*Client // every slice is replaced, never edited in place
	clients  atomic.Int64
	slow     atomic.Int64
	dropped  atomic.Int64
}

// New makes an empty hub.
func New() *Hub { return &Hub{bySymbol: map[string][]*Client{}} }

type seen struct {
	seq     int64
	dataset string
}

// Client is one connection's view of the hub.
type Client struct {
	hub     *Hub
	symbols []string

	mu      sync.Mutex // guards the fields below; never held across anything that can block
	last    map[string]seen
	pending map[string]Tick
	closed  bool
}

// Subscribe registers a client for the symbols.
func (h *Hub) Subscribe(symbols []string) *Client {
	c := &Client{hub: h, symbols: append([]string(nil), symbols...), last: map[string]seen{}, pending: map[string]Tick{}}
	h.mu.Lock()
	for _, s := range c.symbols {
		next := make([]*Client, len(h.bySymbol[s]), len(h.bySymbol[s])+1)
		copy(next, h.bySymbol[s])
		h.bySymbol[s] = append(next, c)
	}
	h.clients.Add(1) // inside the lock: a Publish that sees the client has seen it counted
	h.mu.Unlock()
	return c
}

// Take returns the pending ticks, the newest of each symbol in symbol order, and empties the slots.
func (c *Client) Take() []Tick {
	c.mu.Lock()
	if len(c.pending) == 0 {
		c.mu.Unlock()
		return nil
	}
	out := make([]Tick, 0, len(c.pending))
	for s, t := range c.pending {
		out = append(out, t)
		delete(c.pending, s)
	}
	c.mu.Unlock()
	sort.Slice(out, func(i, j int) bool { return out[i].Symbol < out[j].Symbol })
	return out
}

// Pending is the number of ticks waiting (at most one per symbol).
func (c *Client) Pending() int {
	c.mu.Lock()
	defer c.mu.Unlock()
	return len(c.pending)
}

// Close unsubscribes the client. Safe to call more than once and from any goroutine.
func (c *Client) Close() {
	c.mu.Lock()
	if c.closed {
		c.mu.Unlock()
		return
	}
	c.closed = true
	c.pending = map[string]Tick{}
	c.mu.Unlock()
	c.hub.remove(c)
}

func (h *Hub) remove(c *Client) {
	h.mu.Lock()
	for _, s := range c.symbols {
		list := h.bySymbol[s]
		next := make([]*Client, 0, len(list))
		for _, other := range list {
			if other != c {
				next = append(next, other)
			}
		}
		if len(next) == 0 {
			delete(h.bySymbol, s) // a symbol nobody follows has no entry
		} else {
			h.bySymbol[s] = next
		}
	}
	h.clients.Add(-1)
	h.mu.Unlock()
}

// offer puts the tick in the client's slot for its symbol, replacing an older pending tick (that one is conflated away).
func (c *Client) offer(t Tick) (conflated bool) {
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.closed {
		return false
	}
	if prev, ok := c.last[t.Symbol]; ok && prev.dataset == t.Dataset && t.Seq <= prev.seq && prev.seq-t.Seq < SeqWindow {
		return false // a late or repeated tick: the client has seen this or a newer one
	}
	_, conflated = c.pending[t.Symbol]
	c.pending[t.Symbol] = t
	c.last[t.Symbol] = seen{seq: t.Seq, dataset: t.Dataset} // a restart (another dataset, or far back) starts the guard over
	return conflated
}

// Publish delivers the tick to every client subscribed to its symbol. It never blocks.
func (h *Hub) Publish(t Tick) {
	h.mu.RLock()
	subscribers := h.bySymbol[t.Symbol] // a snapshot: the slice is never edited in place
	h.mu.RUnlock()
	for _, c := range subscribers {
		if c.offer(t) {
			h.dropped.Add(1)
		}
	}
}

// Clients is the number of subscribed clients.
func (h *Hub) Clients() int { return int(h.clients.Load()) }

// Symbols is the number of symbols that have at least one subscriber.
func (h *Hub) Symbols() int {
	h.mu.RLock()
	defer h.mu.RUnlock()
	return len(h.bySymbol)
}

// NoteSlow records that a connection's writer gave up on its client because the socket stopped taking data (any connection, with
// or without prices).
func (h *Hub) NoteSlow() { h.slow.Add(1) }

// SlowDisconnects is how many clients were dropped because their socket stopped taking data, since the start.
func (h *Hub) SlowDisconnects() int64 { return h.slow.Load() }

// DroppedTicks is how many ticks were conflated away (replaced by a newer tick before the client took them), since the start.
func (h *Hub) DroppedTicks() int64 { return h.dropped.Load() }
