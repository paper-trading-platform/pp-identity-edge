// Command stream-gateway fans out live prices and order events to browsers over server-sent events. This file only wires things
// together: settings, dependencies, the HTTP servers and the shutdown.
package main

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"log/slog"
	"net/http"
	"os"
	"os/signal"
	"strings"
	"syscall"
	"time"

	"github.com/prometheus/client_golang/prometheus"

	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/feed"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/hub"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/limits"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/metrics"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/orders"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/platform/clock"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/platform/config"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/sse"
	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/ticket"
)

func main() {
	os.Exit(run(os.Args[1:], os.Getenv))
}

func run(args []string, getenv func(string) string) int {
	if len(args) > 0 && args[0] == "healthcheck" {
		return healthcheck(getenv)
	}
	cfg, err := config.Load(getenv)
	if err != nil {
		fmt.Fprintln(os.Stderr, "error:", err) // names the variable, never the value
		return 2
	}
	log := slog.New(slog.NewJSONHandler(os.Stdout, nil))
	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()

	store := ticket.NewValkey(cfg.ValkeyAddr, cfg.ValkeyPassword)
	defer func() { _ = store.Close() }()

	// the hub routes ticks to connections; the feed reads the ticks topic into it
	prices := hub.New()
	ticks, err := feed.New(cfg.KafkaBrokers, feed.Topic, prices, log)
	if err != nil {
		fmt.Fprintln(os.Stderr, "error: the Kafka client could not be created (check KAFKA_BROKERS)")
		return 2
	}
	feedDone := make(chan struct{})
	go func() {
		defer close(feedDone)
		_ = ticks.Run(ctx)
	}()

	// the router maps each user to that user's open connections; the order consumer reads the order-events topic into it
	router := orders.NewRouter(cfg.OrderBuffer)
	defer router.Close()
	orderFeed, err := orders.NewConsumer(cfg.KafkaBrokers, cfg.OrderTopic, router, log)
	if err != nil {
		fmt.Fprintln(os.Stderr, "error: the Kafka client could not be created (check KAFKA_BROKERS)")
		return 2
	}
	ordersDone := make(chan struct{})
	go func() {
		defer close(ordersDone)
		_ = orderFeed.Run(ctx)
	}()

	// the Prometheus counts (E13.2a): the gateway's own are incremented where the events happen; the feed's, the order consumer's and the
	// router's are read at scrape time, so they are not counted twice
	reg := prometheus.NewRegistry()
	m := metrics.New(reg, metrics.Sources{
		Ticks:               ticks.Ticks,
		OrderEventsConsumed: func() int64 { return orderFeed.State().Events },
		OrderEventsSkipped:  func() int64 { return orderFeed.State().Skipped },
		OrderDeduplicated:   func() int64 { return router.Stats().Deduplicated },
	})

	stream := sse.New(sse.Options{
		AllowedOrigin: cfg.AllowedOrigin, Tickets: store, Clock: clock.Real{}, Log: log,
		Limits: limits.NewRegistry(limits.MaxConnectionsPerUser), Prices: sse.FromHub(prices), Orders: sse.FromRouter(router),
		Metrics: m,
	})
	mux := publicMux(stream, readinessHandler(ticks, orderFeed, router))

	srv := &http.Server{
		Addr:              cfg.Addr,
		Handler:           mux,
		ReadHeaderTimeout: 5 * time.Second,
		MaxHeaderBytes:    16 << 10,
		IdleTimeout:       60 * time.Second, // a keep-alive connection that does nothing does not stay for ever (there is no WriteTimeout: streams are long)
	}
	srv.RegisterOnShutdown(stream.Close) // a restart ends the streams with an event instead of cutting them off
	// the metrics listener is internal (METRICS_LISTEN_ADDR, default 127.0.0.1:9103): it serves GET /metrics and nothing else
	msrv := &http.Server{Addr: cfg.MetricsAddr, Handler: metrics.Handler(reg), ReadHeaderTimeout: 5 * time.Second}
	errc := make(chan error, 2)
	go func() { errc <- fmt.Errorf("stream listener: %w", srv.ListenAndServe()) }()
	go func() { errc <- fmt.Errorf("metrics listener: %w", msrv.ListenAndServe()) }()
	log.Info("stream gateway listening", "addr", cfg.Addr)
	log.Info("metrics listening", "addr", cfg.MetricsAddr)

	code := 0
	select {
	case err := <-errc:
		log.Error("server stopped", "error", err)
		code = 1
	case <-ctx.Done():
	}
	stop()
	shutdown, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()
	if err := srv.Shutdown(shutdown); err != nil {
		if errors.Is(err, context.DeadlineExceeded) {
			log.Warn("some streams were cut off after the shutdown timeout")
		} else {
			log.Error("shutdown", "error", err)
		}
		code = 1
	}
	// the metrics listener stops last, with its own short timer: the stream shutdown may have used all of the first
	mshutdown, mcancel := context.WithTimeout(context.Background(), 2*time.Second)
	defer mcancel()
	if err := msrv.Shutdown(mshutdown); err != nil {
		log.Error("metrics shutdown", "error", err)
		code = 1
	}
	for name, done := range map[string]chan struct{}{"feed": feedDone, "order consumer": ordersDone} {
		select { // the consumers stop with the context; do not wait for ever for them
		case <-done:
		case <-time.After(5 * time.Second):
			log.Error("a consumer did not stop in time", "consumer", name)
			code = 1
		}
	}
	return code
}

