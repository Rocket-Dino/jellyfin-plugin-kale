package doorway

import (
	"bufio"
	"encoding/json"
	"io"
	"log/slog"
	"sort"
	"sync"
	"time"

	"tailscale.com/types/key"
)

// The control channel: the plugin drives the doorway over its stdin and reads its stdout, one JSON object per
// line each way, so the doorway opens no control port at all. Requests carry an id and get exactly one answer
// with the same id; events carry "event" and no id. stdout carries nothing else (logs go to stderr). When
// stdin closes, the plugin is gone, and the doorway stops.
//
//	→ {"id":1,"op":"sync","keys":{"nodekey:…":"guest","nodekey:…":"enrol"}}   the whole allow list
//	← {"id":1,"ok":true,"added":2,"removed":0}
//	→ {"id":2,"op":"allow","key":"nodekey:…","role":"guest"}
//	← {"id":2,"ok":true,"address":"203.0.113.41"}
//	→ {"id":3,"op":"revoke","key":"nodekey:…"}
//	← {"id":3,"ok":true,"role":"guest","connected":true}
//	→ {"id":4,"op":"status"}
//	← {"id":4,"ok":true,"relay":{…},"port":8096,"peers":[{"key":"nodekey:…","role":"guest","address":"203.0.113.41","connected":true,"path":"direct","conns":1}]}
//	→ {"id":5,"op":"address"}
//	← {"id":5,"ok":true,"address":"tc…"}          a bearer secret: the plugin never logs it
//
// Errors: {"id":n,"ok":false,"error":"<code>"} with badRequest, badKey, badRole, unknownOp.

// Request is one line from the plugin.
type Request struct {
	ID   int64             `json:"id"`
	Op   string            `json:"op"`
	Key  string            `json:"key,omitempty"`
	Role string            `json:"role,omitempty"`
	Keys map[string]string `json:"keys,omitempty"`
}

// PeerReport is one admitted key in a status answer. The guest's own network address is never in it.
type PeerReport struct {
	Key       string `json:"key"`
	Role      string `json:"role"`
	Address   string `json:"address,omitempty"`
	Connected bool   `json:"connected"`
	Path      string `json:"path,omitempty"`
	Conns     int    `json:"conns"`
}

// TunnelOps is what the controller needs from the tailcat side (Tunnel; a fake in tests).
type TunnelOps interface {
	DisconnectClient(k key.NodePublic) bool
	Peers() map[key.NodePublic]PeerInfo
	Address() string
	Relay() RelayInfo
	Port() uint16
}

// Controller answers the plugin's requests.
type Controller struct {
	adm    *Admission
	guests *Guests
	tun    TunnelOps
	log    *slog.Logger

	// EnrolGrace is how long a retired enrolment key's open connection is left up after it is removed, so the
	// Redeem answer it is waiting for (which is what retired it) still reaches the guest. It can make no new
	// request meanwhile: the proxy refuses a removed key at once.
	EnrolGrace time.Duration

	// ResetFlush is how long a revocation waits, after resetting the key's connections, before dropping its
	// tunnel: long enough for the resets to leave.
	ResetFlush time.Duration

	outMu sync.Mutex
	out   io.Writer
}

func NewController(adm *Admission, guests *Guests, tun TunnelOps, out io.Writer, log *slog.Logger) *Controller {
	if log == nil {
		log = slog.Default()
	}
	return &Controller{adm: adm, guests: guests, tun: tun, out: out, log: log, EnrolGrace: 3 * time.Second, ResetFlush: 200 * time.Millisecond}
}

// Emit writes one line to the plugin.
func (c *Controller) Emit(v any) {
	b, err := json.Marshal(v)
	if err != nil {
		return
	}
	c.outMu.Lock()
	defer c.outMu.Unlock()
	c.out.Write(append(b, '\n'))
}

// Serve reads requests until in closes (the plugin went away), answering each.
func (c *Controller) Serve(in io.Reader) error {
	sc := bufio.NewScanner(in)
	sc.Buffer(make([]byte, 64<<10), 4<<20) // a sync of every key fits easily
	for sc.Scan() {
		var req Request
		if err := json.Unmarshal(sc.Bytes(), &req); err != nil {
			c.Emit(map[string]any{"id": 0, "ok": false, "error": "badRequest"})
			continue
		}
		c.Emit(c.Handle(req))
	}
	return sc.Err()
}

func fail(id int64, code string) map[string]any {
	return map[string]any{"id": id, "ok": false, "error": code}
}

