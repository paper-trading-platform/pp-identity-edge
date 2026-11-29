package hub

import (
	"fmt"
	"runtime"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"go.uber.org/goleak"
)

func tick(symbol string, seq int64) Tick {
	return Tick{Symbol: symbol, Price: "65432.10987654", TsUs: 1767364200000000 + seq, Seq: seq, Dataset: "d1"}
}

// drain takes what the client has pending (the newest tick of each symbol).
func drain(c *Client) []Tick { return c.Take() }

func TestATickReachesExactlyTheClientsSubscribedToItsSymbol(t *testing.T) {
	h := New()
	btc := h.Subscribe([]string{"BTCUSDT"})
	eth := h.Subscribe([]string{"ETHUSDT"})
	both := h.Subscribe([]string{"BTCUSDT", "ETHUSDT"})
	none := h.Subscribe(nil)
	h.Publish(tick("BTCUSDT", 1))
	h.Publish(tick("ETHUSDT", 1))
	h.Publish(tick("SOLUSDT", 1)) // nobody follows it
	if got := drain(btc); len(got) != 1 || got[0].Symbol != "BTCUSDT" {
		t.Fatalf("btc client: %v", got)
	}
	if got := drain(eth); len(got) != 1 || got[0].Symbol != "ETHUSDT" {
		t.Fatalf("eth client: %v", got)
	}
	if got := drain(both); len(got) != 2 || got[0].Symbol != "BTCUSDT" || got[1].Symbol != "ETHUSDT" {
		t.Fatalf("a client of two symbols got %v (want both, in symbol order)", got)
	}
	if got := drain(none); len(got) != 0 {
		t.Fatalf("a client with no symbols got %v", got)
	}
}

func TestPricesPassThroughAsTheStringsTheyAre(t *testing.T) {
	h := New()
	c := h.Subscribe([]string{"BTCUSDT"})
	h.Publish(Tick{Symbol: "BTCUSDT", Price: "0.10000000", TsUs: 5, Seq: 9})
	got := drain(c)
	if len(got) != 1 || got[0].Price != "0.10000000" || got[0].Seq != 9 || got[0].TsUs != 5 {
		t.Fatalf("%+v", got)
	}
}

// E5.4: many ticks of one symbol leave only the newest one pending, and Take empties the slot.
func TestOnlyTheNewestTickOfASymbolStaysPending(t *testing.T) {
	h := New()
	c := h.Subscribe([]string{"BTCUSDT", "ETHUSDT"})
	for seq := int64(1); seq <= 1000; seq++ {
		h.Publish(tick("BTCUSDT", seq))
	}
	h.Publish(tick("ETHUSDT", 7))
	got := drain(c)
	if len(got) != 2 || got[0].Symbol != "BTCUSDT" || got[0].Seq != 1000 || got[1].Symbol != "ETHUSDT" || got[1].Seq != 7 {
		t.Fatalf("pending %v, want BTC seq 1000 and ETH seq 7", got)
	}
	if h.DroppedTicks() != 999 {
		t.Fatalf("%d conflated ticks, want 999", h.DroppedTicks())
	}
	if again := drain(c); len(again) != 0 {
		t.Fatalf("a second Take returned %v: the slots must be empty", again)
	}
	h.Publish(tick("BTCUSDT", 1001))
	if got := drain(c); len(got) != 1 || got[0].Seq != 1001 {
		t.Fatalf("after a Take the next tick is pending again: %v", got)
	}
}

