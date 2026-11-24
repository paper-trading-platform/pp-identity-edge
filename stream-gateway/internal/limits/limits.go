// Package limits holds the two per-connection limits of the stream (docs/wp/E5.2.md): how many symbols one connection may ask for and
// how many connections one user may have open at once.
package limits

import "sync"

const (
	// MaxSymbols is the most distinct symbols one connection may subscribe to.
	MaxSymbols = 20
	// MaxConnectionsPerUser is the most connections one user may hold open at once.
	MaxConnectionsPerUser = 3
)

// Registry counts open connections per user. It is per process: with several gateway instances each one counts for itself.
type Registry struct {
	mu   sync.Mutex
	max  int
	open map[string]int
}

// NewRegistry makes a registry that lets each user hold max connections.
func NewRegistry(max int) *Registry {
	return &Registry{max: max, open: map[string]int{}}
}

// Acquire takes one slot for the user. When the user is at the limit it returns ok false and no slot is held. Otherwise the returned
// release gives the slot back; calling it more than once gives back only one. Nothing slow happens under the lock.
func (r *Registry) Acquire(userID string) (release func(), ok bool) {
	r.mu.Lock()
	if r.open[userID] >= r.max {
		r.mu.Unlock()
		return nil, false
	}
	r.open[userID]++
	r.mu.Unlock()

	var once sync.Once
	return func() {
		once.Do(func() {
			r.mu.Lock()
			defer r.mu.Unlock()
			if r.open[userID] <= 1 {
				delete(r.open, userID) // a user with nothing open has no entry: the map cannot grow for ever
				return
			}
			r.open[userID]--
		})
	}, true
}

// Users is the number of users with at least one open connection.
func (r *Registry) Users() int {
	r.mu.Lock()
	defer r.mu.Unlock()
	return len(r.open)
}

// Open is the number of open connections of the user.
func (r *Registry) Open(userID string) int {
	r.mu.Lock()
	defer r.mu.Unlock()
	return r.open[userID]
}
