// Package ticket reads the one-time stream tickets auth writes to Valkey (contracts/redis/README.md, E0.18): the key is
// `stream-ticket:` plus the whole ticket, the value is the user's id, and a ticket is taken with GETDEL and nothing else.
package ticket

import (
	"context"
	"errors"
	"regexp"
)

// KeyPrefix is the part of the key before the ticket (the ticket itself starts with tk_).
const KeyPrefix = "stream-ticket:"

// Go's ^ and $ match only the start and the end of the whole text (no multiline flag), so a trailing newline does not pass.
var (
	ticketPattern = regexp.MustCompile(`^tk_[A-Za-z0-9]{32}$`)
	userPattern   = regexp.MustCompile(`^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$`)
)

// ErrNotFound means there is no such ticket: unknown, expired or already used (the three are not told apart).
var ErrNotFound = errors.New("ticket not found")

// ErrStore means the store could not answer. It carries no detail on purpose: the text of a client error can name the server.
var ErrStore = errors.New("ticket store unavailable")

// Valid reports whether s has the form of a ticket. It must be true before a key is built from it.
func Valid(s string) bool { return ticketPattern.MatchString(s) }

// ValidUser reports whether s is a lowercase hyphenated GUID, the only value a ticket may hold.
func ValidUser(s string) bool { return userPattern.MatchString(s) }

// Store takes a ticket exactly once.
type Store interface {
	// Take consumes the ticket and returns the user id it was issued to. ErrNotFound for a ticket that is not there; any other error
	// means the store could not answer (the caller must refuse the connection).
	Take(ctx context.Context, ticket string) (userID string, err error)
}
