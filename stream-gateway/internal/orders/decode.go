// Package orders reads the `order-events` topic and routes each event to the open connections of the order's owner, and to nobody else
// (docs/wp/E5.6.md). It knows nothing about HTTP. This service decodes the event itself (ADR-003: no shared code), and only as far as
// it needs: the owner, the sequence and the type; the payload is passed on exactly as the producer wrote it.
package orders

import (
	"bytes"
	"encoding/json"
	"regexp"
	"strconv"
)

// MaxRecordBytes is the largest record that is looked at: an order event is a few hundred bytes.
const MaxRecordBytes = 64 << 10

// Event is the part of an order event the stream sends. Payload is the contract's payload exactly as the producer wrote it.
type Event struct {
	AccountID string // the owner: the user id (ADR-012)
	EventID   string
	Sequence  int64 // payload.sequence: rising per account
	Type      string
	Payload   json.RawMessage
}

// Reason says why a record was skipped; the empty reason means it was accepted.
type Reason string

// The reasons a record is skipped. They are what the log and the counters say; a record's content never is.
const (
	OK              Reason = ""
	ReasonTooBig    Reason = "too-big"
	ReasonMalformed Reason = "malformed"
	ReasonType      Reason = "unknown-type"
	ReasonAccount   Reason = "bad-account"
	ReasonSequence  Reason = "bad-sequence"
	ReasonKey       Reason = "key-mismatch"
)

var (
	// userID is the form of a user id the ticket store hands out (a lowercase GUID), so that routing is an exact string match.
	userID      = regexp.MustCompile(`^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$`)
	eventID     = regexp.MustCompile(`^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$`)
	sequenceInt = regexp.MustCompile(`^[1-9][0-9]{0,18}$`) // digits only, as written: no sign, fraction, exponent or quotes
)

var types = map[string]bool{"OrderOpened": true, "OrderFilled": true, "OrderCancelled": true, "OrderRejected": true}

// Decode turns a record of `order-events` into an Event, or says why it is skipped. The Kafka key must be the payload's account id: a
// record whose key differs is never routed by either value (D2). Keys are matched exactly (Go's decoder would also take `PAYLOAD`).
func Decode(key, value []byte) (Event, Reason) {
	if len(value) > MaxRecordBytes {
		return Event{}, ReasonTooBig
	}
	var env map[string]json.RawMessage
	if json.Unmarshal(value, &env) != nil {
		return Event{}, ReasonMalformed
	}
	var ev Event
	if json.Unmarshal(env["eventId"], &ev.EventID) != nil || !eventID.MatchString(ev.EventID) {
		return Event{}, ReasonMalformed
	}
	var payload map[string]json.RawMessage
	if json.Unmarshal(env["payload"], &payload) != nil || payload == nil {
		return Event{}, ReasonMalformed
	}
	if json.Unmarshal(env["type"], &ev.Type) != nil || !types[ev.Type] {
		return Event{}, ReasonType
	}
	if json.Unmarshal(payload["accountId"], &ev.AccountID) != nil || !userID.MatchString(ev.AccountID) {
		return Event{}, ReasonAccount
	}
	seq := string(payload["sequence"])
	if !sequenceInt.MatchString(seq) {
		return Event{}, ReasonSequence
	}
	n, err := strconv.ParseInt(seq, 10, 64)
	if err != nil {
		return Event{}, ReasonSequence
	}
	ev.Sequence = n
	if string(key) != ev.AccountID {
		return Event{}, ReasonKey
	}
	// a copy: a slice of the record would keep the whole fetch batch alive for as long as the event waits in a connection's queue
	ev.Payload = bytes.Clone(env["payload"])
	if bytes.ContainsAny(ev.Payload, "\r\n") {
		// a line break between tokens would end the SSE `data:` line: compact the payload (only whitespace between tokens goes: a
		// string cannot hold a raw line break). Any other payload is passed on byte for byte.
		var compact bytes.Buffer
		if json.Compact(&compact, ev.Payload) != nil {
			return Event{}, ReasonMalformed
		}
		ev.Payload = compact.Bytes()
	}
	return ev, OK
}
