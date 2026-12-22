// doorway-test-guest: a Linux (or any) stand-in for a guest's device, for testing kale-doorway end to end.
// Not shipped with the plugin.
//
//	doorway-test-guest genkey --out guest.key.json          # prints the PUBLIC key (nodekey:…), never the private one
//	doorway-test-guest forward --addr-file A --key-file K --listen 127.0.0.1:18800
//
// forward is a loopback port that IS the household's Jellyfin to curl or a player: each connection to it is
// a connection through the doorway, as the key in K. The doorway's address is read from a file (it is a
// bearer secret: never in argv). The client is supervised the way Kale's (kale#372 T4, scripts/tailcat/
// kale_tailcat.go on spike/372-tailcat) is: tailcat's Client announces itself once, so a doorway that
// restarts never re-admits it; a watchdog notices the doorway stopped answering and replaces the Client
// with a new one on the same key. Events go to stdout as JSON lines; nothing secret is printed.
package main

import (
	"context"
	"encoding/json"
	"errors"
	"flag"
	"fmt"
	"io"
	"net"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"time"

	"github.com/tailscale/tailcat"
	"tailscale.com/types/key"
)

func main() {
	if len(os.Args) < 2 {
		fmt.Fprintln(os.Stderr, "usage: doorway-test-guest genkey|forward …")
		os.Exit(2)
	}
	switch os.Args[1] {
	case "genkey":
		fs := flag.NewFlagSet("genkey", flag.ExitOnError)
		out := fs.String("out", "", "where to write the client key (mode 0600)")
		fs.Parse(os.Args[2:])
		if *out == "" {
			fmt.Fprintln(os.Stderr, "genkey needs --out")
			os.Exit(2)
		}
		pk := tailcat.NewPrivateKey()
		j, _ := json.MarshalIndent(pk, "", "\t")
		if err := os.MkdirAll(filepath.Dir(*out), 0o700); err != nil {
			fail(err)
		}
		if err := os.WriteFile(*out, j, 0o600); err != nil {
			fail(err)
		}
		fmt.Println(pk.Private.Public().String())
	case "forward":
		fs := flag.NewFlagSet("forward", flag.ExitOnError)
		addrFile := fs.String("addr-file", "", "file holding the doorway's tc… address")
		keyFile := fs.String("key-file", "", "the client key file (genkey's)")
		listen := fs.String("listen", "127.0.0.1:18800", "loopback address to serve")
		port := fs.Int("port", 8096, "the doorway's port")
		fs.Parse(os.Args[2:])
		forward(*addrFile, *keyFile, *listen, uint16(*port))
	default:
		fmt.Fprintln(os.Stderr, "unknown command")
		os.Exit(2)
	}
}

func fail(err error) {
	fmt.Fprintln(os.Stderr, "doorway-test-guest:", err)
	os.Exit(1)
}

var outMu sync.Mutex

func emit(v map[string]any) {
	v["t"] = time.Now().UTC().Format(time.RFC3339Nano)
	b, _ := json.Marshal(v)
	outMu.Lock()
	os.Stdout.Write(append(b, '\n'))
	outMu.Unlock()
}

func forward(addrFile, keyFile, listen string, port uint16) {
	rawAddr, err := os.ReadFile(addrFile)
	if err != nil {
		fail(err)
	}
	addr := strings.TrimSpace(string(rawAddr))
	if !strings.HasPrefix(addr, "tc") {
		fail(errors.New("the address file does not hold a tc… address"))
	}
	raw, err := os.ReadFile(keyFile)
	if err != nil {
		fail(err)
	}
	var pk tailcat.PrivateKey
	if err := json.Unmarshal(raw, &pk); err != nil || pk.Private.IsZero() {
		fail(errors.New("the key file holds no client key"))
	}
	sc := &supervised{addr: addr, key: pk.Private, port: port, conns: map[net.Conn]int{}}
	sc.cur, sc.gen = sc.make(), 1
	ln, err := net.Listen("tcp", listen)
	if err != nil {
		fail(err)
	}
	emit(map[string]any{"event": "listening", "listen": ln.Addr().String(), "key": pk.Private.Public().String()})
	go sc.watch()
	for {
		c, err := ln.Accept()
		if err != nil {
			fail(err)
		}
		go sc.serve(c)
	}
}

