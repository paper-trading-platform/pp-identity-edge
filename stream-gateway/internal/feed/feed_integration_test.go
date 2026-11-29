//go:build integration

package feed

import (
	"context"
	cryptorand "crypto/rand"
	"encoding/hex"
	"fmt"
	"io"
	"log/slog"
	"net"
	"os"
	"os/exec"
	"strings"
	"testing"
	"time"

	"github.com/twmb/franz-go/pkg/kadm"
	"github.com/twmb/franz-go/pkg/kgo"

	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/hub"
)

// Run: go test -tags integration ./internal/feed/
// With KAFKA_BROKERS set the tests use that cluster (the dev stack's: localhost:29092, with the `ticks` topic); otherwise they start a
// throwaway apache/kafka:3.9.0 container with the Docker CLI and remove it at the end.

func freePort(t *testing.T) int {
	t.Helper()
	l, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	defer func() { _ = l.Close() }()
	return l.Addr().(*net.TCPAddr).Port
}

func docker(t *testing.T, args ...string) string {
	t.Helper()
	out, err := exec.CommandContext(context.Background(), "docker", args...).CombinedOutput()
	if err != nil {
		t.Fatalf("docker %v: %v: %s", args, err, out)
	}
	return strings.TrimSpace(string(out))
}

func startKafka(t *testing.T) []string {
	t.Helper()
	if b := os.Getenv("KAFKA_BROKERS"); b != "" {
		return strings.Split(b, ",")
	}
	port := freePort(t)
	raw := make([]byte, 4)
	_, _ = cryptorand.Read(raw)
	name := "feed-kafka-" + hex.EncodeToString(raw)
	docker(t, "run", "-d", "--rm", "--name", name,
		"-p", fmt.Sprintf("127.0.0.1:%d:9092", port),
		"-e", "KAFKA_CLUSTER_ID=MkU3OEVBNTcwNTJENDM2Qk", "-e", "KAFKA_NODE_ID=1", "-e", "KAFKA_PROCESS_ROLES=broker,controller",
		"-e", "KAFKA_LISTENERS=PLAINTEXT://:9092,CONTROLLER://:9093",
		"-e", fmt.Sprintf("KAFKA_ADVERTISED_LISTENERS=PLAINTEXT://127.0.0.1:%d", port),
		"-e", "KAFKA_LISTENER_SECURITY_PROTOCOL_MAP=CONTROLLER:PLAINTEXT,PLAINTEXT:PLAINTEXT",
		"-e", "KAFKA_CONTROLLER_QUORUM_VOTERS=1@localhost:9093", "-e", "KAFKA_CONTROLLER_LISTENER_NAMES=CONTROLLER",
		"-e", "KAFKA_INTER_BROKER_LISTENER_NAME=PLAINTEXT", "-e", "KAFKA_AUTO_CREATE_TOPICS_ENABLE=false",
		"-e", "KAFKA_OFFSETS_TOPIC_REPLICATION_FACTOR=1", "-e", "KAFKA_TRANSACTION_STATE_LOG_REPLICATION_FACTOR=1",
		"-e", "KAFKA_TRANSACTION_STATE_LOG_MIN_ISR=1", "-e", "KAFKA_GROUP_INITIAL_REBALANCE_DELAY_MS=0",
		"apache/kafka:3.9.0")
	t.Cleanup(func() { _ = exec.CommandContext(context.Background(), "docker", "rm", "-f", name).Run() })
	brokers := []string{fmt.Sprintf("127.0.0.1:%d", port)}
	deadline := time.Now().Add(120 * time.Second)
	for {
		cl, err := kgo.NewClient(kgo.SeedBrokers(brokers...))
		if err == nil {
			ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
			_, err = kadm.NewClient(cl).ListTopics(ctx)
			cancel()
			cl.Close()
		}
		if err == nil {
			return brokers
		}
		if time.Now().After(deadline) {
			t.Fatalf("kafka did not start: %v", err)
		}
		time.Sleep(time.Second)
	}
}

func createTopic(t *testing.T, brokers []string, topic string) {
	t.Helper()
	cl, err := kgo.NewClient(kgo.SeedBrokers(brokers...))
	if err != nil {
		t.Fatal(err)
	}
	defer cl.Close()
	if _, err := kadm.NewClient(cl).CreateTopic(context.Background(), 3, 1, nil, topic); err != nil && !strings.Contains(err.Error(), "TOPIC_ALREADY_EXISTS") {
		t.Fatal(err)
	}
}

