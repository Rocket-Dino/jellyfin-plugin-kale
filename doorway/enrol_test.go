package doorway

import (
	"io"
	"net/http"
	"net/http/httptest"
	"net/url"
	"strings"
	"testing"
	"time"
)

// admittedDoorway is doorwayWith, but the proxy asks roles for every request's role, as the Tailcat doorway does.
func admittedDoorway(t *testing.T, identity string, roles func(string) Role, basePath string, up *url.URL) string {
	t.Helper()
	g, err := NewGuests(DefaultGuestNetwork, "", quiet())
	if err != nil {
		t.Fatal(err)
	}
	p, err := NewProxy(up, g, quiet())
	if err != nil {
		t.Fatal(err)
	}
	p.Admit(roles, basePath)
	ln := listen(t)
	srv := NewServer(p, identity)
	go srv.Serve(ln)
	t.Cleanup(func() { srv.Close() })
	return "http://" + ln.Addr().String()
}

type sentRequest struct {
	method, rawPath, body string
	headers               map[string]string
}

func send(t *testing.T, base string, r sentRequest) int {
	t.Helper()
	req, err := http.NewRequest(r.method, base+r.rawPath, strings.NewReader(r.body))
	if err != nil {
		t.Fatal(err)
	}
	for k, v := range r.headers {
		req.Header.Set(k, v)
	}
	tr := &http.Transport{Proxy: nil, DisableKeepAlives: true}
	resp, err := (&http.Client{Transport: tr, Timeout: 5 * time.Second}).Do(req)
	if err != nil {
		t.Fatal(err)
	}
	io.Copy(io.Discard, resp.Body)
	resp.Body.Close()
	return resp.StatusCode
}

// plainUpstream records every request and answers 200, upgrades included (no hijack, so nothing hangs
// when a guard under test is broken and an upgrade gets through).
func plainUpstream(t *testing.T) (*seen, *url.URL) {
	t.Helper()
	s := &seen{}
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		s.add(r)
		io.Copy(io.Discard, r.Body)
		w.WriteHeader(http.StatusOK)
	}))
	t.Cleanup(srv.Close)
	u, _ := url.Parse(srv.URL)
	return s, u
}

// lastPath is the path and query Jellyfin was last asked for.
func lastURL(t *testing.T, s *seen) string {
	t.Helper()
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.urls[len(s.urls)-1]
}

// THE guard for enrolment keys (kale#372 §3): a connection authenticated as an invitation's enrolment key
// reaches the plugin's Redeem route and nothing else of Jellyfin, however the request is spelled.
func TestAnEnrolmentKeyReachesOnlyRedeem(t *testing.T) {
	s, up := plainUpstream(t)
	enrol := func(string) Role { return RoleEnrol }
	base := admittedDoorway(t, "nodekey:e", enrol, "", up)

	refused := []sentRequest{
		{method: "GET", rawPath: "/System/Info"},
		{method: "POST", rawPath: "/System/Restart"},
		{method: "GET", rawPath: "/Kale/Share/Redeem"},                          // the right path, the wrong method
		{method: "POST", rawPath: "/Kale/Share/Redeem/"},                        // not exactly the route
		{method: "POST", rawPath: "/Kale/Share/Redeem/../../../System/Restart"}, // never cleaned into another route
		{method: "POST", rawPath: "/Kale/Share/Redeem%2F..%2F..%2FSystem%2FRestart"},
		{method: "POST", rawPath: "/Kale/Share%2FRedeem"},
		{method: "POST", rawPath: "/Users/AuthenticateByName", body: `{"Username":"x","Pw":"y"}`},
		{method: "POST", rawPath: "/Kale/Share/Redeem", headers: map[string]string{"Upgrade": "websocket", "Connection": "Upgrade"}},
		{method: "POST", rawPath: "/jellyfin/Kale/Share/Redeem"}, // a base path this server doesn't have
	}
	for _, r := range refused {
		if got := send(t, base, r); got != http.StatusForbidden {
			t.Errorf("%s %s as an enrolment key: %d, want 403", r.method, r.rawPath, got)
		}
	}
	if n := s.count(); n != 0 {
		t.Fatalf("Jellyfin was asked %d times for an enrolment key's refused requests; want never", n)
	}

	if got := send(t, base, sentRequest{method: "POST", rawPath: "/Kale/Share/Redeem", body: `{"Secret":"00"}`}); got != 200 {
		t.Fatalf("POST /Kale/Share/Redeem as an enrolment key: %d, want it forwarded (200)", got)
	}
	if got := send(t, base, sentRequest{method: "POST", rawPath: "/kale/share/REDEEM?next=/System/Restart", body: "{}"}); got != 200 {
		t.Fatalf("Redeem in another letter case: %d, want it forwarded (Jellyfin's routing ignores case)", got)
	}
	if u := lastURL(t, s); u != "/Kale/Share/Redeem" {
		t.Fatalf("Jellyfin was asked for %q; want exactly /Kale/Share/Redeem, the query dropped", u)
	}
	big := strings.Repeat("a", MaxEnrolBody+1)
	if got := send(t, base, sentRequest{method: "POST", rawPath: "/Kale/Share/Redeem", body: big}); got == 200 {
		t.Fatalf("an enrolment body over %d bytes was forwarded whole", MaxEnrolBody)
	}
}