const (
	watchEvery   = 3 * time.Second
	pingWait     = 4 * time.Second
	failLimit    = 2
	proveWait    = 6 * time.Second
	rebuildEvery = 10 * time.Second
	dialAttempt  = 10 * time.Second
)

type supervised struct {
	addr string
	key  key.NodePrivate
	port uint16

	mu          sync.Mutex
	cur         *tailcat.Client
	gen         int
	rebuilds    int
	lastRebuild time.Time
	conns       map[net.Conn]int
}

func (s *supervised) make() *tailcat.Client {
	return &tailcat.Client{Server: tailcat.Addr(s.addr), Key: s.key, Logf: func(string, ...any) {}}
}

func (s *supervised) current() (*tailcat.Client, int) {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.cur, s.gen
}

// rebuild replaces generation from with a new Client on the same key, closing every connection it carried.
func (s *supervised) rebuild(from int, why string) bool {
	s.mu.Lock()
	if s.gen != from {
		s.mu.Unlock()
		return true
	}
	if !s.lastRebuild.IsZero() && time.Since(s.lastRebuild) < rebuildEvery {
		s.mu.Unlock()
		return false
	}
	old := s.cur
	var dead []net.Conn
	for c, g := range s.conns {
		if g == from {
			dead = append(dead, c)
			delete(s.conns, c)
		}
	}
	s.cur, s.gen = s.make(), s.gen+1
	s.rebuilds++
	s.lastRebuild = time.Now()
	n := s.rebuilds
	s.mu.Unlock()
	for _, c := range dead {
		c.Close()
	}
	go old.Close()
	emit(map[string]any{"event": "rebuilt", "why": why, "rebuilds": n})
	return true
}

func (s *supervised) dial() (net.Conn, error) {
	var lastErr error
	for attempt := 0; attempt < 2; attempt++ {
		c, gen := s.current()
		ctx, cancel := context.WithTimeout(context.Background(), dialAttempt)
		conn, err := c.DialTCPPort(ctx, s.port)
		cancel()
		if err == nil {
			s.mu.Lock()
			ok := s.gen == gen
			if ok {
				s.conns[conn] = gen
			}
			s.mu.Unlock()
			if ok {
				return conn, nil
			}
			conn.Close()
			continue
		}
		lastErr = err
		s.rebuild(gen, "a dial failed")
	}
	return nil, lastErr
}

func (s *supervised) serve(local net.Conn) {
	defer local.Close()
	remote, err := s.dial()
	if err != nil {
		emit(map[string]any{"event": "dialFailed", "error": err.Error()})
		return
	}
	defer func() {
		s.mu.Lock()
		delete(s.conns, remote)
		s.mu.Unlock()
		remote.Close()
	}()
	// Which side ended first, and when: a revocation shows as the doorway's side ending (a reset), however
	// long the local reader then takes to drain what its own socket buffer already holds.
	done := make(chan string, 2)
	var fromDoorway int64
	go func() { io.Copy(remote, local); done <- "player" }()
	go func() {
		n, err := io.Copy(local, remote)
		fromDoorway = n
		why := "eof"
		if err != nil {
			why = err.Error()
		}
		done <- "doorway:" + why
	}()
	first := <-done
	emit(map[string]any{"event": "connEnded", "endedBy": first, "bytesFromDoorway": fromDoorway})
}

func (s *supervised) watch() {
	fails := 0
	last := ""
	for range time.Tick(watchEvery) {
		c, gen := s.current()
		ctx, cancel := context.WithTimeout(context.Background(), pingWait)
		r, err := c.DiscoPing(ctx)
		cancel()
		path := "none"
		switch {
		case err != nil:
		case r.Endpoint != "":
			path = "direct"
		default:
			path = "relay"
		}
		if path != last {
			emit(map[string]any{"event": "path", "path": path, "generation": gen})
			last = path
		}
		if path != "none" {
			fails = 0
			continue
		}
		if fails++; fails < failLimit {
			continue
		}
		ctx, cancel = context.WithTimeout(context.Background(), proveWait)
		conn, derr := c.DialTCPPort(ctx, s.port)
		cancel()
		if derr == nil {
			conn.Close()
			fails = 0
			continue
		}
		if s.rebuild(gen, "the doorway stopped answering") {
			fails = 0
		}
	}
}