func produce(t *testing.T, brokers []string, topic string, values ...string) {
	t.Helper()
	cl, err := kgo.NewClient(kgo.SeedBrokers(brokers...), kgo.RecordPartitioner(kgo.StickyKeyPartitioner(nil)))
	if err != nil {
		t.Fatal(err)
	}
	defer cl.Close()
	for _, v := range values {
		r := &kgo.Record{Topic: topic, Key: []byte("BTCUSDT"), Value: []byte(v)}
		if err := cl.ProduceSync(context.Background(), r).FirstErr(); err != nil {
			t.Fatal(err)
		}
	}
}

func tickEvent(symbol string, seq int, price string) string {
	return fmt.Sprintf(`{"eventId":"00000000-0000-4000-8000-%012d","type":"Tick","version":1,"occurredAt":"2026-01-02T00:00:00Z","payload":{"symbol":%q,"tsUs":%d,"seq":%d,"price":%q,"qty":"1.00000000","side":"buy","datasetId":"it"}}`,
		seq, symbol, 1767364200000000+seq, seq, price)
}

func TestATickProducedToTheTopicReachesASubscribedClient(t *testing.T) {
	brokers := startKafka(t)
	topic := fmt.Sprintf("ticks-it-%d", time.Now().UnixNano())
	createTopic(t, brokers, topic)

	// a tick that is already in the topic before the feed starts must not be delivered: the feed starts at the end
	produce(t, brokers, topic, tickEvent("BTCUSDT", 1, "1.00000000"))

	h := hub.New()
	client := h.Subscribe([]string{"BTCUSDT"})
	f, err := New(brokers, topic, h, slog.New(slog.NewTextHandler(io.Discard, nil)))
	if err != nil {
		t.Fatal(err)
	}
	ctx, cancel := context.WithCancel(context.Background())
	done := make(chan struct{})
	go func() { _ = f.Run(ctx); close(done) }()
	defer func() { cancel(); <-done }()

	// poison records and then two good ticks: the poison is skipped and counted; the client holds the newest tick (E5.4 conflates 2 and 3)
	deadline := time.Now().Add(60 * time.Second)
	var got []hub.Tick
	for len(got) < 1 && time.Now().Before(deadline) {
		produce(t, brokers, topic, "not json at all", `{"type":"Tick"}`, tickEvent("BTCUSDT", 2, "65432.10987654"), tickEvent("BTCUSDT", 3, "65433.00000000"))
		time.Sleep(2 * time.Second)
		got = append(got, client.Take()...) // conflated: the newest tick per symbol
	}
	if len(got) < 1 {
		t.Fatalf("received no tick (skipped so far: %d)", f.Skipped())
	}
	for i, tk := range got {
		if tk.Seq < 2 {
			t.Fatalf("tick %+v: the tick from before the start must not be delivered", tk)
		}
		if i > 0 && tk.Seq <= got[i-1].Seq {
			t.Fatalf("not in order: %+v", got)
		}
	}
	if last := got[len(got)-1]; last.Seq != 3 || last.Price != "65433.00000000" {
		t.Fatalf("the newest tick is %+v, want seq 3", last)
	}
	if f.Skipped() < 2 {
		t.Fatalf("%d records skipped, want the poison counted", f.Skipped())
	}
	if !f.Healthy() {
		t.Fatal("the feed reports itself unhealthy while the broker is up")
	}
}

func TestAFeedWithNoBrokerReportsUnhealthyAfterTwoMinutes(t *testing.T) {
	f, err := New([]string{"127.0.0.1:1"}, "ticks", hub.New(), slog.New(slog.NewTextHandler(io.Discard, nil)))
	if err != nil {
		t.Fatal(err)
	}
	defer f.client.Close()
	now := time.Now()
	f.now = func() time.Time { return now }
	f.lastOK.Store(now.UnixNano())
	if !f.Healthy() {
		t.Fatal("unhealthy at once")
	}
	f.now = func() time.Time { return now.Add(119 * time.Second) }
	if !f.Healthy() {
		t.Fatal("unhealthy before two minutes")
	}
	f.now = func() time.Time { return now.Add(121 * time.Second) }
	if f.Healthy() {
		t.Fatal("still healthy after two minutes without a sign of life")
	}
}
