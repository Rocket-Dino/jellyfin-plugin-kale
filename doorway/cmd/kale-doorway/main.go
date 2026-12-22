// kale-doorway: the Kale plugin's doorway to Jellyfin for invited guests (kale#372, kale#373, ADR-020 §1c).
//
//	kale-doorway --key <dir>/doorway.key.json --state <dir>/guests.json --upstream http://127.0.0.1:8096
//
// The plugin runs it as a child process and drives it over stdin/stdout (package doorway, control.go): it
// opens no control port. Guests reach it over Tailcat (a WireGuard tunnel bootstrapped through a relay, then
// direct where the networks allow), each authenticated by its own key. It forwards to Jellyfin as an HTTP
// reverse proxy, never a TCP relay, setting X-Forwarded-For to that key's own address in 203.0.113.0/24, so
// Jellyfin sees each guest as a separate REMOTE client. A key admitted as an enrolment key reaches only the
// plugin's Redeem route.
//
// The first line on stdout is {"event":"ready",…} once guests can connect, or {"event":"error","code":…}
// before exiting 3 when the doorway cannot start (relayUnreachable, keyFile). Logs go to stderr and never
// carry the doorway's address or keys. Exit 2 = bad arguments.
//
// --test-listen ADDR=IDENTITY (repeatable) runs WITHOUT Tailcat instead: a plain TCP listener whose every
// connection is the stand-in guest IDENTITY. It is for tests only, prints {"ready":true,…}, has no control
// channel, and must never face a real guest.
package main

import (
	"context"
	"encoding/json"
	"errors"
	"flag"
	"fmt"
	"io"
	"log/slog"
	"net"
	"net/http"
	"net/netip"
	"net/url"
	"os"
	"os/signal"
	"regexp"
	"strings"
	"syscall"
	"time"

	"github.com/Rocket-Dino/jellyfin-plugin-kale/doorway"
)

type listens []string

func (l *listens) String() string     { return strings.Join(*l, ",") }
func (l *listens) Set(v string) error { *l = append(*l, v); return nil }

func main() {
	upstream := flag.String("upstream", "http://127.0.0.1:8096", "Jellyfin, as this machine reaches it")
	guestNet := flag.String("guest-net", doorway.DefaultGuestNetwork.String(), "the IPv4 range guests' addresses come from")
	state := flag.String("state", "", "file that keeps each guest's address across restarts (none = memory only)")
	keyPath := flag.String("key", "", "the doorway's key file, made on first run (a secret: mode 0600)")
	region := flag.Int("region", 0, "pin a NEW key to this relay region (0 = the nearest)")
	derpMap := flag.String("derp-map-url", "", "an alternative relay (DERP) map URL")
	port := flag.Int("port", doorway.DefaultPort, "the doorway's port on its Tailcat address")
	basePath := flag.String("base-path", "", "Jellyfin's Base URL, e.g. /jellyfin")
	verbose := flag.Bool("verbose", false, "log Tailcat's own messages (redacted) to stderr")
	version := flag.Bool("version", false, "print the version and exit")
	var tests listens
	flag.Var(&tests, "test-listen", "ADDR=IDENTITY: a TEST listener with no Tailcat, every connection the stand-in guest IDENTITY (repeatable)")
	flag.Parse()

	if *version {
		fmt.Println(doorway.Version)
		return
	}
	log := slog.New(slog.NewTextHandler(os.Stderr, nil))
	bad := func(msg string, args ...any) {
		fmt.Fprintf(os.Stderr, "kale-doorway: "+msg+"\n", args...)
		os.Exit(2)
	}
	up, err := url.Parse(*upstream)
	if err != nil {
		bad("bad --upstream: %v", err)
	}
	prefix, err := netip.ParsePrefix(*guestNet)
	if err != nil {
		bad("bad --guest-net: %v", err)
	}
	guests, err := doorway.NewGuests(prefix, *state, log)
	if err != nil {
		bad("%v", err)
	}
	proxy, err := doorway.NewProxy(up, guests, log)
	if err != nil {
		bad("%v", err)
	}
	switch {
	case len(tests) > 0 && *keyPath != "":
		bad("--test-listen and --key are exclusive: a test listener never shares a process with real guests")
	case len(tests) > 0:
		os.Exit(testMode(proxy, guests, up, tests, bad, log))
	case *keyPath == "":
		bad("no --key: the doorway needs its key file")
	}
	if *port < 1 || *port > 65535 {
		bad("bad --port")
	}
	if *basePath != "" && !strings.HasPrefix(*basePath, "/") {
		bad("--base-path must start with /")
	}

	adm := doorway.NewAdmission()
	proxy.Admit(adm.RoleOf, *basePath)
	cfg := doorway.TunnelConfig{KeyPath: *keyPath, RegionID: *region, DERPMapURL: *derpMap, Port: uint16(*port)}
	if *verbose {
		cfg.Logf = redactingLogf(os.Stderr)
	}
	ctx, cancel := context.WithTimeout(context.Background(), 90*time.Second)
	tun, err := doorway.StartTunnel(ctx, cfg, adm)
	cancel()
	if err != nil {
		code := "start"
		switch {
		case errors.Is(err, doorway.ErrRelayUnreachable):
			code = "relayUnreachable"
		case strings.Contains(err.Error(), "key file"):
			code = "keyFile"
		}
		log.Error("the doorway could not start", "code", code, "err", err)
		line, _ := json.Marshal(map[string]any{"event": "error", "code": code})
		fmt.Println(string(line))
		os.Exit(3)
	}
	ctl := doorway.NewController(adm, guests, tun, os.Stdout, log)
	srv := doorway.NewServer(proxy, "")
	served := make(chan error, 1)
	go func() { served <- srv.Serve(tun.Listener()) }()
	ctl.Emit(map[string]any{
		"event": "ready", "ready": true, "version": doorway.Version, "port": tun.Port(), "relay": tun.Relay(),
		"upstream": up.String(), "guestNet": guests.Network().String(),
	})
	log.Info("doorway ready", "relay", tun.Relay().Code, "port", tun.Port())

	controlDone := make(chan error, 1)
	go func() { controlDone <- ctl.Serve(os.Stdin) }()
	sig := make(chan os.Signal, 1)
	signal.Notify(sig, syscall.SIGINT, syscall.SIGTERM)
	code := 0
	select {
	case <-sig:
	case <-controlDone:
		log.Info("the control channel closed: stopping")
	case err := <-served:
		if !errors.Is(err, http.ErrServerClosed) {
			log.Error("the listener stopped", "err", err)
			code = 1
		}
	}
	sctx, scancel := context.WithTimeout(context.Background(), 5*time.Second)
	_ = srv.Shutdown(sctx)
	scancel()
	tun.Close()
	os.Exit(code)
}

