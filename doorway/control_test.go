package doorway

import (
	"bytes"
	"encoding/json"
	"net"
	"strings"
	"sync"
	"testing"
	"time"

	"tailscale.com/types/key"
)

// fakeTunnel records each DisconnectClient and the key's role AT THAT MOMENT.
type fakeTunnel struct {
	mu        sync.Mutex
	adm       *Admission
	connected map[key.NodePublic]bool
	calls     []string // "disconnect <role at the time>"
}

func (f *fakeTunnel) DisconnectClient(k key.NodePublic) bool {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.calls = append(f.calls, "disconnect while "+f.adm.Role(k).String())
	was := f.connected[k]
	delete(f.connected, k)
	return was
}
func (f *fakeTunnel) Peers() map[key.NodePublic]PeerInfo {
	f.mu.Lock()
	defer f.mu.Unlock()
	out := map[key.NodePublic]PeerInfo{}
	for k := range f.connected {
		out[k] = PeerInfo{Connected: true, Path: "direct"}
	}
	return out
}
func (f *fakeTunnel) Address() string  { return "tcSECRETADDRESSxxxxxxxxxxxxxxxx" }
func (f *fakeTunnel) Relay() RelayInfo { return RelayInfo{ID: 1, Code: "test"} }
func (f *fakeTunnel) Port() uint16     { return DefaultPort }

func newTestController(t *testing.T) (*Controller, *Admission, *fakeTunnel, *bytes.Buffer) {
	t.Helper()
	adm := NewAdmission()
	g, err := NewGuests(DefaultGuestNetwork, "", quiet())
	if err != nil {
		t.Fatal(err)
	}
	ft := &fakeTunnel{adm: adm, connected: map[key.NodePublic]bool{}}
	var out bytes.Buffer
	ctl := NewController(adm, g, ft, &out, quiet())
	ctl.ResetFlush = 0
	return ctl, adm, ft, &out
}

// trackedConn is a stand-in tunnelled connection that records being closed.
type trackedConn struct {
	net.Conn
	mu     sync.Mutex
	closed bool
}

func (c *trackedConn) Close() error { c.mu.Lock(); c.closed = true; c.mu.Unlock(); return nil }
func (c *trackedConn) isClosed() bool {
	c.mu.Lock()
	defer c.mu.Unlock()
	return c.closed
}

// THE revocation guard (tailcat's DisconnectClient: "a caller revoking a client should first make
// AllowClient reject it"): at the moment the client is disconnected, the key must already be refused, or a
// client re-announcing in between is admitted again. Then its open connections are closed.
func TestRevokeRemovesTheKeyBeforeDisconnecting(t *testing.T) {
	ctl, adm, ft, _ := newTestController(t)
	k := key.NewNode().Public()
	ctl.Handle(Request{ID: 1, Op: "allow", Key: k.String(), Role: "guest"})
	ft.connected[k] = true
	c := &trackedConn{}
	if !adm.Track(k, c) {
		t.Fatal("an admitted key's connection was not tracked")
	}
	r := ctl.Handle(Request{ID: 2, Op: "revoke", Key: k.String()})
	if r["ok"] != true || r["role"] != "guest" || r["connected"] != true {
		t.Fatalf("revoke answered %v", r)
	}
	if len(ft.calls) != 1 || ft.calls[0] != "disconnect while none" {
		t.Fatalf("DisconnectClient calls = %q; want exactly one, made while the key was already refused", ft.calls)
	}
	if adm.Contains(k) {
		t.Fatal("the revoked key is still admitted (tailcat's AllowClient would let it back in)")
	}
	if !c.isClosed() {
		t.Fatal("the revoked key's open connection was left open")
	}
	if _, ok := ctl.guests.Lookup(k.String()); ok {
		t.Fatal("the revoked key kept its address")
	}
}

// Revoking one guest leaves another untouched.
func TestRevokingOneGuestLeavesTheOther(t *testing.T) {
	ctl, adm, ft, _ := newTestController(t)
	a, b := key.NewNode().Public(), key.NewNode().Public()
	ra := ctl.Handle(Request{ID: 1, Op: "allow", Key: a.String(), Role: "guest"})
	rb := ctl.Handle(Request{ID: 2, Op: "allow", Key: b.String(), Role: "guest"})
	if ra["address"] == rb["address"] || !strings.HasPrefix(ra["address"].(string), "203.0.113.") {
		t.Fatalf("two guests' addresses: %v and %v; want two different 203.0.113.x", ra["address"], rb["address"])
	}
	ft.connected[a], ft.connected[b] = true, true
	cb := &trackedConn{}
	adm.Track(b, cb)
	ctl.Handle(Request{ID: 3, Op: "revoke", Key: a.String()})
	if !adm.Contains(b) || cb.isClosed() || !ft.connected[b] {
		t.Fatal("revoking one guest touched the other")
	}
}

