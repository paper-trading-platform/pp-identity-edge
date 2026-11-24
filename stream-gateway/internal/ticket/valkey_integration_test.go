//go:build integration

package ticket

import (
	"context"
	cryptorand "crypto/rand"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"github.com/redis/go-redis/v9"
)

// Run: go test -tags integration ./internal/ticket/
// With VALKEY_ADDR set the tests use that server; otherwise they start a throwaway valkey/valkey:8.0.2-alpine container with the Docker
// CLI (the dev stack's image) and remove it at the end.
var addr string

func TestMain(m *testing.M) { os.Exit(runAll(m)) }

func runAll(m *testing.M) int {
	if addr = os.Getenv("VALKEY_ADDR"); addr != "" {
		return m.Run()
	}
	b := make([]byte, 4)
	_, _ = cryptorand.Read(b)
	name := "ticket-test-" + hex.EncodeToString(b)
	out, err := exec.CommandContext(context.Background(), "docker", "run", "-d", "--rm", "--name", name, "-p", "127.0.0.1::6379", "valkey/valkey:8.0.2-alpine").CombinedOutput()
	if err != nil {
		fmt.Fprintf(os.Stderr, "docker run valkey: %v: %s\n", err, out)
		return 1
	}
	defer func() { _ = exec.CommandContext(context.Background(), "docker", "rm", "-f", name).Run() }()
	port, err := exec.CommandContext(context.Background(), "docker", "port", name, "6379/tcp").Output()
	if err != nil {
		fmt.Fprintf(os.Stderr, "docker port: %v\n", err)
		return 1
	}
	addr = strings.Replace(strings.TrimSpace(strings.Split(string(port), "\n")[0]), "0.0.0.0", "127.0.0.1", 1)
	cl := redis.NewClient(&redis.Options{Addr: addr})
	defer func() { _ = cl.Close() }()
	for i := 0; ; i++ {
		if cl.Ping(context.Background()).Err() == nil {
			break
		}
		if i > 100 {
			fmt.Fprintln(os.Stderr, "valkey did not start")
			return 1
		}
		time.Sleep(100 * time.Millisecond)
	}
	return m.Run()
}

type example struct {
	Name   string `json:"name"`
	Key    string `json:"key"`
	Value  string `json:"value"`
	Expect string `json:"expect"`
}

func examples(t *testing.T, kind string) []example {
	t.Helper()
	files, err := filepath.Glob(filepath.Join("..", "..", "..", "..", "contracts", "redis", "examples", kind, "*.json"))
	if err != nil || len(files) == 0 {
		t.Fatalf("no %s examples found: %v", kind, err)
	}
	var out []example
	for _, f := range files {
		raw, err := os.ReadFile(f)
		if err != nil {
			t.Fatal(err)
		}
		var e example
		if err := json.Unmarshal(raw, &e); err != nil {
			t.Fatal(err)
		}
		out = append(out, e)
	}
	return out
}

func clientAndStore(t *testing.T) (*redis.Client, *Valkey) {
	t.Helper()
	cl := redis.NewClient(&redis.Options{Addr: addr})
	v := NewValkey(addr, "")
	t.Cleanup(func() { _ = cl.Close(); _ = v.Close() })
	return cl, v
}

// The key and the value of every valid example of the contract, written the way auth writes them (SET key value EX 30 NX), are read
// once and then are gone.
func TestTakeReadsWhatAuthWritesAndOnlyOnce(t *testing.T) {
	cl, v := clientAndStore(t)
	ctx := context.Background()
	for _, e := range examples(t, "valid") {
		if err := cl.SetArgs(ctx, e.Key, e.Value, redis.SetArgs{Mode: "NX", TTL: 30 * time.Second}).Err(); err != nil {
			t.Fatal(err)
		}
		ticket := strings.TrimPrefix(e.Key, KeyPrefix)
		got, err := v.Take(ctx, ticket)
		if err != nil || got != e.Value {
			t.Fatalf("%s: Take = %q, %v", e.Key, got, err)
		}
		if _, err := v.Take(ctx, ticket); err != ErrNotFound {
			t.Fatalf("%s: second Take = %v, want ErrNotFound", e.Key, err)
		}
		if n, _ := cl.Exists(ctx, e.Key).Result(); n != 0 {
			t.Fatalf("%s is still in the store", e.Key)
		}
	}
}

