package config

import (
	"strings"
	"testing"
)

func env(m map[string]string) func(string) string { return func(k string) string { return m[k] } }

func TestLoadReadsTheSettingsAndDefaultsTheAddress(t *testing.T) {
	c, err := Load(env(map[string]string{"VALKEY_ADDR": "valkey:6379", "STREAM_ALLOWED_ORIGIN": "http://localhost:8088", "KAFKA_BROKERS": "kafka:9092, other:9092,"}))
	if err != nil {
		t.Fatal(err)
	}
	if len(c.KafkaBrokers) != 2 || c.KafkaBrokers[1] != "other:9092" {
		t.Fatalf("brokers %v", c.KafkaBrokers)
	}
	if c.Addr != ":8090" || c.ValkeyAddr != "valkey:6379" || c.AllowedOrigin != "http://localhost:8088" {
		t.Fatalf("%+v", c)
	}
}

func TestLoadRefusesWhatIsMissingOrBadAndNamesOnlyTheVariable(t *testing.T) {
	cases := []struct {
		name string
		env  map[string]string
		want string
	}{
		{"no valkey", map[string]string{"STREAM_ALLOWED_ORIGIN": "http://localhost:8088", "KAFKA_BROKERS": "k:9092"}, "VALKEY_ADDR"},
		{"no brokers", map[string]string{"VALKEY_ADDR": "v:6379", "STREAM_ALLOWED_ORIGIN": "http://localhost:8088"}, "KAFKA_BROKERS"},
		{"no origin", map[string]string{"VALKEY_ADDR": "v:6379"}, "STREAM_ALLOWED_ORIGIN"},
		{"a wildcard", map[string]string{"VALKEY_ADDR": "v:6379", "STREAM_ALLOWED_ORIGIN": "*"}, "STREAM_ALLOWED_ORIGIN"},
		{"a path", map[string]string{"VALKEY_ADDR": "v:6379", "STREAM_ALLOWED_ORIGIN": "http://localhost:8088/app"}, "STREAM_ALLOWED_ORIGIN"},
		{"a trailing slash", map[string]string{"VALKEY_ADDR": "v:6379", "STREAM_ALLOWED_ORIGIN": "http://localhost:8088/"}, "STREAM_ALLOWED_ORIGIN"},
		{"a list", map[string]string{"VALKEY_ADDR": "v:6379", "STREAM_ALLOWED_ORIGIN": "http://a.test,http://b.test"}, "STREAM_ALLOWED_ORIGIN"},
		{"another scheme", map[string]string{"VALKEY_ADDR": "v:6379", "STREAM_ALLOWED_ORIGIN": "ftp://localhost"}, "STREAM_ALLOWED_ORIGIN"},
		{"user info", map[string]string{"VALKEY_ADDR": "v:6379", "STREAM_ALLOWED_ORIGIN": "http://user:secretpass@localhost"}, "STREAM_ALLOWED_ORIGIN"},
		{"an upper case host", map[string]string{"VALKEY_ADDR": "v:6379", "STREAM_ALLOWED_ORIGIN": "http://LOCALHOST:8088"}, "STREAM_ALLOWED_ORIGIN"},
		{"the default http port", map[string]string{"VALKEY_ADDR": "v:6379", "STREAM_ALLOWED_ORIGIN": "http://localhost:80"}, "STREAM_ALLOWED_ORIGIN"},
		{"the default https port", map[string]string{"VALKEY_ADDR": "v:6379", "STREAM_ALLOWED_ORIGIN": "https://example.test:443"}, "STREAM_ALLOWED_ORIGIN"},
		{"a wildcard host", map[string]string{"VALKEY_ADDR": "v:6379", "STREAM_ALLOWED_ORIGIN": "http://*.example.test"}, "STREAM_ALLOWED_ORIGIN"},
	}
	for _, c := range cases {
		t.Run(c.name, func(t *testing.T) {
			_, err := Load(env(c.env))
			if err == nil || !strings.Contains(err.Error(), c.want) {
				t.Fatalf("Load = %v, want an error naming %s", err, c.want)
			}
			for _, v := range c.env {
				if strings.Contains(v, "secretpass") && strings.Contains(err.Error(), "secretpass") {
					t.Fatalf("the error quotes a value: %v", err)
				}
			}
		})
	}
}

