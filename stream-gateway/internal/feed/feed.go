package feed

import (
	"context"
	"fmt"
	"log/slog"
	"sync/atomic"
	"time"

	"github.com/twmb/franz-go/pkg/kgo"

	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/hub"
)

// Publisher is what the feed hands ticks to (the hub).
type Publisher interface {
	Publish(hub.Tick)
}

// Topic is the Kafka topic of price ticks (contracts/events/topics.yaml).
const Topic = "ticks"

// maxRecordBytes: a tick is a few hundred bytes; anything bigger is not one and is not even parsed.
const maxRecordBytes = 16 << 10

// maxAge: a record older than this when it is read (a backlog after a broker outage) is not a live price and is not sent to browsers.
const maxAge = 30 * time.Second

// stale is how long the feed may go without a sign of life from the broker before it reports itself unhealthy.
const stale = 2 * time.Minute

// Feed consumes the topic with no consumer group: every gateway instance needs every tick, and it starts at the end of the topic, so
// it never replays history to the browsers.
type Feed struct {
	client  *kgo.Client
	pub     Publisher
	log     *slog.Logger
	now     func() time.Time
	lastOK  atomic.Int64 // unix nanoseconds of the last sign of life from the broker
	lastTk  atomic.Int64 // unix nanoseconds when the last tick was handed to the hub
	ticks   atomic.Int64
	skipped atomic.Int64
	old     atomic.Int64
	logged  atomic.Int64 // unix nanoseconds of the last fetch error that was logged
}

// New connects (lazily) to the brokers.
func New(brokers []string, topic string, pub Publisher, log *slog.Logger, opts ...kgo.Opt) (*Feed, error) {
	if topic == "" {
		topic = Topic
	}
	base := []kgo.Opt{
		kgo.SeedBrokers(brokers...),
		kgo.ConsumeTopics(topic),
		kgo.ConsumeResetOffset(kgo.NewOffset().AtEnd()),
		kgo.FetchMaxWait(500 * time.Millisecond),
		kgo.FetchMaxPartitionBytes(256 << 10), // a record is a few hundred bytes: a big fetch is a backlog
	}
	cl, err := kgo.NewClient(append(base, opts...)...)
	if err != nil {
		return nil, fmt.Errorf("kafka client: %w", err)
	}
	f := &Feed{client: cl, pub: pub, log: log, now: time.Now}
	f.lastOK.Store(f.now().UnixNano())
	return f, nil
}

// Run reads until the context ends. A broker outage is retried by the client library; Run itself never returns because of one.
func (f *Feed) Run(ctx context.Context) error {
	defer f.client.Close()
	go f.watchBroker(ctx)
	for ctx.Err() == nil {
		fetches := f.client.PollFetches(ctx)
		if fetches.IsClientClosed() {
			return nil
		}
		fetches.EachError(func(topic string, partition int32, err error) {
			now := f.now().UnixNano()
			if ctx.Err() == nil && now-f.logged.Load() > int64(10*time.Second) { // an outage must not fill the log
				f.logged.Store(now)
				f.log.Warn("feed fetch failed", "topic", topic, "partition", partition, "error", err.Error())
			}
		})
		fetches.EachRecord(f.handle)
		if fetches.NumRecords() > 0 || len(fetches.Errors()) == 0 {
			f.lastOK.Store(f.now().UnixNano()) // the broker answered
		} else {
			select { // only errors: pause, so that a broker that is down does not make a busy loop
			case <-ctx.Done():
			case <-time.After(500 * time.Millisecond):
			}
		}
	}
	return nil
}

// handle decodes one record and hands the tick to the hub. A record that is too big, not a Tick v1, or old (a backlog) is counted and dropped.
func (f *Feed) handle(r *kgo.Record) {
	if len(r.Value) > maxRecordBytes {
		f.skipped.Add(1)
		return
	}
	if !r.Timestamp.IsZero() && f.now().Sub(r.Timestamp) > maxAge {
		f.old.Add(1)
		return
	}
	t, err := Decode(r.Value)
	if err != nil {
		f.skipped.Add(1)
		return
	}
	f.ticks.Add(1)
	f.lastTk.Store(f.now().UnixNano())
	f.pub.Publish(t)
}

// watchBroker pings the broker now and then, so that an idle topic is not mistaken for a dead broker.
func (f *Feed) watchBroker(ctx context.Context) {
	tick := time.NewTicker(15 * time.Second)
	defer tick.Stop()
	for {
		select {
		case <-ctx.Done():
			return
		case <-tick.C:
			pingCtx, cancel := context.WithTimeout(ctx, 5*time.Second)
			if err := f.client.Ping(pingCtx); err == nil {
				f.lastOK.Store(f.now().UnixNano())
			}
			cancel()
		}
	}
}

// Healthy is false when the broker has given no sign of life for two minutes.
func (f *Feed) Healthy() bool {
	return f.now().Sub(time.Unix(0, f.lastOK.Load())) < stale
}

// State is what the readiness endpoint reports: whether the broker is alive, how many ticks were handed on, how many records were not
// ticks and how many were too old, and when the last tick came.
type State struct {
	Healthy    bool       `json:"healthy"`
	Ticks      int64      `json:"ticks"`
	Skipped    int64      `json:"skipped"`
	Old        int64      `json:"old"`
	LastTickAt *time.Time `json:"lastTickAt,omitempty"`
}

// State reports the feed's counters.
func (f *Feed) State() State {
	s := State{Healthy: f.Healthy(), Ticks: f.ticks.Load(), Skipped: f.skipped.Load(), Old: f.old.Load()}
	if ns := f.lastTk.Load(); ns != 0 {
		t := time.Unix(0, ns).UTC()
		s.LastTickAt = &t
	}
	return s
}

// Ticks, Skipped and Old are the counters.
func (f *Feed) Ticks() int64   { return f.ticks.Load() }
func (f *Feed) Skipped() int64 { return f.skipped.Load() }
func (f *Feed) Old() int64     { return f.old.Load() }