// A retired enrolment key is refused at once but its open connection lives for the grace period, so the
// Redeem answer that retired it still reaches the guest; then it is disconnected.
func TestARetiredEnrolmentKeyKeepsItsConnectionForTheGraceOnly(t *testing.T) {
	ctl, adm, ft, _ := newTestController(t)
	ctl.EnrolGrace = 150 * time.Millisecond
	e := key.NewNode().Public()
	ctl.Handle(Request{ID: 1, Op: "allow", Key: e.String(), Role: "enrol"})
	ft.connected[e] = true
	c := &trackedConn{}
	adm.Track(e, c)
	ctl.Handle(Request{ID: 2, Op: "revoke", Key: e.String()})
	if adm.Contains(e) {
		t.Fatal("a retired enrolment key is still admitted")
	}
	if c.isClosed() {
		t.Fatal("the enrolment connection was closed before its Redeem answer could arrive")
	}
	deadline := time.Now().Add(2 * time.Second)
	for !c.isClosed() && time.Now().Before(deadline) {
		time.Sleep(10 * time.Millisecond)
	}
	if !c.isClosed() {
		t.Fatal("the enrolment connection outlived its grace")
	}
	ft.mu.Lock()
	defer ft.mu.Unlock()
	if len(ft.calls) != 1 || ft.calls[0] != "disconnect while none" {
		t.Fatalf("calls = %q", ft.calls)
	}
}

func TestSyncReplacesTheWholeList(t *testing.T) {
	ctl, adm, ft, _ := newTestController(t)
	keep, drop, fresh := key.NewNode().Public(), key.NewNode().Public(), key.NewNode().Public()
	ctl.Handle(Request{ID: 1, Op: "allow", Key: keep.String(), Role: "guest"})
	ctl.Handle(Request{ID: 2, Op: "allow", Key: drop.String(), Role: "guest"})
	ft.connected[drop] = true
	r := ctl.Handle(Request{ID: 3, Op: "sync", Keys: map[string]string{keep.String(): "guest", fresh.String(): "enrol"}})
	if r["ok"] != true || r["added"] != 1 || r["removed"] != 1 {
		t.Fatalf("sync answered %v", r)
	}
	if adm.Role(keep) != RoleGuest || adm.Role(fresh) != RoleEnrol || adm.Contains(drop) {
		t.Fatalf("after sync: keep %v fresh %v drop %v", adm.Role(keep), adm.Role(fresh), adm.Role(drop))
	}
	if ft.connected[drop] {
		t.Fatal("sync left a dropped key connected")
	}
}

func TestBadRequestsAdmitNobody(t *testing.T) {
	ctl, adm, _, _ := newTestController(t)
	k := key.NewNode().Public()
	for _, req := range []Request{
		{ID: 1, Op: "allow", Key: "nodekey:zz", Role: "guest"},
		{ID: 2, Op: "allow", Key: k.String(), Role: "admin"},
		{ID: 3, Op: "allow", Key: k.String()},
		{ID: 4, Op: "sync", Keys: map[string]string{k.String(): "everything"}},
		{ID: 5, Op: "grant"},
	} {
		if r := ctl.Handle(req); r["ok"] != false {
			t.Errorf("%+v answered %v; want refused", req, r)
		}
	}
	if len(adm.Snapshot()) != 0 {
		t.Fatal("a bad request admitted a key")
	}
}

// The protocol itself: one answer per line, matched by id; the status never carries the address.
func TestTheControlChannel(t *testing.T) {
	ctl, _, _, out := newTestController(t)
	k := key.NewNode().Public()
	in := strings.Join([]string{
		`{"id":7,"op":"allow","key":"` + k.String() + `","role":"guest"}`,
		`not json`,
		`{"id":8,"op":"status"}`,
		`{"id":9,"op":"address"}`,
	}, "\n") + "\n"
	if err := ctl.Serve(strings.NewReader(in)); err != nil {
		t.Fatal(err)
	}
	lines := strings.Split(strings.TrimSpace(out.String()), "\n")
	if len(lines) != 4 {
		t.Fatalf("%d answers for 4 lines: %q", len(lines), lines)
	}
	var status map[string]any
	json.Unmarshal([]byte(lines[2]), &status)
	if status["id"] != float64(8) || strings.Contains(lines[2], "tcSECRET") {
		t.Fatalf("status line: %s", lines[2])
	}
	peers, _ := status["peers"].([]any)
	if len(peers) != 1 || peers[0].(map[string]any)["role"] != "guest" {
		t.Fatalf("status peers: %v", status["peers"])
	}
	if !strings.Contains(lines[3], `"id":9`) || !strings.Contains(lines[3], "tcSECRET") {
		t.Fatalf("address line: %s", lines[3])
	}
}
