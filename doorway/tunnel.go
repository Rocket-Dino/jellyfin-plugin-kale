package doorway

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"net"
	"os"
	"path/filepath"
	"sync"

	"github.com/tailscale/tailcat"
	"tailscale.com/tailcfg"
	"tailscale.com/types/key"
	"tailscale.com/types/logger"
	"tailscale.com/wgengine/filter"
)

// DefaultPort is the doorway's one port on its tailcat address: guests dial it, and it is Jellyfin to them.
const DefaultPort = 8096

// TunnelConfig is how the doorway's Tailcat side starts (kale#372).
type TunnelConfig struct {
	// KeyPath is the doorway's key file (tailcat's own format, the CLI's genkey output). It is made on first
	// run, mode 0600, with the relay region pinned in it, so the doorway's address never changes across
	// restarts. It holds the WireGuard private key and pre-shared key: a bearer secret.
	KeyPath string
	// RegionID pins a new key to this DERP region; 0 = the nearest, measured once when the key is made.
	RegionID int
	// DERPMapURL is an alternative DERP map ("" = tailcat's default, Tailscale's shared relays).
	DERPMapURL string
	// Region, for tests only: a DERP region to use as is (a local test relay), embedded in the address.
	Region *tailcfg.DERPRegion
	// Port is the one tailcat port the doorway serves (DefaultPort when 0).
	Port uint16
	// Logf receives tailcat's own log (nil = discarded: it can carry endpoint addresses).
	Logf logger.Logf
}

// Tunnel is the doorway's tailcat server and its one listener.
type Tunnel struct {
	s      *tailcat.Server
	adm    *Admission
	ln     *tunnelListener
	addr   tailcat.Addr
	region *tailcfg.DERPRegion
	port   uint16
}

// RelayInfo names the doorway's bootstrap relay. Not secret.
type RelayInfo struct {
	ID   int    `json:"id"`
	Code string `json:"code,omitempty"`
	Name string `json:"name,omitempty"`
}

// PeerInfo is one connected guest as the doorway sees it. Never carries the guest's own network address.
type PeerInfo struct {
	Connected bool
	Path      string // "direct", "relay", or "" when not known
}

// LoadOrCreateKey reads the doorway's key, or makes and saves one. created reports which.
func LoadOrCreateKey(ctx context.Context, cfg TunnelConfig) (pk *tailcat.PrivateKey, created bool, err error) {
	raw, err := os.ReadFile(cfg.KeyPath)
	if err == nil {
		pk = new(tailcat.PrivateKey)
		if err := json.Unmarshal(raw, pk); err != nil {
			return nil, false, fmt.Errorf("the doorway key file is damaged: %w", err)
		}
		if pk.Private.IsZero() {
			return nil, false, errors.New("the doorway key file has no private key")
		}
		_ = os.Chmod(cfg.KeyPath, 0o600)
		return pk, false, nil
	}
	if !errors.Is(err, os.ErrNotExist) {
		return nil, false, err
	}
	pk = tailcat.NewPrivateKey() // with a pre-shared key: the address alone is not enough to be a peer
	switch {
	case cfg.Region != nil:
		pk.Public.Region = []*tailcfg.DERPRegion{cfg.Region}
	case cfg.RegionID != 0:
		pk.Public.RegionID = tailcfg.DERPRegionID(cfg.RegionID)
	default:
		opts := []any{tailcat.ExpandForServer}
		if cfg.DERPMapURL != "" {
			opts = append(opts, tailcat.DERPMapURL(cfg.DERPMapURL))
		}
		dm, err := tailcat.FetchDERPMap(ctx, opts...)
		if err != nil {
			return nil, false, fmt.Errorf("%w: %v", ErrRelayUnreachable, err)
		}
		id, err := tailcat.PickBestRegion(ctx, dm)
		if err != nil || id == 0 {
			return nil, false, fmt.Errorf("%w: no relay region answered", ErrRelayUnreachable)
		}
		pk.Public.RegionID = id
	}
	j, err := json.MarshalIndent(pk, "", "\t")
	if err != nil {
		return nil, false, err
	}
	if err := writeFile0600(cfg.KeyPath, j); err != nil {
		return nil, false, err
	}
	return pk, true, nil
}

// ErrRelayUnreachable: no DERP map or relay answered, so the doorway cannot be reached by anyone.
var ErrRelayUnreachable = errors.New("relay unreachable")

func writeFile0600(path string, data []byte) error {
	if err := os.MkdirAll(filepath.Dir(path), 0o700); err != nil {
		return err
	}
	tmp, err := os.CreateTemp(filepath.Dir(path), ".key-*.json")
	if err != nil {
		return err
	}
	defer os.Remove(tmp.Name())
	if err := tmp.Chmod(0o600); err != nil {
		tmp.Close()
		return err
	}
	if _, err := tmp.Write(data); err != nil {
		tmp.Close()
		return err
	}
	if err := tmp.Close(); err != nil {
		return err
	}
	return os.Rename(tmp.Name(), path)
}

