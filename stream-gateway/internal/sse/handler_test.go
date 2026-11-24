package sse_test

import (
	"bufio"
	"bytes"
	"context"
	"encoding/json"
	"io"
	"log/slog"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"go.uber.org/goleak"

	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/platform/clock"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/sse"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/ticket"
)

const (
	dashboard = "http://localhost:8088"
	userA     = "0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d"
	goodTick  = "tk_8f2b6c1e9d4a47f0b3c5e7a9d1f3b5c7"
)

// fakeStore keeps tickets in memory, takes each once, and counts the calls.
type fakeStore struct {
	mu      sync.Mutex
	tickets map[string]string
	calls   atomic.Int32
	err     error
	gate    chan struct{} // when set, Take waits for it (to line parallel callers up)
}

func newStore(pairs ...string) *fakeStore {
	s := &fakeStore{tickets: map[string]string{}}
	for i := 0; i+1 < len(pairs); i += 2 {
		s.tickets[pairs[i]] = pairs[i+1]
	}
	return s
}

func (s *fakeStore) Take(_ context.Context, t string) (string, error) {
	s.calls.Add(1)
	if s.gate != nil {
		<-s.gate
	}
	if s.err != nil {
		return "", s.err
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	user, ok := s.tickets[t]
	if !ok {
		return "", ticket.ErrNotFound
	}
	delete(s.tickets, t) // one use
	return user, nil
}

type env struct {
	srv   *httptest.Server
	store *fakeStore
	clk   *clock.Fake
	logs  *bytes.Buffer
}

func setup(t *testing.T, store *fakeStore) *env {
	t.Helper()
	logs := &bytes.Buffer{}
	clk := clock.NewFake(time.Date(2026, 1, 2, 14, 30, 0, 0, time.UTC))
	h := sse.New(sse.Options{
		AllowedOrigin: dashboard,
		Tickets:       store,
		Clock:         clk,
		Log:           slog.New(slog.NewJSONHandler(logs, &slog.HandlerOptions{Level: slog.LevelDebug})),
	})
	mux := http.NewServeMux()
	mux.Handle("/stream", h)
	srv := httptest.NewServer(mux)
	t.Cleanup(srv.Close)
	return &env{srv: srv, store: store, clk: clk, logs: logs}
}

func (e *env) get(t *testing.T, query string, headers map[string]string) (*http.Response, context.CancelFunc) {
	t.Helper()
	ctx, cancel := context.WithCancel(context.Background())
	t.Cleanup(cancel) // a failing test must not leave a stream open: the server's Close would wait for it
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, e.srv.URL+"/stream"+query, nil)
	if err != nil {
		t.Fatal(err)
	}
	if _, set := headers["Origin"]; !set {
		req.Header.Set("Origin", dashboard)
	}
	for k, v := range headers {
		if v == "" {
			req.Header.Del(k)
		} else {
			req.Header.Set(k, v)
		}
	}
	resp, err := http.DefaultClient.Do(req)
	if err != nil {
		cancel()
		t.Fatal(err)
	}
	return resp, cancel
}

// event reads the next event of a stream, skipping comments.
func event(t *testing.T, r *bufio.Reader) (name, data string, err error) {
	t.Helper()
	for {
		line, err := r.ReadString('\n')
		if err != nil {
			return "", "", err
		}
		line = strings.TrimRight(line, "\r\n")
		switch {
		case strings.HasPrefix(line, "event: "):
			name = strings.TrimPrefix(line, "event: ")
		case strings.HasPrefix(line, "data: "):
			data = strings.TrimPrefix(line, "data: ")
		case line == "" && name != "":
			return name, data, nil
		}
	}
}

func problemOf(t *testing.T, resp *http.Response) (string, int) {
	t.Helper()
	defer func() { _ = resp.Body.Close() }()
	if ct := resp.Header.Get("Content-Type"); ct != "application/problem+json" {
		t.Fatalf("content type %q, want problem+json", ct)
	}
	if cc := resp.Header.Get("Cache-Control"); !strings.Contains(cc, "no-store") {
		t.Fatalf("Cache-Control %q", cc)
	}
	var p struct {
		Type   string `json:"type"`
		Status int    `json:"status"`
	}
	if err := json.NewDecoder(resp.Body).Decode(&p); err != nil {
		t.Fatal(err)
	}
	return p.Type, p.Status
}

