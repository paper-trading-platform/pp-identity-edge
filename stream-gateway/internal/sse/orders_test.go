package sse_test

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"log/slog"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"github.com/santhosh-tekuri/jsonschema/v6"
	"go.uber.org/goleak"
	"gopkg.in/yaml.v3"

	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/hub"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/orders"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/platform/clock"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/sse"
)

const (
	acctAlice = "c3d9d880-14e7-48e0-8b4e-5314ce2c2bc3"
	acctBob   = "0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d"
	acctCarol = "11111111-2222-4333-8444-555555555555"
)

func tk(i int) string { return fmt.Sprintf("tk_%032d", i) }

// fakeWriter is a response writer whose writes can be made to block, as a client that stopped reading does.
type fakeWriter struct {
	mu    sync.Mutex
	hdr   http.Header
	buf   bytes.Buffer
	stall chan struct{}
}

func newFakeWriter(stalled bool) *fakeWriter {
	w := &fakeWriter{hdr: http.Header{}}
	if stalled {
		w.stall = make(chan struct{})
	}
	return w
}

func (w *fakeWriter) Header() http.Header { return w.hdr }
func (w *fakeWriter) WriteHeader(int)     {}
func (w *fakeWriter) Flush()              {}
func (w *fakeWriter) Write(p []byte) (int, error) {
	if w.stall != nil {
		<-w.stall
	}
	w.mu.Lock()
	defer w.mu.Unlock()
	return w.buf.Write(p)
}

// release lets the blocked writes through (once).
func (w *fakeWriter) release() {
	w.mu.Lock()
	defer w.mu.Unlock()
	if w.stall != nil {
		select {
		case <-w.stall:
		default:
			close(w.stall)
		}
	}
}

func (w *fakeWriter) String() string {
	w.mu.Lock()
	defer w.mu.Unlock()
	return w.buf.String()
}

// orderIDs are the `id:` lines of the order events written so far, in order.
func (w *fakeWriter) orderIDs() []int64 {
	var ids []int64
	for _, frame := range strings.Split(w.String(), "\n\n") {
		if !strings.HasPrefix(frame, "event: order\n") {
			continue
		}
		var id int64
		for _, line := range strings.Split(frame, "\n") {
			if v, ok := strings.CutPrefix(line, "id: "); ok {
				_, _ = fmt.Sscan(v, &id)
			}
		}
		ids = append(ids, id)
	}
	return ids
}

type countingPrices struct{ slow atomic.Int32 }

func (p *countingPrices) Subscribe([]string) sse.Subscription { return noPrices{} }
func (p *countingPrices) NoteSlow()                           { p.slow.Add(1) }

type noPrices struct{}

func (noPrices) Take() []hub.Tick { return nil }
func (noPrices) Close()           {}

type ordersEnv struct {
	t      *testing.T
	router *orders.Router
	h      *sse.Handler
	prices *countingPrices
	logs   *bytes.Buffer
}

func newOrdersEnv(t *testing.T, buffer int, tickets map[string]string) *ordersEnv {
	t.Helper()
	store := newStore()
	for k, v := range tickets {
		store.tickets[k] = v
	}
	e := &ordersEnv{t: t, router: orders.NewRouter(buffer), prices: &countingPrices{}, logs: &bytes.Buffer{}}
	e.h = sse.New(sse.Options{
		AllowedOrigin: dashboard, Tickets: store, Clock: clock.NewFake(time.Date(2026, 1, 2, 14, 30, 0, 0, time.UTC)),
		Log: slog.New(slog.NewJSONHandler(e.logs, nil)), Orders: sse.FromRouter(e.router), Prices: e.prices,
	})
	t.Cleanup(e.router.Close)
	return e
}

type openConn struct {
	w      *fakeWriter
	cancel context.CancelFunc
	done   chan struct{}
}

// open serves a stream for the ticket in a goroutine; a stalled writer blocks at its very first write.
func (e *ordersEnv) open(ticket string, stalled bool) *openConn {
	e.t.Helper()
	ctx, cancel := context.WithCancel(context.Background())
	req := httptest.NewRequestWithContext(ctx, http.MethodGet, "/stream?ticket="+ticket, nil)
	req.Header.Set("Origin", dashboard)
	c := &openConn{w: newFakeWriter(stalled), cancel: cancel, done: make(chan struct{})}
	go func() {
		defer close(c.done)
		e.h.ServeHTTP(c.w, req)
	}()
	e.t.Cleanup(func() { c.close(e.t) })
	return c
}

