package hub

import (
	"fmt"
	"sync"
	"testing"
	"time"

	"go.uber.org/goleak"
)

func tick(symbol string, seq int64) Tick {
	return Tick{Symbol: symbol, Price: "65432.10987654", TsUs: 1767364200000000 + seq, Seq: seq}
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
			if got[i].Seq <= got[i-1].Seq {
				t.Fatalf("client %d: seq %d after %d: a client must never see an older tick after a newer one", n, got[i].Seq, got[i-1].Seq)
			}
		}
		if got[len(got)-1].Seq != int64(perPublisher*publishers+publishers-1) {
			t.Fatalf("client %d ended at seq %d, not the highest", n, got[len(got)-1].Seq)
		}
	}
	for _, c := range cs {
		c.Close()
	}
}

// one client that never reads is disconnected, and 199 others keep every tick, in time
func TestAStalledClientIsDroppedAndTheOthersDoNotNotice(t *testing.T) {
	defer goleak.VerifyNone(t)
	h := New()
	stalled := h.Subscribe([]string{"BTCUSDT"}, 2)
	const healthy, ticks = 199, 2000
	type result struct {
		seqs []int64
	}
	results := make([]*result, healthy)
	var wg sync.WaitGroup
	for i := 0; i < healthy; i++ {
		c := h.Subscribe([]string{"BTCUSDT"}, ticks+8) // room for every tick: only the stalled client can overflow
		r := &result{}
		results[i] = r
		wg.Add(1)
		go func() { // a healthy client reads as fast as it can
			defer wg.Done()
			for len(r.seqs) < ticks {
				select {
				case tk := <-c.Events():
					r.seqs = append(r.seqs, tk.Seq)
				case <-c.Slow():
					return
				case <-time.After(10 * time.Second):
					return
				}
			}
			c.Close()
		}()
	}
	start := time.Now()
	slowAfter := -1
	for i := 1; i <= ticks; i++ {
		before := time.Now()
		h.Publish(tick("BTCUSDT", int64(i)))
		if d := time.Since(before); d > 500*time.Millisecond {
			t.Fatalf("Publish %d took %v: a stalled client must not delay it", i, d)
		}
		if slowAfter < 0 {
			select {
			case <-stalled.Slow():
				slowAfter = i
			default:
			}
		}
	}
	wg.Wait()
	if slowAfter < 0 || slowAfter > 4 {
		t.Fatalf("the stalled client was dropped after tick %d, want within the first few", slowAfter)
	}
	for i, r := range results {
		if len(r.seqs) != ticks {
			t.Fatalf("healthy client %d received %d of %d ticks (it was dropped, or it lost some)", i, len(r.seqs), ticks)
		}
		for j := 1; j < len(r.seqs); j++ {
			if r.seqs[j] != r.seqs[j-1]+1 {
				t.Fatalf("healthy client %d: seq %d after %d", i, r.seqs[j], r.seqs[j-1])
			}
		}
	}
	if h.SlowDisconnects() != 1 {
		t.Fatalf("%d slow disconnects, want exactly the one stalled client", h.SlowDisconnects())
	}
	if time.Since(start) > 30*time.Second {
		t.Fatal("too slow overall")
	}
}

func TestAPublishNeverBlocksOnAFullQueue(t *testing.T) {
	h := New()
	c := h.Subscribe([]string{"BTCUSDT"}, 1)
	done := make(chan struct{})
	go func() {
		for i := 1; i <= 100; i++ {
			h.Publish(tick("BTCUSDT", int64(i)))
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

func BenchmarkPublishTo1000Subscribers(b *testing.B) {
	h := New()
	var cs []*Client
	for i := 0; i < 1000; i++ {
		cs = append(cs, h.Subscribe([]string{"BTCUSDT"}, b.N+1))
	}
	b.ResetTimer()
	for i := 1; i <= b.N; i++ {
		h.Publish(tick("BTCUSDT", int64(i)))
	}
	b.StopTimer()
	for _, c := range cs {
		c.Close()
	}
}
