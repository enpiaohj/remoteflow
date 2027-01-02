package main

import (
	"bytes"
	"context"
	"crypto/sha256"
	"crypto/x509"
	"encoding/hex"
	"encoding/json"
	"encoding/pem"
	"errors"
	"fmt"
	"io"
	"net"
	"net/netip"
	"os"
	"os/signal"
	"strings"
	"syscall"
	"time"

	hyclient "github.com/apernet/hysteria/core/v2/client"
)

const maxConfigBytes = 1 << 20 // 1 MiB

type Config struct {
	Listen       string       `json:"listen"`
	Server       string       `json:"server"`
	SNI          string       `json:"sni"`
	Auth         string       `json:"auth"`
	CertPEM      string       `json:"cert_pem,omitempty"`
	CertSHA256   string       `json:"cert_sha256,omitempty"`
	ObfsType     string       `json:"obfs_type,omitempty"`
	ObfsPassword string       `json:"obfs_password,omitempty"`
	UpMbps       int          `json:"up_mbps,omitempty"`
	DownMbps     int          `json:"down_mbps,omitempty"`
	Bypass       BypassConfig `json:"bypass,omitempty"`
}

type BypassConfig struct {
	IPCIDRs        []string `json:"ip_cidrs,omitempty"`
	Domains        []string `json:"domains,omitempty"`
	DomainSuffixes []string `json:"domain_suffixes,omitempty"`
	LocalHostnames bool     `json:"local_hostnames,omitempty"`
}

func main() {
	if err := runCLI(os.Args[1:], os.Stdin, os.Stdout, os.Stderr); err != nil {
		fmt.Fprintf(os.Stderr, "ERROR %s\n", sanitizeTopLevelError(err))
		os.Exit(1)
	}
}

func runCLI(args []string, stdin io.Reader, stdout, stderr io.Writer) error {
	if len(args) == 0 {
		return errors.New("invalid config: missing subcommand (expected run or check)")
	}
	cmd := args[0]
	if cmd != "run" && cmd != "check" {
		return fmt.Errorf("invalid config: unknown subcommand %q", cmd)
	}

	configSrc := ""
	for i := 1; i < len(args); i++ {
		switch args[i] {
		case "-c", "--config":
			if i+1 >= len(args) {
				return errors.New("invalid config: missing argument for -c")
			}
			configSrc = args[i+1]
			i++
		case "--disable-color":
			// accepted for compatibility
		default:
			return fmt.Errorf("invalid config: unknown flag %q", args[i])
		}
	}

	var raw []byte
	var err error
	if configSrc == "" || configSrc == "stdin" || configSrc == "-" {
		raw, err = io.ReadAll(io.LimitReader(stdin, maxConfigBytes+1))
	} else {
		raw, err = os.ReadFile(configSrc)
	}
	if err != nil {
		return fmt.Errorf("invalid config: read failed: %w", err)
	}
	if len(raw) > maxConfigBytes {
		return errors.New("invalid config: exceeds 1 MiB limit")
	}

	cfg, matcher, pinnedHash, err := parseAndValidateConfig(raw)
	if err != nil {
		return fmt.Errorf("invalid config: %w", err)
	}

	if cmd == "check" {
		return nil
	}

	return serve(cfg, matcher, pinnedHash, stdout, stderr)
}

func parseAndValidateConfig(raw []byte) (*Config, *BypassMatcher, []byte, error) {
	dec := json.NewDecoder(bytes.NewReader(raw))
	dec.DisallowUnknownFields()
	var cfg Config
	if err := dec.Decode(&cfg); err != nil {
		return nil, nil, nil, fmt.Errorf("decode json: %w", err)
	}

	if _, _, err := net.SplitHostPort(cfg.Listen); err != nil {
		return nil, nil, nil, fmt.Errorf("invalid listen address: %w", err)
	}
	serverHost, serverPort, err := net.SplitHostPort(cfg.Server)
	if err != nil || strings.TrimSpace(serverHost) == "" || strings.TrimSpace(serverPort) == "" {
		return nil, nil, nil, errors.New("invalid server host:port")
	}
	if strings.TrimSpace(cfg.Auth) == "" {
		return nil, nil, nil, errors.New("auth is required")
	}
	if cfg.UpMbps < 0 || cfg.DownMbps < 0 {
		return nil, nil, nil, errors.New("bandwidth must be non-negative")
	}

	if cfg.ObfsType != "" {
		if !strings.EqualFold(cfg.ObfsType, "salamander") {
			return nil, nil, nil, fmt.Errorf("unsupported obfs_type %q", cfg.ObfsType)
		}
		if len(cfg.ObfsPassword) < smPSKMinLen {
			return nil, nil, nil, errors.New("salamander password too short")
		}
	}

	var pinnedHash []byte
	if strings.TrimSpace(cfg.CertPEM) != "" {
		block, _ := pem.Decode([]byte(cfg.CertPEM))
		if block == nil || block.Type != "CERTIFICATE" {
			return nil, nil, nil, errors.New("invalid cert_pem")
		}
		cert, err := x509.ParseCertificate(block.Bytes)
		if err != nil {
			return nil, nil, nil, fmt.Errorf("parse cert_pem: %w", err)
		}
		sum := sha256.Sum256(cert.Raw)
		pinnedHash = sum[:]
	}

	if fp := normalizeFingerprint(cfg.CertSHA256); fp != "" {
		decoded, err := hex.DecodeString(fp)
		if err != nil || len(decoded) != sha256.Size {
			return nil, nil, nil, errors.New("invalid cert_sha256")
		}
		if len(pinnedHash) > 0 && !bytes.Equal(pinnedHash, decoded) {
			return nil, nil, nil, errors.New("cert_pem and cert_sha256 mismatch")
		}
		pinnedHash = decoded
	}

	matcher, err := newBypassMatcher(cfg.Bypass)
	if err != nil {
		return nil, nil, nil, err
	}

	return &cfg, matcher, pinnedHash, nil
}