// close ends the connection (even a stalled one) and waits for its handler to return.
func (c *openConn) close(t *testing.T) {
	t.Helper()
	c.cancel()
	c.w.release()
	select {
	case <-c.done:
	case <-time.After(5 * time.Second):
		t.Error("the handler did not return")
	}
}

func (c *openConn) ended() bool {
	select {
	case <-c.done:
		return true
	default:
		return false
	}
}

func orderRecord(account string, seq int64) (key, value string) {
	return account, fmt.Sprintf(`{"eventId":"bc3dcffb-6fc6-4e66-ae90-b89763b58fb3","type":"OrderFilled","version":1,"occurredAt":"2026-01-02T03:04:06Z","payload":{"orderId":"a1dd3a28-8c9b-4c8c-8e5b-07b900353111","accountId":%q,"symbol":"BTCUSDT","side":"buy","orderType":"limit","sequence":%d,"fillId":"a961732c-6b0c-446b-bff5-6e7fbf4d2d08","price":"64999.00000000","quantity":"0.01000000","notional":"649.990000"}}`, account, seq)
}

// route decodes a record like the consumer does and hands it to the router.
func (e *ordersEnv) route(account string, seq int64) {
	e.t.Helper()
	k, v := orderRecord(account, seq)
	ev, reason := orders.Decode([]byte(k), []byte(v))
	if reason != orders.OK {
		e.t.Fatalf("the test record was skipped as %q", reason)
	}
	e.router.Route(ev)
}

func (e *ordersEnv) waitConnections(n int) {
	e.t.Helper()
	waitFor(e.t, func() bool { return e.router.Stats().Connections == n }, fmt.Sprintf("%d registered connections", n))
}

func waitIDs(t *testing.T, c *openConn, want ...int64) {
	t.Helper()
	waitFor(t, func() bool { return len(c.w.orderIDs()) >= len(want) }, fmt.Sprintf("%d order events", len(want)))
	got := c.w.orderIDs()
	if fmt.Sprint(got) != fmt.Sprint(want) {
		t.Fatalf("order events %v, want %v", got, want)
	}
}

func noIDs(t *testing.T, c *openConn, what string) {
	t.Helper()
	if got := c.w.orderIDs(); len(got) != 0 {
		t.Fatalf("%s got order events %v", what, got)
	}
}

// checkLeaks fails the test if a goroutine it started is still running at the end. It is registered first, so that it runs after the
// cleanups that close the connections.
func checkLeaks(t *testing.T) {
	t.Helper()
	opts := []goleak.Option{goleak.IgnoreCurrent(), goleak.IgnoreAnyFunction("net/http.(*persistConn).readLoop"), goleak.IgnoreAnyFunction("net/http.(*persistConn).writeLoop")}
	t.Cleanup(func() { goleak.VerifyNone(t, opts...) })
}

// Check 2: ownership. The user is the ticket's, and an event reaches that user's connections only.
func TestAnOrderEventReachesTheOwnersConnectionsAndNobodyElses(t *testing.T) {
	checkLeaks(t)
	e := newOrdersEnv(t, 16, map[string]string{tk(1): acctAlice, tk(2): acctAlice, tk(3): acctBob})
	a1, a2, b := e.open(tk(1), false), e.open(tk(2), false), e.open(tk(3), false)
	e.waitConnections(3)
	e.route(acctAlice, 1)
	e.route(acctBob, 100)
	e.route(acctAlice, 2)
	e.route(acctCarol, 7) // no connection: goes nowhere
	waitIDs(t, a1, 1, 2)
	waitIDs(t, a2, 1, 2)
	waitIDs(t, b, 100)
	// a connection that closed gets nothing more, and its registration is gone
	a2.close(t)
	e.waitConnections(2)
	before := a2.w.String()
	e.route(acctAlice, 3)
	waitIDs(t, a1, 1, 2, 3)
	if a2.w.String() != before {
		t.Fatal("a connection that had closed was written to")
	}
	b.close(t)
	a1.close(t)
	e.waitConnections(0)
	e.route(acctAlice, 4) // nobody is registered: nothing happens
}

