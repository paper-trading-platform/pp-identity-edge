package orders

import (
	"context"
	"fmt"
	"log/slog"
	"sort"
	"sync"
	"sync/atomic"
	"time"

	"github.com/twmb/franz-go/pkg/kgo"
)

// Topic is the Kafka topic of order events (contracts/events/topics.yaml).
const Topic = "order-events"

// stale is how long the consumer may go without a sign of life from the broker before it reports itself unhealthy.
const stale = 2 * time.Minute

// skipLogEvery is how often skipped records are logged: a poison topic must not fill the log.
const skipLogEvery = time.Minute

// Sink is what the consumer hands accepted events to (the router).
type Sink interface{ Route(Event) }

// Consumer reads the topic with no consumer group: every gateway instance needs every event to reach its own connections (D1). It
// starts at the end of the topic, so it never replays history to browsers; history is the REST API's job.
type Consumer struct {
	client *kgo.Client
	sink   Sink
	log    *slog.Logger
	now    func() time.Time

	lastOK  atomic.Int64 // unix nanoseconds of the last sign of life from the broker
	failing atomic.Bool  // the last poll gave only errors: a good ping then is no sign that order events can be read
	lastEv  atomic.Int64 // unix nanoseconds when the last event was handed to the sink
	events  atomic.Int64
	skipped atomic.Int64
	fetchLg atomic.Int64 // unix nanoseconds of the last fetch error that was logged

	mu      sync.Mutex // guards the fields below
	byWhy   map[Reason]int64
	pending map[Reason]int64 // skipped since the last log line
	lastLog time.Time
}

// NewConsumer connects (lazily) to the brokers.
func NewConsumer(brokers []string, topic string, sink Sink, log *slog.Logger, opts ...kgo.Opt) (*Consumer, error) {
	if topic == "" {
		topic = Topic
	}
	base := []kgo.Opt{
		kgo.SeedBrokers(brokers...),
		kgo.ConsumeTopics(topic),
		kgo.ConsumeResetOffset(kgo.NewOffset().AtEnd()),
		kgo.FetchMaxWait(500 * time.Millisecond),
	}
	cl, err := kgo.NewClient(append(base, opts...)...)
	if err != nil {
		return nil, fmt.Errorf("kafka client: %w", err)
	}
	c := &Consumer{client: cl, sink: sink, log: log, now: time.Now, byWhy: map[Reason]int64{}, pending: map[Reason]int64{}}
	c.lastOK.Store(c.now().UnixNano())
	return c, nil
}

// Run reads until the context ends. A broker outage is retried by the client library; Run itself never returns because of one. It
// returns after its own goroutine has stopped.
func (c *Consumer) Run(ctx context.Context) error {
	defer c.client.Close()
	watched := make(chan struct{})
	go func() {
		defer close(watched)
		c.watchBroker(ctx)
	}()
	defer func() { <-watched }()
	for ctx.Err() == nil {
		fetches := c.client.PollFetches(ctx)
		if fetches.IsClientClosed() {
			return nil
		}
		fetches.EachError(func(topic string, partition int32, err error) {
			now := c.now().UnixNano()
			if ctx.Err() == nil && now-c.fetchLg.Load() > int64(10*time.Second) { // an outage must not fill the log
				c.fetchLg.Store(now)
				c.log.Warn("order consumer fetch failed", "topic", topic, "partition", partition, "error", err.Error())
			}
		})
		fetches.EachRecord(c.handle)
		if fetches.NumRecords() > 0 || len(fetches.Errors()) == 0 {
			c.failing.Store(false)
			c.lastOK.Store(c.now().UnixNano()) // the broker answered
		} else {
			c.failing.Store(true)
			select { // only errors: pause, so that a broker that is down does not make a busy loop
			case <-ctx.Done():
			case <-time.After(500 * time.Millisecond):
			}
		}
	}
	return nil
}

// handle decodes one record and hands the event to the sink. A record that is not an order event of its key is counted and skipped.
func (c *Consumer) handle(r *kgo.Record) {
	ev, reason := Decode(r.Key, r.Value)
	if reason != OK {
		c.noteSkip(reason)
		return
	}
	c.events.Add(1)
	c.lastEv.Store(c.now().UnixNano())
	c.sink.Route(ev)
}

// noteSkip counts a skipped record and logs, at most once a minute, how many were skipped and why: never a payload, a key or an id.
func (c *Consumer) noteSkip(reason Reason) {
	c.skipped.Add(1)
	now := c.now()
	c.mu.Lock()
	c.byWhy[reason]++
	c.pending[reason]++
	if !c.lastLog.IsZero() && now.Sub(c.lastLog) < skipLogEvery {
		c.mu.Unlock()
		return
	}
	c.lastLog = now
	var total int64
	reasons := make([]string, 0, len(c.pending))
	for why := range c.pending {
		reasons = append(reasons, string(why))
	}
	sort.Strings(reasons)
	attrs := make([]any, 0, 2+2*len(reasons))
	for _, why := range reasons {
		total += c.pending[Reason(why)]
	}
	attrs = append(attrs, "skipped", total)
	for _, why := range reasons {
		attrs = append(attrs, why, c.pending[Reason(why)])
	}
	c.pending = map[Reason]int64{}
	c.mu.Unlock()
	c.log.Warn("order records skipped", attrs...)
}

// watchBroker pings the broker now and then, so that an idle topic is not mistaken for a dead broker.
func (c *Consumer) watchBroker(ctx context.Context) {
	tick := time.NewTicker(15 * time.Second)
	defer tick.Stop()
	for {
		select {
		case <-ctx.Done():
			return
		case <-tick.C:
			pingCtx, cancel := context.WithTimeout(ctx, 5*time.Second)
			// an idle topic is fine, a topic that cannot be fetched (missing, denied) is not: a ping counts only while fetches succeed
			if err := c.client.Ping(pingCtx); err == nil && !c.failing.Load() {
				c.lastOK.Store(c.now().UnixNano())
			}
			cancel()
		}
	}
}

// Healthy is false when the broker has given no sign of life for two minutes.
func (c *Consumer) Healthy() bool {
	return c.now().Sub(time.Unix(0, c.lastOK.Load())) < stale
}

// State is what the readiness endpoint reports about the consumer.
type State struct {
	Healthy     bool       `json:"healthy"`
	Events      int64      `json:"events"`  // order events handed to the router
	Skipped     int64      `json:"skipped"` // records that were not order events of their key
	LastEventAt *time.Time `json:"lastEventAt,omitempty"`
}

// State reports the consumer's counters.
func (c *Consumer) State() State {
	s := State{Healthy: c.Healthy(), Events: c.events.Load(), Skipped: c.skipped.Load()}
	if ns := c.lastEv.Load(); ns != 0 {
		t := time.Unix(0, ns).UTC()
		s.LastEventAt = &t
	}
	return s
}

// Skipped is how many records were skipped, for any reason.
func (c *Consumer) Skipped() int64 { return c.skipped.Load() }

// SkippedBy is how many records were skipped for one reason.
func (c *Consumer) SkippedBy(r Reason) int64 {
	c.mu.Lock()
	defer c.mu.Unlock()
	return c.byWhy[r]
}
