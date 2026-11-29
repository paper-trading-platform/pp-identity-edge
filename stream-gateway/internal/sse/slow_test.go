package sse_test

import (
	"log/slog"
	"net/http"
	"net/http/httptest"
	"sync/atomic"
	"testing"
	"time"

	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/hub"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/platform/clock"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/sse"
)

// fakePrices records what a connection subscribes to and counts how often its subscription is closed.
type fakePrices struct {
	closed atomic.Int32
	got    chan []string
}

type fakeSub struct{ p *fakePrices }

func (f *fakePrices) Subscribe(symbols []string) sse.Subscription {
	f.got <- symbols
	return fakeSub{f}
}
func (s fakeSub) Take() []hub.Tick { return nil }
func (f *fakePrices) NoteSlow()    {}
func (s fakeSub) Close()           { s.p.closed.Add(1) }

func TestAConnectionThatEndsClosesItsSubscriptionExactlyOnce(t *testing.T) {
	prices := &fakePrices{got: make(chan []string, 1)}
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
