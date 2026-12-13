package orders

import (
	"sync"
	"sync/atomic"
)

// Router maps each user id to that user's open connections and offers an event to the connections of its owner only.
//
// It never writes to a socket and never waits for a connection: Route puts the event into each owner connection's own bounded FIFO
// under that connection's small lock and wakes its loop, so one stalled connection cannot hold up the consumer or any other user
// (docs/wp/E5.6.md D2, D3). The router's lock guards the map only.
type Router struct {
	buffer int

	mu     sync.RWMutex // guards subs, conns and closed; never held across anything that can block
	subs   map[string]map[*Subscription]struct{}
	conns  int
	closed bool

	routed, deduplicated, overflows atomic.Int64
}

// RouterStats are the router's counters since the start.
type RouterStats struct {
	Connections  int   // connections registered now
	Routed       int64 // events put into a connection's buffer
	Deduplicated int64 // events not sent to a connection because it already had that sequence or a later one
	Overflows    int64 // connections ended because their buffer was full
}

// NewRouter makes a router whose connections each hold at most buffer pending events.
func NewRouter(buffer int) *Router {
	if buffer < 1 {
		buffer = 1
	}
	return &Router{buffer: buffer, subs: map[string]map[*Subscription]struct{}{}}
}

// Register adds a connection of the user. The caller closes the subscription when the connection ends. After Close the subscription
// that comes back is already closed.
func (r *Router) Register(userID string) *Subscription {
	s := &Subscription{r: r, userID: userID, max: r.buffer, notify: make(chan struct{}, 1)}
	r.mu.Lock()
	defer r.mu.Unlock()
	if r.closed {
		s.closed = true
		return s
	}
	set := r.subs[userID]
	if set == nil {
		set = map[*Subscription]struct{}{}
		r.subs[userID] = set
	}
	set[s] = struct{}{}
	r.conns++
	return s
}

// Route offers the event to every connection of ev.AccountID. Nobody else's connection is looked at.
func (r *Router) Route(ev Event) {
	r.mu.RLock()
	defer r.mu.RUnlock()
	if r.closed {
		return
	}
	for s := range r.subs[ev.AccountID] {
		switch s.offer(ev) {
		case delivered:
			r.routed.Add(1)
		case duplicate:
			r.deduplicated.Add(1)
		case overflow:
			r.overflows.Add(1)
		}
	}
}

// Close ends every registration: nothing is routed any more. Safe to call twice.
func (r *Router) Close() {
	r.mu.Lock()
	defer r.mu.Unlock()
	if r.closed {
		return
	}
	r.closed = true
	for _, set := range r.subs {
		for s := range set {
			s.markClosed()
		}
	}
	r.subs = map[string]map[*Subscription]struct{}{}
	r.conns = 0
}

// Stats reports the counters.
func (r *Router) Stats() RouterStats {
	r.mu.RLock()
	conns := r.conns
	r.mu.RUnlock()
	return RouterStats{Connections: conns, Routed: r.routed.Load(), Deduplicated: r.deduplicated.Load(), Overflows: r.overflows.Load()}
}

func (r *Router) remove(s *Subscription) {
	r.mu.Lock()
	defer r.mu.Unlock()
	if set := r.subs[s.userID]; set != nil {
		if _, ok := set[s]; ok {
			delete(set, s)
			r.conns--
			if len(set) == 0 {
				delete(r.subs, s.userID)
			}
		}
	}
}

type outcome int

const (
	ignored outcome = iota
	delivered
	duplicate
	overflow
)

// Subscription is one connection's FIFO of order events. The connection's loop is its only reader; the router is its only writer.
type Subscription struct {
	r      *Router
	userID string
	max    int
	notify chan struct{} // holds at most one wake-up

	mu         sync.Mutex // guards the fields below; held only to move a slice, never across a write to a socket
	q          []Event
	last       int64 // the highest sequence taken in: an event not above it is a redelivery
	overflowed bool
	closed     bool
}

// offer puts the event at the end of the FIFO. A sequence not above the last one taken in is a redelivery and is not taken again. A
// full FIFO ends the connection: the events are never conflated and never dropped while it stays open (D3, D5).
func (s *Subscription) offer(ev Event) outcome {
	s.mu.Lock()
	if s.closed || s.overflowed {
		s.mu.Unlock()
		return ignored
	}
	if ev.Sequence <= s.last {
		s.mu.Unlock()
		return duplicate
	}
	if len(s.q) >= s.max {
		s.overflowed = true
		s.q = nil // the connection is ending and the client reloads over REST
		s.mu.Unlock()
		s.wake()
		return overflow
	}
	s.q = append(s.q, ev)
	s.last = ev.Sequence
	s.mu.Unlock()
	s.wake()
	return delivered
}

// wake never blocks: a wake-up already waiting is enough.
func (s *Subscription) wake() {
	select {
	case s.notify <- struct{}{}:
	default:
	}
}

// Notify is signalled when events are pending (and keeps being signalled while any remain after Next) or the buffer overflowed.
func (s *Subscription) Notify() <-chan struct{} { return s.notify }

// Next takes the oldest pending event. It reports false when nothing is pending, the connection is closed or its buffer overflowed.
func (s *Subscription) Next() (Event, bool) {
	s.mu.Lock()
	if s.closed || s.overflowed || len(s.q) == 0 {
		s.mu.Unlock()
		return Event{}, false
	}
	ev := s.q[0]
	s.q[0] = Event{}
	s.q = s.q[1:]
	more := len(s.q) > 0
	s.mu.Unlock()
	if more {
		s.wake()
	}
	return ev, true
}

// Overflowed says the buffer filled up: the connection must be ended with the slow-consumer error.
func (s *Subscription) Overflowed() bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.overflowed
}

// Close removes the connection from the router. Safe to call twice.
func (s *Subscription) Close() {
	s.mu.Lock()
	was := s.closed
	s.closed = true
	s.q = nil
	s.mu.Unlock()
	if !was {
		s.r.remove(s)
	}
}

// markClosed is Close for the router's own shutdown, which already holds the router's lock.
func (s *Subscription) markClosed() {
	s.mu.Lock()
	s.closed = true
	s.q = nil
	s.mu.Unlock()
}
