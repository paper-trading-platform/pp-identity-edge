package orders

import (
	"bytes"
	"log/slog"
	"strings"
	"sync"
	"testing"
	"time"

	"github.com/twmb/franz-go/pkg/kgo"
)

type sink struct {
	mu  sync.Mutex
	got []Event
}

func (s *sink) Route(e Event) {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.got = append(s.got, e)
}

func newConsumer(t *testing.T, now *time.Time) (*Consumer, *sink, *bytes.Buffer) {
	t.Helper()
	s := &sink{}
	logs := &bytes.Buffer{}
	c, err := NewConsumer([]string{"127.0.0.1:1"}, "order-events", s, slog.New(slog.NewJSONHandler(logs, nil))) // connects only when it polls
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(c.client.Close)
	c.now = func() time.Time { return *now }
	return c, s, logs
}

func rec(key, value string) *kgo.Record {
	r := &kgo.Record{Topic: "order-events", Value: []byte(value)}
	if key != "" {
		r.Key = []byte(key)
	}
	return r
}

func TestHandleRoutesAGoodRecordAndNothingElse(t *testing.T) {
	now := time.Date(2026, 1, 2, 14, 30, 0, 0, time.UTC)
	c, s, logs := newConsumer(t, &now)
	good := filled(alice, 5)
	bad := []*kgo.Record{
		rec(alice, "not json at all"),
		rec(alice, strings.Replace(good, `"OrderFilled"`, `"Mystery"`, 1)),
		rec(alice, strings.Replace(good, alice, "not-a-uuid", 1)),
		rec(alice, filled(alice, 0)),
		rec(bob, good), // the Kafka key is not the payload's account: never routed by either value
		rec("", good),
		rec(alice, good+strings.Repeat(" ", 64<<10)),
	}
	for _, r := range bad {
		c.handle(r)
	}
	if len(s.got) != 0 {
		t.Fatalf("routed %d events from bad records: %+v", len(s.got), s.got)
	}
	if c.Skipped() != int64(len(bad)) {
		t.Fatalf("skipped %d, want %d", c.Skipped(), len(bad))
	}
	for reason, n := range map[Reason]int64{ReasonMalformed: 1, ReasonType: 1, ReasonAccount: 1, ReasonSequence: 1, ReasonKey: 2, ReasonTooBig: 1} {
		if got := c.SkippedBy(reason); got != n {
			t.Errorf("skipped as %q: %d, want %d", reason, got, n)
		}
	}
	c.handle(rec(alice, good))
	if len(s.got) != 1 || s.got[0].AccountID != alice || s.got[0].Sequence != 5 {
		t.Fatalf("routed %+v", s.got)
	}
	if st := c.State(); st.Events != 1 || st.Skipped != int64(len(bad)) || st.LastEventAt == nil || !st.LastEventAt.Equal(now) {
		t.Fatalf("state %+v", st)
	}
	// nothing of the records is in the log: no payload text, no account id, no event id, no order id
	out := logs.String()
	for _, secret := range []string{alice, bob, "bc3dcffb", "a1dd3a28", "BTCUSDT", "64999", "not json at all", "not-a-uuid", "Mystery"} {
		if strings.Contains(out, secret) {
			t.Fatalf("the log holds %q:\n%s", secret, out)
		}
	}
}

func TestSkippedRecordsAreLoggedOncePerMinute(t *testing.T) {
	now := time.Date(2026, 1, 2, 14, 30, 0, 0, time.UTC)
	c, _, logs := newConsumer(t, &now)
	lines := func() int { return strings.Count(strings.TrimSpace(logs.String()), "\n") + btoi(logs.Len() > 0) }
	for i := 0; i < 50; i++ {
		c.handle(rec(alice, "junk"))
	}
	if lines() != 1 {
		t.Fatalf("%d log lines for 50 skipped records in one instant:\n%s", lines(), logs)
	}
	now = now.Add(59 * time.Second)
	c.handle(rec(alice, "junk"))
	if lines() != 1 {
		t.Fatalf("a second line before a minute passed:\n%s", logs)
	}
	now = now.Add(2 * time.Second)
	c.handle(rec(alice, "junk"))
	if lines() != 2 {
		t.Fatalf("%d lines after a minute:\n%s", lines(), logs)
	}
	if !strings.Contains(logs.String(), `"skipped":`) {
		t.Fatalf("the line does not say how many were skipped:\n%s", logs)
	}
}

func btoi(b bool) int {
	if b {
		return 1
	}
	return 0
}

func TestTheConsumerReportsUnhealthyAfterTwoMinutesWithoutABroker(t *testing.T) {
	now := time.Date(2026, 1, 2, 14, 30, 0, 0, time.UTC)
	c, _, _ := newConsumer(t, &now)
	c.lastOK.Store(now.UnixNano())
	if !c.Healthy() {
		t.Fatal("unhealthy at once")
	}
	now = now.Add(119 * time.Second)
	if !c.Healthy() {
		t.Fatal("unhealthy before two minutes")
	}
	now = now.Add(2 * time.Second)
	if c.Healthy() {
		t.Fatal("still healthy after two minutes without a sign of life")
	}
	if c.State().Healthy {
		t.Fatal("the state says healthy")
	}
}
