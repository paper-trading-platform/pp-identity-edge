package sse_test

import (
	"context"
	"encoding/json"
	"fmt"
	"log/slog"
	"net/http"
	"net/http/httptest"
	"os"
	"strings"
	"testing"
	"time"

	"github.com/prometheus/client_golang/prometheus"

	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/hub"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/limits"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/metrics"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/orders"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/platform/clock"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/sse"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/ticket"
)

// metricsEnv is a handler with its own registry, the real hub and router, and a fake clock.
type metricsEnv struct {
	store  *fakeStore
	reg    *prometheus.Registry
	h      *sse.Handler
	hub    *hub.Hub
	router *orders.Router
	clk    *clock.Fake
}

func newMetricsEnv(t *testing.T, buffer int, tickets map[string]string) *metricsEnv {
	t.Helper()
	store := newStore()
	for k, v := range tickets {
		store.tickets[k] = v
	}
	e := &metricsEnv{
		store:  store,
		reg:    prometheus.NewRegistry(),
		hub:    hub.New(),
		router: orders.NewRouter(buffer),
		clk:    clock.NewFake(time.Date(2026, 1, 2, 14, 30, 0, 0, time.UTC)),
	}
	e.h = sse.New(sse.Options{
		AllowedOrigin: dashboard, Tickets: store, Clock: e.clk, Log: slog.New(slog.DiscardHandler),
		Limits: limits.NewRegistry(limits.MaxConnectionsPerUser), Prices: sse.FromHub(e.hub), Orders: sse.FromRouter(e.router),
		Metrics: metrics.New(e.reg, metrics.Sources{}),
	})
	t.Cleanup(e.router.Close)
	return e
}

// serveStream runs a stream request in a goroutine with the given writer. The cleanup ends the stream, lets a stalled writer through
// and waits for the handler to return.
func (e *metricsEnv) serveStream(t *testing.T, w http.ResponseWriter, query string) (context.CancelFunc, chan struct{}) {
	t.Helper()
	ctx, cancel := context.WithCancel(context.Background())
	req := httptest.NewRequestWithContext(ctx, http.MethodGet, "/stream"+query, nil)
	req.Header.Set("Origin", dashboard)
	done := make(chan struct{})
	go func() {
		defer close(done)
		e.h.ServeHTTP(w, req)
	}()
	t.Cleanup(func() {
		cancel()
		if fw, ok := w.(*fakeWriter); ok {
			fw.release()
		}
		awaitDone(t, done)
	})
	return cancel, done
}

func awaitDone(t *testing.T, done chan struct{}) {
	t.Helper()
	select {
	case <-done:
	case <-time.After(5 * time.Second):
		t.Fatal("the handler did not return")
	}
}

// metricValue reads the series of name whose labels are exactly labels (nil for an unlabelled one).
func metricValue(reg *prometheus.Registry, name string, labels map[string]string) (float64, bool) {
	mfs, err := reg.Gather()
	if err != nil {
		return 0, false
	}
	for _, mf := range mfs {
		if mf.GetName() != name {
			continue
		}
		for _, m := range mf.GetMetric() {
			got := map[string]string{}
			for _, l := range m.GetLabel() {
				got[l.GetName()] = l.GetValue()
			}
			if sameLabels(got, labels) {
				return m.GetCounter().GetValue() + m.GetGauge().GetValue(), true
			}
		}
	}
	return 0, false
}

func sameLabels(got, want map[string]string) bool {
	if len(got) != len(want) {
		return false
	}
	for k, v := range want {
		if g, ok := got[k]; !ok || g != v {
			return false
		}
	}
	return true
}

func expectMetric(t *testing.T, reg *prometheus.Registry, name string, labels map[string]string, want float64) {
	t.Helper()
	got, ok := metricValue(reg, name, labels)
	if !ok || got != want {
		t.Fatalf("%s %v = %v (series found: %v), want %v", name, labels, got, ok, want)
	}
}

func eventuallyMetric(t *testing.T, reg *prometheus.Registry, name string, labels map[string]string, want float64) {
	t.Helper()
	waitFor(t, func() bool {
		got, ok := metricValue(reg, name, labels)
		return ok && got == want
	}, fmt.Sprintf("%s %v to be %v", name, labels, want))
}

// checkFixedLabels: every label of every series is one of the fixed names and values. A user id, a ticket or a symbol is never one of
// them, so it cannot reach a metric.
func checkFixedLabels(t *testing.T, reg *prometheus.Registry) {
	t.Helper()
	fixed := map[string]map[string]bool{
		"reason":  {"origin": true, "ticket": true, "limit": true, "symbols": true, "validation": true, "store": true, "internal": true},
		"event":   {"price": true, "order": true},
		"channel": {"price": true, "order": true},
	}
	mfs, err := reg.Gather()
	if err != nil {
		t.Fatal(err)
	}
	for _, mf := range mfs {
		for _, m := range mf.GetMetric() {
			for _, l := range m.GetLabel() {
				if !fixed[l.GetName()][l.GetValue()] {
					t.Errorf("%s carries label %s=%q, which is not a fixed value", mf.GetName(), l.GetName(), l.GetValue())
				}
			}
		}
	}
}

