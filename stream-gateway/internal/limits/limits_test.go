package limits

import (
	"fmt"
	"runtime"
	"sync"
	"sync/atomic"
	"testing"
)

func TestTheFourthConnectionOfAUserIsRefusedAndAnotherUserIsNot(t *testing.T) {
	r := NewRegistry(3)
	var releases []func()
	for i := 0; i < 3; i++ {
		rel, ok := r.Acquire("alice")
		if !ok {
			t.Fatalf("connection %d refused", i+1)
		}
		releases = append(releases, rel)
	}
	if rel, ok := r.Acquire("alice"); ok || rel != nil {
		t.Fatal("the 4th connection was let in")
	}
	if r.Open("alice") != 3 {
		t.Fatalf("a refused attempt changed the count: %d", r.Open("alice"))
	}
	if _, ok := r.Acquire("bob"); !ok {
		t.Fatal("another user was refused")
	}
	releases[0]()
	if _, ok := r.Acquire("alice"); !ok {
		t.Fatal("a freed slot was not usable")
	}
}

func TestReleaseTwiceFreesOneSlot(t *testing.T) {
	r := NewRegistry(3)
	a, _ := r.Acquire("alice")
	_, _ = r.Acquire("alice")
	_, _ = r.Acquire("alice")
	a()
	a()
	a()
	if r.Open("alice") != 2 {
		t.Fatalf("open %d, want 2: a release must free exactly one slot however often it is called", r.Open("alice"))
	}
}

func TestAUserWithNothingOpenHasNoEntry(t *testing.T) {
	r := NewRegistry(3)
	var releases []func()
	for i := 0; i < 1000; i++ {
		rel, ok := r.Acquire(fmt.Sprintf("user-%d", i))
		if !ok {
			t.Fatal("refused")
		}
		releases = append(releases, rel)
	}
	if r.Users() != 1000 {
		t.Fatalf("%d users", r.Users())
	}
	for _, rel := range releases {
		rel()
	}
	if r.Users() != 0 {
		t.Fatalf("%d users still have an entry after every connection ended", r.Users())
	}
}

func TestTwoHundredParallelAcquiresForOneUserHoldExactlyThree(t *testing.T) {
	r := NewRegistry(MaxConnectionsPerUser)
	var granted, attempts atomic.Int32
	var wg sync.WaitGroup
	release := make(chan struct{})
	for i := 0; i < 200; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			rel, ok := r.Acquire("alice")
			attempts.Add(1)
			if !ok {
				return
			}
			granted.Add(1)
			<-release // hold the slot until the test lets go
			rel()
		}()
	}
	for attempts.Load() < 200 {
		runtime.Gosched() // every goroutine has asked once: three were let in and are holding, the rest were refused
	}
	if got := r.Open("alice"); got != 3 {
		t.Fatalf("%d open at the same time, want exactly 3", got)
	}
	close(release)
	wg.Wait()
	if granted.Load() != 3 {
		t.Fatalf("%d grants in total while three were held", granted.Load())
	}
	if r.Users() != 0 {
		t.Fatal("entries left after every release")
	}
}
