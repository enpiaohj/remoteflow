package main

import (
	"bufio"
	"encoding/binary"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/netip"
	"strconv"
	"strings"
	"sync"
	"time"
)

type tcpDialer interface {
	TCP(addr string) (net.Conn, error)
}

type BypassMatcher struct {
	prefixes       []netip.Prefix
	domains        map[string]struct{}
	suffixes       []string
	localHostnames bool
}

func newBypassMatcher(cfg BypassConfig) (*BypassMatcher, error) {
	m := &BypassMatcher{
		domains:        make(map[string]struct{}, len(cfg.Domains)),
		localHostnames: cfg.LocalHostnames,
	}
	for _, raw := range cfg.IPCIDRs {
		p, err := parsePrefix(strings.TrimSpace(raw))
		if err != nil {
			return nil, fmt.Errorf("invalid bypass ip_cidr %q: %w", raw, err)
		}
		m.prefixes = append(m.prefixes, p)
	}
	for _, d := range cfg.Domains {
		d = strings.TrimSuffix(strings.ToLower(strings.TrimSpace(d)), ".")
		if d != "" {
			m.domains[d] = struct{}{}
		}
	}
	for _, s := range cfg.DomainSuffixes {
		s = strings.TrimSuffix(strings.ToLower(strings.TrimSpace(s)), ".")
		if s != "" {
			if !strings.HasPrefix(s, ".") {
				s = "." + s
			}
			m.suffixes = append(m.suffixes, s)
		}
	}
	return m, nil
}

func (m *BypassMatcher) ShouldBypass(host string) bool {
	if m == nil {
		return false
	}
	h := strings.TrimSuffix(strings.ToLower(strings.TrimSpace(host)), ".")
	h = strings.TrimPrefix(strings.TrimSuffix(h, "]"), "[")
	if h == "" {
		return false
	}

	if addr, err := netip.ParseAddr(h); err == nil {
		addr = addr.Unmap()
		if addr.IsLoopback() || addr.IsPrivate() || addr.IsLinkLocalUnicast() || addr.IsLinkLocalMulticast() {
			return true
		}
		for _, p := range m.prefixes {
			if p.Contains(addr) {
				return true
			}
		}
		return false
	}

	if h == "localhost" {
		return true
	}
	if _, ok := m.domains[h]; ok {
		return true
	}
	for _, suf := range m.suffixes {
		if strings.HasSuffix(h, suf) || h == suf[1:] {
			return true
		}
	}
	if m.localHostnames && !strings.Contains(h, ".") {
		return true
	}
	return false
}

type MixedProxy struct {
	hyDialer tcpDialer
	bypass   *BypassMatcher
	errOut   io.Writer
	errMu    sync.Mutex
	lastLog  time.Time
}

func newMixedProxy(hyDialer tcpDialer, bypass *BypassMatcher, errOut io.Writer) *MixedProxy {
	return &MixedProxy{
		hyDialer: hyDialer,
		bypass:   bypass,
		errOut:   errOut,
	}
}

func (p *MixedProxy) HandleConn(conn net.Conn) {
	defer conn.Close()
	if tc, ok := conn.(*net.TCPConn); ok {
		_ = tc.SetNoDelay(true)
	}

	br := bufio.NewReaderSize(conn, 16*1024)
	_ = conn.SetReadDeadline(time.Now().Add(15 * time.Second))
	first, err := br.Peek(1)
	if err != nil {
		return
	}
	_ = conn.SetReadDeadline(time.Time{})

	if first[0] == 0x05 {
		p.handleSocks5(conn, br)
		return
	}
	p.handleHTTP(conn, br)
}

func (p *MixedProxy) dialTarget(addr string) (net.Conn, error) {
	host, _, err := net.SplitHostPort(addr)
	if err != nil {
		return nil, err
	}
	if p.bypass.ShouldBypass(host) {
		return net.DialTimeout("tcp", addr, 10*time.Second)
	}
	remote, err := p.hyDialer.TCP(addr)
	if err != nil {
		p.logSanitizedDialError(err)
		return nil, err
	}
	return remote, nil
}

func (p *MixedProxy) logSanitizedDialError(err error) {
	if p.errOut == nil || err == nil {
		return
	}
	msg := strings.ToLower(err.Error())
	var category string
	switch {
	case strings.Contains(msg, "no recent network activity") ||
		strings.Contains(msg, "handshake timeout") ||
		strings.Contains(msg, "context deadline exceeded") ||
		strings.Contains(msg, "i/o timeout"):
		category = "ERROR quic handshake timeout"
	case strings.Contains(msg, "certificate") ||
		strings.Contains(msg, "x509") ||
		strings.Contains(msg, "tls"):
		category = "ERROR tls certificate verification failed"
	case strings.Contains(msg, "authentication") ||
		strings.Contains(msg, "bad password") ||
		strings.Contains(msg, "status 404") ||
		strings.Contains(msg, "unauthorized") ||
		strings.Contains(msg, "status code"):
		category = "ERROR authentication failed"
	case strings.Contains(msg, "connection refused"):
		category = "ERROR connection refused"
	default:
		return
	}

	p.errMu.Lock()
	defer p.errMu.Unlock()
	now := time.Now()
	if now.Sub(p.lastLog) < 500*time.Millisecond {
		return
	}
	p.lastLog = now
	fmt.Fprintln(p.errOut, category)
}

// ── SOCKS5 (RFC 1928, No-Auth, TCP CONNECT with IPv4 / Domain / IPv6) ──