// Order events do not need symbols: this connection has none and no price ticker, and still gets them.
func TestAConnectionWithNoSymbolsStillGetsOrderEvents(t *testing.T) {
	checkLeaks(t)
	e := newOrdersEnv(t, 16, map[string]string{tk(1): acctAlice})
	c := e.open(tk(1), false)
	e.waitConnections(1)
	e.route(acctAlice, 1)
	waitIDs(t, c, 1)
}

// Check 3 helpers: the contract files, read from ../../../../contracts.
func contractFile(parts ...string) string {
	return filepath.Join(append([]string{"..", "..", "..", "..", "contracts"}, parts...)...)
}

func readJSON(t *testing.T, path string) any {
	t.Helper()
	f, err := os.Open(path)
	if err != nil {
		t.Fatal(err)
	}
	defer func() { _ = f.Close() }()
	v, err := jsonschema.UnmarshalJSON(f)
	if err != nil {
		t.Fatalf("%s: %v", path, err)
	}
	return v
}

func compileSchemas(t *testing.T) (orderEvents, streamOrder *jsonschema.Schema) {
	t.Helper()
	c := jsonschema.NewCompiler()
	c.AssertFormat()
	for _, id := range []string{"order-events.v1.schema.json", "common.schema.json"} {
		if err := c.AddResource("https://pp-trade.local/contracts/events/schemas/"+id, readJSON(t, contractFile("events", "schemas", id))); err != nil {
			t.Fatal(err)
		}
	}
	// the OrderStreamEvent schema of stream.yaml, through YAML -> JSON
	raw, err := os.ReadFile(contractFile("openapi", "stream.yaml"))
	if err != nil {
		t.Fatal(err)
	}
	var doc struct {
		Components struct {
			Schemas map[string]any `yaml:"schemas"`
		} `yaml:"components"`
	}
	if err := yaml.Unmarshal(raw, &doc); err != nil {
		t.Fatal(err)
	}
	schema, ok := doc.Components.Schemas["OrderStreamEvent"]
	if !ok {
		t.Fatal("stream.yaml has no OrderStreamEvent")
	}
	asJSON, err := json.Marshal(schema)
	if err != nil {
		t.Fatal(err)
	}
	parsed, err := jsonschema.UnmarshalJSON(bytes.NewReader(asJSON))
	if err != nil {
		t.Fatal(err)
	}
	if err := c.AddResource("https://pp-trade.local/contracts/openapi/stream-order.json", parsed); err != nil {
		t.Fatal(err)
	}
	orderEvents, err = c.Compile("https://pp-trade.local/contracts/events/schemas/order-events.v1.schema.json")
	if err != nil {
		t.Fatal(err)
	}
	streamOrder, err = c.Compile("https://pp-trade.local/contracts/openapi/stream-order.json")
	if err != nil {
		t.Fatal(err)
	}
	return orderEvents, streamOrder
}

// frames returns the events written so far, each as its lines.
func (w *fakeWriter) frames(name string) [][]string {
	var out [][]string
	for _, frame := range strings.Split(w.String(), "\n\n") {
		if strings.HasPrefix(frame, "event: "+name+"\n") {
			out = append(out, strings.Split(frame, "\n"))
		}
	}
	return out
}

