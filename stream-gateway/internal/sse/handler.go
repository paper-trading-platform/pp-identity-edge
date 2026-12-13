// Package sse is the `GET /stream` endpoint (contracts/openapi/stream.yaml, docs/wp/E5.1.md): the handshake with its checks in a fixed
// order, then a server-sent-events stream with a heartbeat and a hard end after one hour.
package sse

import (
	"context"
	"crypto/rand"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"log/slog"
	"net/http"
	"os"
	"sync"
	"time"

	"github.com/prometheus/client_golang/prometheus"

	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/hub"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/limits"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/metrics"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/orders"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/platform/clock"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/platform/problem"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/ticket"
)

const (
	// DefaultHeartbeat is how often a heartbeat event is sent (the contract: every 20 seconds).
	DefaultHeartbeat = 20 * time.Second
	// DefaultMaxSession is how long a connection lives (the contract: one hour); the client then gets a new ticket and reconnects.
	DefaultMaxSession = time.Hour
	// takeTimeout bounds the one call to the ticket store.
	takeTimeout = 3 * time.Second
	// DefaultWriteTimeout bounds every write to a client: a client that stops reading cannot hold its goroutine and socket for ever
	// (E5.4: the slow-consumer rule).
	DefaultWriteTimeout = 5 * time.Second
	// PriceFlushInterval is how often a connection sends its newest price of each symbol (E5.4: at most 4 a second per symbol).
	PriceFlushInterval = 250 * time.Millisecond
)

// Prices is where a connection gets its price events from (the hub, in the service; a fake in tests).
type Prices interface {
	Subscribe(symbols []string) Subscription
	// NoteSlow counts a connection dropped because its socket stopped taking data (also one that has no prices).
	NoteSlow()
}

// Subscription is one connection's view of Prices: Take returns the newest pending tick of each symbol (conflation, E5.4), and Close
// is the way out.
type Subscription interface {
	Take() []hub.Tick
	Close()
}

type hubPrices struct{ h *hub.Hub }

func (p hubPrices) Subscribe(symbols []string) Subscription { return p.h.Subscribe(symbols) }
func (p hubPrices) NoteSlow()                               { p.h.NoteSlow() }

// FromHub makes the Prices of a hub.
func FromHub(h *hub.Hub) Prices { return hubPrices{h} }

// Orders is where a connection registers for its owner's order events (the router, in the service; a fake in tests).
type Orders interface {
	// Register is called before the first byte of a stream is written; the connection closes the subscription when it ends.
	Register(userID string) OrderSubscription
}

// OrderSubscription is one connection's FIFO of order events. Notify wakes the connection's loop when events are pending (it keeps
// waking while any remain), Next takes the oldest, and Overflowed says the buffer filled up and the connection must be ended.
type OrderSubscription interface {
	Notify() <-chan struct{}
	Next() (orders.Event, bool)
	Overflowed() bool
	Close()
}

type routerOrders struct{ r *orders.Router }

func (o routerOrders) Register(userID string) OrderSubscription { return o.r.Register(userID) }

// FromRouter makes the Orders of a router.
func FromRouter(r *orders.Router) Orders { return routerOrders{r} }

// Options are the handler's dependencies and settings.
type Options struct {
	// AllowedOrigin is the one origin that may open a stream, compared as a whole string.
	AllowedOrigin string
	Tickets       ticket.Store
	Clock         clock.Clock
	Log           *slog.Logger
	// Limits counts the connections of each user (E5.2). Nil means no limit on connections.
	Limits *limits.Registry
	// Prices routes prices to the connection (E5.3). Nil means the stream carries heartbeats only.
	Prices Prices
	// Orders delivers the owner's order events (E5.6). Nil means the stream carries no order events.
	Orders Orders
	// Metrics counts the connections, refusals, events sent and slow-consumer ends (E13.2a). Nil means nobody scrapes them.
	Metrics *metrics.Metrics
	// FlushInterval is how often the newest prices are sent (PriceFlushInterval when zero).
	FlushInterval time.Duration
	// WriteTimeout bounds every write; a client that does not take data within it is dropped (DefaultWriteTimeout when zero).
	WriteTimeout time.Duration
	// OnOpen is called when a stream opens, with the user id of its ticket and the symbols it asked for (the hook of the layers above).
	OnOpen     func(userID string, symbols []string)
	Heartbeat  time.Duration // zero means DefaultHeartbeat
	MaxSession time.Duration // zero means DefaultMaxSession
}