func (p *MixedProxy) handleSocks5(conn net.Conn, br *bufio.Reader) {
	var hdr [2]byte
	if _, err := io.ReadFull(br, hdr[:]); err != nil || hdr[0] != 0x05 {
		return
	}
	methods := make([]byte, int(hdr[1]))
	if _, err := io.ReadFull(br, methods); err != nil {
		return
	}
	hasNoAuth := false
	for _, m := range methods {
		if m == 0x00 {
			hasNoAuth = true
			break
		}
	}
	if !hasNoAuth {
		_, _ = conn.Write([]byte{0x05, 0xFF})
		return
	}
	if _, err := conn.Write([]byte{0x05, 0x00}); err != nil {
		return
	}

	var req [4]byte
	if _, err := io.ReadFull(br, req[:]); err != nil || req[0] != 0x05 {
		return
	}
	if req[1] != 0x01 { // Only CONNECT supported
		_, _ = conn.Write([]byte{0x05, 0x07, 0x00, 0x01, 0, 0, 0, 0, 0, 0})
		return
	}

	var host string
	switch req[3] {
	case 0x01: // IPv4
		var ip [4]byte
		if _, err := io.ReadFull(br, ip[:]); err != nil {
			return
		}
		host = net.IP(ip[:]).String()
	case 0x03: // Domain (SOCKS5h remote DNS)
		l, err := br.ReadByte()
		if err != nil || l == 0 {
			return
		}
		domain := make([]byte, int(l))
		if _, err := io.ReadFull(br, domain); err != nil {
			return
		}
		host = string(domain)
	case 0x04: // IPv6
		var ip [16]byte
		if _, err := io.ReadFull(br, ip[:]); err != nil {
			return
		}
		host = net.IP(ip[:]).String()
	default:
		_, _ = conn.Write([]byte{0x05, 0x08, 0x00, 0x01, 0, 0, 0, 0, 0, 0})
		return
	}

	var portBuf [2]byte
	if _, err := io.ReadFull(br, portBuf[:]); err != nil {
		return
	}
	port := binary.BigEndian.Uint16(portBuf[:])
	target := net.JoinHostPort(host, strconv.Itoa(int(port)))

	remote, err := p.dialTarget(target)
	if err != nil {
		_, _ = conn.Write([]byte{0x05, 0x05, 0x00, 0x01, 0, 0, 0, 0, 0, 0})
		return
	}
	defer remote.Close()

	if _, err := conn.Write([]byte{0x05, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0}); err != nil {
		return
	}

	relay(&bufferedConn{Conn: conn, br: br}, remote)
}

// ── HTTP Proxy (CONNECT tunnel + plain HTTP forwarding) ──

func (p *MixedProxy) handleHTTP(conn net.Conn, br *bufio.Reader) {
	req, err := http.ReadRequest(br)
	if err != nil {
		return
	}

	if req.Method == http.MethodConnect {
		target := req.Host
		if _, _, err := net.SplitHostPort(target); err != nil {
			target = net.JoinHostPort(target, "443")
		}
		remote, err := p.dialTarget(target)
		if err != nil {
			_, _ = io.WriteString(conn, "HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\nContent-Length: 0\r\n\r\n")
			return
		}
		defer remote.Close()

		if _, err := io.WriteString(conn, "HTTP/1.1 200 Connection Established\r\n\r\n"); err != nil {
			return
		}
		relay(&bufferedConn{Conn: conn, br: br}, remote)
		return
	}

	// Plain HTTP proxy request: rewrite absolute-form URL to origin-form and forward.
	target := req.URL.Host
	if target == "" {
		target = req.Host
	}
	if target == "" {
		_, _ = io.WriteString(conn, "HTTP/1.1 400 Bad Request\r\nConnection: close\r\nContent-Length: 0\r\n\r\n")
		return
	}
	if _, _, err := net.SplitHostPort(target); err != nil {
		target = net.JoinHostPort(target, "80")
	}

	remote, err := p.dialTarget(target)
	if err != nil {
		_, _ = io.WriteString(conn, "HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\nContent-Length: 0\r\n\r\n")
		return
	}
	defer remote.Close()

	removeHopByHop(req.Header)
	req.RequestURI = ""
	req.URL.Scheme = ""
	req.URL.Host = ""
	if req.URL.Path == "" {
		req.URL.Path = "/"
	}
	req.Close = true
	req.Header.Set("Connection", "close")

	if err := req.Write(remote); err != nil {
		return
	}
	_, _ = io.Copy(conn, remote)
}

func removeHopByHop(h http.Header) {
	if c := h.Get("Connection"); c != "" {
		for _, f := range strings.Split(c, ",") {
			if f = strings.TrimSpace(f); f != "" {
				h.Del(f)
			}
		}
	}
	for _, key := range []string{
		"Proxy-Connection",
		"Proxy-Authenticate",
		"Proxy-Authorization",
		"Keep-Alive",
		"TE",
		"Trailers",
		"Transfer-Encoding",
		"Upgrade",
	} {
		h.Del(key)
	}
}

type bufferedConn struct {
	net.Conn
	br *bufio.Reader
}

func (b *bufferedConn) Read(p []byte) (int, error) {
	return b.br.Read(p)
}

func relay(a, b net.Conn) {
	var wg sync.WaitGroup
	wg.Add(2)
	cp := func(dst, src net.Conn) {
		defer wg.Done()
		buf := make([]byte, 32*1024)
		_, _ = io.CopyBuffer(dst, src, buf)
		if cw, ok := dst.(interface{ CloseWrite() error }); ok {
			_ = cw.CloseWrite()
		} else {
			_ = dst.SetReadDeadline(time.Now().Add(200 * time.Millisecond))
		}
	}
	go cp(b, a)
	go cp(a, b)
	wg.Wait()
}

var _ = errors.New
