package metrics_test

import (
	"io"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"

	"github.com/prometheus/client_golang/prometheus"

	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/metrics"
)

// wantFamilies are the names and types the metrics listener must serve (docs/wp/E13.2a.md).
var wantFamilies = []struct{ name, typ string }{
	{"streamgw_connections", "gauge"},
	{"streamgw_connections_opened_total", "counter"},
	{"streamgw_connections_rejected_total", "counter"},
	{"streamgw_events_sent_total", "counter"},
	{"streamgw_slow_consumer_disconnects_total", "counter"},
	{"streamgw_order_events_consumed_total", "counter"},
	{"streamgw_order_events_skipped_total", "counter"},
	{"streamgw_order_events_deduplicated_total", "counter"},
	{"streamgw_ticks_consumed_total", "counter"},
}

func newRegistry() *prometheus.Registry {
	reg := prometheus.NewRegistry()
	metrics.New(reg, metrics.Sources{
		Ticks:               func() int64 { return 5 },
		OrderEventsConsumed: func() int64 { return 6 },
		OrderEventsSkipped:  func() int64 { return 7 },
		OrderDeduplicated:   func() int64 { return 8 },
	})
	return reg
}

func TestEveryNameIsServedOnTheMetricsListener(t *testing.T) {
	srv := httptest.NewServer(metrics.Handler(newRegistry()))
	t.Cleanup(srv.Close)
	resp, err := http.Get(srv.URL + "/metrics")
	if err != nil {
		t.Fatal(err)
	}
	defer func() { _ = resp.Body.Close() }()
	body, err := io.ReadAll(resp.Body)
	if err != nil {
		t.Fatal(err)
	}
	if resp.StatusCode != http.StatusOK {
		t.Fatalf("status %d", resp.StatusCode)
	}
	for _, f := range wantFamilies {
		if !strings.Contains(string(body), "# TYPE "+f.name+" "+f.typ+"\n") {
			t.Errorf("%s (%s) is not served", f.name, f.typ)
		}
	}
	// the sources are read at scrape time: the counter shows what the source says now
	if !strings.Contains(string(body), "streamgw_ticks_consumed_total 5\n") {
		t.Errorf("streamgw_ticks_consumed_total does not read its source")
	}
}

func TestTheMetricsListenerServesMetricsAndNothingElse(t *testing.T) {
	h := metrics.Handler(newRegistry())
	for path, want := range map[string]int{"/metrics": http.StatusOK, "/healthz": http.StatusNotFound, "/stream": http.StatusNotFound, "/": http.StatusNotFound} {
		rec := httptest.NewRecorder()
		h.ServeHTTP(rec, httptest.NewRequest(http.MethodGet, path, nil))
		if rec.Code != want {
			t.Errorf("GET %s = %d, want %d", path, rec.Code, want)
		}
	}
}

// TestTheLabelSetsAreFixed: a series carries only the documented label names, and each label takes only its fixed values, so no user
// id, ticket, symbol or payload value can end up in a metric (D3).
func TestTheLabelSetsAreFixed(t *testing.T) {
	mfs, err := newRegistry().Gather()
	if err != nil {
		t.Fatal(err)
	}
	wantLabels := map[string]string{
		"streamgw_connections_rejected_total":      "reason",
		"streamgw_events_sent_total":               "event",
		"streamgw_slow_consumer_disconnects_total": "channel",
	}
	fixed := map[string]map[string]bool{
		"reason":  {"origin": true, "ticket": true, "limit": true, "symbols": true, "validation": true, "store": true, "internal": true},
		"event":   {"price": true, "order": true},
		"channel": {"price": true, "order": true},
	}
	seen := map[string]bool{}
	for _, mf := range mfs {
		name := mf.GetName()
		if !strings.HasPrefix(name, "streamgw_") {
			continue
		}
		seen[name] = true
		for _, m := range mf.GetMetric() {
			var names []string
			for _, l := range m.GetLabel() {
				names = append(names, l.GetName())
				if !fixed[l.GetName()][l.GetValue()] {
					t.Errorf("%s: label %s=%q is not one of its fixed values", name, l.GetName(), l.GetValue())
				}
			}
			want := ""
			if l, ok := wantLabels[name]; ok {
				want = l
			}
			if strings.Join(names, ",") != want {
				t.Errorf("%s has labels %v, want %q", name, names, want)
			}
		}
	}
	for _, f := range wantFamilies {
		if !seen[f.name] {
			t.Errorf("%s has no series", f.name)
		}
	}
}