func TestTakeOfAnExpiredTicketFindsNothing(t *testing.T) {
	cl, v := clientAndStore(t)
	ctx := context.Background()
	key := KeyPrefix + "tk_ExpiredExpiredExpiredExpired1234"[:35]
	if err := cl.Set(ctx, key, "0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d", 150*time.Millisecond).Err(); err != nil {
		t.Fatal(err)
	}
	deadline := time.Now().Add(5 * time.Second)
	for {
		if _, err := v.Take(ctx, strings.TrimPrefix(key, KeyPrefix)); err == ErrNotFound {
			return
		}
		if time.Now().After(deadline) {
			t.Fatal("the ticket did not expire")
		}
		_ = cl.Set(ctx, key, "0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d", 150*time.Millisecond).Err()
		time.Sleep(400 * time.Millisecond)
	}
}

// What is not a ticket never reaches GETDEL: a key that exists under a wrong form is not touched.
func TestTakeNeverTouchesAKeyThatIsNotATicketKey(t *testing.T) {
	cl, v := clientAndStore(t)
	ctx := context.Background()
	for _, e := range examples(t, "invalid") {
		if e.Expect == "ttl" {
			continue // the expiry cannot be seen by the reader; the writer's side of the contract (E1.6) tests it
		}
		if err := cl.Set(ctx, e.Key, e.Value, time.Minute).Err(); err != nil {
			t.Fatal(err)
		}
		ticket := strings.TrimPrefix(e.Key, KeyPrefix)
		if _, err := v.Take(ctx, ticket); err != ErrNotFound {
			t.Fatalf("%q: %v", ticket, err)
		}
		// a key that has a valid ticket form (a bad value or a bad ttl) is consumed; the others must stay
		if !Valid(ticket) {
			if n, _ := cl.Exists(ctx, e.Key).Result(); n != 1 {
				t.Fatalf("Take(%q) removed a key that is not a ticket key", ticket)
			}
			_ = cl.Del(ctx, e.Key).Err()
		}
	}
}

func TestAValueThatIsNotAUserIsRefusedAndTheTicketIsStillUsedUp(t *testing.T) {
	cl, v := clientAndStore(t)
	ctx := context.Background()
	key := KeyPrefix + "tk_BadValueBadValueBadValueBadValue12"[:35]
	_ = cl.Set(ctx, key, "not-a-user", time.Minute).Err()
	if _, err := v.Take(ctx, strings.TrimPrefix(key, KeyPrefix)); err != ErrNotFound {
		t.Fatalf("Take = %v", err)
	}
	if n, _ := cl.Exists(ctx, key).Result(); n != 0 {
		t.Fatal("the key stayed after a GETDEL")
	}
}

func TestTwoHundredParallelTakesGiveOneWinner(t *testing.T) {
	cl, v := clientAndStore(t)
	ctx := context.Background()
	key := KeyPrefix + "tk_ParallelParallelParallelParallel12"[:35]
	_ = cl.Set(ctx, key, "0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d", time.Minute).Err()
	var wins atomic.Int32
	var wg sync.WaitGroup
	for i := 0; i < 200; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			if _, err := v.Take(ctx, strings.TrimPrefix(key, KeyPrefix)); err == nil {
				wins.Add(1)
			}
		}()
	}
	wg.Wait()
	if wins.Load() != 1 {
		t.Fatalf("%d winners", wins.Load())
	}
}

func TestAStoreThatCannotBeReachedIsAnErrorAndNotAMiss(t *testing.T) {
	v := NewValkey("127.0.0.1:1", "")
	defer func() { _ = v.Close() }()
	if _, err := v.Take(context.Background(), "tk_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"); err != ErrStore {
		t.Fatalf("Take = %v, want ErrStore", err)
	}
}
