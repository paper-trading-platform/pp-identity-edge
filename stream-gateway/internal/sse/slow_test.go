package sse_test

import (
	"bufio"
	"log/slog"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/hub"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/platform/clock"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/sse"
)

// fakePrices lets the test decide what a subscription delivers and when it is dropped as slow.
type fakePrices struct {
	events chan hub.Tick
	slow   chan struct{}
	closed atomic.Int32
	got    chan []string
}

type fakeSub struct{ p *fakePrices }

func (f *fakePrices) Subscribe(symbols []string, _ int) sse.Subscription {
	f.got <- symbols
	return fakeSub{f}
}
func (s fakeSub) Events() <-chan hub.Tick { return s.p.events }
func (s fakeSub) Slow() <-chan struct{}   { return s.p.slow }
func (s fakeSub) Close()                  { s.p.closed.Add(1) }

func TestAConnectionDroppedAsSlowGetsAnEventAndLeavesTheHub(t *testing.T) {
	prices := &fakePrices{events: make(chan hub.Tick, 4), slow: make(chan struct{}), got: make(chan []string, 1)}
	store := newStore(goodTick, userA)
	h := sse.New(sse.Options{AllowedOrigin: dashboard, Tickets: store, Clock: clock.NewFake(time.Now()), Log: slog.New(slog.DiscardHandler), Prices: prices})
	mux := http.NewServeMux()
	mux.Handle("/stream", h)
	srv := httptest.NewServer(mux)
	t.Cleanup(srv.Close)
	e := &env{srv: srv, store: store}
	resp, cancel := e.get(t, "?ticket="+goodTick+"&symbols=BTCUSDT", nil)
	defer cancel()
	if symbols := <-prices.got; len(symbols) != 1 || symbols[0] != "BTCUSDT" {
		t.Fatalf("subscribed to %v", symbols)
	}
	prices.events <- hub.Tick{Symbol: "BTCUSDT", Price: "1.00000000", TsUs: 1, Seq: 1}
	r := bufio.NewReader(resp.Body)
	if name, _, err := event(t, r); err != nil || name != "price" {
		t.Fatalf("%q %v", name, err)
	}
	close(prices.slow) // the hub gave up on this connection
	name, data, err := event(t, r)
	if err != nil || name != "stream-error" || !strings.Contains(data, `"code":"slow-consumer"`) {
		t.Fatalf("%q %q %v", name, data, err)
	}
	waitFor(t, func() bool { return prices.closed.Load() == 1 }, "the subscription to be closed")
}

func TestAConnectionThatEndsClosesItsSubscriptionExactlyOnce(t *testing.T) {
	prices := &fakePrices{events: make(chan hub.Tick), slow: make(chan struct{}), got: make(chan []string, 1)}
	store := newStore(goodTick, userA)
	h := sse.New(sse.Options{AllowedOrigin: dashboard, Tickets: store, Clock: clock.NewFake(time.Now()), Log: slog.New(slog.DiscardHandler), Prices: prices})
	mux := http.NewServeMux()
	mux.Handle("/stream", h)
	srv := httptest.NewServer(mux)
	t.Cleanup(srv.Close)
	e := &env{srv: srv, store: store}
	_, cancel := e.get(t, "?ticket="+goodTick+"&symbols=BTCUSDT,ETHUSDT", nil)
	<-prices.got
	cancel()
	waitFor(t, func() bool { return prices.closed.Load() == 1 }, "the subscription to be closed")
	time.Sleep(20 * time.Millisecond)
	if prices.closed.Load() != 1 {
		t.Fatalf("closed %d times", prices.closed.Load())
	}
}
