package hub

import (
	"fmt"
	"runtime"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"go.uber.org/goleak"
)

func tick(symbol string, seq int64) Tick {
	return Tick{Symbol: symbol, Price: "65432.10987654", TsUs: 1767364200000000 + seq, Seq: seq, Dataset: "d1"}
}

// drain takes everything waiting in the client's queue.
func drain(c *Client) []Tick {
	var out []Tick
	for {
		select {
		case t := <-c.Events():
			out = append(out, t)
		default:
			return out
		}
	}
}

// stepClock is a clock the test moves by hand.
type stepClock struct {
	mu sync.Mutex
	t  time.Time
}

func (c *stepClock) now() time.Time {
	c.mu.Lock()
	defer c.mu.Unlock()
	return c.t
}

func (c *stepClock) advance(d time.Duration) {
	c.mu.Lock()
	c.t = c.t.Add(d)
	c.mu.Unlock()
}

func TestATickReachesExactlyTheClientsSubscribedToItsSymbol(t *testing.T) {
	h := New()
	btc := h.Subscribe([]string{"BTCUSDT"}, 8)
	eth := h.Subscribe([]string{"ETHUSDT"}, 8)
	both := h.Subscribe([]string{"BTCUSDT", "ETHUSDT"}, 8)
	none := h.Subscribe(nil, 8)
	h.Publish(tick("BTCUSDT", 1))
	h.Publish(tick("ETHUSDT", 1))
	h.Publish(tick("SOLUSDT", 1)) // nobody follows it
	if got := drain(btc); len(got) != 1 || got[0].Symbol != "BTCUSDT" {
		t.Fatalf("btc client: %v", got)
	}
	if got := drain(eth); len(got) != 1 || got[0].Symbol != "ETHUSDT" {
		t.Fatalf("eth client: %v", got)
	}
	if got := drain(both); len(got) != 2 {
		t.Fatalf("a client of two symbols got %v", got)
	}
	if got := drain(none); len(got) != 0 {
		t.Fatalf("a client with no symbols got %v", got)
	}
}

func TestPricesPassThroughAsTheStringsTheyAre(t *testing.T) {
	h := New()
	c := h.Subscribe([]string{"BTCUSDT"}, 4)
	h.Publish(Tick{Symbol: "BTCUSDT", Price: "0.10000000", TsUs: 5, Seq: 9})
	got := drain(c)
	if len(got) != 1 || got[0].Price != "0.10000000" || got[0].Seq != 9 || got[0].TsUs != 5 {
		t.Fatalf("%+v", got)
	}
}

func TestAClosedClientGetsNothingAndLeavesNoTrace(t *testing.T) {
	h := New()
	c := h.Subscribe([]string{"BTCUSDT", "ETHUSDT"}, 8)
	other := h.Subscribe([]string{"BTCUSDT"}, 8)
	c.Close()
	c.Close() // twice is fine
	h.Publish(tick("BTCUSDT", 1))
	if got := drain(c); len(got) != 0 {
		t.Fatalf("a closed client received %v", got)
	}
	if len(drain(other)) != 1 {
		t.Fatal("the other client lost its tick")
	}
	if h.Clients() != 1 || h.Symbols() != 1 {
		t.Fatalf("clients %d, symbols %d: the closed client left entries", h.Clients(), h.Symbols())
	}
	other.Close()
	if h.Clients() != 0 || h.Symbols() != 0 {
		t.Fatalf("clients %d, symbols %d after everybody left", h.Clients(), h.Symbols())
	}
}

func TestALateOrRepeatedTickIsNotDeliveredAgain(t *testing.T) {
	h := New()
	c := h.Subscribe([]string{"BTCUSDT", "ETHUSDT"}, 16)
	for _, seq := range []int64{5, 6, 6, 4, 7, 5, 8} {
		h.Publish(tick("BTCUSDT", seq))
	}
	h.Publish(tick("ETHUSDT", 1)) // another symbol has its own sequence
	var seqs []int64
	for _, got := range drain(c) {
		if got.Symbol == "BTCUSDT" {
			seqs = append(seqs, got.Seq)
		}
	}
	if fmt.Sprint(seqs) != "[5 6 7 8]" {
		t.Fatalf("delivered %v, want [5 6 7 8]", seqs)
	}
}