func baseEnv() map[string]string {
	return map[string]string{"VALKEY_ADDR": "v:6379", "STREAM_ALLOWED_ORIGIN": "http://localhost:8088", "KAFKA_BROKERS": "k:9092"}
}

func TestTheOrderChannelHasDefaults(t *testing.T) {
	c, err := Load(env(baseEnv()))
	if err != nil {
		t.Fatal(err)
	}
	if c.OrderTopic != "order-events" || c.OrderBuffer != 256 {
		t.Fatalf("topic %q, buffer %d", c.OrderTopic, c.OrderBuffer)
	}
}

func TestTheOrderChannelSettingsCanBeChanged(t *testing.T) {
	e := baseEnv()
	e["KAFKA_TOPIC_ORDER_EVENTS"] = " orders-test "
	e["ORDER_EVENTS_BUFFER"] = "8"
	c, err := Load(env(e))
	if err != nil {
		t.Fatal(err)
	}
	if c.OrderTopic != "orders-test" || c.OrderBuffer != 8 {
		t.Fatalf("topic %q, buffer %d", c.OrderTopic, c.OrderBuffer)
	}
}

func TestABadOrderChannelSettingStopsTheStartAndNamesOnlyTheVariable(t *testing.T) {
	for name, kv := range map[string][2]string{
		"zero buffer":      {"ORDER_EVENTS_BUFFER", "0"},
		"negative buffer":  {"ORDER_EVENTS_BUFFER", "-1"},
		"text buffer":      {"ORDER_EVENTS_BUFFER", "lots-secretpass"},
		"huge buffer":      {"ORDER_EVENTS_BUFFER", "10001"},
		"a topic with bad": {"KAFKA_TOPIC_ORDER_EVENTS", "bad topic/secretpass"},
	} {
		t.Run(name, func(t *testing.T) {
			e := baseEnv()
			e[kv[0]] = kv[1]
			_, err := Load(env(e))
			if err == nil || !strings.Contains(err.Error(), kv[0]) {
				t.Fatalf("Load = %v, want an error naming %s", err, kv[0])
			}
			if strings.Contains(err.Error(), "secretpass") {
				t.Fatalf("the error quotes a value: %v", err)
			}
		})
	}
}

func TestTheMetricsListenerHasALoopbackDefault(t *testing.T) {
	c, err := Load(env(baseEnv()))
	if err != nil {
		t.Fatal(err)
	}
	if c.MetricsAddr != "127.0.0.1:9103" {
		t.Fatalf("metrics address %q", c.MetricsAddr)
	}
}

func TestTheMetricsListenerSettingCanBeChanged(t *testing.T) {
	e := baseEnv()
	e["METRICS_LISTEN_ADDR"] = " 0.0.0.0:9203 "
	c, err := Load(env(e))
	if err != nil {
		t.Fatal(err)
	}
	if c.MetricsAddr != "0.0.0.0:9203" {
		t.Fatalf("metrics address %q", c.MetricsAddr)
	}
}

func TestABadMetricsListenerStopsTheStartAndNamesOnlyTheVariable(t *testing.T) {
	for name, v := range map[string]string{
		"no port":        "127.0.0.1",
		"text port":      "127.0.0.1:metrics-secretpass",
		"port too big":   "127.0.0.1:70000",
		"port zero":      "127.0.0.1:0",
		"not an address": "secretpass",
	} {
		t.Run(name, func(t *testing.T) {
			e := baseEnv()
			e["METRICS_LISTEN_ADDR"] = v
			_, err := Load(env(e))
			if err == nil || !strings.Contains(err.Error(), "METRICS_LISTEN_ADDR") {
				t.Fatalf("Load = %v, want an error naming METRICS_LISTEN_ADDR", err)
			}
			if strings.Contains(err.Error(), "secretpass") {
				t.Fatalf("the error quotes a value: %v", err)
			}
		})
	}
}