func TestAnEnrolmentKeyUnderABasePath(t *testing.T) {
	s, up := plainUpstream(t)
	base := admittedDoorway(t, "nodekey:e", func(string) Role { return RoleEnrol }, "/jellyfin", up)
	if got := send(t, base, sentRequest{method: "POST", rawPath: "/Kale/Share/Redeem"}); got != 403 {
		t.Fatalf("Redeem without the server's base path: %d, want 403", got)
	}
	if got := send(t, base, sentRequest{method: "POST", rawPath: "/jellyfin/Kale/Share/Redeem"}); got != 200 {
		t.Fatalf("Redeem under the base path: %d, want 200", got)
	}
	if u := lastURL(t, s); u != "/jellyfin/Kale/Share/Redeem" {
		t.Fatalf("forwarded as %q", u)
	}
}

// A guest's device key reaches everything (Jellyfin's own rules then apply, as for any remote client).
func TestAGuestKeyReachesJellyfin(t *testing.T) {
	s, up := plainUpstream(t)
	base := admittedDoorway(t, "nodekey:g", func(string) Role { return RoleGuest }, "", up)
	for _, p := range []string{"/System/Info", "/Items?userId=1", "/Kale/Share/Redeem"} {
		if got := send(t, base, sentRequest{method: "GET", rawPath: p}); got != 200 {
			t.Errorf("GET %s as a guest: %d, want 200", p, got)
		}
	}
	if s.count() != 3 {
		t.Fatalf("upstream saw %d requests, want 3", s.count())
	}
}

// A revoked key is refused from its next request on, even on a connection that is still open, and Jellyfin
// is never asked.
func TestARevokedKeyIsRefusedOnItsNextRequest(t *testing.T) {
	s, up := plainUpstream(t)
	role := RoleGuest
	base := admittedDoorway(t, "nodekey:g", func(string) Role { return role }, "", up)
	tr := &http.Transport{Proxy: nil} // keep-alive: one connection for both requests
	c := &http.Client{Transport: tr, Timeout: 5 * time.Second}
	defer tr.CloseIdleConnections()
	do := func() int {
		resp, err := c.Get(base + "/System/Info")
		if err != nil {
			t.Fatal(err)
		}
		io.Copy(io.Discard, resp.Body)
		resp.Body.Close()
		return resp.StatusCode
	}
	if got := do(); got != 200 {
		t.Fatalf("before revoking: %d", got)
	}
	role = RoleNone
	if got := do(); got != 403 {
		t.Fatalf("after revoking, on the same connection: %d, want 403", got)
	}
	if s.count() != 1 {
		t.Fatalf("Jellyfin saw %d requests; the revoked one must not reach it", s.count())
	}
}

func TestRolesParse(t *testing.T) {
	for in, want := range map[string]Role{"guest": RoleGuest, "enrol": RoleEnrol, "": RoleNone, "Guest": RoleNone, "admin": RoleNone} {
		if got := ParseRole(in); got != want {
			t.Errorf("ParseRole(%q) = %v, want %v", in, got, want)
		}
	}
}