func TestAClosedClientGetsNothingAndLeavesNoTrace(t *testing.T) {
	h := New()
	c := h.Subscribe([]string{"BTCUSDT", "ETHUSDT"})
	other := h.Subscribe([]string{"BTCUSDT"})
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

// a late or repeated tick never replaces a newer pending tick, nor comes back after it was taken
func TestALateOrRepeatedTickNeverReplacesANewerOne(t *testing.T) {
	h := New()
	c := h.Subscribe([]string{"BTCUSDT"})
	h.Publish(tick("BTCUSDT", 8))
	h.Publish(tick("BTCUSDT", 5)) // late, while 8 is pending
	h.Publish(tick("BTCUSDT", 8)) // repeated
	if got := drain(c); len(got) != 1 || got[0].Seq != 8 {
		t.Fatalf("pending %v, want only seq 8", got)
	}
	h.Publish(tick("BTCUSDT", 6)) // late, after 8 was taken
	h.Publish(tick("BTCUSDT", 8)) // repeated, after it was taken
	if got := drain(c); len(got) != 0 {
		t.Fatalf("a tick already seen came back: %v", got)
	}
	h.Publish(tick("BTCUSDT", 9))
	if got := drain(c); len(got) != 1 || got[0].Seq != 9 {
		t.Fatalf("%v", got)
	}
}

// the replay starts again: seq restarts at 1, or the dataset changes. A connection that lives for an hour must not go silent.
func TestAReplayRestartDoesNotSilenceALongLivedConnection(t *testing.T) {
	h := New()
	c := h.Subscribe([]string{"BTCUSDT"})
	for seq := int64(1); seq <= 5000; seq++ {
		h.Publish(tick("BTCUSDT", seq))
	}
	drain(c)
	h.Publish(tick("BTCUSDT", 1)) // the same dataset replayed from the start: 4999 behind
	h.Publish(tick("BTCUSDT", 2))
	if got := drain(c); len(got) != 1 || got[0].Seq != 2 {
		t.Fatalf("after a restart the connection holds %v, want the new run's newest tick (seq 2)", got)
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

// a client that never takes anything holds at most one tick per subscribed symbol, however many are published
func TestMemoryPerClientDoesNotGrowWithTheTicksPublished(t *testing.T) {
	h := New()
	c := h.Subscribe([]string{"BTCUSDT", "ETHUSDT"})
	for seq := int64(1); seq <= 100000; seq++ {
		h.Publish(tick("BTCUSDT", seq))
		h.Publish(tick("ETHUSDT", seq))
	}
	if n := c.Pending(); n != 2 {
		t.Fatalf("%d pending ticks after 200,000 published, want 2", n)
	}
}

// the stalled-client rule moved to the writer (the write deadline): the hub only counts what the writer reports
func TestNoteSlowIsCounted(t *testing.T) {
	h := New()
	h.NoteSlow()
	if h.SlowDisconnects() != 1 {
		t.Fatalf("%d slow disconnects", h.SlowDisconnects())
	}
}

func TestOrderPerSymbolHoldsUnder50PublishersAnd200Clients(t *testing.T) {
	defer goleak.VerifyNone(t)
	h := New()
	const clients, publishers, perPublisher = 200, 50, 100
	var cs []*Client
	for i := 0; i < clients; i++ {
		cs = append(cs, h.Subscribe([]string{"BTCUSDT"}))
	}
	var wg sync.WaitGroup
	var next atomic.Int64
	for p := 0; p < publishers; p++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			for i := 0; i < perPublisher; i++ {
				h.Publish(tick("BTCUSDT", next.Add(1)))
			}
		}()
	}
	// readers take while the publishers run: a client never sees seq go backwards
	var rg sync.WaitGroup
	for _, c := range cs {
		rg.Add(1)
		go func() {
			defer rg.Done()
			var last int64
			for i := 0; i < 200; i++ {
				for _, tk := range c.Take() {
					if tk.Seq <= last {
						t.Errorf("seq went backwards: %d after %d", tk.Seq, last)
						return
					}
					last = tk.Seq
				}
				runtime.Gosched()
			}
		}()
	}
	wg.Wait()
	rg.Wait()
	for _, c := range cs {
		c.Close()
	}
	if h.Clients() != 0 {
		t.Fatalf("%d clients left", h.Clients())
	}
}

func TestSubscribeCloseAndPublishRaceWithoutHarm(t *testing.T) {
	defer goleak.VerifyNone(t)
	h := New()
	stop := make(chan struct{})
	var wg sync.WaitGroup
	wg.Add(1)
	go func() {
		defer wg.Done()
		for seq := int64(1); ; seq++ {
			select {
			case <-stop:
				return
			default:
				h.Publish(tick("BTCUSDT", seq))
				h.Publish(tick("ETHUSDT", seq))
			}
		}
	}()
	var cg sync.WaitGroup
	for g := 0; g < 8; g++ {
		cg.Add(1)
		go func() {
			defer cg.Done()
			for i := 0; i < 300; i++ {
				c := h.Subscribe([]string{"BTCUSDT", "ETHUSDT"})
				c.Take()
				c.Close()
			}
		}()
	}
	cg.Wait()
	close(stop)
	wg.Wait()
	if h.Clients() != 0 || h.Symbols() != 0 {
		t.Fatalf("clients %d, symbols %d after everybody left", h.Clients(), h.Symbols())
	}
}

// liveGoroutines counts the goroutines that really exist, from a stack dump: runtime.NumGoroutine can over-count for a moment after
// earlier tests ended hundreds of goroutines (the race detector's free lists), which made this check flaky.
func liveGoroutines() int {
	buf := make([]byte, 1<<20)
	return strings.Count(string(buf[:runtime.Stack(buf, true)]), "\ngoroutine ") + 1
}

func TestPublishStartsNoGoroutines(t *testing.T) {
	h := New()
	for i := 0; i < 50; i++ {
		h.Subscribe([]string{"BTCUSDT"})
	}
	base := liveGoroutines()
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
				if n := int64(liveGoroutines()); n > peak.Load() {
					peak.Store(n)
				}
				time.Sleep(100 * time.Microsecond)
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
		cs = append(cs, h.Subscribe([]string{"BTCUSDT"}))
	}
	b.ResetTimer()
	for i := 1; i <= b.N; i++ {
		h.Publish(tick("BTCUSDT", int64(i)))
	}
	b.StopTimer()
	for _, c := range cs {
		c.Close()
	}
	_ = fmt.Sprint
}