// the replay starts again: seq restarts at 1, or the dataset changes. A connection that lives for an hour must not go silent.
func TestAReplayRestartDoesNotSilenceALongLivedConnection(t *testing.T) {
	h := New()
	c := h.Subscribe([]string{"BTCUSDT"}, 4096)
	for seq := int64(1); seq <= 5000; seq++ {
		h.Publish(tick("BTCUSDT", seq))
	}
	drain(c)
	h.Publish(tick("BTCUSDT", 1)) // the same dataset replayed from the start: 4999 behind
	h.Publish(tick("BTCUSDT", 2))
	if got := drain(c); len(got) != 2 || got[0].Seq != 1 || got[1].Seq != 2 {
		t.Fatalf("after a restart the connection received %v, want the new run's ticks", got)
	}
	// another dataset starting low, only a few ticks behind
	h.Publish(Tick{Symbol: "BTCUSDT", Price: "1.00000000", TsUs: 9, Seq: 1, Dataset: "d2"})
	if got := drain(c); len(got) != 1 || got[0].Dataset != "d2" {
		t.Fatalf("a new dataset was dropped: %v", got)
	}
	// and redeliveries close behind are still dropped
	h.Publish(Tick{Symbol: "BTCUSDT", Price: "1.00000000", TsUs: 9, Seq: 5, Dataset: "d2"})
	h.Publish(Tick{Symbol: "BTCUSDT", Price: "1.00000000", TsUs: 9, Seq: 4, Dataset: "d2"})
	if got := drain(c); len(got) != 1 || got[0].Seq != 5 {
		t.Fatalf("got %v, want only seq 5 (4 is a redelivery)", got)
	}
}

func TestOrderPerSymbolHoldsUnder50PublishersAnd200Clients(t *testing.T) {
	defer goleak.VerifyNone(t)
	h := New()
	const clients, publishers, perPublisher = 200, 50, 100
	var cs []*Client
	for i := 0; i < clients; i++ {
		cs = append(cs, h.Subscribe([]string{"BTCUSDT"}, publishers*perPublisher+10))
	}
	var wg sync.WaitGroup
	for p := 0; p < publishers; p++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			for i := 1; i <= perPublisher; i++ {
				h.Publish(tick("BTCUSDT", int64(i*publishers+p))) // interleaved: every publisher's numbers are mixed with the others'
			}
		}()
	}
	wg.Wait()
	for n, c := range cs {
		got := drain(c)
		if len(got) == 0 {
			t.Fatalf("client %d received nothing", n)
		}
		for i := 1; i < len(got); i++ {
			if got[i].Seq <= got[i-1].Seq && got[i-1].Seq-got[i].Seq < SeqWindow {
				t.Fatalf("client %d: seq %d after %d: a client must never see an older tick right after a newer one", n, got[i].Seq, got[i-1].Seq)
			}
		}
	}
	for _, c := range cs {
		c.Close()
	}
}

// Subscribe, Close and Publish all racing: nothing panics, nothing deadlocks and the counters come back to zero (run with -race)
func TestSubscribeCloseAndPublishRaceWithoutHarm(t *testing.T) {
	defer goleak.VerifyNone(t)
	h := New()
	stop := make(chan struct{})
	var pubs sync.WaitGroup
	for p := 0; p < 8; p++ {
		pubs.Add(1)
		go func() {
			defer pubs.Done()
			for i := int64(1); ; i++ {
				select {
				case <-stop:
					return
				default:
					h.Publish(tick("BTCUSDT", i))
					h.Publish(tick("ETHUSDT", i))
				}
			}
		}()
	}
	var churn sync.WaitGroup
	for w := 0; w < 16; w++ {
		churn.Add(1)
		go func() {
			defer churn.Done()
			for i := 0; i < 300; i++ {
				c := h.Subscribe([]string{"BTCUSDT", "ETHUSDT"}, 4)
				drain(c)
				if i%2 == 0 {
					go c.Close() // closed from another goroutine, racing the publishers and this one
				}
				c.Close()
			}
		}()
	}
	churn.Wait()
	close(stop)
	pubs.Wait()
	if h.Clients() != 0 || h.Symbols() != 0 {
		t.Fatalf("clients %d, symbols %d after every client closed", h.Clients(), h.Symbols())
	}
}

