package sse

import (
	"errors"
	"net/url"
	"regexp"
	"strings"

	"github.com/paper-trading-platform/pp-identity-edge/stream-gateway/internal/ticket"
)

var symbolPattern = regexp.MustCompile(`^[A-Z0-9]{2,20}$`)

var (
	errTicket  = errors.New("ticket is missing, repeated or malformed")
	errSymbols = errors.New("symbols are malformed")
)

// maxQuery bounds the query string that is parsed at all.
const maxQuery = 4096

// params is what a request may carry: one ticket and a list of symbols. Anything else in the query string is ignored and never read
// as a credential.
type params struct {
	Ticket  string
	Symbols []string // distinct, in the order given
}

// parseParams reads the query string. The ticket is checked first (a malformed one is the caller's 401), then the symbols (a 400).
func parseParams(rawQuery string) (params, error) {
	if len(rawQuery) > maxQuery {
		return params{}, errTicket
	}
	q, err := url.ParseQuery(rawQuery) // decoded once
	if err != nil {
		return params{}, errTicket
	}
	tickets := q["ticket"]
	if len(tickets) != 1 || !ticket.Valid(tickets[0]) {
		return params{}, errTicket
	}
	p := params{Ticket: tickets[0]}
	symbols := q["symbols"]
	if len(symbols) > 1 {
		return params{}, errSymbols
	}
	if len(symbols) == 1 && symbols[0] != "" {
		seen := map[string]bool{}
		for _, s := range strings.Split(symbols[0], ",") {
			if !symbolPattern.MatchString(s) {
				return params{}, errSymbols
			}
			if !seen[s] {
				seen[s] = true
				p.Symbols = append(p.Symbols, s)
			}
		}
	}
	return p, nil
}