// unreadClientWriter takes the first write (the connected comment) and then answers every write with the deadline error that a client
// which stopped reading causes.
type unreadClientWriter struct {
	hdr    http.Header
	writes int
}

func (w *unreadClientWriter) Header() http.Header { return w.hdr }
func (w *unreadClientWriter) WriteHeader(int)     {}
func (w *unreadClientWriter) Flush()              {}
func (w *unreadClientWriter) Write(p []byte) (int, error) {
	w.writes++
	if w.writes == 1 {
		return len(p), nil
	}
	return 0, os.ErrDeadlineExceeded
}

func TestAnOpenConnectionRaisesTheGaugeAndItsEndLowersIt(t *testing.T) {
	e := newMetricsEnv(t, 8, map[string]string{tk(1): userA})
	w := newFakeWriter(false)
	cancel, done := e.serveStream(t, w, "?ticket="+tk(1))
	eventuallyMetric(t, e.reg, "streamgw_connections", nil, 1)
	expectMetric(t, e.reg, "streamgw_connections_opened_total", nil, 1)
	cancel() // the client leaves
	awaitDone(t, done)
	expectMetric(t, e.reg, "streamgw_connections", nil, 0)
	expectMetric(t, e.reg, "streamgw_connections_opened_total", nil, 1)
}

func TestTheGaugeComesDownWhenTheServerEndsTheStream(t *testing.T) {
	e := newMetricsEnv(t, 8, map[string]string{tk(1): userA})
	w := newFakeWriter(false)
	_, done := e.serveStream(t, w, "?ticket="+tk(1))
	eventuallyMetric(t, e.reg, "streamgw_connections", nil, 1)
	e.h.Close() // the server stops: the stream ends with an event
	awaitDone(t, done)
	expectMetric(t, e.reg, "streamgw_connections", nil, 0)
}

func TestARefusedRequestIsCountedByItsReasonAndOpensNothing(t *testing.T) {
	e := newMetricsEnv(t, 8, map[string]string{})
	// a well-formed ticket the store does not hold: refused as a ticket
	rec := httptest.NewRecorder()
	req := httptest.NewRequest(http.MethodGet, "/stream?ticket="+tk(999), nil)
	req.Header.Set("Origin", dashboard)
	e.h.ServeHTTP(rec, req)
	// a wrong origin: refused as an origin, before the ticket is touched
	rec = httptest.NewRecorder()
	req = httptest.NewRequest(http.MethodGet, "/stream?ticket="+tk(999), nil)
	req.Header.Set("Origin", "http://evil.test")
	e.h.ServeHTTP(rec, req)
	expectMetric(t, e.reg, "streamgw_connections_rejected_total", map[string]string{"reason": "ticket"}, 1)
	expectMetric(t, e.reg, "streamgw_connections_rejected_total", map[string]string{"reason": "origin"}, 1)
	expectMetric(t, e.reg, "streamgw_connections_rejected_total", map[string]string{"reason": "limit"}, 0)
	expectMetric(t, e.reg, "streamgw_connections_opened_total", nil, 0)
	expectMetric(t, e.reg, "streamgw_connections", nil, 0)
}

func TestAConnectionRefusedForTheLimitIsCountedAsALimit(t *testing.T) {
	e := newMetricsEnv(t, 8, map[string]string{tk(1): userA, tk(2): userA, tk(3): userA, tk(4): userA})
	for i := 1; i <= limits.MaxConnectionsPerUser; i++ {
		w := newFakeWriter(false)
		e.serveStream(t, w, fmt.Sprintf("?ticket=%s", tk(i)))
	}
	eventuallyMetric(t, e.reg, "streamgw_connections", nil, limits.MaxConnectionsPerUser)
	rec := httptest.NewRecorder()
	req := httptest.NewRequest(http.MethodGet, "/stream?ticket="+tk(4), nil)
	req.Header.Set("Origin", dashboard)
	e.h.ServeHTTP(rec, req)
	if rec.Code != http.StatusTooManyRequests {
		t.Fatalf("status %d, want 429", rec.Code)
	}
	expectMetric(t, e.reg, "streamgw_connections_rejected_total", map[string]string{"reason": "limit"}, 1)
	expectMetric(t, e.reg, "streamgw_connections", nil, limits.MaxConnectionsPerUser)
}

