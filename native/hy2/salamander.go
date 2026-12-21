package main

import (
	"crypto/rand"
	"errors"
	"net"
	"sync"
	"time"

	hyclient "github.com/apernet/hysteria/core/v2/client"
	"golang.org/x/crypto/blake2b"
)

const (
	smPSKMinLen  = 4
	smSaltLen    = 8
	smKeyLen     = blake2b.Size256
	maxUDPPacket = 65535
)

type salamanderConnFactory struct {
	psk []byte
}

func newSalamanderConnFactory(psk []byte) (hyclient.ConnFactory, error) {
	if len(psk) < smPSKMinLen {
		return nil, errors.New("salamander psk must be at least 4 bytes")
	}
	return &salamanderConnFactory{psk: append([]byte(nil), psk...)}, nil
}

func (f *salamanderConnFactory) New(_ net.Addr) (net.PacketConn, error) {
	conn, err := net.ListenUDP("udp", nil)
	if err != nil {
		return nil, err
	}
	return newSalamanderPacketConn(conn, f.psk), nil
}

type salamanderObfuscator struct {
	psk []byte
}

func (o *salamanderObfuscator) obfuscate(in, out []byte) (int, error) {
	outLen := len(in) + smSaltLen
	if len(out) < outLen {
		return 0, ioErrShortBuffer
	}
	if _, err := rand.Read(out[:smSaltLen]); err != nil {
		return 0, err
	}
	key := o.deriveKey(out[:smSaltLen])
	for i, b := range in {
		out[i+smSaltLen] = b ^ key[i%smKeyLen]
	}
	return outLen, nil
}

func (o *salamanderObfuscator) deobfuscate(in, out []byte) int {
	outLen := len(in) - smSaltLen
	if outLen <= 0 || len(out) < outLen {
		return 0
	}
	key := o.deriveKey(in[:smSaltLen])
	for i, b := range in[smSaltLen:] {
		out[i] = b ^ key[i%smKeyLen]
	}
	return outLen
}

func (o *salamanderObfuscator) deriveKey(salt []byte) [smKeyLen]byte {
	buf := make([]byte, len(o.psk)+smSaltLen)
	copy(buf, o.psk)
	copy(buf[len(o.psk):], salt[:smSaltLen])
	return blake2b.Sum256(buf)
}

var ioErrShortBuffer = errors.New("short buffer")

type salamanderPacketConn struct {
	net.PacketConn
	obfs     *salamanderObfuscator
	readMu   sync.Mutex
	readBuf  []byte
	writeMu  sync.Mutex
	writeBuf []byte
}

func newSalamanderPacketConn(conn net.PacketConn, psk []byte) net.PacketConn {
	return &salamanderPacketConn{
		PacketConn: conn,
		obfs:       &salamanderObfuscator{psk: append([]byte(nil), psk...)},
		readBuf:    make([]byte, maxUDPPacket),
		writeBuf:   make([]byte, maxUDPPacket),
	}
}

func (c *salamanderPacketConn) ReadFrom(p []byte) (int, net.Addr, error) {
	c.readMu.Lock()
	defer c.readMu.Unlock()
	for {
		n, addr, err := c.PacketConn.ReadFrom(c.readBuf)
		if n <= 0 {
			return 0, addr, err
		}
		decoded := c.obfs.deobfuscate(c.readBuf[:n], p)
		if decoded > 0 {
			return decoded, addr, err
		}
		if err != nil {
			return 0, addr, err
		}
		// Ignore malformed or short probes without truncating c.readBuf.
	}
}

func (c *salamanderPacketConn) WriteTo(p []byte, addr net.Addr) (int, error) {
	c.writeMu.Lock()
	defer c.writeMu.Unlock()
	n, err := c.obfs.obfuscate(p, c.writeBuf)
	if err != nil {
		return 0, err
	}
	_, err = c.PacketConn.WriteTo(c.writeBuf[:n], addr)
	if err != nil {
		return 0, err
	}
	return len(p), nil
}

func (c *salamanderPacketConn) SetReadBuffer(bytes int) error {
	if u, ok := c.PacketConn.(*net.UDPConn); ok {
		return u.SetReadBuffer(bytes)
	}
	return nil
}

func (c *salamanderPacketConn) SetWriteBuffer(bytes int) error {
	if u, ok := c.PacketConn.(*net.UDPConn); ok {
		return u.SetWriteBuffer(bytes)
	}
	return nil
}

func (c *salamanderPacketConn) SetDeadline(t time.Time) error {
	return c.PacketConn.SetDeadline(t)
}
