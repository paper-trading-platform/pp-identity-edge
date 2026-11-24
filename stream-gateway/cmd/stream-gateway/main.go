// Command stream-gateway fans out live prices and order events to browsers over server-sent events. This file only wires things
// together: settings, dependencies, the HTTP server and the shutdown.
package main

import (
	"context"
	"errors"
	"fmt"
	"log/slog"
	"net/http"
	"os"
	"os/signal"
	"strings"
	"syscall"
	"time"

	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/limits"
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

	store := ticket.NewValkey(cfg.ValkeyAddr, cfg.ValkeyPassword)
	defer func() { _ = store.Close() }()

	mux := http.NewServeMux()
	stream := sse.New(sse.Options{AllowedOrigin: cfg.AllowedOrigin, Tickets: store, Clock: clock.Real{}, Log: log, Limits: limits.NewRegistry(limits.MaxConnectionsPerUser)})
	mux.Handle("/stream", stream)
	mux.HandleFunc("GET /healthz", func(w http.ResponseWriter, _ *http.Request) { w.WriteHeader(http.StatusOK) })

	srv := &http.Server{
		Addr:              cfg.Addr,
		Handler:           mux,
		ReadHeaderTimeout: 5 * time.Second,
		MaxHeaderBytes:    16 << 10,
		IdleTimeout:       60 * time.Second, // a keep-alive connection that does nothing does not stay for ever (there is no WriteTimeout: streams are long)
	}
	srv.RegisterOnShutdown(stream.Close) // a restart ends the streams with an event instead of cutting them off
	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()
	errc := make(chan error, 1)
	go func() { errc <- srv.ListenAndServe() }()
	log.Info("stream gateway listening", "addr", cfg.Addr)

	select {
	case err := <-errc:
		log.Error("server stopped", "error", err)
		return 1
	case <-ctx.Done():
	}
	shutdown, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()
	if err := srv.Shutdown(shutdown); err != nil && !errors.Is(err, context.DeadlineExceeded) {
		log.Error("shutdown", "error", err)
		return 1
	}
	return 0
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
