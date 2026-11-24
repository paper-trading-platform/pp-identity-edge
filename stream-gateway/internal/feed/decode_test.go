package feed

import (
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func exampleFiles(t *testing.T, kind string) []string {
	t.Helper()
	files, err := filepath.Glob(filepath.Join("..", "..", "..", "..", "contracts", "events", "examples", "tick.v1", kind, "*.json"))
	if err != nil || len(files) == 0 {
		t.Fatalf("no %s examples found: %v", kind, err)
	}
	return files
}

func TestTheContractsValidExamplesDecode(t *testing.T) {
	for _, f := range exampleFiles(t, "valid") {
		raw, err := os.ReadFile(f)
		if err != nil {
			t.Fatal(err)
		}
		tick, err := Decode(raw)
		if err != nil {
			t.Fatalf("%s: %v", filepath.Base(f), err)
		}
		if tick.Symbol == "" || tick.Seq < 1 || tick.Price == "" {
			t.Fatalf("%s: %+v", filepath.Base(f), tick)
		}
	}
}

func TestTheContractsInvalidExamplesAreRefusedWithoutPanicking(t *testing.T) {
	for _, f := range exampleFiles(t, "invalid") {
		raw, err := os.ReadFile(f)
		if err != nil {
			t.Fatal(err)
		}
		if _, err := Decode(raw); err != ErrNotATick {
			t.Fatalf("%s: Decode = %v, want ErrNotATick", filepath.Base(f), err)
		}
	}
}

func TestADecodedTickKeepsThePriceAsTheStringItCameAs(t *testing.T) {
	raw := tickJSON(`"symbol":"BTCUSDT","tsUs":1767323045000000,"seq":42,"price":"0.50000000","qty":"0.01000000","side":"sell","datasetId":"d"`)
	got, err := Decode([]byte(raw))
	if err != nil {
		t.Fatal(err)
	}
	if got.Price != "0.50000000" || got.Seq != 42 || got.TsUs != 1767323045000000 || got.Symbol != "BTCUSDT" {
		t.Fatalf("%+v", got)
	}
}

func tickJSON(payload string) string {
	return `{"eventId":"0e4d8fc8-3f37-4d39-b55e-1605df1da302","type":"Tick","version":1,"occurredAt":"2026-01-02T03:04:05Z","payload":{` + payload + `}}`
}

const goodPayload = `"symbol":"BTCUSDT","tsUs":1,"seq":1,"price":"65432.10000000","qty":"0.01000000","side":"buy","datasetId":"d"`

func TestEveryKindOfBadRecordIsSkipped(t *testing.T) {
	bad := map[string]string{
		"empty":                 "",
		"not json":              "hello",
		"an array":              "[]",
		"null":                  "null",
		"two events":            tickJSON(goodPayload) + tickJSON(goodPayload),
		"trailing garbage":      tickJSON(goodPayload) + "x",
		"another type":          strings.Replace(tickJSON(goodPayload), `"type":"Tick"`, `"type":"OrderOpened"`, 1),
		"version 2":             strings.Replace(tickJSON(goodPayload), `"version":1`, `"version":2`, 1),
		"no version":            strings.Replace(tickJSON(goodPayload), `"version":1,`, ``, 1),
		"bad event id":          strings.Replace(tickJSON(goodPayload), `0e4d8fc8-3f37-4d39-b55e-1605df1da302`, `nope`, 1),
		"an extra field":        tickJSON(goodPayload + `,"extra":1`),
		"an extra envelope":     strings.Replace(tickJSON(goodPayload), `"type":"Tick",`, `"type":"Tick","x":1,`, 1),
		"no payload":            `{"eventId":"0e4d8fc8-3f37-4d39-b55e-1605df1da302","type":"Tick","version":1,"occurredAt":"x"}`,
		"price 9 decimals":      tickJSON(strings.Replace(goodPayload, `65432.10000000`, `65432.100000001`, 1)),
		"price 7 decimals":      tickJSON(strings.Replace(goodPayload, `65432.10000000`, `65432.1000000`, 1)),
		"price negative":        tickJSON(strings.Replace(goodPayload, `65432.10000000`, `-1.00000000`, 1)),
		"price as a number":     tickJSON(strings.Replace(goodPayload, `"price":"65432.10000000"`, `"price":65432.1`, 1)),
		"price with an exp":     tickJSON(strings.Replace(goodPayload, `65432.10000000`, `1e5`, 1)),
		"price empty":           tickJSON(strings.Replace(goodPayload, `65432.10000000`, ``, 1)),
		"qty bad":               tickJSON(strings.Replace(goodPayload, `"qty":"0.01000000"`, `"qty":"0.01"`, 1)),
		"symbol lower case":     tickJSON(strings.Replace(goodPayload, `BTCUSDT`, `btcusdt`, 1)),
		"symbol too short":      tickJSON(strings.Replace(goodPayload, `BTCUSDT`, `B`, 1)),
		"symbol too long":       tickJSON(strings.Replace(goodPayload, `BTCUSDT`, strings.Repeat("A", 21), 1)),
		"symbol with a slash":   tickJSON(strings.Replace(goodPayload, `BTCUSDT`, `BTC/USDT`, 1)),
		"seq zero":              tickJSON(strings.Replace(goodPayload, `"seq":1`, `"seq":0`, 1)),
		"seq negative":          tickJSON(strings.Replace(goodPayload, `"seq":1`, `"seq":-5`, 1)),
		"seq a float":           tickJSON(strings.Replace(goodPayload, `"seq":1`, `"seq":1.5`, 1)),
		"seq too big":           tickJSON(strings.Replace(goodPayload, `"seq":1`, `"seq":99999999999999999999`, 1)),
		"seq a string":          tickJSON(strings.Replace(goodPayload, `"seq":1`, `"seq":"1"`, 1)),
		"tsUs negative":         tickJSON(strings.Replace(goodPayload, `"tsUs":1`, `"tsUs":-1`, 1)),
		"tsUs a float":          tickJSON(strings.Replace(goodPayload, `"tsUs":1`, `"tsUs":1.5`, 1)),
		"side unknown value":    tickJSON(strings.Replace(goodPayload, `"side":"buy"`, `"side":"hold"`, 1)),
		"dataset empty":         tickJSON(strings.Replace(goodPayload, `"datasetId":"d"`, `"datasetId":""`, 1)),
		"payload with null":     tickJSON(strings.Replace(goodPayload, `"seq":1`, `"seq":null`, 1)),
		"payload a string":      `{"eventId":"0e4d8fc8-3f37-4d39-b55e-1605df1da302","type":"Tick","version":1,"occurredAt":"x","payload":"x"}`,
		"a huge garbage value":  strings.Repeat("{", 100000),
		"a stray bracket":       tickJSON(goodPayload) + "}",
		"a stray array end":     tickJSON(goodPayload) + "]",
		"keys in another case":  strings.Replace(tickJSON(goodPayload), `"payload"`, `"PAYLOAD"`, 1),
		"payload key in case":   tickJSON(strings.Replace(goodPayload, `"symbol"`, `"Symbol"`, 1)),
		"occurredAt not a date": strings.Replace(tickJSON(goodPayload), `2026-01-02T03:04:05Z`, `yesterday`, 1),
	}
	for name, raw := range bad {
		if _, err := Decode([]byte(raw)); err != ErrNotATick {
			t.Errorf("%s: Decode = %v, want ErrNotATick", name, err)
		}
	}
}

func TestAnAcceptedTickIsOnlyTheContractsShape(t *testing.T) {
	for name, payload := range map[string]string{
		"a tiny price":     strings.Replace(goodPayload, `65432.10000000`, `0.00000001`, 1),
		"a big price":      strings.Replace(goodPayload, `65432.10000000`, `123456789012.12345678`, 1),
		"side unknown":     strings.Replace(goodPayload, `"side":"buy"`, `"side":"unknown"`, 1),
		"tsUs zero":        strings.Replace(goodPayload, `"tsUs":1`, `"tsUs":0`, 1),
		"a 20-char symbol": strings.Replace(goodPayload, `BTCUSDT`, strings.Repeat("A", 20), 1),
	} {
		if _, err := Decode([]byte(tickJSON(payload))); err != nil {
			t.Errorf("%s: %v", name, err)
		}
	}
}
