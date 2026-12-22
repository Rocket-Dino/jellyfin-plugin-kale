// Package doorway is kale-doorway's HTTP reverse proxy: the only path a Kale Share guest has to the
// household's Jellyfin (kale#373, ADR-020 §1c).
//
// Jellyfin trusts any client it classes as on the LAN, and a doorway that forwards on loopback makes
// every guest look like loopback. So the doorway is an HTTP proxy, never a TCP relay: it drops every
// forwarding header the guest sent and sets X-Forwarded-For to the guest's own address from a
// documentation range (203.0.113.0/24), which Jellyfin classes as remote once the plugin has put the
// doorway's upstream source address in Known Proxies.
//
// The guest's address comes from the CONNECTION (who connected), never from anything in the request.
package doorway

import (
	"context"
	"errors"
	"log/slog"
	"net"
	"net/http"
	"net/http/httputil"
	"net/netip"
	"net/url"
	"strings"
	"time"
)

// forwardingHeaders are the headers, besides any X-Forwarded-*, that a client could use to claim an
// address, scheme or host. Jellyfin (ASP.NET's ForwardedHeadersMiddleware) reads only X-Forwarded-For,
// -Proto and -Host, but anything that names a client address is removed so no later hop can read one.
var forwardingHeaders = map[string]bool{
	"forwarded":           true,
	"x-real-ip":           true,
	"x-client-ip":         true,
	"true-client-ip":      true,
	"cf-connecting-ip":    true,
	"fastly-client-ip":    true,
	"x-cluster-client-ip": true,
	"client-ip":           true,
	"x-original-for":      true,
	"x-original-host":     true,
	"x-original-proto":    true,
	"x-proxyuser-ip":      true,
}

// IsForwardingHeader reports whether a request header names a client address, scheme or host.
// Underscores count as dashes (some servers fold X_Forwarded_For into X-Forwarded-For).
func IsForwardingHeader(name string) bool {
	n := strings.ToLower(strings.ReplaceAll(name, "_", "-"))
	return strings.HasPrefix(n, "x-forwarded-") || forwardingHeaders[n]
}

type guestAddrKey struct{}

// Proxy forwards each guest's requests, WebSockets included, to Jellyfin.
type Proxy struct {
	rp     *httputil.ReverseProxy
	guests *Guests
	log    *slog.Logger

	// roles answers a connection identity's role on every request; nil = every identity is a guest (the
	// --test-listen stand-ins). redeemPath is the one route an enrolment key may reach.
	roles      func(identity string) Role
	redeemPath string
}

// RedeemRoute is the plugin's invitation sign-in (KaleShareController.Redeem), below Jellyfin's base URL.
const RedeemRoute = "/Kale/Share/Redeem"

// MaxEnrolBody caps what an enrolment connection may send: a Redeem body is a secret and a key, well under 1 KB.
const MaxEnrolBody = 8 << 10

// Admit makes the proxy ask roles for each request's role, and route an enrolment key only to
// basePath + RedeemRoute (basePath is Jellyfin's Base URL, "" or "/jellyfin").
func (p *Proxy) Admit(roles func(identity string) Role, basePath string) {
	p.roles = roles
	p.redeemPath = strings.TrimRight(basePath, "/") + RedeemRoute
}