func testMode(proxy *doorway.Proxy, guests *doorway.Guests, up *url.URL, tests listens, bad func(string, ...any), log *slog.Logger) int {
	var servers []*http.Server
	var addrs []string
	errs := make(chan error, len(tests))
	for _, spec := range tests {
		addr, identity, ok := strings.Cut(spec, "=")
		if !ok || addr == "" || identity == "" {
			bad("--test-listen wants ADDR=IDENTITY, got %q", spec)
		}
		ln, err := net.Listen("tcp", addr)
		if err != nil {
			bad("listen %s: %v", addr, err)
		}
		srv := doorway.NewServer(proxy, identity)
		servers = append(servers, srv)
		addrs = append(addrs, ln.Addr().String())
		go func() { errs <- srv.Serve(ln) }()
	}
	ready, _ := json.Marshal(map[string]any{
		"ready": true, "listen": addrs, "upstream": up.String(), "guestNet": guests.Network().String(),
	})
	fmt.Println(string(ready))
	sig := make(chan os.Signal, 1)
	signal.Notify(sig, syscall.SIGINT, syscall.SIGTERM)
	code := 0
	select {
	case <-sig:
	case err := <-errs:
		if !errors.Is(err, http.ErrServerClosed) {
			log.Error("listener stopped", "err", err)
			code = 1
		}
	}
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	for _, s := range servers {
		_ = s.Shutdown(ctx)
	}
	cancel()
	return code
}

// Tailcat's log can name the doorway's address (it embeds the pre-shared key) and key material; cut them.
var redactions = []*regexp.Regexp{
	regexp.MustCompile(`tc[A-Za-z0-9_-]{16,}`),
	regexp.MustCompile(`(privkey|psk|discokey|nlpriv):[0-9a-fA-F]{8,}`),
}

func redactingLogf(w io.Writer) func(string, ...any) {
	return func(format string, args ...any) {
		line := fmt.Sprintf(format, args...)
		for _, re := range redactions {
			line = re.ReplaceAllString(line, "[redacted]")
		}
		fmt.Fprintln(w, "tailcat: "+strings.TrimRight(line, "\n"))
	}
}
