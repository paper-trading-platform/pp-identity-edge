// Package metrics is the stream gateway's Prometheus registry (E13.2a). The counts the gateway makes itself (connections, events sent,
// refusals, slow-consumer disconnects) are counters that the event happens in; the counts other packages already keep (the feed, the
// order consumer and the router) are read at scrape time. Labels are small fixed sets only: never a user id, a ticket, a symbol or a
// payload value (D3).
package metrics

import (
	"net/http"

	"github.com/prometheus/client_golang/prometheus"
	"github.com/prometheus/client_golang/prometheus/promhttp"
)

// Reasons is the fixed set of `reason` values of streamgw_connections_rejected_total: why a connection was refused before it streamed.
var Reasons = []string{"origin", "ticket", "limit", "symbols", "validation", "store", "internal"}

// Events is the fixed set of `event` values of streamgw_events_sent_total.
var Events = []string{"price", "order"}

// Channels is the fixed set of `channel` values of streamgw_slow_consumer_disconnects_total.
var Channels = []string{"price", "order"}

// Metrics holds the counters the stream gateway increments. The methods are safe for concurrent use.
type Metrics struct {
	Connections       prometheus.Gauge       // SSE connections open now
	ConnectionsOpened prometheus.Counter     // connections accepted (after the ticket check)
	Rejected          *prometheus.CounterVec // reason: connections refused before streaming
	EventsSent        *prometheus.CounterVec // event: events written to a client
	SlowDisconnects   *prometheus.CounterVec // channel: connections ended for falling behind
}

// Sources are the counts the other packages keep. Each is read at scrape time; a nil one reads as zero.
type Sources struct {
	Ticks               func() int64 // ticks read from the feed
	OrderEventsConsumed func() int64 // order records accepted
	OrderEventsSkipped  func() int64 // order records skipped as bad
	OrderDeduplicated   func() int64 // redelivered order events not sent again
}

// New makes the counters, registers them with reg and pre-creates every fixed label value, so that each series is served from the
// first scrape on.
func New(reg *prometheus.Registry, src Sources) *Metrics {
	m := &Metrics{
		Connections: prometheus.NewGauge(prometheus.GaugeOpts{
			Name: "streamgw_connections", Help: "SSE connections open now.",
		}),
		ConnectionsOpened: prometheus.NewCounter(prometheus.CounterOpts{
			Name: "streamgw_connections_opened_total", Help: "SSE connections accepted, after the ticket check.",
		}),
		Rejected: prometheus.NewCounterVec(prometheus.CounterOpts{
			Name: "streamgw_connections_rejected_total", Help: "SSE connections refused before streaming, by reason.",
		}, []string{"reason"}),
		EventsSent: prometheus.NewCounterVec(prometheus.CounterOpts{
			Name: "streamgw_events_sent_total", Help: "Events written to a client, by event.",
		}, []string{"event"}),
		SlowDisconnects: prometheus.NewCounterVec(prometheus.CounterOpts{
			Name: "streamgw_slow_consumer_disconnects_total", Help: "Connections ended because the client fell behind, by channel.",
		}, []string{"channel"}),
	}
	for _, r := range Reasons {
		m.Rejected.WithLabelValues(r)
	}
	for _, e := range Events {
		m.EventsSent.WithLabelValues(e)
	}
	for _, c := range Channels {
		m.SlowDisconnects.WithLabelValues(c)
	}
	reg.MustRegister(
		m.Connections, m.ConnectionsOpened, m.Rejected, m.EventsSent, m.SlowDisconnects,
		counterFunc("streamgw_ticks_consumed_total", "Ticks read from the feed and handed to the hub.", src.Ticks),
		counterFunc("streamgw_order_events_consumed_total", "Order records accepted from order-events.", src.OrderEventsConsumed),
		counterFunc("streamgw_order_events_skipped_total", "Order records skipped as bad.", src.OrderEventsSkipped),
		counterFunc("streamgw_order_events_deduplicated_total", "Redelivered order events not sent again to a connection.", src.OrderDeduplicated),
	)
	return m
}

// Discard is a set of counters that nobody scrapes: the default of a handler made without metrics.
func Discard() *Metrics { return New(prometheus.NewRegistry(), Sources{}) }

func counterFunc(name, help string, read func() int64) prometheus.Collector {
	if read == nil {
		read = func() int64 { return 0 }
	}
	return prometheus.NewCounterFunc(prometheus.CounterOpts{Name: name, Help: help}, func() float64 { return float64(read()) })
}

// Handler serves GET /metrics from reg and nothing else: it is the handler of the internal metrics listener (METRICS_LISTEN_ADDR).
func Handler(reg *prometheus.Registry) http.Handler {
	mux := http.NewServeMux()
	mux.Handle("GET /metrics", promhttp.HandlerFor(reg, promhttp.HandlerOpts{}))
	return mux
}
