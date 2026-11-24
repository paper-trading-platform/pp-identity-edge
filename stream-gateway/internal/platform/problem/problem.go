// Package problem writes the RFC 9457 error bodies of contracts/openapi (`urn:pptrade:problem:*`). Nothing in them can carry a secret.
package problem

import (
	"encoding/json"
	"net/http"
	"strconv"
)

// A Type is one of the stable problem types of the contract.
type Type struct {
	URN    string
	Title  string
	Status int
}

var (
	TicketInvalid      = Type{"urn:pptrade:problem:ticket-invalid", "Get a new stream ticket", http.StatusUnauthorized}
	ForbiddenOrigin    = Type{"urn:pptrade:problem:forbidden-origin", "Origin not allowed", http.StatusForbidden}
	Validation         = Type{"urn:pptrade:problem:validation", "The request is not valid", http.StatusBadRequest}
	TooManySymbols     = Type{"urn:pptrade:problem:too-many-symbols", "At most 20 symbols per connection", http.StatusBadRequest}
	TooManyConnections = Type{"urn:pptrade:problem:too-many-connections", "At most 3 connections per user", http.StatusTooManyRequests}
	Internal           = Type{"urn:pptrade:problem:internal", "Something went wrong", http.StatusInternalServerError}
)

type body struct {
	Type   string `json:"type"`
	Title  string `json:"title"`
	Status int    `json:"status"`
}

// Write answers with the problem. Headers set before the call (CORS, Retry-After) are kept.
func Write(w http.ResponseWriter, t Type) {
	h := w.Header()
	h.Set("Content-Type", "application/problem+json")
	h.Set("Cache-Control", "no-store")
	h.Set("X-Content-Type-Options", "nosniff")
	h.Set("Content-Length", "")
	h.Del("Content-Length")
	payload, _ := json.Marshal(body{Type: t.URN, Title: t.Title, Status: t.Status})
	h.Set("Content-Length", strconv.Itoa(len(payload)))
	w.WriteHeader(t.Status)
	_, _ = w.Write(payload)
}
