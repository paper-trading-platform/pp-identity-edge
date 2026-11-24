// Package feed reads the `ticks` topic and hands each tick to the hub (docs/wp/E5.3.md). This service decodes the Tick v1 event itself
// (ADR-003: no shared code), strictly: anything that is not exactly the contract is counted and skipped, and never crashes the feed.
package feed

import (
	"bytes"
	"encoding/json"
	"errors"
	"io"
	"regexp"
	"strconv"
	"time"

	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/hub"
)

var digits = regexp.MustCompile(`^(0|[1-9][0-9]{0,18})$`)

var (
	symbolPattern = regexp.MustCompile(`^[A-Z0-9]{2,20}$`)
	price8Pattern = regexp.MustCompile(`^[0-9]+\.[0-9]{8}$`)
	uuidPattern   = regexp.MustCompile(`^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$`)
)

// ErrNotATick is returned for a record that is not a valid Tick v1 event.
var ErrNotATick = errors.New("not a valid Tick v1 event")

// event mirrors contracts/events/schemas/tick.v1.schema.json. The two integers are kept raw and read by `integer`, so that a float, a
// quoted number or an exponent is refused instead of rounded.
type event struct {
	EventID    string `json:"eventId"`
	Type       string `json:"type"`
	Version    *int   `json:"version"`
	OccurredAt string `json:"occurredAt"`
	Payload    *struct {
		Symbol    string          `json:"symbol"`
		TsUs      json.RawMessage `json:"tsUs"`
		Seq       json.RawMessage `json:"seq"`
		Price     string          `json:"price"`
		Qty       string          `json:"qty"`
		Side      string          `json:"side"`
		DatasetID string          `json:"datasetId"`
	} `json:"payload"`
}

// integer reads a JSON integer exactly as written: digits only, no sign, fraction, exponent or quotes (a quoted "1" is a string).
func integer(raw json.RawMessage) (int64, bool) {
	if !digits.Match(raw) {
		return 0, false
	}
	n, err := strconv.ParseInt(string(raw), 10, 64)
	return n, err == nil
}

var (
	envelopeKeys = map[string]bool{"eventId": true, "type": true, "version": true, "occurredAt": true, "payload": true}
	payloadKeys  = map[string]bool{"symbol": true, "tsUs": true, "seq": true, "price": true, "qty": true, "side": true, "datasetId": true}
)

// exactKeys checks that the keys are written exactly as the contract writes them: Go's decoder would also take `PAYLOAD` or `Symbol`.
func exactKeys(value []byte) bool {
	var top map[string]json.RawMessage
	if json.Unmarshal(value, &top) != nil || len(top) != len(envelopeKeys) {
		return false
	}
	for k := range top {
		if !envelopeKeys[k] {
			return false
		}
	}
	var payload map[string]json.RawMessage
	if json.Unmarshal(top["payload"], &payload) != nil || len(payload) != len(payloadKeys) {
		return false
	}
	for k := range payload {
		if !payloadKeys[k] {
			return false
		}
	}
	return true
}

// Decode turns the value of a `ticks` record into a hub tick. The price stays the 8-decimal string it came as.
func Decode(value []byte) (hub.Tick, error) {
	dec := json.NewDecoder(bytes.NewReader(value))
	dec.DisallowUnknownFields()
	dec.UseNumber()
	var e event
	if err := dec.Decode(&e); err != nil {
		return hub.Tick{}, ErrNotATick
	}
	if _, err := dec.Token(); err != io.EOF { // anything after the event, even a stray bracket, is not a tick
		return hub.Tick{}, ErrNotATick
	}
	if !exactKeys(value) {
		return hub.Tick{}, ErrNotATick
	}
	p := e.Payload
	if e.Type != "Tick" || e.Version == nil || *e.Version != 1 || p == nil || !uuidPattern.MatchString(e.EventID) {
		return hub.Tick{}, ErrNotATick
	}
	if _, err := time.Parse(time.RFC3339, e.OccurredAt); err != nil {
		return hub.Tick{}, ErrNotATick
	}
	if !symbolPattern.MatchString(p.Symbol) || !price8Pattern.MatchString(p.Price) || !price8Pattern.MatchString(p.Qty) || p.DatasetID == "" {
		return hub.Tick{}, ErrNotATick
	}
	if p.Side != "buy" && p.Side != "sell" && p.Side != "unknown" {
		return hub.Tick{}, ErrNotATick
	}
	tsUs, ok := integer(p.TsUs)
	if !ok {
		return hub.Tick{}, ErrNotATick
	}
	seq, ok := integer(p.Seq)
	if !ok || seq < 1 {
		return hub.Tick{}, ErrNotATick
	}
	return hub.Tick{Symbol: p.Symbol, Price: p.Price, TsUs: tsUs, Seq: seq, Dataset: p.DatasetID}, nil
}
