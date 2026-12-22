package doorway

import (
	"context"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/http/httptest"
	"net/url"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"testing"
	"time"

	"github.com/tailscale/tailcat"
	"tailscale.com/tstest/integration"
	"tailscale.com/types/key"
)

// The doorway end to end over REAL Tailcat (a local relay, no internet): admission by key, a separate remote
// address per key, enrolment keys held to Redeem, and revocation that cuts a live stream at once while the
// other guest carries on.

type xffUpstream struct {
	mu    sync.Mutex
	xff   []string
	paths []string
}

func (u *xffUpstream) seen() ([]string, []string) {
	u.mu.Lock()
	defer u.mu.Unlock()
	return append([]string(nil), u.xff...), append([]string(nil), u.paths...)
}

func startXFFUpstream(t *testing.T) (*xffUpstream, *url.URL) {
	t.Helper()
	u := &xffUpstream{}
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		u.mu.Lock()
		u.xff = append(u.xff, r.Header.Get("X-Forwarded-For"))
		u.paths = append(u.paths, r.URL.Path)
		u.mu.Unlock()
		if r.URL.Path == "/stream" { // a film: bytes until the guest goes away
			chunk := []byte(strings.Repeat("x", 16<<10))
			for {
				if _, err := w.Write(chunk); err != nil {
					return
				}
				w.(http.Flusher).Flush()
				time.Sleep(5 * time.Millisecond)
			}
		}
		fmt.Fprintf(w, "ok %s", r.Header.Get("X-Forwarded-For"))
	}))
	t.Cleanup(srv.Close)
	up, _ := url.Parse(srv.URL)
	return u, up
}

type testDoorway struct {
	tun *Tunnel
	ctl *Controller
	adm *Admission
}

func startTestDoorway(t *testing.T, up *url.URL) *testDoorway {
	t.Helper()
	dm := integration.RunDERPAndSTUN(t, func(string, ...any) {}, "127.0.0.1")
	adm := NewAdmission()
	g, err := NewGuests(DefaultGuestNetwork, "", quiet())
	if err != nil {
		t.Fatal(err)
	}
	p, err := NewProxy(up, g, quiet())
	if err != nil {
		t.Fatal(err)
	}
	p.Admit(adm.RoleOf, "")
	keyPath := filepath.Join(t.TempDir(), "doorway.key.json")
	ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
	defer cancel()
	tun, err := StartTunnel(ctx, TunnelConfig{KeyPath: keyPath, Region: dm.Regions[1]}, adm)
	if err != nil {
		t.Fatalf("StartTunnel: %v", err)
	}
	t.Cleanup(func() { tun.Close() })
	if fi, err := os.Stat(keyPath); err != nil || fi.Mode().Perm() != 0o600 {
		t.Fatalf("the doorway key file: %v, mode %v; want it made, 0600", err, fi.Mode().Perm())
	}
	srv := NewServer(p, "")
	go srv.Serve(tun.Listener())
	t.Cleanup(func() { srv.Close() })
	ctl := NewController(adm, g, tun, io.Discard, quiet())
	ctl.EnrolGrace = 0
	return &testDoorway{tun: tun, ctl: ctl, adm: adm}
}

// guest is a Tailcat client with an HTTP client that dials the doorway through it.
type guest struct {
	c    *tailcat.Client
	http *http.Client
}

func newGuest(t *testing.T, d *testDoorway) (*guest, key.NodePublic) {
	t.Helper()
	k := key.NewNode()
	c := &tailcat.Client{Server: tailcat.Addr(d.tun.Address()), Key: k, Logf: func(string, ...any) {}}
	t.Cleanup(func() { c.Close() })
	tr := &http.Transport{
		Proxy: nil,
		DialContext: func(ctx context.Context, _, _ string) (net.Conn, error) {
			return c.DialTCPPort(ctx, d.tun.Port())
		},
	}
	t.Cleanup(tr.CloseIdleConnections)
	return &guest{c: c, http: &http.Client{Transport: tr, Timeout: 20 * time.Second}}, k.Public()
}

func (g *guest) do(method, path string) (int, string, error) {
	req, _ := http.NewRequest(method, "http://doorway"+path, strings.NewReader("{}"))
	resp, err := g.http.Do(req)
	if err != nil {
		return 0, "", err
	}
	defer resp.Body.Close()
	b, _ := io.ReadAll(resp.Body)
	return resp.StatusCode, string(b), nil
}

