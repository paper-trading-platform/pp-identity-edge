// Package clock is the one place time comes from, so that tests can drive heartbeats and session ends without sleeping.
package clock

import (
	"sync"
	"time"
)

// Clock is what the rest of the service uses instead of the time package.
type Clock interface {
	Now() time.Time
	// After sends once on the channel after d.
	After(d time.Duration) (<-chan time.Time, func())
	// NewTicker sends on its channel every d until stopped.
	NewTicker(d time.Duration) (<-chan time.Time, func())
}

// Real is the system clock.
type Real struct{}

func (Real) Now() time.Time { return time.Now() }

func (Real) After(d time.Duration) (<-chan time.Time, func()) {
	t := time.NewTimer(d)
	return t.C, func() { t.Stop() }
}

func (Real) NewTicker(d time.Duration) (<-chan time.Time, func()) {
	t := time.NewTicker(d)
	return t.C, t.Stop
}

// Fake is a clock that only moves when the test says so. Advance fires every timer and ticker that falls due, in time order.
type Fake struct {
	mu      sync.Mutex
	cond    *sync.Cond
	now     time.Time
	timers  []*fakeTimer
	stopped int
}

type fakeTimer struct {
	at      time.Time
	every   time.Duration // zero for a one-shot timer
	ch      chan time.Time
	stopped bool
}

// NewFake starts a fake clock at the given time.
func NewFake(start time.Time) *Fake {
	f := &Fake{now: start}
	f.cond = sync.NewCond(&f.mu)
	return f
}

func (f *Fake) Now() time.Time {
	f.mu.Lock()
	defer f.mu.Unlock()
	return f.now
}

func (f *Fake) add(d, every time.Duration) (<-chan time.Time, func()) {
	f.mu.Lock()
	defer f.mu.Unlock()
	t := &fakeTimer{at: f.now.Add(d), every: every, ch: make(chan time.Time, 1)}
	f.timers = append(f.timers, t)
	f.cond.Broadcast()
	return t.ch, func() {
		f.mu.Lock()
		defer f.mu.Unlock()
		if !t.stopped {
			t.stopped = true
			f.stopped++
		}
		f.cond.Broadcast()
	}
}

func (f *Fake) After(d time.Duration) (<-chan time.Time, func()) { return f.add(d, 0) }

func (f *Fake) NewTicker(d time.Duration) (<-chan time.Time, func()) { return f.add(d, d) }

// Active is the number of timers and tickers that have not been stopped.
func (f *Fake) Active() int {
	f.mu.Lock()
	defer f.mu.Unlock()
	n := 0
	for _, t := range f.timers {
		if !t.stopped {
			n++
		}
	}
	return n
}

// BlockUntil waits until at least n timers and tickers are active (the code under test has registered them).
func (f *Fake) BlockUntil(n int) {
	f.mu.Lock()
	defer f.mu.Unlock()
	for {
		active := 0
		for _, t := range f.timers {
			if !t.stopped {
				active++
			}
		}
		if active >= n {
			return
		}
		f.cond.Wait()
	}
}

// Advance moves the clock forward by d, firing everything that falls due on the way, in order.
func (f *Fake) Advance(d time.Duration) {
	f.mu.Lock()
	target := f.now.Add(d)
	for {
		var next *fakeTimer
		for _, t := range f.timers {
			if t.stopped || t.at.After(target) {
				continue
			}
			if next == nil || t.at.Before(next.at) {
				next = t
			}
		}
		if next == nil {
			break
		}
		f.now = next.at
		select {
		case next.ch <- next.at:
		default: // a tick nobody has read yet is dropped, like a real ticker
		}
		if next.every > 0 {
			next.at = next.at.Add(next.every)
		} else {
			next.stopped = true
			f.stopped++
		}
	}
	f.now = target
	f.mu.Unlock()
}