func TestPricesAndOrderEventsAreCountedByTheirOwnLabels(t *testing.T) {
	e := newMetricsEnv(t, 8, map[string]string{tk(1): userA})
	w := newFakeWriter(false)
	e.serveStream(t, w, "?ticket="+tk(1)+"&symbols=BTCUSDT")
	eventuallyMetric(t, e.reg, "streamgw_connections", nil, 1)
	publishUntilSeen(t, e.hub, hub.Tick{Symbol: "BTCUSDT", Price: "65432.10987654", TsUs: 1767364200000000, Seq: 1042})
	e.clk.BlockUntil(3) // the heartbeat, the session end and the 250 ms flush
	e.clk.Advance(250 * time.Millisecond)
	eventuallyMetric(t, e.reg, "streamgw_events_sent_total", map[string]string{"event": "price"}, 1)
	e.router.Route(orders.Event{AccountID: userA, Sequence: 1, Type: "OrderFilled", Payload: json.RawMessage(`{"sequence":1}`)})
	eventuallyMetric(t, e.reg, "streamgw_events_sent_total", map[string]string{"event": "order"}, 1)
	expectMetric(t, e.reg, "streamgw_events_sent_total", map[string]string{"event": "price"}, 1)
	checkFixedLabels(t, e.reg)
}

// An order buffer that fills up ends the connection with the slow-consumer error: counted on the order channel.
func TestAnOrderBufferThatFillsCountsAsASlowConsumerOnTheOrderChannel(t *testing.T) {
	e := newMetricsEnv(t, 1, map[string]string{tk(1): userA})
	w := newFakeWriter(true) // stalled: the stream waits at its first write, registered with the router
	_, done := e.serveStream(t, w, "?ticket="+tk(1))
	eventuallyMetric(t, e.reg, "streamgw_connections", nil, 1)
	e.router.Route(orders.Event{AccountID: userA, Sequence: 1, Type: "OrderFilled", Payload: json.RawMessage(`{"sequence":1}`)})
	e.router.Route(orders.Event{AccountID: userA, Sequence: 2, Type: "OrderFilled", Payload: json.RawMessage(`{"sequence":2}`)}) // does not fit
	w.release()
	awaitDone(t, done)
	expectMetric(t, e.reg, "streamgw_slow_consumer_disconnects_total", map[string]string{"channel": "order"}, 1)
	expectMetric(t, e.reg, "streamgw_slow_consumer_disconnects_total", map[string]string{"channel": "price"}, 0)
	expectMetric(t, e.reg, "streamgw_connections", nil, 0)
}

// A connection whose client stopped reading ends on the write deadline: counted on the channel of the write that failed.
func TestAPriceConnectionThatStopsReadingCountsAsASlowConsumerOnThePriceChannel(t *testing.T) {
	e := newMetricsEnv(t, 8, map[string]string{tk(1): userA})
	w := &unreadClientWriter{hdr: http.Header{}}
	_, done := e.serveStream(t, w, "?ticket="+tk(1)+"&symbols=BTCUSDT")
	eventuallyMetric(t, e.reg, "streamgw_connections", nil, 1)
	publishUntilSeen(t, e.hub, hub.Tick{Symbol: "BTCUSDT", Price: "65432.10987654", TsUs: 1767364200000000, Seq: 1042})
	e.clk.BlockUntil(3)
	e.clk.Advance(250 * time.Millisecond) // the flush writes the price, and the write fails
	awaitDone(t, done)
	expectMetric(t, e.reg, "streamgw_slow_consumer_disconnects_total", map[string]string{"channel": "price"}, 1)
	expectMetric(t, e.reg, "streamgw_events_sent_total", map[string]string{"event": "price"}, 0)
	expectMetric(t, e.reg, "streamgw_connections", nil, 0)
}

// Every refusal before streaming is counted under its own reason, once, and opens nothing.
func TestEachRefusalReasonIsCountedOnce(t *testing.T) {
	cases := []struct {
		name, query, reason string
		storeErr            error
	}{
		{"a malformed ticket", "?ticket=nope", "ticket", nil},
		{"a lower case symbol", "?ticket=" + tk(1) + "&symbols=btcusdt", "validation", nil},
		{"21 symbols", "?ticket=" + tk(1) + "&symbols=" + manySymbols(limits.MaxSymbols+1), "symbols", nil},
		{"the ticket store fails", "?ticket=" + tk(1), "store", ticket.ErrStore},
	}
	for _, c := range cases {
		t.Run(c.name, func(t *testing.T) {
			e := newMetricsEnv(t, 8, map[string]string{tk(1): userA})
			if c.storeErr != nil {
				e.store.err = c.storeErr
			}
			rec := httptest.NewRecorder()
			req := httptest.NewRequest(http.MethodGet, "/stream"+c.query, nil)
			req.Header.Set("Origin", dashboard)
			e.h.ServeHTTP(rec, req)
			if rec.Code < 400 {
				t.Fatalf("status %d, want a refusal", rec.Code)
			}
			for _, r := range metrics.Reasons {
				want := 0.0
				if r == c.reason {
					want = 1
				}
				expectMetric(t, e.reg, "streamgw_connections_rejected_total", map[string]string{"reason": r}, want)
			}
			expectMetric(t, e.reg, "streamgw_connections_opened_total", nil, 0)
			expectMetric(t, e.reg, "streamgw_connections", nil, 0)
		})
	}
}

func manySymbols(n int) string {
	s := make([]string, n)
	for i := range s {
		s[i] = fmt.Sprintf("SYM%03d", i)
	}
	return strings.Join(s, ",")
}