func TestRefusalsHappenInOrderAndNeverReachTheStoreWhenTheyMustNot(t *testing.T) {
	cases := []struct {
		name    string
		query   string
		headers map[string]string
		status  int
		kind    string
		touched bool // may the store be called?
	}{
		{"no origin", "?ticket=" + goodTick, map[string]string{"Origin": ""}, 403, "forbidden-origin", false},
		{"another origin", "?ticket=" + goodTick, map[string]string{"Origin": "https://evil.example"}, 403, "forbidden-origin", false},
		{"null origin", "?ticket=" + goodTick, map[string]string{"Origin": "null"}, 403, "forbidden-origin", false},
		{"origin with a trailing slash", "?ticket=" + goodTick, map[string]string{"Origin": dashboard + "/"}, 403, "forbidden-origin", false},
		{"origin in another case", "?ticket=" + goodTick, map[string]string{"Origin": "HTTP://localhost:8088"}, 403, "forbidden-origin", false},
		{"origin as a prefix match", "?ticket=" + goodTick, map[string]string{"Origin": dashboard + ".evil.test"}, 403, "forbidden-origin", false},
		{"a wrong origin and a bad ticket: origin first", "?ticket=nope", map[string]string{"Origin": "https://evil.example"}, 403, "forbidden-origin", false},
		{"no ticket", "", nil, 401, "ticket-invalid", false},
		{"empty ticket", "?ticket=", nil, 401, "ticket-invalid", false},
		{"two tickets", "?ticket=" + goodTick + "&ticket=" + goodTick, nil, 401, "ticket-invalid", false},
		{"no tk_ prefix", "?ticket=8f2b6c1e9d4a47f0b3c5e7a9d1f3b5c7", nil, 401, "ticket-invalid", false},
		{"31 characters", "?ticket=tk_8f2b6c1e9d4a47f0b3c5e7a9d1f3b5c", nil, 401, "ticket-invalid", false},
		{"33 characters", "?ticket=tk_8f2b6c1e9d4a47f0b3c5e7a9d1f3b5c77", nil, 401, "ticket-invalid", false},
		{"a character outside the alphabet", "?ticket=tk_8f2b6c1e9d4a47f0b3c5e7a9d1f3b5c-", nil, 401, "ticket-invalid", false},
		{"upper case prefix", "?ticket=TK_8f2b6c1e9d4a47f0b3c5e7a9d1f3b5c7", nil, 401, "ticket-invalid", false},
		{"a trailing newline", "?ticket=" + goodTick + "%0A", nil, 401, "ticket-invalid", false},
		{"a leading space", "?ticket=%20" + goodTick, nil, 401, "ticket-invalid", false},
		{"a ticket with a key prefix", "?ticket=stream-ticket:" + goodTick, nil, 401, "ticket-invalid", false},
		{"a ticket twice encoded", "?ticket=tk%255F8f2b6c1e9d4a47f0b3c5e7a9d1f3b5c7", nil, 401, "ticket-invalid", false},
		{"a malformed query", "?ticket=%zz", nil, 401, "ticket-invalid", false},
		{"symbols twice", "?ticket=" + goodTick + "&symbols=BTCUSDT&symbols=ETHUSDT", nil, 400, "validation", false},
		{"a lower case symbol", "?ticket=" + goodTick + "&symbols=btcusdt", nil, 400, "validation", false},
		{"an empty symbol in the list", "?ticket=" + goodTick + "&symbols=BTCUSDT,,ETHUSDT", nil, 400, "validation", false},
		{"a symbol that is too long", "?ticket=" + goodTick + "&symbols=" + strings.Repeat("A", 21), nil, 400, "validation", false},
		{"a symbol with a path in it", "?ticket=" + goodTick + "&symbols=../etc", nil, 400, "validation", false},
		{"a very long query", "?ticket=" + goodTick + "&x=" + strings.Repeat("a", 5000), nil, 401, "ticket-invalid", false},
		{"a ticket nobody issued", "?ticket=tk_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", nil, 401, "ticket-invalid", true},
	}
	for _, c := range cases {
		t.Run(c.name, func(t *testing.T) {
			e := setup(t, newStore(goodTick, userA))
			resp, cancel := e.get(t, c.query, c.headers)
			defer cancel()
			if resp.StatusCode != c.status {
				t.Fatalf("status %d, want %d", resp.StatusCode, c.status)
			}
			kind, status := problemOf(t, resp)
			if kind != "urn:pptrade:problem:"+c.kind || status != c.status {
				t.Fatalf("problem %s (%d), want %s", kind, status, c.kind)
			}
			if !c.touched && e.store.calls.Load() != 0 {
				t.Fatalf("the store was called %d times for a request that must be refused before it", e.store.calls.Load())
			}
			// the valid ticket is still there: a refused request does not use it up
			if _, ok := e.store.tickets[goodTick]; !ok {
				t.Fatal("the ticket was consumed by a refused request")
			}
		})
	}
}