// Handle answers one request.
func (c *Controller) Handle(req Request) map[string]any {
	switch req.Op {
	case "ping":
		return map[string]any{"id": req.ID, "ok": true}
	case "allow":
		k, ok := parseKey(req.Key)
		if !ok {
			return fail(req.ID, "badKey")
		}
		role := ParseRole(req.Role)
		if role == RoleNone {
			return fail(req.ID, "badRole")
		}
		addr := c.allow(k, role)
		return map[string]any{"id": req.ID, "ok": true, "address": addr}
	case "revoke":
		k, ok := parseKey(req.Key)
		if !ok {
			return fail(req.ID, "badKey")
		}
		was, connected := c.Revoke(k)
		return map[string]any{"id": req.ID, "ok": true, "role": was.String(), "connected": connected}
	case "sync":
		want := map[key.NodePublic]Role{}
		for ks, rs := range req.Keys {
			k, ok := parseKey(ks)
			if !ok {
				return fail(req.ID, "badKey")
			}
			r := ParseRole(rs)
			if r == RoleNone {
				return fail(req.ID, "badRole")
			}
			want[k] = r
		}
		added, removed := c.sync(want)
		return map[string]any{"id": req.ID, "ok": true, "added": added, "removed": removed}
	case "status":
		return map[string]any{"id": req.ID, "ok": true, "relay": c.tun.Relay(), "port": c.tun.Port(), "peers": c.Peers()}
	case "address":
		return map[string]any{"id": req.ID, "ok": true, "address": c.tun.Address()}
	default:
		return fail(req.ID, "unknownOp")
	}
}

func parseKey(s string) (key.NodePublic, bool) {
	var k key.NodePublic
	if err := k.UnmarshalText([]byte(s)); err != nil || k.IsZero() {
		return key.NodePublic{}, false
	}
	return k, true
}

func (c *Controller) allow(k key.NodePublic, role Role) string {
	before := c.adm.Set(k, role)
	if before != RoleNone && before != role {
		// A key never changes role in Kale's flow (an enrolment key and a device key are different keys); if
		// one does, its open connections were made under the old role, so they go.
		c.tun.DisconnectClient(k)
		for _, conn := range c.adm.TakeConns(k) {
			conn.Close()
		}
	}
	a, err := c.guests.AddressFor(k.String())
	if err != nil {
		c.log.Warn("no address for an admitted key", "guest", Fingerprint(k.String()), "err", err)
		return ""
	}
	if before == RoleNone {
		c.log.Info("admitted", "guest", Fingerprint(k.String()), "role", role.String(), "address", a.String())
	}
	return a.String()
}

// Revoke cuts k off. The ORDER is the guard (tailcat's DisconnectClient doc): first stop admitting it, so
// neither a reconnect nor its next request gets in, THEN reset its connections and drop its tunnel. The
// other way round, a client that re-announces between the two steps is admitted again. A retired enrolment
// key keeps its open connection for EnrolGrace (it can make no new request) so the Redeem answer reaches it.
func (c *Controller) Revoke(k key.NodePublic) (was Role, connected bool) {
	was = c.adm.Remove(k)
	finish := func() bool {
		if c.adm.Role(k) != RoleNone {
			return false // admitted again meanwhile
		}
		// Reset its open connections while its tunnel still carries the resets, so a stream stops at once
		// instead of stalling until the guest's own timeout (DisconnectClient alone resets nothing).
		if conns := c.adm.TakeConns(k); len(conns) > 0 {
			for _, conn := range conns {
				abortConn(conn)
			}
			time.Sleep(c.ResetFlush)
		}
		if c.adm.Role(k) != RoleNone {
			return false
		}
		connected := c.tun.DisconnectClient(k)
		c.guests.Release(k.String())
		return connected
	}
	if was == RoleEnrol && c.EnrolGrace > 0 {
		time.AfterFunc(c.EnrolGrace, func() { finish() })
		connected = c.tun.Peers()[k].Connected
	} else {
		connected = finish()
	}
	if was != RoleNone {
		c.log.Info("revoked", "guest", Fingerprint(k.String()), "role", was.String(), "wasConnected", connected)
	}
	return was, connected
}

func (c *Controller) sync(want map[key.NodePublic]Role) (added, removed int) {
	for k, had := range c.adm.Snapshot() {
		if r, keep := want[k]; !keep || r != had {
			if !keep {
				c.Revoke(k)
				removed++
			}
		}
	}
	for k, r := range want {
		if c.adm.Role(k) != r {
			added++
		}
		c.allow(k, r)
	}
	return added, removed
}

// Peers is every admitted key with its address and whether it is connected, sorted by key.
func (c *Controller) Peers() []PeerReport {
	live := c.tun.Peers()
	var out []PeerReport
	for k, r := range c.adm.Snapshot() {
		id := k.String()
		rep := PeerReport{Key: id, Role: r.String(), Conns: c.adm.OpenConns(k)}
		if a, ok := c.guests.Lookup(id); ok {
			rep.Address = a.String()
		}
		if p, ok := live[k]; ok {
			rep.Connected, rep.Path = p.Connected, p.Path
		}
		out = append(out, rep)
	}
	sort.Slice(out, func(i, j int) bool { return out[i].Key < out[j].Key })
	return out
}
