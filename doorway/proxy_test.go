package doorway

import (
	"bufio"
	"fmt"
	"io"
	"log/slog"
	"net"
	"net/http"
	"net/http/httptest"
	"net/netip"
	"net/url"
	"strings"
	"sync"
	"testing"
	"time"
)

// seen records what Jellyfin (the upstream) was sent.
type seen struct {
	mu      sync.Mutex
	headers []http.Header
	hosts   []string
	urls    []string
}

func (s *seen) add(r *http.Request) {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.headers = append(s.headers, r.Header.Clone())
	s.hosts = append(s.hosts, r.Host)
	s.urls = append(s.urls, r.URL.RequestURI())
}

func (s *seen) last(t *testing.T) (http.Header, string) {
	t.Helper()
	s.mu.Lock()
	defer s.mu.Unlock()
	if len(s.headers) == 0 {
		t.Fatal("the upstream was never called")
	}
	return s.headers[len(s.headers)-1], s.hosts[len(s.hosts)-1]
}

func (s *seen) count() int {
	s.mu.Lock()
	defer s.mu.Unlock()
	return len(s.headers)
}

func quiet() *slog.Logger { return slog.New(slog.NewTextHandler(io.Discard, nil)) }

// upstream is a stand-in Jellyfin: it records each request, echoes WebSocket-style upgrades.
func upstream(t *testing.T) (*seen, *url.URL) {
	t.Helper()
	s := &seen{}
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		s.add(r)
		if strings.EqualFold(r.Header.Get("Upgrade"), "websocket") {
			conn, rw, err := http.NewResponseController(w).Hijack()
			if err != nil {
				t.Errorf("hijack: %v", err)
				return
			}
			defer conn.Close()
			fmt.Fprint(rw, "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n\r\n")
			rw.Flush()
			buf := make([]byte, 64)
			n, _ := rw.Read(buf)
			rw.Write(buf[:n]) // echo one frame's worth
			rw.Flush()
			return
		}
		w.WriteHeader(http.StatusOK)
		io.WriteString(w, "ok")
	}))
	t.Cleanup(srv.Close)
	u, _ := url.Parse(srv.URL)
	return s, u
}

// doorwayWith starts the doorway on a real listener with the given listener (so ConnContext runs).
func doorwayWith(t *testing.T, ln net.Listener, staticIdentity string, up *url.URL) (*Guests, string) {
	t.Helper()
	g, err := NewGuests(DefaultGuestNetwork, "", quiet())
	if err != nil {
		t.Fatal(err)
	}
	p, err := NewProxy(up, g, quiet())
	if err != nil {
		t.Fatal(err)
	}
	srv := NewServer(p, staticIdentity)
	go srv.Serve(ln)
	t.Cleanup(func() { srv.Close() })
	return g, "http://" + ln.Addr().String()
}

func listen(t *testing.T) net.Listener {
	t.Helper()
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	return ln
}

func get(t *testing.T, base string, headers map[string][]string) *http.Response {
	t.Helper()
	req, _ := http.NewRequest("GET", base+"/System/Endpoint", nil)
	for k, vs := range headers {
		for _, v := range vs {
			req.Header.Add(k, v) // Add, not Set: keeps odd spellings and repeats on the wire
		}
	}
	tr := &http.Transport{Proxy: nil, DisableKeepAlives: true}
	resp, err := (&http.Client{Transport: tr, Timeout: 5 * time.Second}).Do(req)
	if err != nil {
		t.Fatal(err)
	}
	io.Copy(io.Discard, resp.Body)
	resp.Body.Close()
	return resp
}

func assertOnlyOurXFF(t *testing.T, h http.Header, want netip.Addr) {
	t.Helper()
	if got := h.Values("X-Forwarded-For"); len(got) != 1 || got[0] != want.String() {
		t.Fatalf("X-Forwarded-For = %q, want exactly [%s]", got, want)
	}
	for name := range h {
		if IsForwardingHeader(name) && !strings.EqualFold(name, "X-Forwarded-For") {
			t.Errorf("forwarding header %s reached the upstream: %q", name, h.Values(name))
		}
	}
}

func TestEveryClientForwardingHeaderIsDroppedAndXFFIsOverwritten(t *testing.T) {
	s, up := upstream(t)
	g, base := doorwayWith(t, listen(t), "guest-a", up)
	resp := get(t, base, map[string][]string{
		"X-Forwarded-For":    {"127.0.0.1", "10.0.0.5, 192.168.1.2"},
		"X-Forwarded-Host":   {"evil.example"},
		"X-Forwarded-Proto":  {"https"},
		"X-Forwarded-Port":   {"443"},
		"X-Forwarded-Prefix": {"/x"},
		"Forwarded":          {"for=127.0.0.1;proto=https"},
		"X-Real-IP":          {"127.0.0.1"},
		"True-Client-IP":     {"10.0.0.5"},
		"CF-Connecting-IP":   {"10.0.0.5"},
		"X-Original-For":     {"127.0.0.1"},
		"X_Forwarded_For":    {"127.0.0.1"},
		"X-Kale-Guest":       {"guest-b"}, // a header can't choose the identity either
	})
	if resp.StatusCode != 200 {
		t.Fatalf("status %d", resp.StatusCode)
	}
	h, host := s.last(t)
	want, _ := g.AddressFor("guest-a")
	assertOnlyOurXFF(t, h, want)
	if !DefaultGuestNetwork.Contains(want) {
		t.Fatalf("guest address %s is outside %s", want, DefaultGuestNetwork)
	}
	if !strings.HasPrefix(host, "127.0.0.1:") {
		t.Errorf("Host = %q, want the guest's own Host header", host)
	}
}

