package orders

import (
	"fmt"
	"sync"
	"testing"
	"time"
)

func ev(account string, seq int64) Event {
	return Event{AccountID: account, EventID: fmt.Sprintf("00000000-0000-4000-8000-%012d", seq), Sequence: seq, Type: "OrderFilled", Payload: []byte(fmt.Sprintf(`{"sequence":%d}`, seq))}
}

// drain takes everything pending on a subscription.
func drain(s *Subscription) []int64 {
	var got []int64
	for {
		e, ok := s.Next()
		if !ok {
			return got
		}
		got = append(got, e.Sequence)
	}
}

func equal(a, b []int64) bool {
	if len(a) != len(b) {
		return false
	}
	for i := range a {
		if a[i] != b[i] {
			return false
		}
	}
	return true
}

func TestAnEventGoesToTheConnectionsOfItsOwnerOnly(t *testing.T) {
	r := NewRouter(16)
	a1, a2, b1 := r.Register(alice), r.Register(alice), r.Register(bob)
	defer r.Close()
	r.Route(ev(alice, 1))
	r.Route(ev(bob, 10))
	r.Route(ev(alice, 2))
	r.Route(ev("11111111-2222-4333-8444-555555555555", 99)) // a user with no connection: nowhere
	if got := drain(a1); !equal(got, []int64{1, 2}) {
		t.Fatalf("alice 1 got %v", got)
	}
	if got := drain(a2); !equal(got, []int64{1, 2}) {
		t.Fatalf("alice 2 got %v", got)
	}
	if got := drain(b1); !equal(got, []int64{10}) {
		t.Fatalf("bob got %v", got)
	}
	if s := r.Stats(); s.Connections != 3 || s.Routed != 5 {
		t.Fatalf("stats %+v", s)
	}
}

func TestAConnectionThatClosedGetsNothingMore(t *testing.T) {
	r := NewRouter(16)
	a1, a2 := r.Register(alice), r.Register(alice)
	defer r.Close()
	r.Route(ev(alice, 1))
	a1.Close()
	a1.Close() // twice is fine
	r.Route(ev(alice, 2))
	if got := drain(a1); len(got) != 0 {
		t.Fatalf("a closed connection got %v", got)
	}
	if got := drain(a2); !equal(got, []int64{1, 2}) {
		t.Fatalf("the open connection got %v", got)
	}
	if r.Stats().Connections != 1 {
		t.Fatalf("%d connections", r.Stats().Connections)
	}
	a2.Close()
	if r.Stats().Connections != 0 {
		t.Fatalf("%d connections after both closed", r.Stats().Connections)
	}
}

func TestTheRouterOnceClosedTakesNoMoreConnectionsAndRoutesNothing(t *testing.T) {
	r := NewRouter(16)
	a := r.Register(alice)
	r.Close()
	r.Close()
	r.Route(ev(alice, 1))
	late := r.Register(alice)
	r.Route(ev(alice, 2))
	if got := drain(a); len(got) != 0 {
		t.Fatalf("got %v", got)
	}
	if got := drain(late); len(got) != 0 {
		t.Fatalf("a connection registered after Close got %v", got)
	}
	if r.Stats().Connections != 0 {
		t.Fatal("connections left")
	}
}

func TestAnEventIsSentToAConnectionAtMostOnce(t *testing.T) {
	r := NewRouter(16)
	defer r.Close()
	first := r.Register(alice)
	for _, seq := range []int64{5, 6, 6, 5, 7} {
		r.Route(ev(alice, seq))
	}
	if got := drain(first); !equal(got, []int64{5, 6, 7}) {
		t.Fatalf("got %v, want 5 6 7", got)
	}
	if s := r.Stats(); s.Deduplicated != 2 || s.Routed != 3 {
		t.Fatalf("stats %+v", s)
	}
	// a connection opened later: the redelivery of 7 is new to it, and not to the first one
	second := r.Register(alice)
	r.Route(ev(alice, 7))
	if got := drain(first); len(got) != 0 {
		t.Fatalf("the first connection got %v again", got)
	}
	if got := drain(second); !equal(got, []int64{7}) {
		t.Fatalf("the second connection got %v, want 7", got)
	}
}