func TestAGoodTicketOpensTheStreamAndIsUsedUp(t *testing.T) {
	e := setup(t, newStore(goodTick, userA))
	resp, cancel := e.get(t, "?ticket="+goodTick, nil)
	defer cancel()
	if resp.StatusCode != 200 {
		t.Fatalf("status %d", resp.StatusCode)
	}
	if ct := resp.Header.Get("Content-Type"); ct != "text/event-stream" {
		t.Fatalf("content type %q", ct)
	}
	if cc := resp.Header.Get("Cache-Control"); !strings.Contains(cc, "no-store") {
		t.Fatalf("Cache-Control %q", cc)
	}
	if got := resp.Header.Get("Access-Control-Allow-Origin"); got != dashboard {
		t.Fatalf("Access-Control-Allow-Origin %q, want the dashboard's origin and never *", got)
	}
	if !strings.Contains(resp.Header.Get("Vary"), "Origin") {
		t.Fatal("no Vary: Origin")
	}
	// the same ticket again: used up
	second, cancel2 := e.get(t, "?ticket="+goodTick, nil)
	defer cancel2()
	if kind, _ := problemOf(t, second); kind != "urn:pptrade:problem:ticket-invalid" || second.StatusCode != 401 {
		t.Fatalf("second use: %d %s", second.StatusCode, kind)
	}
}

func TestOneTicketUsedByManyAtOnceOpensExactlyOneStream(t *testing.T) {
	store := newStore(goodTick, userA)
	store.gate = make(chan struct{})
	e := setup(t, store)
	const n = 50
	var wg sync.WaitGroup
	var opened, refused atomic.Int32
	cancels := make(chan context.CancelFunc, n)
	for i := 0; i < n; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			resp, cancel := e.get(t, "?ticket="+goodTick, nil)
			cancels <- cancel
			if resp.StatusCode == 200 {
				opened.Add(1)
			} else {
				refused.Add(1)
				_ = resp.Body.Close()
			}
		}()
	}
	for store.calls.Load() < n {
		time.Sleep(time.Millisecond) // wait until every request is inside Take (a real wait on the test's own plumbing, not on the clock)
	}
	close(store.gate)
	wg.Wait()
	close(cancels)
	for c := range cancels {
		c()
	}
	if opened.Load() != 1 || refused.Load() != n-1 {
		t.Fatalf("opened %d, refused %d: a ticket must work once", opened.Load(), refused.Load())
	}
}

func TestOnlyTheTicketAuthenticates(t *testing.T) {
	e := setup(t, newStore(goodTick, userA))
	for _, q := range []string{"?access_token=" + goodTick, "?token=" + goodTick, "?jwt=" + goodTick, "?Authorization=" + goodTick} {
		resp, cancel := e.get(t, q, map[string]string{"Authorization": "Bearer " + goodTick})
		if resp.StatusCode != 401 {
			t.Fatalf("%s: status %d, a token in the URL or a header must not authenticate", q, resp.StatusCode)
		}
		_ = resp.Body.Close()
		cancel()
	}
	if e.store.calls.Load() != 0 {
		t.Fatal("a request without a ticket parameter reached the store")
	}
	// and a good ticket with the extra parameters still works: they are ignored, not refused
	resp, cancel := e.get(t, "?ticket="+goodTick+"&access_token=whatever&x=1", map[string]string{"Authorization": "Bearer nonsense"})
	defer cancel()
	if resp.StatusCode != 200 {
		t.Fatalf("status %d", resp.StatusCode)
	}
}

func TestAFailingStoreRefusesTheConnection(t *testing.T) {
	store := newStore(goodTick, userA)
	store.err = ticket.ErrStore
	e := setup(t, store)
	resp, cancel := e.get(t, "?ticket="+goodTick, nil)
	defer cancel()
	kind, status := problemOf(t, resp)
	if status != 500 || kind != "urn:pptrade:problem:internal" {
		t.Fatalf("%d %s", status, kind)
	}
}

