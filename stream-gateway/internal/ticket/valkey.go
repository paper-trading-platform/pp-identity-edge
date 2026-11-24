package ticket

import (
	"context"
	"errors"
	"time"

	"github.com/redis/go-redis/v9"
)

// Valkey is the Store over a Valkey (or Redis) server, database 0, with no key prefix added by the client.
type Valkey struct {
	rdb *redis.Client
}

// NewValkey connects lazily to addr (host:port) with short timeouts: a slow store must not hold a connection request for long.
func NewValkey(addr, password string) *Valkey {
	return &Valkey{rdb: redis.NewClient(&redis.Options{
		Addr:         addr,
		Password:     password,
		DB:           0,
		DialTimeout:  2 * time.Second,
		ReadTimeout:  2 * time.Second,
		WriteTimeout: 2 * time.Second,
		MaxRetries:   1,
	})}
}

// Take is one GETDEL: read and remove in one atomic step, so two connections can never use one ticket.
func (v *Valkey) Take(ctx context.Context, ticket string) (string, error) {
	if !Valid(ticket) {
		return "", ErrNotFound // never build a key from something that is not a ticket
	}
	value, err := v.rdb.GetDel(ctx, KeyPrefix+ticket).Result()
	switch {
	case errors.Is(err, redis.Nil):
		return "", ErrNotFound
	case err != nil:
		return "", ErrStore // the text of a Valkey error can name the server, so it is not passed on
	case !ValidUser(value):
		return "", ErrNotFound // a value that is not a user id is not a ticket
	}
	return value, nil
}

// Ping asks the server (for the health check).
func (v *Valkey) Ping(ctx context.Context) error { return v.rdb.Ping(ctx).Err() }

// Close closes the connection pool.
func (v *Valkey) Close() error { return v.rdb.Close() }