func TestTheSequenceGuardIsPerConnectionAndPerAccount(t *testing.T) {
	r := NewRouter(16)
	defer r.Close()
	a, b := r.Register(alice), r.Register(bob)
	r.Route(ev(alice, 100))
	r.Route(ev(bob, 3)) // a lower number than Alice's, but Bob's own first
	if got := drain(a); !equal(got, []int64{100}) {
		t.Fatalf("alice %v", got)
	}
	if got := drain(b); !equal(got, []int64{3}) {
		t.Fatalf("bob %v", got)
	}
}

func TestEventsAreNeverConflatedOrReordered(t *testing.T) {
	r := NewRouter(256)
	defer r.Close()
	s := r.Register(alice)
	var want []int64
	for i := int64(1); i <= 200; i++ {
		r.Route(ev(alice, i))
		want = append(want, i)
	}
	if s.Overflowed() {
		t.Fatal("overflowed with 200 events in a buffer of 256")
	}
	if got := drain(s); !equal(got, want) {
		t.Fatalf("got %d events, first %v", len(got), got[:min(len(got), 5)])
	}
}

func TestAFullBufferEndsTheConnectionAndNobodyElse(t *testing.T) {
	r := NewRouter(8)
	defer r.Close()
	stalled, other := r.Register(alice), r.Register(bob)
	for i := int64(1); i <= 8; i++ {
		r.Route(ev(alice, i))
	}
	if stalled.Overflowed() {
		t.Fatal("overflowed at the 8th event of 8")
	}
	r.Route(ev(alice, 9))
	if !stalled.Overflowed() {
		t.Fatal("the 9th event did not end the connection")
	}
	if r.Stats().Overflows != 1 {
		t.Fatalf("overflows %d", r.Stats().Overflows)
	}
	r.Route(ev(alice, 10)) // more after the overflow is not counted again
	if r.Stats().Overflows != 1 {
		t.Fatalf("overflows %d after another event", r.Stats().Overflows)
	}
	r.Route(ev(bob, 1))
	if got := drain(other); !equal(got, []int64{1}) {
		t.Fatalf("bob got %v", got)
	}
}

func TestNotifyWakesTheConnectionAndKeepsWakingWhileEventsRemain(t *testing.T) {
	r := NewRouter(16)
	defer r.Close()
	s := r.Register(alice)
	select {
	case <-s.Notify():
		t.Fatal("notified with nothing pending")
	default:
	}
	r.Route(ev(alice, 1))
	r.Route(ev(alice, 2))
	r.Route(ev(alice, 3))
	var got []int64
	for len(got) < 3 {
		select {
		case <-s.Notify():
		case <-time.After(5 * time.Second):
			t.Fatalf("no wake-up with events pending; got %v", got)
		}
		e, ok := s.Next()
		if !ok {
			t.Fatal("woken with nothing pending")
		}
		got = append(got, e.Sequence)
	}
	if !equal(got, []int64{1, 2, 3}) {
		t.Fatalf("got %v", got)
	}
}

func TestRegisteringRoutingAndClosingTogetherIsSafe(t *testing.T) {
	r := NewRouter(4)
	defer r.Close()
	var wg sync.WaitGroup
	for i := 0; i < 4; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			for n := 0; n < 200; n++ {
				s := r.Register(alice)
				_, _ = s.Next()
				s.Close()
			}
		}()
	}
	wg.Add(1)
	go func() {
		defer wg.Done()
		for n := int64(1); n <= 2000; n++ {
			r.Route(ev(alice, n))
		}
	}()
	wg.Wait()
	if r.Stats().Connections != 0 {
		t.Fatalf("%d connections left", r.Stats().Connections)
	}
}
