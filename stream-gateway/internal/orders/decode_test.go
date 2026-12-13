package orders

import (
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

const (
	alice = "c3d9d880-14e7-48e0-8b4e-5314ce2c2bc3"
	bob   = "0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d"
)

// filled builds a contract-shaped OrderFilled record for the account with the given sequence.
func filled(account string, seq int) string {
	return fmt.Sprintf(`{"eventId":"bc3dcffb-6fc6-4e66-ae90-b89763b58fb3","type":"OrderFilled","version":1,"occurredAt":"2026-01-02T03:04:06Z","payload":{"orderId":"a1dd3a28-8c9b-4c8c-8e5b-07b900353111","accountId":%q,"symbol":"BTCUSDT","side":"buy","orderType":"limit","sequence":%d,"fillId":"a961732c-6b0c-446b-bff5-6e7fbf4d2d08","price":"64999.00000000","quantity":"0.01000000","notional":"649.990000"}}`, account, seq)
}

func TestDecodeReadsTheContractExamples(t *testing.T) {
	files, err := filepath.Glob(filepath.Join("..", "..", "..", "..", "contracts", "events", "examples", "order-events.v1", "valid", "*.json"))
	if err != nil || len(files) != 4 {
		t.Fatalf("examples: %v %v", files, err)
	}
	want := map[string]string{"1.json": "OrderOpened", "2.json": "OrderFilled", "3.json": "OrderCancelled", "4.json": "OrderRejected"}
	for _, f := range files {
		raw, err := os.ReadFile(f)
		if err != nil {
			t.Fatal(err)
		}
		ev, reason := Decode([]byte("c3d9d880-14e7-48e0-8b4e-5314ce2c2bc3"), raw)
		if reason != OK {
			t.Fatalf("%s: skipped as %q", f, reason)
		}
		if ev.Type != want[filepath.Base(f)] || ev.AccountID != alice || ev.Sequence < 1 || len(ev.Payload) == 0 {
			t.Fatalf("%s: %+v", f, ev)
		}
		if strings.ContainsAny(string(ev.Payload), "\r\n") {
			t.Fatalf("%s: the payload still holds a line break, which would break the SSE data line", f)
		}
	}
}

func TestDecodeKeepsThePayloadByteForByte(t *testing.T) {
	// unusual spacing and key order, as a producer might write it
	payload := `{ "sequence" :7,"accountId":"` + alice + `" ,	"symbol":"BTCUSDT","orderId":"a1dd3a28-8c9b-4c8c-8e5b-07b900353111","side":"buy","orderType":"market", "fillId":"a961732c-6b0c-446b-bff5-6e7fbf4d2d08","price":"1.00000000","quantity":"1.00000000","notional":"1.000000" }`
	rec := `{"payload":` + payload + `,"type":"OrderFilled","eventId":"bc3dcffb-6fc6-4e66-ae90-b89763b58fb3","version":1,"occurredAt":"2026-01-02T03:04:06Z"}`
	ev, reason := Decode([]byte(alice), []byte(rec))
	if reason != OK {
		t.Fatal(reason)
	}
	if string(ev.Payload) != payload {
		t.Fatalf("payload changed:\n got %s\nwant %s", ev.Payload, payload)
	}
	if ev.Sequence != 7 || ev.AccountID != alice || ev.Type != "OrderFilled" || ev.EventID != "bc3dcffb-6fc6-4e66-ae90-b89763b58fb3" {
		t.Fatalf("%+v", ev)
	}
}

func TestDecodeSkipsEverythingThatIsNotAnOrderEventOfItsKey(t *testing.T) {
	good := filled(alice, 5)
	cases := []struct {
		name string
		key  string
		val  string
		want Reason
	}{
		{"not JSON", alice, "garbage", ReasonMalformed},
		{"empty", alice, "", ReasonMalformed},
		{"an array", alice, "[]", ReasonMalformed},
		{"trailing data", alice, good + " {}", ReasonMalformed},
		{"no payload", alice, `{"eventId":"bc3dcffb-6fc6-4e66-ae90-b89763b58fb3","type":"OrderFilled"}`, ReasonMalformed},
		{"a payload that is not an object", alice, `{"eventId":"bc3dcffb-6fc6-4e66-ae90-b89763b58fb3","type":"OrderFilled","payload":[1]}`, ReasonMalformed},
		{"no event id", alice, strings.Replace(good, `"eventId":"bc3dcffb-6fc6-4e66-ae90-b89763b58fb3",`, "", 1), ReasonMalformed},
		{"an unknown type", alice, strings.Replace(good, `"OrderFilled"`, `"OrderExploded"`, 1), ReasonType},
		{"a tick", alice, strings.Replace(good, `"OrderFilled"`, `"Tick"`, 1), ReasonType},
		{"no type", alice, strings.Replace(good, `"type":"OrderFilled",`, "", 1), ReasonType},
		{"an account id that is not a UUID", "x", strings.Replace(good, alice, "x", 1), ReasonAccount},
		{"an upper-case account id", strings.ToUpper(alice), strings.Replace(good, alice, strings.ToUpper(alice), 1), ReasonAccount},
		{"no account id", alice, strings.Replace(good, `"accountId":"`+alice+`",`, "", 1), ReasonAccount},
		{"sequence 0", alice, filled(alice, 0), ReasonSequence},
		{"a negative sequence", alice, strings.Replace(good, `"sequence":5`, `"sequence":-5`, 1), ReasonSequence},
		{"a sequence with a fraction", alice, strings.Replace(good, `"sequence":5`, `"sequence":5.5`, 1), ReasonSequence},
		{"a quoted sequence", alice, strings.Replace(good, `"sequence":5`, `"sequence":"5"`, 1), ReasonSequence},
		{"an exponent sequence", alice, strings.Replace(good, `"sequence":5`, `"sequence":5e0`, 1), ReasonSequence},
		{"a sequence past int64", alice, strings.Replace(good, `"sequence":5`, `"sequence":9223372036854775808`, 1), ReasonSequence},
		{"no sequence", alice, strings.Replace(good, `"sequence":5,`, "", 1), ReasonSequence},
		{"the key is another account", bob, good, ReasonKey},
		{"no key", "", good, ReasonKey},
		{"the key is the account id with a suffix", alice + "x", good, ReasonKey},
		{"larger than 64 KiB", alice, good + strings.Repeat(" ", 64<<10), ReasonTooBig},
	}
	for _, c := range cases {
		t.Run(c.name, func(t *testing.T) {
			var key []byte
			if c.key != "" {
				key = []byte(c.key)
			}
			if _, reason := Decode(key, []byte(c.val)); reason != c.want {
				t.Fatalf("reason %q, want %q", reason, c.want)
			}
		})
	}
	if _, reason := Decode([]byte(alice), []byte(good)); reason != OK {
		t.Fatalf("the good record was skipped as %q", reason)
	}
}

func TestDecodeTakesARecordOfExactly64KiB(t *testing.T) {
	good := filled(alice, 5)
	rec := good + strings.Repeat(" ", 64<<10-len(good))
	if len(rec) != 64<<10 {
		t.Fatal(len(rec))
	}
	if _, reason := Decode([]byte(alice), []byte(rec)); reason != OK {
		t.Fatalf("skipped as %q", reason)
	}
}