// Handler serves GET /stream.
type Handler struct {
	allowedOrigin string
	tickets       ticket.Store
	clk           clock.Clock
	log           *slog.Logger
	limits        *limits.Registry
	prices        Prices
	orders        Orders
	flushEvery    time.Duration
	writeTimeout  time.Duration
	onOpen        func(userID string, symbols []string)
	heartbeat     time.Duration
	maxSession    time.Duration
	m             *metrics.Metrics
	sentPrice     prometheus.Counter // the two hot counters, resolved once (no label lookup per event)
	sentOrder     prometheus.Counter
	done          chan struct{}
	closeOnce     sync.Once
}

// New makes the handler.
func New(o Options) *Handler {
	h := &Handler{allowedOrigin: o.AllowedOrigin, tickets: o.Tickets, clk: o.Clock, log: o.Log, limits: o.Limits, prices: o.Prices, orders: o.Orders, flushEvery: o.FlushInterval, writeTimeout: o.WriteTimeout, onOpen: o.OnOpen, heartbeat: o.Heartbeat, maxSession: o.MaxSession, m: o.Metrics, done: make(chan struct{})}
	if h.m == nil {
		h.m = metrics.Discard()
	}
	h.sentPrice = h.m.EventsSent.WithLabelValues("price")
	h.sentOrder = h.m.EventsSent.WithLabelValues("order")
	if h.clk == nil {
		h.clk = clock.Real{}
	}
	if h.log == nil {
		h.log = slog.New(slog.DiscardHandler)
	}
	if h.flushEvery <= 0 {
		h.flushEvery = PriceFlushInterval
	}
	if h.writeTimeout <= 0 {
		h.writeTimeout = DefaultWriteTimeout
	}
	if h.heartbeat <= 0 {
		h.heartbeat = DefaultHeartbeat
	}
	if h.maxSession <= 0 {
		h.maxSession = DefaultMaxSession
	}
	return h
}

// conn is one accepted connection: who it belongs to (the user id of its ticket, and nothing a client sends) and what it asked for.
type conn struct {
	userID  string
	symbols []string
}

// Close ends every open stream with a stream-error event (the server is stopping) and makes new streams end at once. Safe to call twice.
func (h *Handler) Close() { h.closeOnce.Do(func() { close(h.done) }) }

// canFlush says whether the writer (or one it wraps) can flush: a stream cannot work without it, and the ticket must not be burned for one.
func canFlush(w http.ResponseWriter) bool {
	for {
		if _, ok := w.(http.Flusher); ok {
			return true
		}
		u, ok := w.(interface{ Unwrap() http.ResponseWriter })
		if !ok {
			return false
		}
		w = u.Unwrap()
	}
}

