package doorway

import (
	"crypto/sha256"
	"encoding/binary"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"log/slog"
	"net/netip"
	"os"
	"path/filepath"
	"sync"
)

// DefaultGuestNetwork is TEST-NET-3 (RFC 5737): outside every LAN range a household could
// reasonably list, and not a real host anywhere. IPv4 on purpose: Jellyfin classes every IPv6
// address as local when TrustAllIPv6Interfaces is on, so an IPv6 guest range is unsafe.
var DefaultGuestNetwork = netip.MustParsePrefix("203.0.113.0/24")

// neverGuests are ranges a guest address must not come from: Jellyfin's default LAN ranges
// (loopback and the private ones), Tailscale's CGNAT range, link-local, and the unroutable rest.
// The plugin makes the authoritative check against the server's own LAN setting before the doorway
// runs; this one stops an obviously wrong --guest-net before it can serve anyone.
var neverGuests = []netip.Prefix{
	netip.MustParsePrefix("0.0.0.0/8"),
	netip.MustParsePrefix("10.0.0.0/8"),
	netip.MustParsePrefix("100.64.0.0/10"),
	netip.MustParsePrefix("127.0.0.0/8"),
	netip.MustParsePrefix("169.254.0.0/16"),
	netip.MustParsePrefix("172.16.0.0/12"),
	netip.MustParsePrefix("192.168.0.0/16"),
	netip.MustParsePrefix("224.0.0.0/3"), // multicast, reserved, broadcast
}

// Guests gives each guest identity one stable address in the guest network, so Jellyfin's log and
// activity list tell guests apart. An identity's first-choice address is derived from a hash of it,
// so most guests keep their address even without the state file; collisions take the next free one,
// and the state file keeps every assignment across restarts. Identities are stored only as SHA-256.
type Guests struct {
	mu     sync.Mutex
	prefix netip.Prefix
	first  netip.Addr
	size   uint32
	byKey  map[string]netip.Addr
	taken  map[netip.Addr]bool
	path   string
	log    *slog.Logger
}

type guestState struct {
	Version  int               `json:"version"`
	GuestNet string            `json:"guestNet"`
	Guests   map[string]string `json:"guests"` // sha256(identity) hex -> address
}

// NewGuests hands out addresses from prefix. statePath "" keeps assignments in memory only.
func NewGuests(prefix netip.Prefix, statePath string, log *slog.Logger) (*Guests, error) {
	if !prefix.IsValid() || !prefix.Addr().Is4() {
		return nil, errors.New("the guest network must be IPv4")
	}
	if prefix != prefix.Masked() {
		return nil, fmt.Errorf("%s is not a network address", prefix)
	}
	if prefix.Bits() < 16 || prefix.Bits() > 30 {
		return nil, errors.New("the guest network must be between /16 and /30")
	}
	for _, p := range neverGuests {
		if p.Overlaps(prefix) {
			return nil, fmt.Errorf("%s overlaps %s, which Jellyfin or a tailnet treats as local", prefix, p)
		}
	}
	if log == nil {
		log = slog.Default()
	}
	g := &Guests{
		prefix: prefix,
		first:  prefix.Addr().Next(), // skip the network address
		size:   (uint32(1) << (32 - prefix.Bits())) - 2,
		byKey:  map[string]netip.Addr{},
		taken:  map[netip.Addr]bool{},
		path:   statePath,
		log:    log,
	}
	if statePath != "" {
		if err := g.load(); err != nil {
			return nil, err
		}
	}
	return g, nil
}

// Network is the range guest addresses come from.
func (g *Guests) Network() netip.Prefix { return g.prefix }

func identityKeyHash(identity string) (string, [32]byte) {
	sum := sha256.Sum256([]byte(identity))
	return hex.EncodeToString(sum[:]), sum
}

// AddressFor is identity's address, assigning one the first time.
func (g *Guests) AddressFor(identity string) (netip.Addr, error) {
	if identity == "" {
		return netip.Addr{}, errors.New("no identity")
	}
	key, sum := identityKeyHash(identity)
	g.mu.Lock()
	defer g.mu.Unlock()
	if a, ok := g.byKey[key]; ok {
		return a, nil
	}
	if uint32(len(g.taken)) >= g.size {
		return netip.Addr{}, errors.New("every guest address is taken")
	}
	slot := binary.BigEndian.Uint32(sum[:4]) % g.size
	for i := uint32(0); i < g.size; i++ {
		a := g.nth((slot + i) % g.size)
		if !g.taken[a] {
			g.byKey[key] = a
			g.taken[a] = true
			if err := g.save(); err != nil {
				// The address still works; it may change at the next restart. Stability is for the
				// owner's reading of the log, never for safety (every address here is remote).
				g.log.Warn("could not save guest addresses", "err", err)
			}
			return a, nil
		}
	}
	return netip.Addr{}, errors.New("every guest address is taken")
}

// Release frees identity's address (the key was revoked), so the /24 is not used up by keys long gone.
// It reports whether identity had one.
func (g *Guests) Release(identity string) bool {
	key, _ := identityKeyHash(identity)
	g.mu.Lock()
	defer g.mu.Unlock()
	a, ok := g.byKey[key]
	if !ok {
		return false
	}
	delete(g.byKey, key)
	delete(g.taken, a)
	if err := g.save(); err != nil {
		g.log.Warn("could not save guest addresses", "err", err)
	}
	return true
}

// Lookup is identity's address if it has one, without assigning.
func (g *Guests) Lookup(identity string) (netip.Addr, bool) {
	key, _ := identityKeyHash(identity)
	g.mu.Lock()
	defer g.mu.Unlock()
	a, ok := g.byKey[key]
	return a, ok
}

func (g *Guests) nth(n uint32) netip.Addr {
	b := g.first.As4()
	v := binary.BigEndian.Uint32(b[:]) + n
	binary.BigEndian.PutUint32(b[:], v)
	return netip.AddrFrom4(b)
}

func (g *Guests) contains(a netip.Addr) bool {
	if !g.prefix.Contains(a) || a == g.prefix.Addr() {
		return false
	}
	last := g.nth(g.size - 1)
	return a.Compare(last) <= 0
}

func (g *Guests) load() error {
	raw, err := os.ReadFile(g.path)
	if errors.Is(err, os.ErrNotExist) {
		return nil
	}
	if err != nil {
		return err
	}
	var s guestState
	if err := json.Unmarshal(raw, &s); err != nil {
		return fmt.Errorf("guest state %s: %w", g.path, err)
	}
	for key, v := range s.Guests {
		a, err := netip.ParseAddr(v)
		if err != nil || !g.contains(a) || g.taken[a] {
			continue // another network, or damaged: that guest gets a new address
		}
		g.byKey[key] = a
		g.taken[a] = true
	}
	return nil
}

func (g *Guests) save() error {
	if g.path == "" {
		return nil
	}
	s := guestState{Version: 1, GuestNet: g.prefix.String(), Guests: make(map[string]string, len(g.byKey))}
	for k, a := range g.byKey {
		s.Guests[k] = a.String()
	}
	raw, err := json.MarshalIndent(s, "", "  ")
	if err != nil {
		return err
	}
	tmp, err := os.CreateTemp(filepath.Dir(g.path), ".guests-*.json")
	if err != nil {
		return err
	}
	defer os.Remove(tmp.Name())
	if err := tmp.Chmod(0o600); err != nil {
		tmp.Close()
		return err
	}
	if _, err := tmp.Write(raw); err != nil {
		tmp.Close()
		return err
	}
	if err := tmp.Close(); err != nil {
		return err
	}
	return os.Rename(tmp.Name(), g.path)
}