// NewProxy proxies to upstream (Jellyfin, normally http://127.0.0.1:8096). The plugin puts the
// address this process connects FROM (127.0.0.1 for that upstream) in Jellyfin's Known Proxies.
func NewProxy(upstream *url.URL, guests *Guests, log *slog.Logger) (*Proxy, error) {
	if upstream == nil || (upstream.Scheme != "http" && upstream.Scheme != "https") || upstream.Host == "" {
		return nil, errors.New("upstream must be an http(s) URL with a host")
	}
	if guests == nil {
		return nil, errors.New("no guest addresses")
	}
	if log == nil {
		log = slog.Default()
	}
	transport := &http.Transport{
		// Never an environment proxy: the upstream is Jellyfin on this machine, and an HTTP_PROXY in the
		// supervisor's environment must not route guests anywhere else.
		Proxy:                 nil,
		DialContext:           (&net.Dialer{Timeout: 10 * time.Second, KeepAlive: 30 * time.Second}).DialContext,
		MaxIdleConns:          64,
		MaxIdleConnsPerHost:   64,
		IdleConnTimeout:       90 * time.Second,
		ExpectContinueTimeout: time.Second,
	}
	p := &Proxy{guests: guests, log: log}
	p.rp = &httputil.ReverseProxy{
		// Rewrite (not Director): ReverseProxy has already removed hop-by-hop headers (so a guest's
		// `Connection: X-Forwarded-For` cannot remove ours) and the inbound Forwarded and X-Forwarded-*
		// before this runs; the rest are removed here, and X-Forwarded-For is SET, never appended.
		Rewrite: func(pr *httputil.ProxyRequest) {
			addr, ok := pr.In.Context().Value(guestAddrKey{}).(netip.Addr)
			if !ok || !addr.IsValid() {
				panic(http.ErrAbortHandler) // unreachable: ServeHTTP always sets it
			}
			pr.SetURL(upstream)
			pr.Out.Host = pr.In.Host
			for name := range pr.Out.Header {
				if IsForwardingHeader(name) {
					delete(pr.Out.Header, name)
				}
			}
			pr.Out.Header.Set("X-Forwarded-For", addr.String())
		},
		Transport: transport,
		ErrorHandler: func(w http.ResponseWriter, r *http.Request, err error) {
			if !errors.Is(err, context.Canceled) {
				log.Warn("upstream request failed", "path", r.URL.Path, "err", err)
			}
			w.WriteHeader(http.StatusBadGateway)
		},
		ErrorLog: slog.NewLogLogger(log.Handler(), slog.LevelWarn),
	}
	return p, nil
}

func (p *Proxy) ServeHTTP(w http.ResponseWriter, r *http.Request) {
	id, ok := IdentityFrom(r.Context())
	if !ok {
		http.Error(w, "no guest identity on this connection", http.StatusForbidden)
		return
	}
	role := RoleGuest
	if p.roles != nil {
		role = p.roles(id)
	}
	switch role {
	case RoleGuest:
	case RoleEnrol:
		if !p.enrolmentMayAsk(r) {
			p.log.Info("refused an enrolment key's request: it may only redeem its invitation", "guest", Fingerprint(id), "method", r.Method)
			http.Error(w, "this connection may only redeem an invitation", http.StatusForbidden)
			return
		}
		// Forward exactly the canonical route, no query, a bounded body: nothing the guest chose but the body.
		r.URL.Path = p.redeemPath
		r.URL.RawPath = ""
		r.URL.RawQuery = ""
		r.Body = http.MaxBytesReader(w, r.Body, MaxEnrolBody)
	default:
		// Revoked (or never admitted): refused, and the connection closed after this answer.
		w.Header().Set("Connection", "close")
		http.Error(w, "this guest is no longer admitted", http.StatusForbidden)
		return
	}
	addr, err := p.guests.AddressFor(id)
	if err != nil {
		p.log.Warn("no address for a guest", "guest", Fingerprint(id), "err", err)
		http.Error(w, "the doorway has no address for this guest", http.StatusServiceUnavailable)
		return
	}
	p.rp.ServeHTTP(w, r.WithContext(context.WithValue(r.Context(), guestAddrKey{}, addr)))
}

// enrolmentMayAsk: POST to exactly the Redeem route (any letter case: Jellyfin's routing ignores it), with no
// encoded characters in the path, no query smuggling a second route, and no protocol upgrade.
func (p *Proxy) enrolmentMayAsk(r *http.Request) bool {
	if p.redeemPath == "" || r.Method != http.MethodPost || r.URL.RawPath != "" {
		return false
	}
	if r.Header.Get("Upgrade") != "" || headerHasToken(r.Header, "Connection", "upgrade") {
		return false
	}
	return strings.EqualFold(r.URL.Path, p.redeemPath)
}

func headerHasToken(h http.Header, name, token string) bool {
	for _, v := range h.Values(name) {
		for _, t := range strings.Split(v, ",") {
			if strings.EqualFold(strings.TrimSpace(t), token) {
				return true
			}
		}
	}
	return false
}
