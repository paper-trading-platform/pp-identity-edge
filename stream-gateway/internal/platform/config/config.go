// Package config reads the service's settings from the environment and checks them at start. A message names the variable and never
// quotes its value.
package config

import (
	"errors"
	"fmt"
	"net"
	"net/url"
	"regexp"
	"strconv"
	"strings"
)

// Config is everything the service needs from the environment.
type Config struct {
	// Addr is where the HTTP server listens (STREAM_ADDR).
	Addr string
	// ValkeyAddr is host:port of the store that holds the tickets (VALKEY_ADDR).
	ValkeyAddr string
	// KafkaBrokers are the seed brokers of the `ticks` topic (KAFKA_BROKERS, comma-separated).
	KafkaBrokers []string
	// ValkeyPassword is the store's password when it has one (VALKEY_PASSWORD, optional, never logged).
	ValkeyPassword string
	// AllowedOrigin is the one origin that may open a stream (STREAM_ALLOWED_ORIGIN): the dashboard's.
	AllowedOrigin string
	// OrderTopic is the topic of order events (KAFKA_TOPIC_ORDER_EVENTS, default order-events).
	OrderTopic string
	// OrderBuffer is how many order events one connection may have pending before it is ended (ORDER_EVENTS_BUFFER, default 256).
	OrderBuffer int
	// MetricsAddr is where the internal Prometheus /metrics listens (METRICS_LISTEN_ADDR, default 127.0.0.1:9103). It is never the
	// browser-facing address (E13.2a D1, D2).
	MetricsAddr string
}

// MaxOrderBuffer bounds ORDER_EVENTS_BUFFER: every connection may hold that many pending events.
const MaxOrderBuffer = 10000 // 10000 events of at most 64 KiB: a bound on what one stalled connection can hold

var topicName = regexp.MustCompile(`^[A-Za-z0-9._-]{1,249}$`)

func validTopic(s string) bool { return topicName.MatchString(s) && s != "." && s != ".." }

// Load reads and checks the environment.
func Load(getenv func(string) string) (Config, error) {
	c := Config{
		Addr:           strings.TrimSpace(getenv("STREAM_ADDR")),
		ValkeyAddr:     strings.TrimSpace(getenv("VALKEY_ADDR")),
		ValkeyPassword: getenv("VALKEY_PASSWORD"),
		AllowedOrigin:  strings.TrimSpace(getenv("STREAM_ALLOWED_ORIGIN")),
	}
	if c.Addr == "" {
		c.Addr = ":8090"
	}
	for _, b := range strings.Split(getenv("KAFKA_BROKERS"), ",") {
		if b = strings.TrimSpace(b); b != "" {
			c.KafkaBrokers = append(c.KafkaBrokers, b)
		}
	}
	c.OrderTopic = strings.TrimSpace(getenv("KAFKA_TOPIC_ORDER_EVENTS"))
	if c.OrderTopic == "" {
		c.OrderTopic = "order-events"
	}
	c.OrderBuffer = 256
	var errs []error
	if !validTopic(c.OrderTopic) {
		errs = append(errs, errors.New("KAFKA_TOPIC_ORDER_EVENTS must be a Kafka topic name (letters, digits, . _ -)"))
	}
	if v := strings.TrimSpace(getenv("ORDER_EVENTS_BUFFER")); v != "" {
		if n, err := strconv.Atoi(v); err != nil || n < 1 || n > MaxOrderBuffer {
			errs = append(errs, fmt.Errorf("ORDER_EVENTS_BUFFER must be a whole number from 1 to %d", MaxOrderBuffer))
		} else {
			c.OrderBuffer = n
		}
	}
	c.MetricsAddr = strings.TrimSpace(getenv("METRICS_LISTEN_ADDR"))
	if c.MetricsAddr == "" {
		c.MetricsAddr = "127.0.0.1:9103"
	} else if !validListenAddr(c.MetricsAddr) {
		errs = append(errs, errors.New("METRICS_LISTEN_ADDR must be host:port such as 127.0.0.1:9103 (a port from 1 to 65535)"))
	}
	if len(c.KafkaBrokers) == 0 {
		errs = append(errs, errors.New("KAFKA_BROKERS is not set (host:port of the Kafka brokers, comma-separated)"))
	}
	if c.ValkeyAddr == "" {
		errs = append(errs, errors.New("VALKEY_ADDR is not set (host:port of the store that holds the stream tickets)"))
	}
	if c.AllowedOrigin == "" {
		errs = append(errs, errors.New("STREAM_ALLOWED_ORIGIN is not set (the dashboard's origin, such as http://localhost:8088)"))
	} else if !ValidOrigin(c.AllowedOrigin) {
		errs = append(errs, errors.New("STREAM_ALLOWED_ORIGIN must be one http or https origin such as http://localhost:8088 (no path, query or wildcard)"))
	}
	if err := errors.Join(errs...); err != nil {
		return Config{}, fmt.Errorf("configuration: %w", err)
	}
	return c, nil
}

// validListenAddr accepts host:port with a decimal port from 1 to 65535 (the host may be empty or an address).
func validListenAddr(s string) bool {
	_, port, err := net.SplitHostPort(s)
	if err != nil || port == "" || len(port) > 5 {
		return false
	}
	for _, r := range port {
		if r < '0' || r > '9' {
			return false
		}
	}
	n, err := strconv.Atoi(port)
	return err == nil && n >= 1 && n <= 65535
}

// ValidOrigin accepts exactly `scheme://host[:port]` for http and https: no path, query, fragment, user info, wildcard or list.
func ValidOrigin(s string) bool {
	u, err := url.Parse(s)
	if err != nil || (u.Scheme != "http" && u.Scheme != "https") || u.Host == "" || u.User != nil {
		return false
	}
	if strings.ContainsAny(s, "*, ") {
		return false
	}
	// what a browser sends: a lower-case host and no port that is the default of the scheme (anything else would never match)
	if u.Host != strings.ToLower(u.Host) || (u.Scheme == "http" && u.Port() == "80") || (u.Scheme == "https" && u.Port() == "443") {
		return false
	}
	return s == u.Scheme+"://"+u.Host
}