// publicMux is the browser-facing listener (STREAM_ADDR): the stream and the two probes. It never serves /metrics: that is on the
// internal METRICS_LISTEN_ADDR (E13.2a, D1).
func publicMux(stream, ready http.Handler) *http.ServeMux {
	mux := http.NewServeMux()
	mux.Handle("/stream", stream)
	// /healthz: the process is up (what the container's health check and a liveness probe ask: an outage of Kafka is not cured by a restart)
	mux.HandleFunc("GET /healthz", func(w http.ResponseWriter, _ *http.Request) { w.WriteHeader(http.StatusOK) })
	mux.Handle("GET /readyz", ready)
	return mux
}

// readinessHandler is /readyz: the prices and the order events are flowing. 503 when either consumer has had no sign of life from the
// broker for two minutes; the body says what they have seen: counts and times, never an event, an id or a payload.
func readinessHandler(ticks *feed.Feed, orderFeed *orders.Consumer, router *orders.Router) http.Handler {
	return http.HandlerFunc(func(w http.ResponseWriter, _ *http.Request) {
		state := readiness{State: ticks.State(), Orders: newOrderState(orderFeed, router)}
		w.Header().Set("Content-Type", "application/json")
		w.Header().Set("Cache-Control", "no-store")
		if !state.Healthy || !state.Orders.Healthy {
			w.WriteHeader(http.StatusServiceUnavailable)
		}
		_ = json.NewEncoder(w).Encode(state)
	})
}

// readiness is the body of /readyz: the tick feed's state as before, and the order channel's under "orders".
type readiness struct {
	feed.State
	Orders orderState `json:"orders"`
}

// orderState is the order consumer's state and the router's counters.
type orderState struct {
	orders.State
	Connections  int   `json:"connections"`  // connections registered for order events now
	Routed       int64 `json:"routed"`       // events put into a connection's buffer
	Deduplicated int64 `json:"deduplicated"` // redelivered events not sent again to a connection
	Overflows    int64 `json:"overflows"`    // connections ended because their order buffer was full
}

func newOrderState(c *orders.Consumer, r *orders.Router) orderState {
	st := r.Stats()
	return orderState{State: c.State(), Connections: st.Connections, Routed: st.Routed, Deduplicated: st.Deduplicated, Overflows: st.Overflows}
}

// healthcheck asks this process's own /healthz and answers with the exit code (the image's HEALTHCHECK). It prints nothing.
func healthcheck(getenv func(string) string) int {
	addr := strings.TrimSpace(getenv("STREAM_ADDR"))
	if addr == "" {
		addr = ":8090"
	}
	port := afterLastColon(addr)
	client := &http.Client{Timeout: 4 * time.Second, Transport: &http.Transport{Proxy: nil}}
	resp, err := client.Get("http://127.0.0.1:" + port + "/healthz")
	if err != nil {
		return 1
	}
	defer func() { _ = resp.Body.Close() }()
	if resp.StatusCode != http.StatusOK {
		return 1
	}
	return 0
}

func afterLastColon(s string) string {
	for i := len(s) - 1; i >= 0; i-- {
		if s[i] == ':' {
			return s[i+1:]
		}
	}
	return s
}
