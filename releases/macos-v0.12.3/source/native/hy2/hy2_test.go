package main

import (
	"bufio"
	"bytes"
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/sha256"
	"crypto/x509"
	"crypto/x509/pkix"
	"encoding/binary"
	"encoding/hex"
	"encoding/json"
	"encoding/pem"
	"io"
	"math/big"
	"net"
	"net/http"
	"strings"
	"testing"
	"time"
)

func generateTestCertPEM(t *testing.T) (string, string) {
	t.Helper()
	key, err := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	tmpl := &x509.Certificate{
		SerialNumber: big.NewInt(1),
		Subject:      pkix.Name{CommonName: "remoteflow.internal"},
		NotBefore:    time.Now().Add(-time.Hour),
		NotAfter:     time.Now().Add(24 * time.Hour),
	}
	der, err := x509.CreateCertificate(rand.Reader, tmpl, tmpl, &key.PublicKey, key)
	if err != nil {
		t.Fatal(err)
	}
	pemBytes := pem.EncodeToMemory(&pem.Block{Type: "CERTIFICATE", Bytes: der})
	sum := sha256.Sum256(der)
	return string(pemBytes), hex.EncodeToString(sum[:])
}

func TestParseAndValidateConfig(t *testing.T) {
	certPEM, fp := generateTestCertPEM(t)
	cfg := Config{
		Listen:       "127.0.0.1:10808",
		Server:       "203.0.113.10:8443",
		SNI:          "remoteflow.internal",
		Auth:         "secret-pass",
		CertPEM:      certPEM,
		CertSHA256:   fp,
		ObfsType:     "salamander",
		ObfsPassword: "obfs-password",
		UpMbps:       40,
		DownMbps:     200,
		Bypass: BypassConfig{
			IPCIDRs:        []string{"192.168.0.0/16", "10.0.0.0/8"},
			Domains:        []string{"localhost", "corp.example"},
			DomainSuffixes: []string{".internal"},
			LocalHostnames: true,
		},
	}
	raw, _ := json.Marshal(cfg)

	parsed, matcher, pinned, err := parseAndValidateConfig(raw)
	if err != nil {
		t.Fatalf("unexpected error: %v", err)
	}
	if parsed.Server != "203.0.113.10:8443" {
		t.Fatalf("unexpected server: %s", parsed.Server)
	}
	if hex.EncodeToString(pinned) != fp {
		t.Fatalf("fingerprint mismatch")
	}
	if !matcher.ShouldBypass("192.168.1.10") || !matcher.ShouldBypass("127.0.0.1") {
		t.Fatalf("private/loopback should bypass")
	}
	if !matcher.ShouldBypass("app.internal") || !matcher.ShouldBypass("corp.example") || !matcher.ShouldBypass("intranet") {
		t.Fatalf("configured domains and local hostnames should bypass")
	}
	if matcher.ShouldBypass("1.1.1.1") || matcher.ShouldBypass("example.com") {
		t.Fatalf("public addresses should not bypass")
	}

	// Mismatched fingerprint must fail.
	cfg.CertSHA256 = strings.Repeat("0", 64)
	badRaw, _ := json.Marshal(cfg)
	if _, _, _, err := parseAndValidateConfig(badRaw); err == nil {
		t.Fatalf("expected fingerprint mismatch error")
	}
}

func TestSalamanderRoundTrip(t *testing.T) {
	o := &salamanderObfuscator{psk: []byte("my-salamander-key")}
	plain := []byte("hello quic initial packet payload 1234567890")
	wire := make([]byte, len(plain)+smSaltLen+32)
	n, err := o.obfuscate(plain, wire)
	if err != nil {
		t.Fatal(err)
	}
	if n != len(plain)+smSaltLen {
		t.Fatalf("unexpected wire len: %d", n)
	}
	if bytes.Contains(wire[:n], plain) {
		t.Fatalf("payload was not obfuscated")
	}

	out := make([]byte, len(plain)+32)
	m := o.deobfuscate(wire[:n], out)
	if m != len(plain) || !bytes.Equal(out[:m], plain) {
		t.Fatalf("round-trip mismatch: got %q", string(out[:m]))
	}

	// Short packet returns 0 without panic.
	if o.deobfuscate([]byte{1, 2, 3}, out) != 0 {
		t.Fatalf("short packet should be dropped")
	}
}

type fakeHyDialer struct {
	targetAddr string
}