// ServeHTTP runs the handshake in this order, and each step refuses before the next one happens:
//  1. the Origin, before anything else is read, so a refused request cannot use up a ticket;
//  2. the parameters (a malformed ticket never reaches the store);
//  3. the ticket, taken once with GETDEL; a store that cannot answer is a refusal, never a stream.
func (h *Handler) ServeHTTP(w http.ResponseWriter, r *http.Request) {
	reqID := newRequestID()
	log := h.log.With("req", reqID) // never the URL: its query holds the ticket

	if r.Method != http.MethodGet && r.Method != http.MethodOptions {
		w.Header().Set("Allow", "GET, OPTIONS")
		w.WriteHeader(http.StatusMethodNotAllowed)
		return
	}
	if !h.originAllowed(r) {
		log.Info("refused", "outcome", "forbidden-origin")
		h.m.Rejected.WithLabelValues("origin").Inc()
		problem.Write(w, problem.ForbiddenOrigin)
		return
	}
	h.setCORS(w)
	if r.Method == http.MethodOptions {
		w.Header().Set("Access-Control-Allow-Methods", "GET")
		w.Header().Set("Access-Control-Max-Age", "600")
		w.WriteHeader(http.StatusNoContent)
		return
	}

	p, err := parseParams(r.URL.RawQuery)
	switch {
	case errors.Is(err, errTicket):
		log.Info("refused", "outcome", "ticket-invalid")
		h.m.Rejected.WithLabelValues("ticket").Inc()
		problem.Write(w, problem.TicketInvalid)
		return
	case err != nil:
		log.Info("refused", "outcome", "validation")
		h.m.Rejected.WithLabelValues("validation").Inc()
		problem.Write(w, problem.Validation)
		return
	}

	if len(p.Symbols) > limits.MaxSymbols {
		// before the ticket is taken: the user keeps their ticket and can try again with fewer symbols
		log.Info("refused", "outcome", "too-many-symbols")
		h.m.Rejected.WithLabelValues("symbols").Inc()
		problem.Write(w, problem.TooManySymbols)
		return
	}

	if !canFlush(w) {
		log.Error("refused", "outcome", "no-flush") // before the ticket is taken
		h.m.Rejected.WithLabelValues("internal").Inc()
		problem.Write(w, problem.Internal)
		return
	}

	ctx, cancel := context.WithTimeout(r.Context(), takeTimeout)
	userID, err := h.tickets.Take(ctx, p.Ticket)
	cancel()
	switch {
	case errors.Is(err, ticket.ErrNotFound):
		log.Info("refused", "outcome", "ticket-invalid")
		h.m.Rejected.WithLabelValues("ticket").Inc()
		problem.Write(w, problem.TicketInvalid)
		return
	case err != nil:
		log.Error("refused", "outcome", "store-error") // fail closed: no ticket, no stream
		h.m.Rejected.WithLabelValues("store").Inc()
		problem.Write(w, problem.Internal)
		return
	}

	if h.limits != nil {
		release, ok := h.limits.Acquire(userID)
		if !ok {
			log.Info("refused", "outcome", "too-many-connections")
			h.m.Rejected.WithLabelValues("limit").Inc()
			w.Header().Set("Retry-After", "5")
			problem.Write(w, problem.TooManyConnections)
			return
		}
		defer release() // however the stream ends: the client left, the session expired, the server stops, a panic
	}

	h.stream(w, r, log, conn{userID: userID, symbols: p.Symbols})
}

// originAllowed is true only for exactly one Origin header equal to the allowed origin. A missing header, `null`, another case or a
// trailing slash are all refused.
func (h *Handler) originAllowed(r *http.Request) bool {
	values := r.Header.Values("Origin")
	return h.allowedOrigin != "" && len(values) == 1 && values[0] == h.allowedOrigin
}

func (h *Handler) setCORS(w http.ResponseWriter) {
	hd := w.Header()
	hd.Set("Access-Control-Allow-Origin", h.allowedOrigin)
	hd.Add("Vary", "Origin")
}