// Check 3: the bytes on the wire.
func TestAnOrderEventIsWrittenExactlyAsTheContractSays(t *testing.T) {
	checkLeaks(t)
	orderSchema, streamSchema := compileSchemas(t)
	e := newOrdersEnv(t, 16, map[string]string{tk(1): acctAlice})
	c := e.open(tk(1), false)
	e.waitConnections(1)

	// unusual spacing and key order in the payload, which must come out identical
	payload := `{ "sequence" :7,"accountId":"` + acctAlice + `" ,	"symbol":"BTCUSDT","orderId":"a1dd3a28-8c9b-4c8c-8e5b-07b900353111","side":"buy","orderType":"market", "fillId":"a961732c-6b0c-446b-bff5-6e7fbf4d2d08","price":"1.00000000","quantity":"1.00000000","notional":"1.000000" }`
	record := `{"payload":` + payload + `,"type":"OrderFilled","eventId":"bc3dcffb-6fc6-4e66-ae90-b89763b58fb3","version":1,"occurredAt":"2026-01-02T03:04:06Z"}`
	ev, reason := orders.Decode([]byte(acctAlice), []byte(record))
	if reason != orders.OK {
		t.Fatal(reason)
	}
	e.router.Route(ev)
	waitIDs(t, c, 7)
	want := "event: order\nid: 7\ndata: {\"sequence\":7,\"type\":\"OrderFilled\",\"payload\":" + payload + "}\n\n"
	if !strings.Contains(c.w.String(), want) {
		t.Fatalf("the stream does not hold exactly\n%q\ngot\n%q", want, c.w.String())
	}
	// the record is a contract event, and the data is the contract's OrderStreamEvent with the same payload
	var parsed any
	if err := json.Unmarshal([]byte(record), &parsed); err != nil {
		t.Fatal(err)
	}
	if err := orderSchema.Validate(parsed); err != nil {
		t.Fatalf("the record is not an order-events v1 event: %v", err)
	}
	data := strings.TrimSuffix(strings.TrimPrefix(want[strings.Index(want, "data: ")+len("data: "):], ""), "\n\n")
	dataJSON, err := jsonschema.UnmarshalJSON(strings.NewReader(data))
	if err != nil {
		t.Fatal(err)
	}
	if err := streamSchema.Validate(dataJSON); err != nil {
		t.Fatalf("the data is not an OrderStreamEvent: %v", err)
	}
}

// Check 3, for the four contract examples (pretty-printed, so their payloads have line breaks, which an SSE data line cannot hold).
func TestEveryContractExampleIsWrittenAsOneValidOrderStreamEvent(t *testing.T) {
	checkLeaks(t)
	orderSchema, streamSchema := compileSchemas(t)
	files, err := filepath.Glob(contractFile("events", "examples", "order-events.v1", "valid", "*.json"))
	if err != nil || len(files) != 4 {
		t.Fatalf("examples %v %v", files, err)
	}
	e := newOrdersEnv(t, 16, map[string]string{tk(1): "c3d9d880-14e7-48e0-8b4e-5314ce2c2bc3"})
	c := e.open(tk(1), false)
	e.waitConnections(1)
	for i, f := range files {
		raw, err := os.ReadFile(f)
		if err != nil {
			t.Fatal(err)
		}
		if err := orderSchema.Validate(readJSON(t, f)); err != nil {
			t.Fatalf("%s: %v", f, err)
		}
		ev, reason := orders.Decode([]byte("c3d9d880-14e7-48e0-8b4e-5314ce2c2bc3"), raw)
		if reason != orders.OK {
			t.Fatalf("%s: skipped as %q", f, reason)
		}
		e.router.Route(ev)
		waitFor(t, func() bool { return len(c.w.frames("order")) == i+1 }, "the example on the wire")
		lines := c.w.frames("order")[i]
		if len(lines) != 3 || !strings.HasPrefix(lines[1], "id: ") || !strings.HasPrefix(lines[2], "data: ") {
			t.Fatalf("%s: the frame is not event, id and one data line: %q", f, lines)
		}
		data := strings.TrimPrefix(lines[2], "data: ")
		dataJSON, err := jsonschema.UnmarshalJSON(strings.NewReader(data))
		if err != nil {
			t.Fatalf("%s: %v", f, err)
		}
		if err := streamSchema.Validate(dataJSON); err != nil {
			t.Fatalf("%s: %v", f, err)
		}
		var out struct {
			Sequence int64           `json:"sequence"`
			Type     string          `json:"type"`
			Payload  json.RawMessage `json:"payload"`
		}
		var in struct {
			Type    string          `json:"type"`
			Payload json.RawMessage `json:"payload"`
		}
		if err := json.Unmarshal([]byte(data), &out); err != nil || json.Unmarshal(raw, &in) != nil {
			t.Fatal(err)
		}
		var compact bytes.Buffer
		if err := json.Compact(&compact, in.Payload); err != nil {
			t.Fatal(err)
		}
		if string(out.Payload) != compact.String() || out.Type != in.Type || lines[1] != fmt.Sprintf("id: %d", out.Sequence) {
			t.Fatalf("%s: the data %s does not carry the record's payload", f, data)
		}
	}
}

