package sse_test

import (
	"bufio"
	"context"
	"fmt"
	"log/slog"
	"net"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"go.uber.org/goleak"

	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/hub"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/limits"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/platform/clock"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/sse"
)

func btc(seq int64) hub.Tick {
	return hub.Tick{Symbol: "BTCUSDT", Price: fmt.Sprintf("%d.00000000", 60000+seq), TsUs: 1767364200000000 + seq, Seq: seq, Dataset: "d1"}
}

// E5.4 check 2: 1,000 ticks of one symbol within one simulated second give at most 4 price events, and the last carries the newest tick.
func TestAThousandTicksInASecondGiveAtMostFourPriceEvents(t *testing.T) {
	e, prices := setupWithHub(t, newStore(goodTick, userA))
	resp, cancel := e.get(t, "?ticket="+goodTick+"&symbols=BTCUSDT", nil)
	defer cancel()
	r := bufio.NewReader(resp.Body)
	e.clk.BlockUntil(3)
	publishUntilSeen(t, prices, btc(1))
	var wg sync.WaitGroup
	wg.Add(1)
	events := make(chan string, 64)
	go func() { // the reader
		defer wg.Done()
		for {
			name, data, err := event(t, r)
			if err != nil {
				return
			}
			if name == "price" {
				events <- data
			}
		}
	}()
	var sent int
	for step := 0; step < 4; step++ { // four 250 ms steps = one simulated second
		for i := 0; i < 250; i++ {
			sent++
			prices.Publish(btc(int64(1 + sent)))
		}
		e.clk.Advance(250 * time.Millisecond)
		waitFor(t, func() bool { return len(events) == step+1 }, fmt.Sprintf("price event %d", step+1))
	}
	time.Sleep(50 * time.Millisecond)
	if len(events) != 4 {
		t.Fatalf("%d price events in one simulated second, want exactly 4", len(events))
	}
	var last string
	for len(events) > 0 {
		last = <-events
	}
	if !strings.Contains(last, fmt.Sprintf(`"seq":%d`, 1+sent)) {
		t.Fatalf("the last event %s is not the newest tick (seq %d)", last, 1+sent)
	}
	cancel()
	wg.Wait()
}

// E5.4 check 3: symbols are conflated independently, a quiet symbol sends nothing, and nothing is sent before the next 250 ms boundary.
func TestSymbolsAreConflatedIndependentlyAndTheFirstTickWaitsForTheBoundary(t *testing.T) {
	e, prices := setupWithHub(t, newStore(goodTick, userA))
	resp, cancel := e.get(t, "?ticket="+goodTick+"&symbols=BTCUSDT,ETHUSDT,SOLUSDT", nil)
	defer cancel()
	r := bufio.NewReader(resp.Body)
	e.clk.BlockUntil(3)
	publishUntilSeen(t, prices, btc(1))
	prices.Publish(hub.Tick{Symbol: "ETHUSDT", Price: "1.00000000", TsUs: 2, Seq: 1, Dataset: "d1"})
	prices.Publish(btc(2))
	// nothing is written before the boundary: a heartbeat is the only thing that can come first, and 20 s is far away
	got := make(chan string, 8)
	go func() {
		for {
			name, data, err := event(t, r)
			if err != nil {
				return
			}
			got <- name + " " + data
		}
	}()
	time.Sleep(100 * time.Millisecond)
	if len(got) != 0 {
		t.Fatalf("an event came before the 250 ms boundary: %q", <-got)
	}
	e.clk.Advance(250 * time.Millisecond)
	waitFor(t, func() bool { return len(got) == 2 }, "two price events (BTC and ETH, not SOL)")
	first, second := <-got, <-got
	if !strings.Contains(first, `"symbol":"BTCUSDT"`) || !strings.Contains(first, `"seq":2`) || !strings.Contains(second, `"symbol":"ETHUSDT"`) {
		t.Fatalf("events %q and %q", first, second)
	}
	// a tick published after the flush appears at the next flush only
	prices.Publish(btc(3))
	time.Sleep(50 * time.Millisecond)
	if len(got) != 0 {
		t.Fatalf("an event came between flushes: %q", <-got)
	}
	e.clk.Advance(250 * time.Millisecond)
	waitFor(t, func() bool { return len(got) == 1 }, "the next flush")
	if s := <-got; !strings.Contains(s, `"seq":3`) {
		t.Fatalf("%q", s)
	}
	e.clk.Advance(250 * time.Millisecond) // nothing new: nothing sent
	time.Sleep(50 * time.Millisecond)
	if len(got) != 0 {
		t.Fatalf("a quiet flush sent %q", <-got)
	}
}

// a connection without symbols has no flush timer at all
func TestAConnectionWithoutSymbolsHasNoFlushTimer(t *testing.T) {
	e, _ := setupWithHub(t, newStore(goodTick, userA))
	_, cancel := e.get(t, "?ticket="+goodTick, nil)
	defer cancel()
	e.clk.BlockUntil(2)
	time.Sleep(50 * time.Millisecond)
	if n := e.clk.Active(); n != 2 {
		t.Fatalf("%d timers, want 2 (heartbeat and session end)", n)
	}
}