func TestTheDoorwayOverTailcat(t *testing.T) {
	if testing.Short() {
		t.Skip("starts a local relay and Tailcat peers")
	}
	ups, up := startXFFUpstream(t)
	d := startTestDoorway(t, up)
	a, ka := newGuest(t, d)
	b, kb := newGuest(t, d)
	e, ke := newGuest(t, d)

	// Nobody is admitted yet: a stranger's key gets no tunnel at all (tailcat ignores its announcement).
	ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
	if conn, err := a.c.DialTCPPort(ctx, d.tun.Port()); err == nil {
		conn.Close()
		t.Fatal("a key that was never admitted got a connection")
	}
	cancel()

	d.ctl.Handle(Request{ID: 1, Op: "allow", Key: ka.String(), Role: "guest"})
	d.ctl.Handle(Request{ID: 2, Op: "allow", Key: kb.String(), Role: "guest"})
	d.ctl.Handle(Request{ID: 3, Op: "allow", Key: ke.String(), Role: "enrol"})

	st, bodyA, err := a.do("GET", "/System/Info")
	if err != nil || st != 200 {
		t.Fatalf("guest a through the doorway: %d %v", st, err)
	}
	st, bodyB, err := b.do("GET", "/System/Info")
	if err != nil || st != 200 {
		t.Fatalf("guest b through the doorway: %d %v", st, err)
	}
	addrA, addrB := strings.TrimPrefix(bodyA, "ok "), strings.TrimPrefix(bodyB, "ok ")
	if !strings.HasPrefix(addrA, "203.0.113.") || !strings.HasPrefix(addrB, "203.0.113.") || addrA == addrB {
		t.Fatalf("Jellyfin saw guests a and b as %q and %q; want two different 203.0.113.x", addrA, addrB)
	}

	// The enrolment key: Redeem only.
	_, before := ups.seen()
	if st, _, err := e.do("GET", "/System/Info"); err != nil || st != 403 {
		t.Fatalf("an enrolment key asking for /System/Info: %d %v; want 403", st, err)
	}
	if st, _, err := e.do("POST", "/System/Restart"); err != nil || st != 403 {
		t.Fatalf("an enrolment key asking for /System/Restart: %d %v; want 403", st, err)
	}
	if _, after := ups.seen(); len(after) != len(before) {
		t.Fatalf("Jellyfin was asked %v for an enrolment key's refused requests", after[len(before):])
	}
	if st, _, err := e.do("POST", "/Kale/Share/Redeem"); err != nil || st != 200 {
		t.Fatalf("an enrolment key redeeming: %d %v; want it forwarded", st, err)
	}

	// Status: three admitted keys, each with its address; the address (a secret) is not in it.
	status := d.ctl.Handle(Request{ID: 4, Op: "status"})
	peers := status["peers"].([]PeerReport)
	if len(peers) != 3 {
		t.Fatalf("status peers: %+v", peers)
	}
	for _, p := range peers {
		if !p.Connected || !strings.HasPrefix(p.Address, "203.0.113.") {
			t.Errorf("status peer %s (%s): connected %v, address %q; want connected with its address", Fingerprint(p.Key), p.Role, p.Connected, p.Address)
		}
	}

	// Revocation, mid-stream: guest a is watching; revoking it ends the stream at once, without restarting
	// the doorway, and guest b carries on.
	req, _ := http.NewRequest("GET", "http://doorway/stream", nil)
	resp, err := a.http.Do(req)
	if err != nil || resp.StatusCode != 200 {
		t.Fatalf("guest a's stream: %v", err)
	}
	buf := make([]byte, 64<<10)
	if _, err := io.ReadFull(resp.Body, buf); err != nil {
		t.Fatalf("guest a's stream before revoking: %v", err)
	}
	revokedAt := time.Now()
	d.ctl.Handle(Request{ID: 5, Op: "revoke", Key: ka.String()})
	var readErr error
	for readErr == nil && time.Since(revokedAt) < 10*time.Second {
		_, readErr = resp.Body.Read(buf)
	}
	cut := time.Since(revokedAt)
	resp.Body.Close()
	if readErr == nil || cut > 2*time.Second {
		t.Fatalf("guest a's stream after revoking: still reading after %v (err %v); want it cut within 2 s", cut, readErr)
	}
	t.Logf("revoked guest's stream ended %v after the revoke", cut.Round(time.Millisecond))
	if st, _, err := b.do("GET", "/System/Info"); err != nil || st != 200 {
		t.Fatalf("guest b after a was revoked: %d %v", st, err)
	}
	a.http.Transport.(*http.Transport).CloseIdleConnections()
	a.http.Timeout = 4 * time.Second
	if st, _, err := a.do("GET", "/System/Info"); err == nil && st == 200 {
		t.Fatal("revoked guest a got through again")
	}
}