// StartTunnel brings up the doorway's tailcat server with adm as its allow list, listening on one port.
func StartTunnel(ctx context.Context, cfg TunnelConfig, adm *Admission) (*Tunnel, error) {
	pk, _, err := LoadOrCreateKey(ctx, cfg)
	if err != nil {
		return nil, err
	}
	port := cfg.Port
	if port == 0 {
		port = DefaultPort
	}
	ci := pk.Public
	psk := ci.PresharedKey
	embed := len(ci.Region) > 0 // a key made with a region given as is carries it in its address
	var reg *tailcfg.DERPRegion
	if cfg.Region != nil {
		reg, embed = cfg.Region, true
	} else {
		opts := []any{tailcat.ExpandForServer}
		if cfg.DERPMapURL != "" {
			opts = append(opts, tailcat.DERPMapURL(cfg.DERPMapURL))
		}
		if err := ci.Expand(ctx, opts...); err != nil {
			return nil, fmt.Errorf("%w: %v", ErrRelayUnreachable, err)
		}
		if len(ci.Region) == 0 {
			return nil, fmt.Errorf("%w: the key's relay region is not in the DERP map", ErrRelayUnreachable)
		}
		reg = ci.Region[0]
	}
	addrInfo := tailcat.ConnInfo{
		ServerPublic:      tailcat.NodePublic{NodePublic: pk.Private.Public()},
		ServerDiscoPublic: tailcat.DiscoPublicForNode(pk.Private),
		PresharedKey:      psk,
	}
	if embed {
		addrInfo.Region = []*tailcfg.DERPRegion{reg}
	} else {
		addrInfo.RegionID = reg.RegionID
	}
	logf := cfg.Logf
	if logf == nil {
		logf = logger.Discard
	}
	s := &tailcat.Server{
		Key:          pk.Private,
		PresharedKey: psk,
		Region:       reg,
		Logf:         logf,
		AllowClient:  adm.Contains,
		// Only the listener's port: nothing else on the doorway's address answers, not even with a RST.
		ServedTCPPorts: []filter.PortRange{{First: port, Last: port}},
		ServedUDPPorts: []filter.PortRange{},
	}
	inner, err := s.Listen(ctx, "tcp", fmt.Sprintf(":%d", port))
	if err != nil {
		s.Close()
		return nil, fmt.Errorf("%w: %v", ErrRelayUnreachable, err)
	}
	return &Tunnel{
		s:      s,
		adm:    adm,
		ln:     &tunnelListener{Listener: inner, s: s, adm: adm},
		addr:   addrInfo.Addr(),
		region: reg,
		port:   port,
	}, nil
}

// Listener yields only connections from admitted keys, each carrying its key as its PeerIdentity.
func (t *Tunnel) Listener() net.Listener { return t.ln }

// Address is the doorway's tc… address: a BEARER SECRET (it embeds the pre-shared key). Only the control
// channel's "address" answer ever carries it.
func (t *Tunnel) Address() string { return string(t.addr) }

// Relay names the bootstrap relay.
func (t *Tunnel) Relay() RelayInfo {
	return RelayInfo{ID: int(t.region.RegionID), Code: t.region.RegionCode, Name: t.region.RegionName}
}

// Port is the tailcat port guests dial.
func (t *Tunnel) Port() uint16 { return t.port }

// DisconnectClient drops k's tunnel at the server. Call Admission.Remove first.
func (t *Tunnel) DisconnectClient(k key.NodePublic) bool { return t.s.DisconnectClient(k) }

// Peers is every client the tailcat server has as a peer now.
func (t *Tunnel) Peers() map[key.NodePublic]PeerInfo {
	st := t.s.Status()
	out := map[key.NodePublic]PeerInfo{}
	if st == nil {
		return out
	}
	for k, p := range st.Peer {
		info := PeerInfo{Connected: true}
		switch {
		case p.CurAddr != "":
			info.Path = "direct"
		case p.Relay != "" && p.Active:
			info.Path = "relay"
		}
		out[k] = info
	}
	return out
}

// Close stops the server and its listener.
func (t *Tunnel) Close() error {
	t.ln.Close()
	return t.s.Close()
}

type tunnelListener struct {
	net.Listener
	s   *tailcat.Server
	adm *Admission
}

func (l *tunnelListener) Accept() (net.Conn, error) {
	for {
		c, err := l.Listener.Accept()
		if err != nil {
			return nil, err
		}
		k, ok := l.s.PeerKey(c.RemoteAddr())
		if !ok || !l.adm.Track(k, c) {
			c.Close() // not a known peer, or revoked between its handshake and this connection
			continue
		}
		return &peerConn{Conn: c, k: k, adm: l.adm}, nil
	}
}

// peerConn is a tunnelled connection that knows which key is on the other end (tailcat's PeerKey: fixed by
// WireGuard's cryptokey routing, never by anything the guest sends).
type peerConn struct {
	net.Conn
	k    key.NodePublic
	adm  *Admission
	once sync.Once
}

func (c *peerConn) PeerIdentity() string { return c.k.String() }

func (c *peerConn) Close() error {
	c.once.Do(func() { c.adm.Untrack(c.k, c.Conn) })
	return c.Conn.Close()
}