func TestHeartbeatEveryTwentySecondsAndTheSessionEndsAfterAnHour(t *testing.T) {
	e := setup(t, newStore(goodTick, userA))
	resp, cancel := e.get(t, "?ticket="+goodTick, nil)
	defer cancel()
	e.clk.BlockUntil(2) // the heartbeat ticker and the session timer
	r := bufio.NewReader(resp.Body)

	for i := 1; i <= 3; i++ {
		e.clk.Advance(20 * time.Second)
		name, data, err := event(t, r)
		if err != nil || name != "heartbeat" {
			t.Fatalf("beat %d: %q %v", i, name, err)
		}
		var hb struct {
			ServerTime string `json:"serverTime"`
		}
		if err := json.Unmarshal([]byte(data), &hb); err != nil {
			t.Fatal(err)
		}
		want := time.Date(2026, 1, 2, 14, 30, 0, 0, time.UTC).Add(time.Duration(i) * 20 * time.Second).Format("2006-01-02T15:04:05Z")
		if hb.ServerTime != want {
			t.Fatalf("serverTime %s, want %s", hb.ServerTime, want)
		}
	}
	// the hour: the next events are heartbeats and finally the end of the session
	go e.clk.Advance(time.Hour)
	for {
		name, data, err := event(t, r)
		if err != nil {
			t.Fatalf("the stream ended without a session-expired event: %v", err)
		}
		if name == "stream-error" {
			if !strings.Contains(data, `"code":"session-expired"`) {
				t.Fatalf("stream-error data %s", data)
			}
			break
		}
	}
	if _, err := io.ReadAll(r); err != nil {
		t.Fatal(err)
	}
}

func TestAClientThatLeavesFreesItsGoroutines(t *testing.T) {
	defer goleak.VerifyNone(t, goleak.IgnoreCurrent(), goleak.IgnoreAnyFunction("net/http.(*persistConn).readLoop"), goleak.IgnoreAnyFunction("net/http.(*persistConn).writeLoop"))
	store := newStore()
	for i := 0; i < 20; i++ {
		store.tickets["tk_"+strings.Repeat("A", 31)+string(rune('A'+i))] = userA
	}
	e := setup(t, store)
	var cancels []context.CancelFunc
	for i := 0; i < 20; i++ {
		resp, cancel := e.get(t, "?ticket=tk_"+strings.Repeat("A", 31)+string(rune('A'+i)), nil)
		if resp.StatusCode != 200 {
			t.Fatalf("status %d", resp.StatusCode)
		}
		cancels = append(cancels, cancel)
	}
	e.clk.BlockUntil(40)
	for _, c := range cancels {
		c() // the clients leave
	}
	// the server side notices and stops its timers: wait for that with the fake clock's own count, not with a sleep
	deadline := time.Now().Add(5 * time.Second)
	for e.clk.Active() > 0 {
		if time.Now().After(deadline) {
			t.Fatalf("%d timers still running after every client left", e.clk.Active())
		}
		time.Sleep(time.Millisecond)
	}
	http.DefaultClient.CloseIdleConnections()
	e.srv.Close()
}

func TestTheTicketNeverReachesALog(t *testing.T) {
	e := setup(t, newStore(goodTick, userA))
	// one request of each kind: refused for the origin, malformed, unknown, used up, store failure, and an open stream
	queries := []struct {
		q string
		h map[string]string
	}{
		{"?ticket=" + goodTick, map[string]string{"Origin": "https://evil.example"}},
		{"?ticket=" + goodTick + "x", nil},
		{"?ticket=tk_BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB&access_token=" + goodTick, nil},
	}
	failing := newStore()
	failing.err = ticket.ErrStore
	eFail := setup(t, failing)
	respFail, cancelFail := eFail.get(t, "?ticket="+goodTick, nil)
	_ = respFail.Body.Close()
	cancelFail()
	if strings.Contains(eFail.logs.String(), goodTick) || !strings.Contains(eFail.logs.String(), "store-error") {
		t.Fatalf("a store failure is logged wrongly:\n%s", eFail.logs.String())
	}
	for _, q := range queries {
		resp, cancel := e.get(t, q.q, q.h)
		_ = resp.Body.Close()
		cancel()
	}
	resp, cancel := e.get(t, "?ticket="+goodTick, nil)
	e.clk.BlockUntil(2)
	cancel()
	_ = resp.Body.Close()
	again, cancel2 := e.get(t, "?ticket="+goodTick, nil)
	_ = again.Body.Close()
	cancel2()
	logs := e.logs.String()
	for _, secret := range []string{goodTick, "tk_BBBB", "ticket=", "access_token", userA} {
		if strings.Contains(logs, secret) {
			t.Fatalf("a log line holds %q:\n%s", secret, logs)
		}
	}
	if !strings.Contains(logs, "forbidden-origin") || !strings.Contains(logs, "ticket-invalid") {
		t.Fatalf("the outcomes are not logged:\n%s", logs)
	}
}