func normalizeFingerprint(s string) string {
	s = strings.TrimSpace(s)
	s = strings.ReplaceAll(s, ":", "")
	s = strings.ReplaceAll(s, " ", "")
	return strings.ToLower(s)
}

func buildHy2ClientConfig(cfg *Config, pinnedHash []byte) (*hyclient.Config, error) {
	udpAddr, err := net.ResolveUDPAddr("udp", cfg.Server)
	if err != nil {
		return nil, err
	}

	sni := strings.TrimSpace(cfg.SNI)
	if sni == "" {
		host, _, _ := net.SplitHostPort(cfg.Server)
		sni = host
	}

	tlsCfg := hyclient.TLSConfig{
		ServerName: sni,
	}
	if len(pinnedHash) > 0 {
		expected := append([]byte(nil), pinnedHash...)
		// Pinning exact leaf certificate DER SHA-256 while still parsing the X.509 cert.
		tlsCfg.InsecureSkipVerify = true
		tlsCfg.VerifyPeerCertificate = func(rawCerts [][]byte, _ [][]*x509.Certificate) error {
			if len(rawCerts) == 0 {
				return errors.New("tls certificate missing")
			}
			if _, err := x509.ParseCertificate(rawCerts[0]); err != nil {
				return fmt.Errorf("tls certificate parse failed: %w", err)
			}
			sum := sha256.Sum256(rawCerts[0])
			if !bytes.Equal(sum[:], expected) {
				return errors.New("tls certificate fingerprint mismatch")
			}
			return nil
		}
	}

	clientCfg := &hyclient.Config{
		ServerAddr: udpAddr,
		Auth:       cfg.Auth,
		TLSConfig:  tlsCfg,
		FastOpen:   true,
	}

	if cfg.UpMbps > 0 && cfg.DownMbps > 0 {
		clientCfg.CongestionConfig = hyclient.CongestionConfig{Type: "brutal"}
		clientCfg.BandwidthConfig = hyclient.BandwidthConfig{
			MaxTx: uint64(cfg.UpMbps) * 125_000,
			MaxRx: uint64(cfg.DownMbps) * 125_000,
		}
	} else {
		clientCfg.CongestionConfig = hyclient.CongestionConfig{Type: "bbr"}
	}

	if strings.EqualFold(cfg.ObfsType, "salamander") {
		factory, err := newSalamanderConnFactory([]byte(cfg.ObfsPassword))
		if err != nil {
			return nil, err
		}
		clientCfg.ConnFactory = factory
	}

	return clientCfg, nil
}

func serve(cfg *Config, matcher *BypassMatcher, pinnedHash []byte, stdout, stderr io.Writer) error {
	hyClient, err := hyclient.NewReconnectableClient(
		func() (*hyclient.Config, error) {
			return buildHy2ClientConfig(cfg, pinnedHash)
		},
		nil,
		true, // lazy connect so local listener comes up immediately
	)
	if err != nil {
		return err
	}
	defer hyClient.Close()

	listener, err := net.Listen("tcp", cfg.Listen)
	if err != nil {
		return fmt.Errorf("listen failed: %w", err)
	}
	defer listener.Close()

	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()

	go func() {
		<-ctx.Done()
		_ = listener.Close()
	}()

	proxy := newMixedProxy(hyClient, matcher, stderr)
	fmt.Fprintln(stdout, "INFO remoteflow-hy2 started")

	for {
		conn, err := listener.Accept()
		if err != nil {
			if ctx.Err() != nil {
				return nil
			}
			var ne net.Error
			if errors.As(err, &ne) && ne.Temporary() {
				time.Sleep(20 * time.Millisecond)
				continue
			}
			return nil
		}
		go proxy.HandleConn(conn)
	}
}

func sanitizeTopLevelError(err error) string {
	msg := strings.ToLower(err.Error())
	switch {
	case strings.Contains(msg, "address already in use") || strings.Contains(msg, "only one usage of each socket address"):
		return "address already in use"
	case strings.Contains(msg, "invalid config") || strings.Contains(msg, "decode"):
		return "invalid config"
	case strings.Contains(msg, "certificate") || strings.Contains(msg, "x509") || strings.Contains(msg, "tls"):
		return "tls certificate error"
	case strings.Contains(msg, "timeout") || strings.Contains(msg, "deadline"):
		return "quic handshake timeout"
	case strings.Contains(msg, "auth") || strings.Contains(msg, "404") || strings.Contains(msg, "unauthorized"):
		return "authentication failed"
	case strings.Contains(msg, "refused"):
		return "connection refused"
	default:
		return "engine error"
	}
}

func parsePrefix(s string) (netip.Prefix, error) {
	if strings.Contains(s, "/") {
		return netip.ParsePrefix(s)
	}
	addr, err := netip.ParseAddr(s)
	if err != nil {
		return netip.Prefix{}, err
	}
	return netip.PrefixFrom(addr, addr.BitLen()), nil
}
