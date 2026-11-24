// Package hub routes ticks to the connections subscribed to their symbol (docs/wp/E5.3.md). It knows nothing about HTTP or Kafka.
//
// Publish never blocks and never writes to a socket: for each subscriber it does a non-blocking send to that client's own bounded queue.
// A burst can fill a queue for a moment: the tick that does not fit is dropped (the next one carries the newer price; conflation, E5.4,
// makes this the rule). Only a queue that stays full for DefaultGrace, which means the client has stopped reading, disconnects the
// client as slow, and the others are never affected. The routing table is copy-on-write, so Publish holds the lock only to read a slice
// and never while it sends.
package hub

import (
	"sync"
	"sync/atomic"
	"time"
)

const (
	// DefaultQueue is how many ticks one client may have waiting.
	DefaultQueue = 256
	// DefaultGrace is how long a queue may stay full, continuously, before its client counts as slow and is disconnected.
	DefaultGrace = 2 * time.Second
	// SeqWindow is how far behind its newest tick a tick of the same symbol may be and still count as a redelivery to drop. A tick further
	// back (or from another dataset) means the replay started again: it is accepted and the guard starts over, so that a long-lived
	// connection is not silenced for up to an hour by a restart.
	SeqWindow = 1000
)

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
	now      func() time.Time
	grace    time.Duration
	clients  atomic.Int64
	slow     atomic.Int64
	dropped  atomic.Int64
}

// New makes an empty hub with the real clock and the default grace.
func New() *Hub { return NewWith(time.Now, DefaultGrace) }

// NewWith makes a hub with an injected clock and grace (tests).
func NewWith(now func() time.Time, grace time.Duration) *Hub {
	return &Hub{bySymbol: map[string][]*Client{}, now: now, grace: grace}
}

type seen struct {
	seq     int64
	dataset string
}

// Client is one connection's view of the hub.
type Client struct {
	hub     *Hub
	symbols []string
	queue   chan Tick
	slow    chan struct{}

	mu        sync.Mutex // guards the fields below; never held across anything that can block
	last      map[string]seen
	fullSince time.Time
	closed    bool
	slowSet   bool
}

// Subscribe registers a client for the symbols with a queue of the given size (DefaultQueue when zero or less).
func (h *Hub) Subscribe(symbols []string, queue int) *Client {
	if queue <= 0 {
		queue = DefaultQueue
	}
	c := &Client{hub: h, symbols: append([]string(nil), symbols...), queue: make(chan Tick, queue), slow: make(chan struct{}), last: map[string]seen{}}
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

// Events is the client's queue. It is never closed: a client stops reading when it is Closed, when Slow closes, or when its own context ends.
func (c *Client) Events() <-chan Tick { return c.queue }

// Slow is closed when the hub disconnected the client because its queue stayed full.
func (c *Client) Slow() <-chan struct{} { return c.slow }

// Close unsubscribes the client. Safe to call more than once and from any goroutine.
func (c *Client) Close() {
	c.mu.Lock()
	if c.closed {
		c.mu.Unlock()
		return
	}
	c.closed = true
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

// offer hands one tick to the client without ever blocking. It returns false when the client has been full for longer than the grace
// and must be dropped.
func (c *Client) offer(t Tick, now time.Time, grace time.Duration) (keep bool, dropped bool) {
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.closed || c.slowSet {
		return true, false // already leaving
	}
	if prev, ok := c.last[t.Symbol]; ok && prev.dataset == t.Dataset && t.Seq <= prev.seq && prev.seq-t.Seq < SeqWindow {
		return true, false // a late or repeated tick: the client has seen this or a newer one
	}
	select {
	case c.queue <- t:
		c.last[t.Symbol] = seen{seq: t.Seq, dataset: t.Dataset} // a restart (another dataset, or far back) starts the guard over
		c.fullSince = time.Time{}
		return true, false
	default:
		// full: this tick is dropped, the next carries a newer price; only a queue that never gets room for the whole grace is a dead client
		if c.fullSince.IsZero() {
			c.fullSince = now
		}
		if now.Sub(c.fullSince) >= grace {
			c.slowSet = true
			close(c.slow)
			return false, true
		}
		return true, true
	}
}

// Publish delivers the tick to every client subscribed to its symbol. It never blocks: a tick that does not fit a full queue is dropped
// for that client, a client whose queue stays full is disconnected as slow, and everybody else gets the tick.
func (h *Hub) Publish(t Tick) {
	h.mu.RLock()
	subscribers := h.bySymbol[t.Symbol] // a snapshot: the slice is never edited in place
	h.mu.RUnlock()
	now := h.now()
	var slow []*Client
	for _, c := range subscribers {
		keep, dropped := c.offer(t, now, h.grace)
		if dropped {
			h.dropped.Add(1)
		}
		if !keep {
			slow = append(slow, c)
		}
	}
	for _, c := range slow {
		h.slow.Add(1)
		c.Close()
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

// SlowDisconnects is how many clients were dropped for a queue that stayed full, since the start.
func (h *Hub) SlowDisconnects() int64 { return h.slow.Load() }

// DroppedTicks is how many ticks did not fit a full queue, since the start.
func (h *Hub) DroppedTicks() int64 { return h.dropped.Load() }