// the identity of a connection is the ticket's value and nothing the client sends
func TestTheConnectionsUserIsTheTicketsValueAndNothingTheClientSends(t *testing.T) {
	store := newStore(goodTick, userA)
	var gotUser string
	var gotSymbols []string
	var opened atomic.Int32
	h := sse.New(sse.Options{AllowedOrigin: dashboard, Tickets: store, Clock: clock.NewFake(time.Now()), OnOpen: func(u string, s []string) {
		gotUser, gotSymbols = u, s
		opened.Add(1)
	}})
	mux := http.NewServeMux()
	mux.Handle("/stream", h)
	srv := httptest.NewServer(mux)
	t.Cleanup(srv.Close)
	ctx, cancel := context.WithCancel(context.Background())
	t.Cleanup(cancel)
	req, _ := http.NewRequestWithContext(ctx, http.MethodGet, srv.URL+"/stream?ticket="+goodTick+"&symbols=ETHUSDT,BTCUSDT&user=evil&sub=evil&userId=evil", nil)
	req.Header.Set("Origin", dashboard)
	for k, v := range map[string]string{"X-User-Id": "evil", "X-Forwarded-User": "evil", "X-Auth-Subject": "evil", "Authorization": "Bearer evil"} {
		req.Header.Set(k, v)
	}
	resp, err := http.DefaultClient.Do(req)
	if err != nil {
		t.Fatal(err)
	}
	defer func() { _ = resp.Body.Close() }()
	if resp.StatusCode != 200 || opened.Load() != 1 {
		t.Fatalf("status %d, opened %d", resp.StatusCode, opened.Load())
	}
	if gotUser != userA {
		t.Fatalf("the connection belongs to %q, want the ticket's user %q", gotUser, userA)
	}
	if strings.Join(gotSymbols, ",") != "ETHUSDT,BTCUSDT" {
		t.Fatalf("symbols %v", gotSymbols)
	}
}

// a writer that cannot flush must be refused before the ticket is taken
type noFlush struct{ http.ResponseWriter }

func TestAWriterThatCannotFlushIsRefusedBeforeTheTicketIsTaken(t *testing.T) {
	store := newStore(goodTick, userA)
	h := sse.New(sse.Options{AllowedOrigin: dashboard, Tickets: store, Clock: clock.NewFake(time.Now())})
	rec := httptest.NewRecorder()
	req := httptest.NewRequest(http.MethodGet, "/stream?ticket="+goodTick, nil)
	req.Header.Set("Origin", dashboard)
	h.ServeHTTP(noFlush{rec}, req)
	if rec.Code != 500 || store.calls.Load() != 0 {
		t.Fatalf("status %d, store calls %d", rec.Code, store.calls.Load())
	}
}

// every write has a deadline, so a client that stops reading cannot hold the goroutine for ever
type deadlineWriter struct {
	*httptest.ResponseRecorder
	mu        sync.Mutex
	deadlines []time.Time
}

func (d *deadlineWriter) SetWriteDeadline(t time.Time) error {
	d.mu.Lock()
	defer d.mu.Unlock()
	d.deadlines = append(d.deadlines, t)
	return nil
}

func TestEveryWriteGetsAFreshDeadline(t *testing.T) {
	store := newStore(goodTick, userA)
	clk := clock.NewFake(time.Date(2026, 1, 2, 14, 30, 0, 0, time.UTC))
	h := sse.New(sse.Options{AllowedOrigin: dashboard, Tickets: store, Clock: clk})
	w := &deadlineWriter{ResponseRecorder: httptest.NewRecorder()}
	ctx, cancel := context.WithCancel(context.Background())
	req := httptest.NewRequest(http.MethodGet, "/stream?ticket="+goodTick, nil).WithContext(ctx)
	req.Header.Set("Origin", dashboard)
	done := make(chan struct{})
	go func() { h.ServeHTTP(w, req); close(done) }()
	clk.BlockUntil(2)
	count := func() int { w.mu.Lock(); defer w.mu.Unlock(); return len(w.deadlines) }
	waitFor2(t, func() bool { return count() >= 1 }, "a deadline for the first write")
	clk.Advance(20 * time.Second)
	waitFor2(t, func() bool { return count() >= 2 }, "a deadline for the first heartbeat")
	clk.Advance(20 * time.Second)
	waitFor2(t, func() bool { return count() >= 3 }, "a deadline for the second heartbeat")
	cancel()
	<-done
	w.mu.Lock()
	defer w.mu.Unlock()
	for i, d := range w.deadlines {
		if d.Before(time.Now()) || d.After(time.Now().Add(10*time.Second)) {
			t.Fatalf("deadline %d is %v: not a few seconds ahead", i, d)
		}
	}
}

