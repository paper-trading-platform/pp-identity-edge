//go:build integration

package orders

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
)

// Run: go test -race -tags integration ./internal/orders/...
// With KAFKA_BROKERS set the tests use that cluster (the dev stack's: localhost:29092); otherwise they start a throwaway
// apache/kafka:3.9.0 container with the Docker CLI and remove it at the end. Without Docker (and without KAFKA_BROKERS) they FAIL: a
// missing broker is never a silent skip.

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
	name := "orders-kafka-" + hex.EncodeToString(raw)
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

// produce sends the records in order, one at a time, each waiting for its confirmation (like the ledger's relay). The key is the first
// element of each pair.
func produce(t *testing.T, brokers []string, topic string, keyValue ...string) {
	t.Helper()
	cl, err := kgo.NewClient(kgo.SeedBrokers(brokers...), kgo.RecordPartitioner(kgo.StickyKeyPartitioner(nil)))
	if err != nil {
		t.Fatal(err)
	}
	defer cl.Close()
	for i := 0; i+1 < len(keyValue); i += 2 {
		r := &kgo.Record{Topic: topic, Value: []byte(keyValue[i+1])}
		if keyValue[i] != "" {
			r.Key = []byte(keyValue[i])
		}
		if err := cl.ProduceSync(context.Background(), r).FirstErr(); err != nil {
			t.Fatal(err)
		}
	}
}

func waitUntil(t *testing.T, what string, cond func() bool) {
	t.Helper()
	deadline := time.Now().Add(60 * time.Second)
	for !cond() {
		if time.Now().After(deadline) {
			t.Fatalf("timed out waiting for %s", what)
		}
		time.Sleep(50 * time.Millisecond)
	}
}

func TestOrderEventsProducedToTheTopicReachTheRightConnectionsInOrderAndOnce(t *testing.T) {
	brokers := startKafka(t)
	topic := fmt.Sprintf("order-events-it-%d", time.Now().UnixNano())
	createTopic(t, brokers, topic)
	const carol = "11111111-2222-4333-8444-555555555555"

	// an event that is already in the topic before the consumer starts must not be delivered: the consumer starts at the end
	_, old := orderRecord(alice, 1000)
	produce(t, brokers, topic, alice, old)

	router := NewRouter(256)
	defer router.Close()
	alice1, alice2, bobSub := router.Register(alice), router.Register(alice), router.Register(bob)
	c, err := NewConsumer(brokers, topic, router, slog.New(slog.NewTextHandler(io.Discard, nil)))
	if err != nil {
		t.Fatal(err)
	}
	ctx, cancel := context.WithCancel(context.Background())
	done := make(chan struct{})
	go func() { _ = c.Run(ctx); close(done) }()
	defer func() { cancel(); <-done }()

	// wait until the consumer is positioned at the end of every partition: probe events for accounts nobody has open, from many keys so
	// that all three partitions get some, until a good number have arrived
	probe := func(round int) {
		var kv []string
		for i := 0; i < 30; i++ {
			account := fmt.Sprintf("00000000-0000-4000-8000-%012d", round*100+i)
			_, v := orderRecord(account, int64(round+1))
			kv = append(kv, account, v)
		}
		produce(t, brokers, topic, kv...)
	}
	for round := 0; c.State().Events < 30; round++ {
		if round > 120 {
			t.Fatalf("the consumer never caught up (events %d, skipped %d)", c.State().Events, c.Skipped())
		}
		probe(round)
		time.Sleep(500 * time.Millisecond)
	}
	before := c.State().Events

	// the real traffic, in the order the ledger's relay would publish it: Alice's 1 to 5 and Bob's 10 to 12 interleaved, an event for a
	// user with no connection, three records that are not order events of their key, and a relay restart that sends Alice's 4 and 5 again
	rec := func(account string, seq int64) (string, string) { return orderRecord(account, seq) }
	var kv []string
	add := func(account string, seq int64) {
		k, v := rec(account, seq)
		kv = append(kv, k, v)
	}
	add(alice, 1)
	add(bob, 10)
	add(alice, 2)
	add(carol, 7)
	_, wrongKeyValue := rec(alice, 99)
	kv = append(kv, bob, wrongKeyValue) // the key is Bob's, the payload is Alice's: skipped, never routed by either
	kv = append(kv, alice, "not json at all")
	add(alice, 3)
	add(bob, 11)
	add(alice, 4)
	add(alice, 5)
	add(bob, 12)
	add(alice, 4) // redelivered
	add(alice, 5)
	produce(t, brokers, topic, kv...)

	collect := func(s *Subscription, n int) []int64 {
		var got []int64
		waitUntil(t, fmt.Sprintf("%d events", n), func() bool {
			for {
				e, ok := s.Next()
				if !ok {
					return len(got) >= n
				}
				got = append(got, e.Sequence)
			}
		})
		return got
	}
	if got := collect(alice1, 5); !equal(got, []int64{1, 2, 3, 4, 5}) {
		t.Fatalf("Alice's first connection got %v", got)
	}
	if got := collect(alice2, 5); !equal(got, []int64{1, 2, 3, 4, 5}) {
		t.Fatalf("Alice's second connection got %v", got)
	}
	if got := collect(bobSub, 3); !equal(got, []int64{10, 11, 12}) {
		t.Fatalf("Bob's connection got %v", got)
	}
	// the redelivered records have been read by now (they are at the end of Alice's partition): wait for them to be counted
	waitUntil(t, "the redelivered records", func() bool { return router.Stats().Deduplicated >= 4 })
	for name, s := range map[string]*Subscription{"alice 1": alice1, "alice 2": alice2, "bob": bobSub} {
		if e, ok := s.Next(); ok {
			t.Fatalf("%s got one more event after the expected ones: sequence %d", name, e.Sequence)
		}
	}
	st := router.Stats()
	if st.Routed < 13 || st.Deduplicated != 4 || st.Overflows != 0 { // 5+5+3 for the three connections, plus none for the probes
		t.Fatalf("router stats %+v", st)
	}
	if got := c.State().Events - before; got != 11 { // 5 of Alice's and the 2 redelivered, 3 of Bob's, 1 of Carol's
		t.Fatalf("%d accepted events in the traffic, want 11", got)
	}
	if c.Skipped() != 2 || c.SkippedBy(ReasonKey) != 1 || c.SkippedBy(ReasonMalformed) != 1 {
		t.Fatalf("skipped %d (key %d, malformed %d), want the two bad records", c.Skipped(), c.SkippedBy(ReasonKey), c.SkippedBy(ReasonMalformed))
	}
	if !c.Healthy() {
		t.Fatal("the consumer reports itself unhealthy while the broker is up")
	}
}

// orderRecord is the key and the value of a contract-shaped event of the account.
func orderRecord(account string, seq int64) (key, value string) {
	return account, filled(account, int(seq))
}
