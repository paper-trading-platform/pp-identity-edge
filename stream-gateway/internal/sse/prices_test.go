package sse_test

import (
	"bufio"
	"encoding/json"
	"log/slog"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"
	"time"

	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/hub"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/limits"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/platform/clock"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/sse"
)

func setupWithHub(t *testing.T, store *fakeStore) (*env, *hub.Hub) {
	t.Helper()
	prices := hub.New()
	clk := clock.NewFake(time.Date(2026, 1, 2, 14, 30, 0, 0, time.UTC))
	h := sse.New(sse.Options{
		AllowedOrigin: dashboard, Tickets: store, Clock: clk, Log: slog.New(slog.DiscardHandler),
		Limits: limits.NewRegistry(limits.MaxConnectionsPerUser), Prices: sse.FromHub(prices),
	})
	mux := http.NewServeMux()
	mux.Handle("/stream", h)
	srv := httptest.NewServer(mux)
	t.Cleanup(srv.Close)
	return &env{srv: srv, store: store, clk: clk}, prices
}

func publishUntilSeen(t *testing.T, prices *hub.Hub, tk hub.Tick) {
	t.Helper()
	// the stream is subscribed a moment after the headers are written: publish until the hub has the client
	deadline := time.Now().Add(5 * time.Second)
	for prices.Clients() == 0 {
		if time.Now().After(deadline) {
			t.Fatal("the connection never subscribed")
		}
		time.Sleep(time.Millisecond)
	}
	prices.Publish(tk)
}

func TestASubscribedConnectionReceivesPriceEventsForItsSymbolsOnly(t *testing.T) {
	e, prices := setupWithHub(t, newStore(goodTick, userA))
	resp, cancel := e.get(t, "?ticket="+goodTick+"&symbols=BTCUSDT,ETHUSDT", nil)
	defer cancel()
	r := bufio.NewReader(resp.Body)
	publishUntilSeen(t, prices, hub.Tick{Symbol: "SOLUSDT", Price: "1.00000000", TsUs: 1, Seq: 1}) // not subscribed
	prices.Publish(hub.Tick{Symbol: "BTCUSDT", Price: "65432.10987654", TsUs: 1767364200000000, Seq: 1042})
	prices.Publish(hub.Tick{Symbol: "ETHUSDT", Price: "0.50000000", TsUs: 1767364200000001, Seq: 7})
	e.clk.BlockUntil(3) // the heartbeat, the session end and the 250 ms flush
	e.clk.Advance(250 * time.Millisecond)
	name, data, err := event(t, r)
	if err != nil || name != "price" {
		t.Fatalf("%q %v", name, err)
	}
	var first map[string]any
	if err := json.Unmarshal([]byte(data), &first); err != nil {
		t.Fatal(err)
	}
	// exactly the contract's PriceEvent: symbol, price (a string), tsUs and seq
	if len(first) != 4 || first["symbol"] != "BTCUSDT" || first["price"] != "65432.10987654" || first["tsUs"] != float64(1767364200000000) || first["seq"] != float64(1042) {
		t.Fatalf("price event %v", first)
	}
	name, data, err = event(t, r)
	if err != nil || name != "price" || !strings.Contains(data, `"price":"0.50000000"`) {
		t.Fatalf("%q %q %v", name, data, err)
	}
}

func TestAConnectionWithoutSymbolsReceivesNoPricesButStillHeartbeats(t *testing.T) {
	e, prices := setupWithHub(t, newStore(goodTick, userA))
	resp, cancel := e.get(t, "?ticket="+goodTick, nil)
	defer cancel()
	e.clk.BlockUntil(2)
	prices.Publish(hub.Tick{Symbol: "BTCUSDT", Price: "1.00000000", TsUs: 1, Seq: 1})
	e.clk.Advance(20 * time.Second)
	r := bufio.NewReader(resp.Body)
	name, _, err := event(t, r)
	if err != nil || name != "heartbeat" {
		t.Fatalf("first event %q %v", name, err)
	}
	if prices.Clients() != 0 {
		t.Fatalf("%d hub clients for a connection that asked for no symbols", prices.Clients())
	}
}

func TestAConnectionThatEndsLeavesTheHub(t *testing.T) {
	e, prices := setupWithHub(t, newStore(goodTick, userA))
	resp, cancel := e.get(t, "?ticket="+goodTick+"&symbols=BTCUSDT", nil)
	_ = resp
	deadline := time.Now().Add(5 * time.Second)
	for prices.Clients() == 0 && time.Now().Before(deadline) {
		time.Sleep(time.Millisecond)
	}
	if prices.Clients() != 1 {
		t.Fatalf("%d hub clients", prices.Clients())
	}
	cancel()
	waitFor(t, func() bool { return prices.Clients() == 0 && prices.Symbols() == 0 }, "the connection to leave the hub")
}
