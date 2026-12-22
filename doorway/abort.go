package doorway

import (
	"net"
	"reflect"
	"unsafe"

	"gvisor.dev/gvisor/pkg/tcpip"
	"gvisor.dev/gvisor/pkg/tcpip/adapters/gonet"
)

// abortConn resets a tunnelled connection (a TCP RST to the guest) rather than closing it gracefully. A
// graceful close queues its FIN behind whatever is still in the send buffer, which for a film is megabytes
// the revoked guest would go on receiving. gonet exposes no Abort, so this reaches its endpoint the same way
// tailcat itself does (gonetTCPConnInternals, tailcat.go); if gVisor's layout ever changes it falls back to
// Close, and the revocation still holds (the key is refused and its tunnel dropped), just less promptly.
func abortConn(c net.Conn) {
	if pc, ok := c.(*peerConn); ok {
		c = pc.Conn
	}
	tc, ok := c.(*gonet.TCPConn)
	if !ok {
		c.Close()
		return
	}
	defer func() {
		if recover() != nil {
			c.Close()
		}
	}()
	v := reflect.ValueOf(tc).Elem().FieldByName("ep")
	if !v.IsValid() {
		c.Close()
		return
	}
	ep, ok := reflect.NewAt(v.Type(), unsafe.Pointer(v.UnsafeAddr())).Elem().Interface().(tcpip.Endpoint)
	if !ok || ep == nil {
		c.Close()
		return
	}
	ep.Abort()
	c.Close()
}
