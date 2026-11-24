// Package hub routes ticks to the connections subscribed to their symbol (docs/wp/E5.3.md). It knows nothing about HTTP or Kafka.
//
// Publish never blocks and never writes to a socket: for each subscriber it does a non-blocking send to that client's own bounded queue.
// A client whose queue is full is disconnected as slow (its Slow channel closes) and the others are not affected. The routing table is
// copy-on-write, so Publish holds the lock only to read a slice and never while it sends.
package hub

import (
	"sync"
	"sync/atomic"
)

// DefaultQueue is how many ticks one client may have waiting before it counts as slow.
const DefaultQueue = 256

// Tick is the part of a Tick event the stream sends: the symbol, the price as the 8-decimal string it came as, and the ordering fields.
type Tick struct {
	Symbol string
	Price  string
	TsUs   int64
	Seq    int64
}

// Hub is the routing table.
type Hub struct {
	mu       sync.RWMutex
	bySymbol map[string][]*Client // every slice is replaced, never edited in place
	clients  atomic.Int64
	slow     atomic.Int64
}

// New makes an empty hub.
func New() *Hub { return &Hub{bySymbol: map[string][]*Client{}} }

// Client is one connection's view of the hub.
type Client struct {
	hub     *Hub
	symbols []string
	queue   chan Tick
	slow    chan struct{}

	mu      sync.Mutex // guards lastSeq and closed; never held across anything that can block
	lastSeq map[string]int64
	closed  bool
	slowSet bool
}

// Subscribe registers a client for the symbols with a queue of the given size (DefaultQueue when zero or less).
func (h *Hub) Subscribe(symbols []string, queue int) *Client {
	if queue <= 0 {
		queue = DefaultQueue
	}
	c := &Client{hub: h, symbols: append([]string(nil), symbols...), queue: make(chan Tick, queue), slow: make(chan struct{}), lastSeq: map[string]int64{}}
	h.mu.Lock()
	for _, s := range c.symbols {
		next := make([]*Client, len(h.bySymbol[s]), len(h.bySymbol[s])+1)
		copy(next, h.bySymbol[s])
		h.bySymbol[s] = append(next, c)
	}
	h.mu.Unlock()
	h.clients.Add(1)
	return c
}

// Events is the client's queue. It is never closed: a client stops reading when it is Closed, when Slow closes, or when its own context ends.
func (c *Client) Events() <-chan Tick { return c.queue }

// Slow is closed when the hub disconnected the client because its queue was full.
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
	h.mu.Unlock()
	h.clients.Add(-1)
}

// offer hands one tick to the client without ever blocking. It returns false when the client is slow and must be dropped.
func (c *Client) offer(t Tick) (keep bool) {
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.closed || c.slowSet {
		return true // already leaving: nothing to do, and nothing to drop again
	}
	if t.Seq <= c.lastSeq[t.Symbol] {
		return true // a late or repeated tick: the client has seen this or a newer one
	}
	select {
	case c.queue <- t:
		c.lastSeq[t.Symbol] = t.Seq
		return true
	default:
		c.slowSet = true
		close(c.slow)
		return false
	}
}

// Publish delivers the tick to every client subscribed to its symbol. It never blocks: a client with a full queue is disconnected as
// slow and removed, and everybody else gets the tick.
func (h *Hub) Publish(t Tick) {
	h.mu.RLock()
	subscribers := h.bySymbol[t.Symbol] // a snapshot: the slice is never edited in place
	h.mu.RUnlock()
	var slow []*Client
	for _, c := range subscribers {
		if !c.offer(t) {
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

// SlowDisconnects is how many clients were dropped for a full queue since the start.
func (h *Hub) SlowDisconnects() int64 { return h.slow.Load() }