// Check 5, first half: a connection that is not read keeps all its events, in order, and delivers them once it reads. The writer is
// blocked from its very first write, so this also shows that a connection registers before anything is written to it.
func TestTwoHundredEventsToAConnectionThatIsNotReadAreAllWrittenInOrder(t *testing.T) {
	checkLeaks(t)
	e := newOrdersEnv(t, 256, map[string]string{tk(1): acctAlice})
	c := e.open(tk(1), true)
	e.waitConnections(1)
	var want []int64
	for i := int64(1); i <= 200; i++ {
		e.route(acctAlice, i)
		want = append(want, i)
	}
	c.w.release()
	waitIDs(t, c, want...)
	if strings.Contains(c.w.String(), "stream-error") {
		t.Fatal("the connection was ended")
	}
	if e.router.Stats().Overflows != 0 || e.prices.slow.Load() != 0 {
		t.Fatalf("overflows %d, slow %d", e.router.Stats().Overflows, e.prices.slow.Load())
	}
}

// Check 5, second half: a full buffer ends that connection with the contract's slow-consumer error, and nobody else.
func TestAFullBufferEndsThatConnectionWithASlowConsumerErrorAndOthersKeepReceiving(t *testing.T) {
	checkLeaks(t)
	e := newOrdersEnv(t, 8, map[string]string{tk(1): acctAlice, tk(2): acctBob})
	alice := e.open(tk(1), true)
	bob := e.open(tk(2), false)
	e.waitConnections(2)
	for i := int64(1); i <= 8; i++ {
		e.route(acctAlice, i)
	}
	if e.router.Stats().Overflows != 0 {
		t.Fatal("overflowed within the buffer")
	}
	e.route(acctAlice, 9) // the 9th does not fit
	if e.router.Stats().Overflows != 1 {
		t.Fatalf("overflows %d after the 9th event", e.router.Stats().Overflows)
	}
	e.route(acctBob, 1)
	e.route(acctBob, 2)
	waitIDs(t, bob, 1, 2)

	alice.w.release() // the client reads again
	waitFor(t, alice.ended, "the overflowing connection to end")
	out := alice.w.String()
	if !strings.Contains(out, "event: stream-error\ndata: {\"code\":\"slow-consumer\",\"message\":") {
		t.Fatalf("no slow-consumer error event in\n%s", out)
	}
	if strings.Contains(out, "event: order") {
		t.Fatalf("an order event was written to a connection that was ended for falling behind:\n%s", out)
	}
	if e.prices.slow.Load() != 1 {
		t.Fatalf("slow disconnects counted: %d", e.prices.slow.Load())
	}
	e.waitConnections(1) // Bob's only
	e.route(acctBob, 3)
	waitIDs(t, bob, 1, 2, 3)
	if bob.ended() {
		t.Fatal("Bob's connection ended")
	}
}

// Check 7: one stalled connection must not delay another user's events. The writer of Alice's connection is blocked; the consumer
// side (this goroutine, like the Kafka loop) keeps routing, and Bob's events arrive.
func TestAStalledConnectionDoesNotDelayAnotherUsersEvents(t *testing.T) {
	checkLeaks(t)
	e := newOrdersEnv(t, 64, map[string]string{tk(1): acctAlice, tk(2): acctBob})
	alice := e.open(tk(1), true)
	bob := e.open(tk(2), false)
	e.waitConnections(2)
	routed := make(chan struct{})
	go func() {
		defer close(routed)
		for i := int64(1); i <= 5; i++ {
			e.route(acctAlice, i)
		}
		for i := int64(1); i <= 3; i++ {
			e.route(acctBob, i)
		}
	}()
	// released at the end whatever happens, so that a failing run does not hang on the blocked goroutine
	t.Cleanup(func() { alice.w.release(); <-routed })
	start := time.Now()
	waitIDs(t, bob, 1, 2, 3)
	if took := time.Since(start); took > 500*time.Millisecond { // a tight bound: Bob is never queued behind Alice's stalled writer
		t.Fatalf("Bob's events took %v while Alice's writer was stalled", took)
	}
	if alice.ended() {
		t.Fatal("Alice's connection ended")
	}
	noIDs(t, alice, "a stalled connection")
}
