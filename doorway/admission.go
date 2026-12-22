package doorway

import (
	"net"
	"sync"

	"tailscale.com/types/key"
)

// Role is what an admitted key may do through the doorway.
type Role int

const (
	// RoleNone: not admitted (never was, or revoked). Its connections are refused and closed.
	RoleNone Role = iota
	// RoleGuest: a guest's own device key. Reaches Jellyfin, as its own remote address.
	RoleGuest
	// RoleEnrol: an invitation's enrolment key. Reaches ONLY the plugin's Redeem route, where the guest's
	// device registers its own key; the plugin then admits that key and retires this one (kale#372 §3).
	RoleEnrol
)

func (r Role) String() string {
	switch r {
	case RoleGuest:
		return "guest"
	case RoleEnrol:
		return "enrol"
	default:
		return "none"
	}
}

// ParseRole reads a role from the control protocol. Anything unknown is RoleNone, so a typo never admits.
func ParseRole(s string) Role {
	switch s {
	case "guest":
		return RoleGuest
	case "enrol":
		return RoleEnrol
	default:
		return RoleNone
	}
}

// Admission is the doorway's allow list: each admitted key and its role, and the tunnelled connections each
// key has open, so revoking a key can close them at once. It is the tailcat server's AllowClient (through
// Contains), and the proxy asks it for a connection's role on EVERY request, so a revoked key is refused
// from the next request on, even on a connection that is still open.
type Admission struct {
	mu    sync.Mutex
	roles map[key.NodePublic]Role
	conns map[key.NodePublic]map[net.Conn]struct{}
}

func NewAdmission() *Admission {
	return &Admission{roles: map[key.NodePublic]Role{}, conns: map[key.NodePublic]map[net.Conn]struct{}{}}
}

// Contains reports whether k is admitted in any role: tailcat's Server.AllowClient.
func (a *Admission) Contains(k key.NodePublic) bool { return a.Role(k) != RoleNone }

// Role is k's role now.
func (a *Admission) Role(k key.NodePublic) Role {
	a.mu.Lock()
	defer a.mu.Unlock()
	return a.roles[k]
}

// RoleOf is the role of an identity as the proxy knows it (a node key's text form). Unparseable = RoleNone.
func (a *Admission) RoleOf(identity string) Role {
	var k key.NodePublic
	if err := k.UnmarshalText([]byte(identity)); err != nil {
		return RoleNone
	}
	return a.Role(k)
}

// Set admits k as role (RoleNone is not a role to set: use Remove). It reports the role k had before.
func (a *Admission) Set(k key.NodePublic, role Role) Role {
	a.mu.Lock()
	defer a.mu.Unlock()
	before := a.roles[k]
	if role == RoleNone {
		return before
	}
	a.roles[k] = role
	return before
}

// Remove stops admitting k, so tailcat refuses its next announcement and the proxy its next request. It
// returns the role k had. Disconnecting the client and closing its connections is the caller's next step,
// in that order (tailcat's DisconnectClient: "first make AllowClient reject it").
func (a *Admission) Remove(k key.NodePublic) Role {
	a.mu.Lock()
	defer a.mu.Unlock()
	before := a.roles[k]
	delete(a.roles, k)
	return before
}

// Snapshot is every admitted key and its role.
func (a *Admission) Snapshot() map[key.NodePublic]Role {
	a.mu.Lock()
	defer a.mu.Unlock()
	out := make(map[key.NodePublic]Role, len(a.roles))
	for k, r := range a.roles {
		out[k] = r
	}
	return out
}

// Track records c as one of k's open connections. False (and c is not recorded) when k is not admitted:
// the caller closes c.
func (a *Admission) Track(k key.NodePublic, c net.Conn) bool {
	a.mu.Lock()
	defer a.mu.Unlock()
	if a.roles[k] == RoleNone {
		return false
	}
	m := a.conns[k]
	if m == nil {
		m = map[net.Conn]struct{}{}
		a.conns[k] = m
	}
	m[c] = struct{}{}
	return true
}

// Untrack forgets c (it closed).
func (a *Admission) Untrack(k key.NodePublic, c net.Conn) {
	a.mu.Lock()
	defer a.mu.Unlock()
	if m := a.conns[k]; m != nil {
		delete(m, c)
		if len(m) == 0 {
			delete(a.conns, k)
		}
	}
}

// TakeConns forgets and returns k's open connections, for the caller to close.
func (a *Admission) TakeConns(k key.NodePublic) []net.Conn {
	a.mu.Lock()
	defer a.mu.Unlock()
	var out []net.Conn
	for c := range a.conns[k] {
		out = append(out, c)
	}
	delete(a.conns, k)
	return out
}

// OpenConns is how many tunnelled connections k has open.
func (a *Admission) OpenConns(k key.NodePublic) int {
	a.mu.Lock()
	defer a.mu.Unlock()
	return len(a.conns[k])
}
