package feed

import (
	"io"
	"log/slog"
	"strings"
	"sync"
	"testing"
	"time"

	"github.com/twmb/franz-go/pkg/kgo"

	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/hub"
)

type recorder struct {
	mu    sync.Mutex
	ticks []hub.Tick
}

func (r *recorder) Publish(t hub.Tick) {
	r.mu.Lock()
	defer r.mu.Unlock()
	r.ticks = append(r.ticks, t)
}

func newFeed(t *testing.T, now time.Time) (*Feed, *recorder) {
	t.Helper()
	rec := &recorder{}
	f, err := New([]string{"127.0.0.1:1"}, "ticks", rec, slog.New(slog.NewTextHandler(io.Discard, nil))) // the client connects only when it polls
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(f.client.Close)
	f.now = func() time.Time { return now }
	return f, rec
}

func TestHandleDropsWhatIsTooBigTooOldOrNotATick(t *testing.T) {
	now := time.Date(2026, 1, 2, 14, 30, 0, 0, time.UTC)
	f, rec := newFeed(t, now)
	good := tickJSON(goodPayload)
	f.handle(&kgo.Record{Value: []byte(good), Timestamp: now})                                       // accepted
	f.handle(&kgo.Record{Value: []byte(good), Timestamp: now.Add(-29 * time.Second)})                // a little late: accepted
	f.handle(&kgo.Record{Value: []byte(good), Timestamp: now.Add(-31 * time.Second)})                // a backlog after an outage: old
	f.handle(&kgo.Record{Value: []byte(tickJSON(goodPayload + `,"x":1`)), Timestamp: now})           // not a tick
	f.handle(&kgo.Record{Value: []byte(good + strings.Repeat(" ", maxRecordBytes)), Timestamp: now}) // too big, not even parsed
	f.handle(&kgo.Record{Value: []byte("garbage"), Timestamp: now})                                  // not a tick
	f.handle(&kgo.Record{Value: []byte(good)})                                                       // no timestamp: accepted
	if len(rec.ticks) != 3 || f.Ticks() != 3 || f.Old() != 1 || f.Skipped() != 3 {
		t.Fatalf("published %d, ticks %d, old %d, skipped %d", len(rec.ticks), f.Ticks(), f.Old(), f.Skipped())
	}
	s := f.State()
	if s.Ticks != 3 || s.Skipped != 3 || s.Old != 1 || s.LastTickAt == nil || !s.LastTickAt.Equal(now) {
		t.Fatalf("state %+v", s)
	}
}

func TestTheDatasetTravelsWithTheTick(t *testing.T) {
	f, rec := newFeed(t, time.Now())
	f.handle(&kgo.Record{Value: []byte(tickJSON(goodPayload))})
	if len(rec.ticks) != 1 || rec.ticks[0].Dataset != "d" {
		t.Fatalf("%+v", rec.ticks)
	}
}