// E5.4 check 8: a real TCP peer that never reads is dropped after the write deadline; the others keep receiving; the slot comes back.
func TestAStalledPeerIsDroppedOnTheWriteDeadlineAndTheOthersNeverNotice(t *testing.T) {
	// E5.4 check 9: nothing is left behind once everybody has gone (connect, stall, drop, leave)
	defer goleak.VerifyNone(t, goleak.IgnoreCurrent(), goleak.IgnoreAnyFunction("net/http.(*persistConn).readLoop"), goleak.IgnoreAnyFunction("net/http.(*persistConn).writeLoop"))
	prices := hub.New()
	clk := clock.NewFake(time.Date(2026, 1, 2, 14, 30, 0, 0, time.UTC))
	reg := limits.NewRegistry(limits.MaxConnectionsPerUser)
	const healthy = 10
	stalledTicket := fmt.Sprintf("tk_stalled%025d", 0)
	healthyTicket := func(i int) string { return fmt.Sprintf("tk_healthy%025d", i) }
	pairs := []string{stalledTicket, userA}
	for i := 0; i < healthy; i++ {
		pairs = append(pairs, healthyTicket(i), fmt.Sprintf("00000000-0000-4000-8000-%012d", i+1))
	}
	store := newStore(pairs...)
	h := sse.New(sse.Options{AllowedOrigin: dashboard, Tickets: store, Clock: clk, Log: slog.New(slog.DiscardHandler), Limits: reg, Prices: sse.FromHub(prices), WriteTimeout: time.Second})
	mux := http.NewServeMux()
	mux.Handle("/stream", h)
	srv := httptest.NewServer(mux)
	t.Cleanup(srv.Close)
	syms := make([]string, 20)
	for i := range syms {
		syms[i] = fmt.Sprintf("SYMBOL%02d", i)
	}
	query := "&symbols=" + strings.Join(syms, ",")

	// the stalled peer: a raw connection with a tiny receive buffer that sends its request and then never reads
	conn, err := net.Dial("tcp", srv.Listener.Addr().String())
	if err != nil {
		t.Fatal(err)
	}
	defer func() { _ = conn.Close() }()
	_ = conn.(*net.TCPConn).SetReadBuffer(1024)
	_, _ = fmt.Fprintf(conn, "GET /stream?ticket=%s%s HTTP/1.1\r\nHost: x\r\nOrigin: %s\r\n\r\n", stalledTicket, query, dashboard)

	// the healthy peers read everything and count the price events
	var counts [healthy]atomic.Int64
	var cancels []context.CancelFunc
	for i := 0; i < healthy; i++ {
		e := &env{srv: srv, store: store}
		resp, cancel := e.get(t, "?ticket="+healthyTicket(i)+query, nil)
		cancels = append(cancels, cancel)
		go func() {
			r := bufio.NewReader(resp.Body)
			for {
				name, _, err := event(t, r)
				if err != nil {
					return
				}
				if name == "price" {
					counts[i].Add(1)
				}
			}
		}()
	}
	waitFor(t, func() bool { return prices.Clients() == healthy+1 }, "every connection to subscribe")

	// publish and flush until the stalled socket's buffers are full and the write deadline drops it
	seq := int64(0)
	deadline := time.Now().Add(20 * time.Second)
	for prices.Clients() > healthy {
		if time.Now().After(deadline) {
			t.Fatal("the stalled peer was never dropped")
		}
		seq++
		for _, s := range syms {
			prices.Publish(hub.Tick{Symbol: s, Price: "1.00000000", TsUs: seq, Seq: seq, Dataset: "d1"})
		}
		clk.Advance(250 * time.Millisecond)
		time.Sleep(time.Millisecond)
	}
	if prices.SlowDisconnects() != 1 {
		t.Fatalf("%d slow disconnects, want exactly the stalled one", prices.SlowDisconnects())
	}
	waitFor(t, func() bool { return reg.Users() == healthy }, "the stalled user's connection slot to come back")
	// the healthy clients got on: every one of them has received prices, and still does after the drop
	before := make([]int64, healthy)
	for i := range before {
		before[i] = counts[i].Load()
		if before[i] == 0 {
			t.Fatalf("healthy client %d received nothing", i)
		}
	}
	seq++
	for _, s := range syms {
		prices.Publish(hub.Tick{Symbol: s, Price: "2.00000000", TsUs: seq, Seq: seq, Dataset: "d1"})
	}
	clk.Advance(250 * time.Millisecond)
	for i := range before {
		i := i
		waitFor(t, func() bool { return counts[i].Load() > before[i] }, fmt.Sprintf("healthy client %d to receive after the drop", i))
	}
	for _, c := range cancels {
		c() // the healthy clients leave
	}
	_ = conn.Close()
	waitFor(t, func() bool { return prices.Clients() == 0 && reg.Users() == 0 }, "everybody to leave the hub and the limits")
	http.DefaultClient.CloseIdleConnections()
	srv.Close()
}