// one client that never reads is dropped after the grace, and 199 others keep every tick
func TestAStalledClientIsDroppedAfterTheGraceAndTheOthersDoNotNotice(t *testing.T) {
	defer goleak.VerifyNone(t)
	clk := &stepClock{t: time.Date(2026, 1, 2, 14, 30, 0, 0, time.UTC)}
	h := NewWith(clk.now, 2*time.Second)
	stalled := h.Subscribe([]string{"BTCUSDT"}, 2)
	const healthy, ticks = 199, 2000
	results := make([][]int64, healthy)
	var wg sync.WaitGroup
	for i := 0; i < healthy; i++ {
		c := h.Subscribe([]string{"BTCUSDT"}, ticks+8) // room for every tick: only the stalled client can be full
		wg.Add(1)
		go func() {
			defer wg.Done()
			for len(results[i]) < ticks {
				select {
				case tk := <-c.Events():
					results[i] = append(results[i], tk.Seq)
				case <-c.Slow():
					return
				case <-time.After(10 * time.Second):
					return
				}
			}
			c.Close()
		}()
	}
	slowAfter := -1
	for i := 1; i <= ticks; i++ {
		before := time.Now()
		h.Publish(tick("BTCUSDT", int64(i)))
		if d := time.Since(before); d > 500*time.Millisecond {
			t.Fatalf("Publish %d took %v: a stalled client must not delay it", i, d)
		}
		clk.advance(time.Second) // one second of the stalled client's queue being full per tick
		if slowAfter < 0 {
			select {
			case <-stalled.Slow():
				slowAfter = i
			default:
			}
		}
	}
	wg.Wait()
	if slowAfter != 5 { // ticks 1 and 2 fill its queue, tick 3 finds it full (the grace starts), tick 5 is 2 s later
		t.Fatalf("the stalled client was dropped after tick %d, want 5", slowAfter)
	}
	for i, seqs := range results {
		if len(seqs) != ticks {
			t.Fatalf("healthy client %d received %d of %d ticks", i, len(seqs), ticks)
		}
		for j := 1; j < len(seqs); j++ {
			if seqs[j] != seqs[j-1]+1 {
				t.Fatalf("healthy client %d: seq %d after %d", i, seqs[j], seqs[j-1])
			}
		}
	}
	if h.SlowDisconnects() != 1 {
		t.Fatalf("%d slow disconnects, want exactly the one stalled client", h.SlowDisconnects())
	}
}

// a burst fills a queue for a moment: nobody who is still reading is disconnected for it
func TestABurstThatFillsAQueueDoesNotDisconnectAClientThatIsReading(t *testing.T) {
	clk := &stepClock{t: time.Date(2026, 1, 2, 14, 30, 0, 0, time.UTC)}
	h := NewWith(clk.now, 2*time.Second)
	c := h.Subscribe([]string{"BTCUSDT"}, 64)
	for i := int64(1); i <= 1000; i++ { // a batch from the broker, back to back, nobody has read yet
		h.Publish(tick("BTCUSDT", i))
	}
	select {
	case <-c.Slow():
		t.Fatal("a burst disconnected the client")
	default:
	}
	got := drain(c) // the client now reads what fits
	if len(got) != 64 || h.DroppedTicks() != 1000-64 {
		t.Fatalf("got %d ticks, %d dropped", len(got), h.DroppedTicks())
	}
	clk.advance(time.Hour)
	h.Publish(tick("BTCUSDT", 1001)) // and the client keeps getting prices afterwards
	if got := drain(c); len(got) != 1 || got[0].Seq != 1001 {
		t.Fatalf("after the burst: %v", got)
	}
	select {
	case <-c.Slow():
		t.Fatal("the client was marked slow")
	default:
	}
}

func TestAPublishNeverBlocksOnAFullQueue(t *testing.T) {
	clk := &stepClock{t: time.Date(2026, 1, 2, 14, 30, 0, 0, time.UTC)}
	h := NewWith(clk.now, time.Second)
	c := h.Subscribe([]string{"BTCUSDT"}, 1)
	done := make(chan struct{})
	go func() {
		for i := 1; i <= 100; i++ {
			h.Publish(tick("BTCUSDT", int64(i)))
			clk.advance(time.Second)
		}
		close(done)
	}()
	select {
	case <-done:
	case <-time.After(5 * time.Second):
		t.Fatal("Publish blocked on a client whose queue was full")
	}
	select {
	case <-c.Slow():
	default:
		t.Fatal("the client was not marked slow")
	}
}

func TestPublishStartsNoGoroutines(t *testing.T) {
	h := New()
	for i := 0; i < 50; i++ {
		h.Subscribe([]string{"BTCUSDT"}, 1<<12)
	}
	base := runtime.NumGoroutine()
	var peak atomic.Int64
	stop := make(chan struct{})
	sampled := make(chan struct{})
	go func() {
		defer close(sampled)
		for {
			select {
			case <-stop:
				return
			default:
				if n := int64(runtime.NumGoroutine()); n > peak.Load() {
					peak.Store(n)
				}
			}
		}
	}()
	for i := int64(1); i <= 2000; i++ {
		h.Publish(tick("BTCUSDT", i))
	}
	close(stop)
	<-sampled
	if peak.Load() > int64(base)+2 { // the sampler itself is one
		t.Fatalf("goroutines grew from %d to %d while publishing", base, peak.Load())
	}
}

func BenchmarkPublishTo1000Subscribers(b *testing.B) {
	h := New()
	var cs []*Client
	for i := 0; i < 1000; i++ {
		cs = append(cs, h.Subscribe([]string{"BTCUSDT"}, 1024))
	}
	b.ResetTimer()
	for i := 1; i <= b.N; i++ {
		h.Publish(tick("BTCUSDT", int64(i)))
		if i%512 == 0 { // the readers keep up
			b.StopTimer()
			for _, c := range cs {
				drain(c)
			}
			b.StartTimer()
		}
	}
	b.StopTimer()
	for _, c := range cs {
		c.Close()
	}
}