// stream sends the event stream until the client leaves or the session ends. The timers are registered before the status line is
// written, so a client that has seen the headers knows they exist (the tests rely on it).
func (h *Handler) stream(w http.ResponseWriter, r *http.Request, log *slog.Logger, c conn) {
	rc := http.NewResponseController(w)
	beats, stopBeats := h.clk.NewTicker(h.heartbeat)
	defer stopBeats()
	end, stopEnd := h.clk.After(h.maxSession)
	defer stopEnd()

	// order events: registered before the first byte is written, so that nothing the client does once it sees the stream open (and
	// nothing published meanwhile) can be missed; and closed by the defer that ends this connection, whatever ends it
	var orderSub OrderSubscription
	var orderWake <-chan struct{} // nil without orders: blocks for ever in the select
	if h.orders != nil {
		orderSub = h.orders.Register(c.userID)
		defer orderSub.Close()
		orderWake = orderSub.Notify()
	}
	// the connection counts: the gauge goes back down in this defer, whatever ends the stream (E13.2a)
	h.m.Connections.Inc()
	h.m.ConnectionsOpened.Inc()
	defer h.m.Connections.Dec()

	hd := w.Header()
	hd.Set("Content-Type", "text/event-stream")
	hd.Set("Cache-Control", "no-store")
	hd.Set("X-Accel-Buffering", "no")
	hd.Set("X-Content-Type-Options", "nosniff")
	w.WriteHeader(http.StatusOK)
	// a comment first, so that a proxy or the browser sees the stream open at once
	_ = rc.SetWriteDeadline(time.Now().Add(h.writeTimeout))
	if _, err := fmt.Fprint(w, ": connected\n\n"); err != nil || rc.Flush() != nil {
		return
	}
	if h.onOpen != nil {
		h.onOpen(c.userID, c.symbols)
	}
	log.Info("stream opened")
	defer log.Info("stream closed")

	// prices: this connection's own slots in the hub (the newest tick per symbol), flushed on the connection's own ticker. A nil channel
	// blocks for ever in the select, which is what "no prices" needs, and no ticker is made for a connection without symbols.
	var flush <-chan time.Time
	var sub Subscription
	if h.prices != nil && len(c.symbols) > 0 {
		var stopFlush func()
		flush, stopFlush = h.clk.NewTicker(h.flushEvery)
		defer stopFlush()
		sub = h.prices.Subscribe(c.symbols)
		defer sub.Close()
	}
	// a write that failed on its deadline means the client stopped reading: count it, log the outcome, and end only this connection
	dropped := func(channel string, err error) {
		if errors.Is(err, os.ErrDeadlineExceeded) {
			if h.prices != nil {
				h.prices.NoteSlow()
			}
			h.m.SlowDisconnects.WithLabelValues(channel).Inc()
			log.Info("dropped", "outcome", "slow-consumer")
		}
	}

	for {
		select {
		case <-r.Context().Done():
			return
		case <-beats:
			if err := h.writeEvent(w, rc, "heartbeat", fmt.Sprintf(`{"serverTime":%q}`, h.clk.Now().UTC().Format("2006-01-02T15:04:05Z"))); err != nil {
				dropped("price", err) // a heartbeat counts on the price channel, where the hub's own slow count is
				return
			}
		case <-orderWake:
			// one event per turn of the loop, so that heartbeats and prices are never starved by a backlog
			if orderSub.Overflowed() {
				if h.prices != nil {
					h.prices.NoteSlow()
				}
				h.m.SlowDisconnects.WithLabelValues("order").Inc()
				log.Info("dropped", "outcome", "order-overflow")
				_ = h.writeEvent(w, rc, "stream-error", `{"code":"slow-consumer","message":"Order events backed up. Reconnect and reload your orders."}`)
				return
			}
			if ev, ok := orderSub.Next(); ok {
				if err := h.writeOrder(w, rc, ev); err != nil {
					dropped("order", err)
					return
				}
				h.sentOrder.Inc()
			}
		case <-flush:
			for _, t := range sub.Take() {
				if err := h.writeEvent(w, rc, "price", priceJSON(t)); err != nil {
					dropped("price", err)
					return
				}
				h.sentPrice.Inc()
			}
		case <-h.done:
			_ = h.writeEvent(w, rc, "stream-error", `{"code":"session-expired","message":"The server is restarting. Get a new ticket and reconnect."}`)
			return
		case <-end:
			_ = h.writeEvent(w, rc, "stream-error", `{"code":"session-expired","message":"The session ended after one hour. Get a new ticket and reconnect."}`)
			return
		}
	}
}

// priceJSON is the `price` event's data: the symbol, the price as the 8-decimal string it came as, and the ordering fields.
func priceJSON(t hub.Tick) string {
	b, _ := json.Marshal(struct {
		Symbol string `json:"symbol"`
		Price  string `json:"price"`
		TsUs   int64  `json:"tsUs"`
		Seq    int64  `json:"seq"`
	}{t.Symbol, t.Price, t.TsUs, t.Seq})
	return string(b)
}

// writeEvent writes one event and flushes it. An error means the client is gone.
func (h *Handler) writeEvent(w http.ResponseWriter, rc *http.ResponseController, name, data string) error {
	return h.writeFrame(w, rc, fmt.Sprintf("event: %s\ndata: %s\n\n", name, data))
}

// writeOrder writes one `order` event: the id is the sequence (for Last-Event-ID, E16.2), and the payload is the producer's own bytes
// (the type is one of four fixed names, so it needs no escaping, and the payload holds no line break: orders.Decode took them out).
func (h *Handler) writeOrder(w http.ResponseWriter, rc *http.ResponseController, ev orders.Event) error {
	return h.writeFrame(w, rc, fmt.Sprintf("event: order\nid: %d\ndata: {\"sequence\":%d,\"type\":\"%s\",\"payload\":%s}\n\n", ev.Sequence, ev.Sequence, ev.Type, ev.Payload))
}

func (h *Handler) writeFrame(w http.ResponseWriter, rc *http.ResponseController, frame string) error {
	_ = rc.SetWriteDeadline(time.Now().Add(h.writeTimeout)) // a writer without deadlines (a test recorder) answers ErrNotSupported: ignored
	if _, err := fmt.Fprint(w, frame); err != nil {
		return err
	}
	return rc.Flush()
}

func newRequestID() string {
	b := make([]byte, 6)
	_, _ = rand.Read(b)
	return hex.EncodeToString(b)
}
