package doorway

import (
	"context"
	"crypto/sha256"
	"encoding/hex"
	"net"
	"net/http"
	"time"
)

// PeerIdentifier is implemented by a connection that knows which guest is on the other end. The
// Tailcat layer (kale#372) will wrap every connection it accepts in one, answering with the guest's
// identity as the doorway's --allow list knows it: the device's node key, or the invitation the plugin
// enrolled that key for. Whatever it is, it is opaque here, fixed per connection, and never read from
// a request: a guest cannot name itself.
type PeerIdentifier interface {
	PeerIdentity() string
}

type identityKey struct{}

// IdentityFrom returns the guest identity fixed on this request's connection.
func IdentityFrom(ctx context.Context) (string, bool) {
	id, ok := ctx.Value(identityKey{}).(string)
	return id, ok && id != ""
}

// Fingerprint is a short, stable, non-reversible label for an identity, for logs.
func Fingerprint(identity string) string {
	sum := sha256.Sum256([]byte(identity))
	return hex.EncodeToString(sum[:4])
}

// NewServer serves h, fixing each connection's guest when it is accepted: the connection's own
// PeerIdentity when it has one, else staticIdentity (a test listener's single stand-in guest), else
// none, and the proxy refuses a connection with none.
func NewServer(h http.Handler, staticIdentity string) *http.Server {
	return &http.Server{
		Handler:           h,
		ReadHeaderTimeout: 30 * time.Second,
		IdleTimeout:       2 * time.Minute,
		// No write timeout: a film streams for hours.
		ConnContext: func(ctx context.Context, c net.Conn) context.Context {
			id := staticIdentity
			if p, ok := c.(PeerIdentifier); ok {
				id = p.PeerIdentity()
			}
			return context.WithValue(ctx, identityKey{}, id)
		},
	}
}