func TestConnectionHeaderCannotStripOurXFF(t *testing.T) {
	s, up := upstream(t)
	g, base := doorwayWith(t, listen(t), "guest-a", up)
	get(t, base, map[string][]string{
		"Connection":      {"X-Forwarded-For, keep-alive"},
		"X-Forwarded-For": {"127.0.0.1"},
	})
	h, _ := s.last(t)
	want, _ := g.AddressFor("guest-a")
	assertOnlyOurXFF(t, h, want)
}

func TestAConnectionWithNoIdentityIsRefusedAndNeverForwarded(t *testing.T) {
	s, up := upstream(t)
	_, base := doorwayWith(t, listen(t), "", up)
	resp := get(t, base, map[string][]string{"X-Forwarded-For": {"203.0.113.9"}})
	if resp.StatusCode != http.StatusForbidden {
		t.Fatalf("status %d, want 403", resp.StatusCode)
	}
	if s.count() != 0 {
		t.Fatal("a request with no guest identity reached the upstream")
	}
}

// identified stands in for the Tailcat layer's connections.
type identified struct {
	net.Conn
	id string
}

func (c identified) PeerIdentity() string { return c.id }

type identifyingListener struct {
	net.Listener
	mu  sync.Mutex
	ids []string // handed out in accept order
}

func (l *identifyingListener) Accept() (net.Conn, error) {
	c, err := l.Listener.Accept()
	if err != nil {
		return nil, err
	}
	l.mu.Lock()
	defer l.mu.Unlock()
	id := l.ids[0]
	l.ids = l.ids[1:]
	return identified{c, id}, nil
}

func TestEachPeerGetsItsOwnStableAddressFromTheConnection(t *testing.T) {
	s, up := upstream(t)
	ln := &identifyingListener{Listener: listen(t), ids: []string{"key-alice", "key-bob", "key-alice", ""}}
	// The static identity must lose to the connection's own (and an identified connection with an
	// empty identity is refused, not given the static one).
	_, base := doorwayWith(t, ln, "static-should-not-be-used", up)
	var xff []string
	for i := 0; i < 3; i++ {
		get(t, base, nil) // keep-alives off: one connection per request
		h, _ := s.last(t)
		xff = append(xff, h.Get("X-Forwarded-For"))
	}
	if xff[0] == xff[1] {
		t.Fatalf("two guests share %s", xff[0])
	}
	if xff[0] != xff[2] {
		t.Fatalf("the same guest moved from %s to %s", xff[0], xff[2])
	}
	if resp := get(t, base, nil); resp.StatusCode != http.StatusForbidden {
		t.Fatalf("an identified connection with no identity got %d, want 403", resp.StatusCode)
	}
}

func TestWebSocketUpgradeGoesThroughTheSameRewrite(t *testing.T) {
	s, up := upstream(t)
	g, base := doorwayWith(t, listen(t), "guest-ws", up)
	c, err := net.Dial("tcp", strings.TrimPrefix(base, "http://"))
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	c.SetDeadline(time.Now().Add(5 * time.Second))
	fmt.Fprint(c, "GET /socket?api_key=x HTTP/1.1\r\nHost: jf\r\nConnection: Upgrade\r\nUpgrade: websocket\r\n"+
		"Sec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n"+
		"X-Forwarded-For: 127.0.0.1\r\nX-Real-IP: 10.0.0.5\r\n\r\n")
	br := bufio.NewReader(c)
	resp, err := http.ReadResponse(br, nil)
	if err != nil {
		t.Fatal(err)
	}
	if resp.StatusCode != http.StatusSwitchingProtocols {
		t.Fatalf("status %d, want 101", resp.StatusCode)
	}
	fmt.Fprint(c, "ping-frame")
	buf := make([]byte, len("ping-frame"))
	if _, err := io.ReadFull(br, buf); err != nil || string(buf) != "ping-frame" {
		t.Fatalf("echo through the upgraded connection = %q, %v", buf, err)
	}
	h, _ := s.last(t)
	want, _ := g.AddressFor("guest-ws")
	assertOnlyOurXFF(t, h, want)
	if !strings.EqualFold(h.Get("Upgrade"), "websocket") {
		t.Errorf("Upgrade header lost: %q", h.Get("Upgrade"))
	}
}

func TestUpstreamMustBeHTTP(t *testing.T) {
	g, _ := NewGuests(DefaultGuestNetwork, "", quiet())
	for _, raw := range []string{"tcp://127.0.0.1:8096", "127.0.0.1:8096", "http://"} {
		u, _ := url.Parse(raw)
		if _, err := NewProxy(u, g, quiet()); err == nil {
			t.Errorf("%q accepted as an upstream", raw)
		}
	}
}