func waitFor2(t *testing.T, cond func() bool, what string) {
	t.Helper()
	deadline := time.Now().Add(5 * time.Second)
	for !cond() {
		if time.Now().After(deadline) {
			t.Fatalf("timed out waiting for %s", what)
		}
		time.Sleep(time.Millisecond)
	}
}

func TestClosingTheHandlerEndsEveryStreamWithAnEvent(t *testing.T) {
	store := newStore(goodTick, userA)
	clk := clock.NewFake(time.Now())
	h := sse.New(sse.Options{AllowedOrigin: dashboard, Tickets: store, Clock: clk})
	mux := http.NewServeMux()
	mux.Handle("/stream", h)
	srv := httptest.NewServer(mux)
	t.Cleanup(srv.Close)
	ctx, cancel := context.WithCancel(context.Background())
	t.Cleanup(cancel)
	req, _ := http.NewRequestWithContext(ctx, http.MethodGet, srv.URL+"/stream?ticket="+goodTick, nil)
	req.Header.Set("Origin", dashboard)
	resp, err := http.DefaultClient.Do(req)
	if err != nil {
		t.Fatal(err)
	}
	defer func() { _ = resp.Body.Close() }()
	clk.BlockUntil(2)
	h.Close()
	h.Close() // twice is fine
	r := bufio.NewReader(resp.Body)
	name, data, err := event(t, r)
	if err != nil || name != "stream-error" || !strings.Contains(data, "restarting") {
		t.Fatalf("%q %q %v", name, data, err)
	}
}

func TestAnEmptySymbolsValueMeansNoSymbols(t *testing.T) {
	e := setup(t, newStore(goodTick, userA))
	resp, cancel := e.get(t, "?ticket="+goodTick+"&symbols=", nil)
	defer cancel()
	if resp.StatusCode != 200 {
		t.Fatalf("status %d", resp.StatusCode)
	}
}

func TestPreflightAnswersForTheDashboardOnly(t *testing.T) {
	e := setup(t, newStore())
	req, _ := http.NewRequest(http.MethodOptions, e.srv.URL+"/stream", nil)
	req.Header.Set("Origin", dashboard)
	req.Header.Set("Access-Control-Request-Method", "GET")
	resp, err := http.DefaultClient.Do(req)
	if err != nil {
		t.Fatal(err)
	}
	_ = resp.Body.Close()
	if resp.StatusCode != 204 || resp.Header.Get("Access-Control-Allow-Origin") != dashboard {
		t.Fatalf("preflight %d %q", resp.StatusCode, resp.Header.Get("Access-Control-Allow-Origin"))
	}
	req2, _ := http.NewRequest(http.MethodOptions, e.srv.URL+"/stream", nil)
	req2.Header.Set("Origin", "https://evil.example")
	resp2, err := http.DefaultClient.Do(req2)
	if err != nil {
		t.Fatal(err)
	}
	_ = resp2.Body.Close()
	if resp2.StatusCode != 403 || resp2.Header.Get("Access-Control-Allow-Origin") != "" {
		t.Fatalf("another origin's preflight: %d %q", resp2.StatusCode, resp2.Header.Get("Access-Control-Allow-Origin"))
	}
	if e.store.calls.Load() != 0 {
		t.Fatal("a preflight touched the store")
	}
}

func TestOtherMethodsAreRefused(t *testing.T) {
	e := setup(t, newStore(goodTick, userA))
	for _, m := range []string{http.MethodPost, http.MethodPut, http.MethodDelete, http.MethodPatch} {
		req, _ := http.NewRequest(m, e.srv.URL+"/stream?ticket="+goodTick, nil)
		req.Header.Set("Origin", dashboard)
		resp, err := http.DefaultClient.Do(req)
		if err != nil {
			t.Fatal(err)
		}
		_ = resp.Body.Close()
		if resp.StatusCode != 405 {
			t.Fatalf("%s: %d", m, resp.StatusCode)
		}
	}
	if e.store.calls.Load() != 0 {
		t.Fatal("a refused method reached the store")
	}
}
