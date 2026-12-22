package doorway

import (
	"fmt"
	"net/netip"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestAddressesAreStableAcrossARestartAndDistinct(t *testing.T) {
	path := filepath.Join(t.TempDir(), "guests.json")
	g, err := NewGuests(DefaultGuestNetwork, path, quiet())
	if err != nil {
		t.Fatal(err)
	}
	seen := map[netip.Addr]string{}
	first := map[string]netip.Addr{}
	for i := 0; i < 200; i++ { // enough to force hash collisions in 254 slots
		id := fmt.Sprintf("nodekey:%04d", i)
		a, err := g.AddressFor(id)
		if err != nil {
			t.Fatal(err)
		}
		if other, dup := seen[a]; dup {
			t.Fatalf("%s given to %s and %s", a, other, id)
		}
		if a == DefaultGuestNetwork.Addr() || a == netip.MustParseAddr("203.0.113.255") || !DefaultGuestNetwork.Contains(a) {
			t.Fatalf("%s is not a host address in %s", a, DefaultGuestNetwork)
		}
		seen[a] = id
		first[id] = a
	}
	again, err := NewGuests(DefaultGuestNetwork, path, quiet())
	if err != nil {
		t.Fatal(err)
	}
	for id, want := range first {
		if got, _ := again.AddressFor(id); got != want {
			t.Fatalf("%s moved from %s to %s after a restart", id, want, got)
		}
	}
	raw, _ := os.ReadFile(path)
	if strings.Contains(string(raw), "nodekey:") {
		t.Fatal("the state file holds an identity, not its hash")
	}
	if fi, _ := os.Stat(path); fi.Mode().Perm() != 0o600 {
		t.Fatalf("state file mode %v, want 0600", fi.Mode().Perm())
	}
}

func TestAFullRangeRefusesRatherThanSharing(t *testing.T) {
	g, err := NewGuests(netip.MustParsePrefix("203.0.113.0/30"), "", quiet()) // two hosts
	if err != nil {
		t.Fatal(err)
	}
	a, _ := g.AddressFor("a")
	b, _ := g.AddressFor("b")
	if a == b {
		t.Fatal("two guests share an address")
	}
	if _, err := g.AddressFor("c"); err == nil {
		t.Fatal("a third guest was given an address in a two-host range")
	}
}

func TestGuestNetworksThatJellyfinOrATailnetTreatAsLocalAreRefused(t *testing.T) {
	for _, p := range []string{"127.0.0.0/24", "10.0.0.0/24", "192.168.8.0/24", "172.20.0.0/16", "100.100.0.0/24",
		"169.254.1.0/24", "2001:db8::/64", "203.0.113.7/24", "203.0.113.0/31", "0.0.0.0/16"} {
		if _, err := NewGuests(netip.MustParsePrefix(p), "", quiet()); err == nil {
			t.Errorf("%s accepted as the guest network", p)
		}
	}
	for _, p := range []string{"203.0.113.0/24", "198.51.100.0/24", "192.0.2.0/24"} {
		if _, err := NewGuests(netip.MustParsePrefix(p), "", quiet()); err != nil {
			t.Errorf("%s refused: %v", p, err)
		}
	}
}

func TestForwardingHeaderNames(t *testing.T) {
	for _, n := range []string{"X-Forwarded-For", "x-forwarded-host", "X_Forwarded_Proto", "X-Forwarded-Anything", "Forwarded", "X-Real-Ip", "True-Client-IP"} {
		if !IsForwardingHeader(n) {
			t.Errorf("%s not treated as a forwarding header", n)
		}
	}
	for _, n := range []string{"Authorization", "X-Emby-Token", "Host", "Upgrade", "X-Forwarder"} {
		if IsForwardingHeader(n) {
			t.Errorf("%s treated as a forwarding header", n)
		}
	}
}
