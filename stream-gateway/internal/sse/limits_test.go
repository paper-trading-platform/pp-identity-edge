package sse_test

import (
	"context"
	"fmt"
	"log/slog"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/limits"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/platform/clock"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/sse"
)

const userB = "1b2c3d4e-5f6a-4b7c-8d9e-0f1a2b3c4d5e"

func nth(i int) string { return fmt.Sprintf("tk_%032d", i) }

func setupLimited(t *testing.T, store *fakeStore) (*env, *limits.Registry) {
	t.Helper()
	reg := limits.NewRegistry(limits.MaxConnectionsPerUser)
	clk := clock.NewFake(time.Date(2026, 1, 2, 14, 30, 0, 0, time.UTC))
	h := sse.New(sse.Options{AllowedOrigin: dashboard, Tickets: store, Clock: clk, Log: slog.New(slog.DiscardHandler), Limits: reg})
	mux := http.NewServeMux()
	mux.Handle("/stream", h)
	srv := httptest.NewServer(mux)
	t.Cleanup(srv.Close)
	return &env{srv: srv, store: store, clk: clk}, reg
}

func symbolsQuery(n int) string {
	var s []string
	for i := 0; i < n; i++ {
		s = append(s, fmt.Sprintf("SYM%d", 100+i))
	}
	return strings.Join(s, ",")
}

func TestTwentySymbolsPassAndTheTwentyFirstIsRefusedBeforeTheTicketIsTaken(t *testing.T) {
	store := newStore(goodTick, userA, nth(2), userA)
	e, _ := setupLimited(t, store)

	over, cancel := e.get(t, "?ticket="+goodTick+"&symbols="+symbolsQuery(21), nil)
	defer cancel()
	kind, status := problemOf(t, over)
	if status != 400 || kind != "urn:pptrade:problem:too-many-symbols" {
		t.Fatalf("%d %s", status, kind)
	}
	if store.calls.Load() != 0 {
		t.Fatal("the ticket was taken for a request with too many symbols")
	}
	// the same ticket now works with 20
	ok, cancel2 := e.get(t, "?ticket="+goodTick+"&symbols="+symbolsQuery(20), nil)
	defer cancel2()
	if ok.StatusCode != 200 {
		t.Fatalf("20 symbols: status %d", ok.StatusCode)
	}
}

func TestRepeatedSymbolsCountOnce(t *testing.T) {
	e, _ := setupLimited(t, newStore(goodTick, userA))
	q := symbolsQuery(20) + strings.Repeat(",SYM100", 30) // 20 distinct, 50 entries
	resp, cancel := e.get(t, "?ticket="+goodTick+"&symbols="+q, nil)
	defer cancel()
	if resp.StatusCode != 200 {
		t.Fatalf("status %d: duplicates must not count against the limit", resp.StatusCode)
	}
}

func TestTheFourthConnectionOfAUserIsRefusedWithTheContractsBody(t *testing.T) {
	store := newStore(nth(1), userA, nth(2), userA, nth(3), userA, nth(4), userA, nth(5), userB)
	e, reg := setupLimited(t, store)
	var cancels []context.CancelFunc
	for i := 1; i <= 3; i++ {
		resp, cancel := e.get(t, "?ticket="+nth(i), nil)
		if resp.StatusCode != 200 {
			t.Fatalf("connection %d: status %d", i, resp.StatusCode)
		}
		cancels = append(cancels, cancel)
	}
	fourth, cancel4 := e.get(t, "?ticket="+nth(4), nil)
	defer cancel4()
	kind, status := problemOf(t, fourth)
	if status != 429 || kind != "urn:pptrade:problem:too-many-connections" {
		t.Fatalf("%d %s", status, kind)
	}
	if fourth.Header.Get("Retry-After") != "5" {
		t.Fatalf("Retry-After %q", fourth.Header.Get("Retry-After"))
	}
	if reg.Open(userA) != 3 {
		t.Fatalf("a refused request holds a slot: %d open", reg.Open(userA))
	}
	// another user is not limited by the first
	other, cancelB := e.get(t, "?ticket="+nth(5), nil)
	defer cancelB()
	if other.StatusCode != 200 {
		t.Fatalf("another user: status %d", other.StatusCode)
	}
	// closing one connection lets the next one in
	cancels[0]()
	waitFor(t, func() bool { return reg.Open(userA) == 2 }, "the closed connection's slot to come back")
	store.mu.Lock()
	store.tickets[nth(6)] = userA
	store.mu.Unlock()
	again, cancel6 := e.get(t, "?ticket="+nth(6), nil)
	defer cancel6()
	if again.StatusCode != 200 {
		t.Fatalf("after a slot was freed: status %d", again.StatusCode)
	}
}

func TestTwoHundredParallelOpensOfOneUserEndWithExactlyThreeOpen(t *testing.T) {
	store := newStore()
	for i := 0; i < 200; i++ {
		store.tickets[nth(i)] = userA
	}
	e, reg := setupLimited(t, store)
	var opened, refused atomic.Int32
	cancels := make(chan context.CancelFunc, 200)
	var wg sync.WaitGroup
	for i := 0; i < 200; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			resp, cancel := e.get(t, "?ticket="+nth(i), nil)
			cancels <- cancel
			switch resp.StatusCode {
			case 200:
				opened.Add(1)
			case 429:
				refused.Add(1)
				_ = resp.Body.Close()
			}
		}()
	}
	wg.Wait()
	if opened.Load() != 3 || refused.Load() != 197 {
		t.Fatalf("opened %d, refused %d: exactly 3 connections of one user may be open", opened.Load(), refused.Load())
	}
	if reg.Open(userA) != 3 {
		t.Fatalf("%d slots held", reg.Open(userA))
	}
	close(cancels)
	for c := range cancels {
		c()
	}
	waitFor(t, func() bool { return reg.Users() == 0 }, "every slot to come back after the clients left")
}

func TestAConnectionThatEndsBecauseTheSessionExpiredGivesItsSlotBack(t *testing.T) {
	e, reg := setupLimited(t, newStore(goodTick, userA))
	resp, cancel := e.get(t, "?ticket="+goodTick, nil)
	defer cancel()
	e.clk.BlockUntil(2)
	go e.clk.Advance(time.Hour)
	buf := make([]byte, 4096)
	for {
		if _, err := resp.Body.Read(buf); err != nil {
			break
		}
	}
	waitFor(t, func() bool { return reg.Users() == 0 }, "the slot of an expired session")
}

func TestARequestRefusedForAnyReasonHoldsNoSlot(t *testing.T) {
	store := newStore(goodTick, userA)
	e, reg := setupLimited(t, store)
	for _, q := range []string{"", "?ticket=nope", "?ticket=" + nth(9), "?ticket=" + goodTick + "&symbols=bad symbol"} {
		resp, cancel := e.get(t, q, nil)
		_ = resp.Body.Close()
		cancel()
	}
	if reg.Users() != 0 || reg.Open(userA) != 0 {
		t.Fatal("a refused request holds a slot")
	}
}

// waitFor polls a condition on the server's own bookkeeping with a deadline (a connection ending is seen by the server a moment later).
func waitFor(t *testing.T, cond func() bool, what string) {
	t.Helper()
	deadline := time.Now().Add(5 * time.Second)
	for !cond() {
		if time.Now().After(deadline) {
			t.Fatalf("timed out waiting for %s", what)
		}
		time.Sleep(time.Millisecond)
	}
}