func (f *fakeHyDialer) TCP(_ string) (net.Conn, error) {
	return net.DialTimeout("tcp", f.targetAddr, 2*time.Second)
}

func TestMixedProxy_Socks5_And_HTTP_Connect_And_PlainHTTP(t *testing.T) {
	// 1. Start echo/HTTP backend
	echoLn, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	defer echoLn.Close()
	go func() {
		for {
			c, err := echoLn.Accept()
			if err != nil {
				return
			}
			go func(conn net.Conn) {
				defer conn.Close()
				br := bufio.NewReader(conn)
				peek, err := br.Peek(4)
				if err != nil {
					return
				}
				if string(peek) == "GET " {
					_, _ = http.ReadRequest(br)
					_, _ = io.WriteString(conn, "HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: close\r\n\r\nhello")
					return
				}
				_, _ = io.Copy(conn, br)
			}(c)
		}
	}()

	// 2. Start MixedProxy backed by fakeHyDialer -> echoLn
	proxyLn, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	defer proxyLn.Close()
	matcher, _ := newBypassMatcher(BypassConfig{})
	proxy := newMixedProxy(&fakeHyDialer{targetAddr: echoLn.Addr().String()}, matcher, io.Discard)
	go func() {
		for {
			c, err := proxyLn.Accept()
			if err != nil {
				return
			}
			go proxy.HandleConn(c)
		}
	}()

	// 3. Test SOCKS5h domain CONNECT (remote DNS -> goes through fakeHyDialer)
	t.Run("SOCKS5h", func(t *testing.T) {
		c, err := net.Dial("tcp", proxyLn.Addr().String())
		if err != nil {
			t.Fatal(err)
		}
		defer c.Close()

		_, _ = c.Write([]byte{0x05, 0x01, 0x00})
		var rep [2]byte
		if _, err := io.ReadFull(c, rep[:]); err != nil || rep != [2]byte{0x05, 0x00} {
			t.Fatalf("socks5 auth failed: %v %v", rep, err)
		}
		domain := "example.com"
		req := []byte{0x05, 0x01, 0x00, 0x03, byte(len(domain))}
		req = append(req, []byte(domain)...)
		var port [2]byte
		binary.BigEndian.PutUint16(port[:], 443)
		req = append(req, port[:]...)
		_, _ = c.Write(req)

		var connRep [10]byte
		if _, err := io.ReadFull(c, connRep[:]); err != nil || connRep[1] != 0x00 {
			t.Fatalf("socks5 connect failed: %v %v", connRep, err)
		}

		_, _ = io.WriteString(c, "ping-socks5")
		buf := make([]byte, 11)
		if _, err := io.ReadFull(c, buf); err != nil || string(buf) != "ping-socks5" {
			t.Fatalf("echo failed: %q %v", string(buf), err)
		}
	})

	// 4. Test HTTP CONNECT
	t.Run("HTTP_CONNECT", func(t *testing.T) {
		c, err := net.Dial("tcp", proxyLn.Addr().String())
		if err != nil {
			t.Fatal(err)
		}
		defer c.Close()

		_, _ = io.WriteString(c, "CONNECT example.com:443 HTTP/1.1\r\nHost: example.com:443\r\n\r\n")
		br := bufio.NewReader(c)
		line, err := br.ReadString('\n')
		if err != nil || !strings.HasPrefix(line, "HTTP/1.1 200") {
			t.Fatalf("connect failed: %q %v", line, err)
		}
		_, _ = br.ReadString('\n') // blank line
		_, _ = io.WriteString(c, "ping-http")
		buf := make([]byte, 9)
		if _, err := io.ReadFull(br, buf); err != nil || string(buf) != "ping-http" {
			t.Fatalf("echo failed: %q %v", string(buf), err)
		}
	})

	// 5. Test plain HTTP GET
	t.Run("HTTP_Plain", func(t *testing.T) {
		c, err := net.Dial("tcp", proxyLn.Addr().String())
		if err != nil {
			t.Fatal(err)
		}
		defer c.Close()

		_, _ = io.WriteString(c, "GET http://example.com/test HTTP/1.1\r\nHost: example.com\r\nProxy-Connection: keep-alive\r\n\r\n")
		resp, err := http.ReadResponse(bufio.NewReader(c), nil)
		if err != nil {
			t.Fatal(err)
		}
		body, _ := io.ReadAll(resp.Body)
		if resp.StatusCode != 200 || string(body) != "hello" {
			t.Fatalf("unexpected http response: %d %q", resp.StatusCode, string(body))
		}
	})
}
