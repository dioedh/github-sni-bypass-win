// ghrp —— 本地 TLS 反向代理（Windows 版，按 4.3.6 行为重建）
// 受管域在 hosts 里指向 127.0.0.1，本进程用自签叶子证书完成握手，
// 再以直连（或经本地 SOCKS5/ciadpi）的方式向上游真实 IP 发起独立 TLS 连接。
package main

import (
	"bytes"
	"context"
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/tls"
	"crypto/x509"
	"crypto/x509/pkix"
	"encoding/pem"
	"errors"
	"flag"
	"fmt"
	"io"
	"log"
	"math/big"
	"net"
	"net/http"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"sync"
	"time"
)

// rotLog 是带尺寸上限的日志写入器：超过上限就把当前文件改名为 .1 后重开，
// 避免 ghrp.log 无限增长（实测曾到 98MB）。
type rotLog struct {
	mu   sync.Mutex
	path string
	max  int64
	f    *os.File
	size int64
}

func newRotLog(path string, max int64) *rotLog {
	r := &rotLog{path: path, max: max}
	r.open()
	return r
}

func (r *rotLog) open() {
	f, err := os.OpenFile(r.path, os.O_CREATE|os.O_WRONLY|os.O_APPEND, 0o644)
	if err != nil {
		return
	}
	if st, err := f.Stat(); err == nil {
		r.size = st.Size()
	}
	r.f = f
}

func (r *rotLog) rotateLocked() {
	if r.f != nil {
		r.f.Close()
		r.f = nil
	}
	_ = os.Remove(r.path + ".1")
	if err := os.Rename(r.path, r.path+".1"); err != nil {
		// 改名失败（被杀软/索引占用）时继续写原文件，至少不丢日志
		r.open()
		return
	}
	r.size = 0
	r.open()
}

func (r *rotLog) Write(p []byte) (int, error) {
	r.mu.Lock()
	defer r.mu.Unlock()
	if r.f == nil {
		r.open()
		if r.f == nil {
			return 0, os.ErrClosed
		}
	}
	if r.size > 0 && r.size+int64(len(p)) > r.max {
		r.rotateLocked()
	}
	n, err := r.f.Write(p)
	r.size += int64(n)
	return n, err
}

type proxy struct {
	allowed  []string
	seed     []string
	direct   []string
	cliHint  map[string][]string
	roots    *x509.CertPool
	upALPN   []string
	certMu   sync.Mutex
	certs    map[string]*tls.Certificate
	caCert   *x509.Certificate
	caKey    *ecdsa.PrivateKey
	resMu    sync.Mutex
	resCache map[string]resEntry
	prefMu   sync.Mutex
	pref     map[string]string
	failMu   sync.Mutex
	fail     map[string]time.Time
	up       *http.Transport
}

type resEntry struct {
	ips []string
	exp time.Time
}

var (
	certDir  string
	caFile   string
	keyFile  string
	frontMap = map[string]string{}
	socksAdr string
	upALPN   = []string{"h2", "http/1.1"}
	leafKey  *ecdsa.PrivateKey
)

const (
	dialPerIP = 3 * time.Second
	maxTry    = 3
	resTTL    = 10 * time.Minute
	ipFailTTL = 60 * time.Second
)

// hosts 把受管域全部指向 127.0.0.1，系统解析拿不到真实地址；这里是各域的固定兜底。
var builtinIPs = map[string][]string{
	"raw.githubusercontent.com":     {"185.199.108.133", "185.199.109.133", "185.199.110.133", "185.199.111.133"},
	"avatars.githubusercontent.com": {"185.199.108.133", "185.199.109.133", "185.199.110.133", "185.199.111.133"},
	"api.github.com":                {"20.205.243.168", "140.82.112.6", "140.82.113.6"},
	"github.com":                    {"20.200.245.247", "20.205.243.166", "140.82.114.3", "140.82.112.3", "140.82.113.3"},
	"github.githubassets.com":       {"185.199.108.215", "185.199.109.215", "185.199.110.215", "185.199.111.215"},
}

func main() {
	addr := flag.String("addr", "127.0.0.1:8766", "监听地址（只允许本机回环）")
	allow := flag.String("allow", "github.com,githubusercontent.com,githubassets.com,github.dev,ghcr.io", "允许代理的域名后缀，逗号分隔")
	caDir := flag.String("ca", "/data/adb/ghsni/ca", "CA 与缓存目录")
	logFile := flag.String("log", "", "日志文件（留空输出到 stderr）")
	hint := flag.String("hint", "", "启动时由模块带进来的「域名 IP」结果，分号分隔")
	seed := flag.String("seed", "", "github.com 系的最后兜底上游 IP，空格或逗号分隔")
	initOnly := flag.Bool("init", false, "只生成/读取 CA 并打印落位信息，不启动服务")
	probeHost := flag.String("probe", "", "自检：直连该域名并打印对端证书与校验结果后退出")
	showRoots := flag.Bool("roots", false, "自检：打印可用根证书数量后退出")
	alpn := flag.String("alpn", "h2,http/1.1", "出站 ALPN，逗号分隔")
	_ = flag.Int("uid", 0, "兼容参数；Windows 无 uid 概念，忽略")
	pass := flag.Bool("pass", true, "未知 SNI 直通：不在许可后缀的域名原样转发")
	ffront := flag.String("front", "", "SNI 前置：域名=替身SNI，逗号分隔")
	fsocks := flag.String("socks", "", "出站走本地 SOCKS5（如 ciadpi 127.0.0.1:1081）")
	fdirect := flag.String("direct", "", "直连域名（后缀匹配）：这些域先直连，失败再走 SOCKS")
	flag.Parse()

	certDir = *caDir
	caFile = filepath.Join(certDir, "ca.crt")
	keyFile = filepath.Join(certDir, "ca.key")
	upALPN = splitList(*alpn)
	frontMap = parseFront(*ffront)
	socksAdr = strings.TrimSpace(*fsocks)

	if *logFile != "" {
		if err := os.MkdirAll(filepath.Dir(*logFile), 0o755); err == nil {
			log.SetOutput(newRotLog(*logFile, 8<<20))
		}
	}
	log.SetFlags(log.LstdFlags)

	p := &proxy{allowed: splitList(*allow), seed: splitList(*seed), direct: splitList(*fdirect), cliHint: parseHint(*hint),
		certs: map[string]*tls.Certificate{}, resCache: map[string]resEntry{}, pref: map[string]string{}, fail: map[string]time.Time{}}
	if err := p.loadCA(); err != nil {
		fatal("CA 初始化失败: %v", err)
	}
	if *initOnly {
		fmt.Printf("CA=%s\nKEY=%s\nSUBJECT=%s\nNOTAFTER=%s\n", caFile, keyFile, p.caCert.Subject.CommonName, p.caCert.NotAfter.Format("2006-01-02"))
		return
	}
	if *showRoots {
		pool, _ := x509.SystemCertPool()
		n := 0
		if pool != nil {
			n = len(pool.Subjects())
		}
		fmt.Printf("ROOTS=%d\n", n)
		return
	}
	if *probeHost != "" {
		ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
		defer cancel()
		c, ip, err := p.dialUpstream(ctx, *probeHost)
		if err != nil {
			fmt.Printf("PROBE=FAIL %s %v\n", *probeHost, err)
			os.Exit(1)
		}
		cs := c.(*tls.Conn).ConnectionState()
		fmt.Printf("PROBE=OK %s ip=%s tls=%d\n", *probeHost, ip, cs.Version)
		c.Close()
		return
	}
	if *hint != "" {
		log.Printf("hint 载入 %d 个域名", len(p.cliHint))
	}
	p.roots, _ = x509.SystemCertPool()
	if p.roots == nil {
		p.roots = x509.NewCertPool()
	}
	p.up = p.newUpstreamTransport()
	ln, err := net.Listen("tcp", *addr)
	if err != nil {
		fatal("监听失败: %v", err)
	}
	ch := make(chan net.Conn, 64)
	go p.acceptLoop(ln, ch, *pass)
	srv := &http.Server{Handler: p, ReadHeaderTimeout: 10 * time.Second}
	log.Printf("ghrp 启动：监听 %s，允许后缀 %v，CA 到期 %s", *addr, p.allowed, p.caCert.NotAfter.Format("2006-01-02"))
	if err := srv.Serve(&chanListener{ch: ch, addr: ln.Addr()}); err != nil {
		fatal("服务退出: %v", err)
	}
}

// ---------- 监听与 SNI 分流 ----------

type chanListener struct {
	ch   chan net.Conn
	addr net.Addr
}

func (l *chanListener) Accept() (net.Conn, error) {
	c, ok := <-l.ch
	if !ok {
		return nil, errors.New("closed")
	}
	return c, nil
}
func (l *chanListener) Close() error   { return nil }
func (l *chanListener) Addr() net.Addr { return l.addr }

type prefixConn struct {
	net.Conn
	r io.Reader
}

func (c *prefixConn) Read(b []byte) (int, error) { return c.r.Read(b) }

func (p *proxy) acceptLoop(ln net.Listener, ch chan net.Conn, passthru bool) {
	for {
		c, err := ln.Accept()
		if err != nil {
			return
		}
		go p.handleConn(c, ch, passthru)
	}
}

func (p *proxy) handleConn(raw net.Conn, ch chan net.Conn, passthru bool) {
	_ = raw.SetDeadline(time.Now().Add(10 * time.Second))
	hello, sni, err := readHello(raw)
	if err != nil || sni == "" {
		raw.Close()
		return
	}
	if !p.isAllowed(sni) {
		if passthru {
			p.rawPassthrough(raw, hello, sni)
		} else {
			raw.Close()
		}
		return
	}
	cert, err := p.leafFor(sni)
	if err != nil {
		log.Printf("签发叶子失败 %s: %v", sni, err)
		raw.Close()
		return
	}
	cfg := &tls.Config{Certificates: []tls.Certificate{*cert}, MinVersion: tls.VersionTLS12, NextProtos: []string{"http/1.1"}}
	pc := &prefixConn{Conn: raw, r: io.MultiReader(bytes.NewReader(hello), raw)}
	tc := tls.Server(pc, cfg)
	if err := tc.Handshake(); err != nil {
		raw.Close()
		return
	}
	_ = tc.SetDeadline(time.Time{})
	ch <- tc
}

func (p *proxy) rawPassthrough(raw net.Conn, hello []byte, sni string) {
	defer raw.Close()
	ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()
	up, err := dialTarget(ctx, sni, "443")
	if err != nil {
		return
	}
	defer up.Close()
	if _, err := up.Write(hello); err != nil {
		return
	}
	go func() { io.Copy(up, raw); up.Close() }()
	io.Copy(raw, up)
}

func (p *proxy) isAllowed(host string) bool {
	host = strings.ToLower(host)
	for _, s := range p.allowed {
		if host == s || strings.HasSuffix(host, "."+s) {
			return true
		}
	}
	return false
}

// readHello 读到完整 ClientHello 并取出 SNI（返回已读字节，供后续复用）。
func readHello(c net.Conn) ([]byte, string, error) {
	buf := make([]byte, 0, 4096)
	tmp := make([]byte, 1024)
	for len(buf) < 16384 {
		n, err := c.Read(tmp)
		if n > 0 {
			buf = append(buf, tmp[:n]...)
			if sni, ok := parseSNI(buf); ok {
				return buf, sni, nil
			}
		}
		if err != nil {
			return buf, "", err
		}
	}
	return buf, "", errors.New("ClientHello 过大或缺少 SNI")
}

func parseSNI(b []byte) (string, bool) {
	if len(b) < 5 || b[0] != 0x16 {
		return "", false
	}
	recLen := int(b[3])<<8 | int(b[4])
	if len(b) < 5+recLen {
		return "", false
	}
	h := b[5 : 5+recLen]
	if len(h) < 4 || h[0] != 1 {
		return "", false
	}
	hsLen := int(h[1])<<16 | int(h[2])<<8 | int(h[3])
	if len(h) < 4+hsLen {
		return "", false
	}
	body := h[4 : 4+hsLen]
	if len(body) < 34 {
		return "", false
	}
	i := 34
	if i >= len(body) {
		return "", false
	}
	sidLen := int(body[i])
	i += 1 + sidLen
	if i+2 > len(body) {
		return "", false
	}
	csLen := int(body[i])<<8 | int(body[i+1])
	i += 2 + csLen
	if i >= len(body) {
		return "", false
	}
	compLen := int(body[i])
	i += 1 + compLen
	if i+2 > len(body) {
		return "", false
	}
	extLen := int(body[i])<<8 | int(body[i+1])
	i += 2
	end := i + extLen
	if end > len(body) {
		end = len(body)
	}
	for i+4 <= end {
		et := int(body[i])<<8 | int(body[i+1])
		el := int(body[i+2])<<8 | int(body[i+3])
		i += 4
		if i+el > end {
			break
		}
		if et == 0 && el >= 3 {
			d := body[i : i+el]
			nl := int(d[3])<<8 | int(d[4])
			if 5+nl <= len(d) {
				return string(d[5 : 5+nl]), true
			}
		}
		i += el
	}
	return "", false
}

// ---------- CA 与叶子证书 ----------

func (p *proxy) loadCA() error {
	if err := os.MkdirAll(certDir, 0o755); err != nil {
		return err
	}
	if b, err := os.ReadFile(caFile); err == nil {
		kb, kerr := os.ReadFile(keyFile)
		if kerr == nil {
			cb, _ := pem.Decode(b)
			kb2, _ := pem.Decode(kb)
			if cb != nil && kb2 != nil {
				cert, err := x509.ParseCertificate(cb.Bytes)
				if err == nil {
					k, err := x509.ParseECPrivateKey(kb2.Bytes)
					if err == nil {
						p.caCert, p.caKey = cert, k
						leafKey, _ = ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
						return nil
					}
				}
			}
		}
	}
	key, err := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	if err != nil {
		return err
	}
	tpl := &x509.Certificate{
		SerialNumber:          big.NewInt(1),
		Subject:               pkix.Name{CommonName: "github-sni-bypass Local Root"},
		NotBefore:             time.Now().Add(-time.Hour),
		NotAfter:              time.Now().AddDate(100, 0, 0),
		IsCA:                  true,
		KeyUsage:              x509.KeyUsageCertSign | x509.KeyUsageDigitalSignature,
		BasicConstraintsValid: true,
	}
	der, err := x509.CreateCertificate(rand.Reader, tpl, tpl, &key.PublicKey, key)
	if err != nil {
		return err
	}
	cert, _ := x509.ParseCertificate(der)
	p.caCert, p.caKey = cert, key
	leafKey, _ = ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	if err := os.WriteFile(caFile, pem.EncodeToMemory(&pem.Block{Type: "CERTIFICATE", Bytes: der}), 0o644); err != nil {
		return err
	}
	kb, err := x509.MarshalECPrivateKey(key)
	if err != nil {
		return err
	}
	return os.WriteFile(keyFile, pem.EncodeToMemory(&pem.Block{Type: "EC PRIVATE KEY", Bytes: kb}), 0o600)
}

func (p *proxy) leafFor(sni string) (*tls.Certificate, error) {
	p.certMu.Lock()
	defer p.certMu.Unlock()
	if c, ok := p.certs[sni]; ok {
		return c, nil
	}
	if leafKey == nil {
		k, err := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
		if err != nil {
			return nil, err
		}
		leafKey = k
	}
	serial, _ := rand.Int(rand.Reader, big.NewInt(1<<62))
	tpl := &x509.Certificate{
		SerialNumber: serial,
		Subject:      pkix.Name{CommonName: sni},
		DNSNames:     []string{sni},
		NotBefore:    time.Now().Add(-time.Hour),
		NotAfter:     time.Now().AddDate(10, 0, 0),
		KeyUsage:     x509.KeyUsageDigitalSignature | x509.KeyUsageKeyEncipherment,
		ExtKeyUsage:  []x509.ExtKeyUsage{x509.ExtKeyUsageServerAuth},
	}
	der, err := x509.CreateCertificate(rand.Reader, tpl, p.caCert, &leafKey.PublicKey, p.caKey)
	if err != nil {
		return nil, err
	}
	c := &tls.Certificate{Certificate: [][]byte{der}, PrivateKey: leafKey}
	p.certs[sni] = c
	return c, nil
}

// ---------- 上游选路 ----------

// hosts 已把受管域指向 127.0.0.1，系统解析拿不到真实 IP 时，绕过 hosts 直接问外部 DNS。
func (p *proxy) resolve(host string) []string {
	p.resMu.Lock()
	if e, ok := p.resCache[host]; ok && time.Now().Before(e.exp) {
		ips := append([]string{}, e.ips...)
		p.resMu.Unlock()
		return ips
	}
	p.resMu.Unlock()

	seen := map[string]bool{}
	var out []string
	add := func(ip string) {
		ip = strings.TrimSpace(ip)
		if ip == "" || seen[ip] {
			return
		}
		seen[ip] = true
		out = append(out, ip)
	}
	for _, ip := range p.cliHint[host] {
		add(ip)
	}
	for _, ip := range builtinIPs[host] {
		add(ip)
	}
	if isGitHubWeb(host) {
		for _, ip := range p.seed {
			add(ip)
		}
	}
	ctx, cancel := context.WithTimeout(context.Background(), 6*time.Second)
	defer cancel()
	if ips, err := net.DefaultResolver.LookupIPAddr(ctx, host); err == nil {
		for _, a := range ips {
			if a.IP.To4() == nil {
				continue
			}
			s := a.IP.String()
			// hosts 已把受管域指向 127.0.0.1，必须排除，否则自环
			if s == "127.0.0.1" || s == "0.0.0.0" {
				continue
			}
			add(s)
		}
	}
	p.resMu.Lock()
	p.resCache[host] = resEntry{ips: out, exp: time.Now().Add(resTTL)}
	p.resMu.Unlock()
	return out
}

func (p *proxy) markFail(ip string) {
	p.failMu.Lock()
	p.fail[ip] = time.Now()
	p.failMu.Unlock()
}

func (p *proxy) clearFail(ip string) {
	p.failMu.Lock()
	delete(p.fail, ip)
	p.failMu.Unlock()
}

func (p *proxy) forget(host string) {
	p.resMu.Lock()
	delete(p.resCache, host)
	p.resMu.Unlock()
}

func isGitHubWeb(host string) bool {
	return host == "github.com" || strings.HasSuffix(host, ".github.com")
}

func (p *proxy) dialUpstream(ctx context.Context, host string) (net.Conn, string, error) {
	ips := p.resolve(host)
	if f := frontFor(host); f != host {
		for _, ip := range p.resolve(f) {
			dup := false
			for _, x := range ips {
				if x == ip {
					dup = true
					break
				}
			}
			if !dup {
				ips = append(ips, ip)
			}
		}
	}
	if len(ips) == 0 {
		return nil, "", fmt.Errorf("解析不到上游 IP: %s", host)
	}
	// 把上次成功的 IP 提到最前，避免每轮都从最慢的候选开始试
	p.prefMu.Lock()
	if good, ok := p.pref[host]; ok {
		found := false
		for i, x := range ips {
			if x == good {
				found = true
				if i > 0 {
					ips[0], ips[i] = ips[i], ips[0]
				}
				break
			}
		}
		// 上次成功的 IP 即使这一轮 hint/seed 里没有，也必须留在候选首位，
		// 否则 DoH 换一批地址后会把已知可用的落地 IP 丢掉，表现就是「一阵能上一阵不能」。
		if !found {
			ips = append([]string{good}, ips...)
		}
	}
	p.prefMu.Unlock()
	// 60 秒内失败过的 IP 不再重试，避免每个请求反复打同一批死 IP
	p.failMu.Lock()
	now := time.Now()
	var cand []string
	for _, x := range ips {
		if t, ok := p.fail[x]; ok && now.Sub(t) < ipFailTTL {
			continue
		}
		cand = append(cand, x)
	}
	p.failMu.Unlock()
	if len(cand) > 0 {
		ips = cand
	}
	var lastErr error
	directHost := false
	for _, d := range p.direct {
		if strings.TrimSpace(d) != "" && host == strings.TrimSpace(d) {
			directHost = true
			break
		}
	}
	for i, ip := range ips {
		if i >= maxTry {
			break
		}
		var tc *tls.Conn
		if directHost {
			// 这类域经 ciadpi 分片会把 TLS 握手打断（release-assets 实测），先直连；
			// 直连失败再回落到 SOCKS，不放弃原链。
			tc, lastErr = p.upstreamTLS(ctx, ip, host, true)
			if tc == nil {
				log.Printf("上游 %s 直连失败（%s）：%v，回落到 SOCKS", ip, host, lastErr)
			}
		}
		if tc == nil {
			tc, lastErr = p.upstreamTLS(ctx, ip, host, false)
		}
		if tc == nil {
			p.markFail(ip)
			continue
		}
		log.Printf("上游 %s:443 建连（%s）", ip, host)
		p.prefMu.Lock()
		p.pref[host] = ip
		p.prefMu.Unlock()
		p.clearFail(ip)
		return tc, ip, nil
	}
	if lastErr == nil {
		lastErr = errors.New("上游无可用 IP")
	}
	p.forget(host)
	log.Printf("上游 %s 全部候选失败（%d 个），已丢弃解析缓存", host, len(ips))
	return nil, "", lastErr
}

// upstreamTLS 完成一次“建连 + TLS 握手”。direct 为 true 时绕过 SOCKS。
func (p *proxy) upstreamTLS(ctx context.Context, ip, host string, direct bool) (*tls.Conn, error) {
	dctx, cancel := context.WithTimeout(ctx, dialPerIP)
	defer cancel()
	var raw net.Conn
	var err error
	if direct {
		raw, err = (&net.Dialer{}).DialContext(dctx, "tcp", net.JoinHostPort(ip, "443"))
	} else {
		raw, err = dialTarget(dctx, ip, "443")
	}
	if err != nil {
		return nil, err
	}
	tc := tls.Client(raw, &tls.Config{ServerName: frontFor(host), RootCAs: p.roots, MinVersion: tls.VersionTLS12, NextProtos: upALPN})
	if herr := tc.HandshakeContext(dctx); herr != nil {
		tc.Close()
		return nil, herr
	}
	return tc, nil
}

// dialTarget 直连或经 SOCKS5 建到目标 IP:port。
func dialTarget(ctx context.Context, ip, port string) (net.Conn, error) {
	d := &net.Dialer{}
	if socksAdr == "" {
		return d.DialContext(ctx, "tcp", net.JoinHostPort(ip, port))
	}
	c, err := d.DialContext(ctx, "tcp", socksAdr)
	if err != nil {
		return nil, err
	}
	if dl, ok := ctx.Deadline(); ok {
		c.SetDeadline(dl)
	}
	if err := socks5(c, ip, port); err != nil {
		c.Close()
		return nil, err
	}
	c.SetDeadline(time.Time{})
	return c, nil
}

func socks5(c net.Conn, ip, port string) error {
	if _, err := c.Write([]byte{5, 1, 0}); err != nil {
		return err
	}
	b := make([]byte, 2)
	if _, err := io.ReadFull(c, b); err != nil {
		return err
	}
	if b[0] != 5 || b[1] != 0 {
		return fmt.Errorf("socks5 协商失败 %d/%d", b[0], b[1])
	}
	p, err := strconv.Atoi(port)
	if err != nil || p <= 0 || p > 65535 {
		return fmt.Errorf("端口非法 %s", port)
	}
	v4 := net.ParseIP(ip).To4()
	if v4 == nil {
		return fmt.Errorf("需要 IPv4: %s", ip)
	}
	req := append([]byte{5, 1, 0, 1}, v4...)
	req = append(req, byte(p>>8), byte(p&0xff))
	if _, err := c.Write(req); err != nil {
		return err
	}
	rep := make([]byte, 10)
	if _, err := io.ReadFull(c, rep); err != nil {
		return err
	}
	if rep[1] != 0 {
		return fmt.Errorf("socks5 CONNECT 被拒 %d", rep[1])
	}
	return nil
}

// ---------- HTTP 转发 ----------

// newUpstreamTransport 只建一次。http.Transport 自身按 host 维护空闲连接池，
// 以前在 ServeHTTP 里每个请求新建一个再 CloseIdleConnections，等于每次都重做
// TCP + TLS 握手，首字节会稳定多出 1 秒以上。
func (p *proxy) newUpstreamTransport() *http.Transport {
	return &http.Transport{
		ForceAttemptHTTP2:   true,
		MaxIdleConns:        100,
		MaxIdleConnsPerHost: 8,
		IdleConnTimeout:     90 * time.Second,
		TLSHandshakeTimeout: 10 * time.Second,
		DialTLSContext: func(ctx context.Context, network, addr string) (net.Conn, error) {
			host := addr
			if h, _, err := net.SplitHostPort(addr); err == nil {
				host = h
			}
			c, _, err := p.dialUpstream(ctx, strings.ToLower(host))
			return c, err
		},
	}
}

func (p *proxy) ServeHTTP(w http.ResponseWriter, r *http.Request) {
	out := r.Clone(r.Context())
	out.RequestURI = ""
	out.URL.Scheme = "https"
	out.URL.Host = r.Host
	resp, err := p.up.RoundTrip(out)
	if err != nil {
		log.Printf("上游失败 %s: %v", r.URL, err)
		w.WriteHeader(http.StatusBadGateway)
		return
	}
	defer resp.Body.Close()
	for k, v := range resp.Header {
		for _, x := range v {
			w.Header().Add(k, x)
		}
	}
	w.WriteHeader(resp.StatusCode)
	io.Copy(w, resp.Body)
}

// ---------- 参数解析 ----------

func splitList(s string) []string {
	var out []string
	for _, v := range strings.FieldsFunc(s, func(r rune) bool { return r == ',' || r == ' ' }) {
		if v = strings.ToLower(strings.TrimSpace(v)); v != "" {
			out = append(out, v)
		}
	}
	return out
}

func parseHint(s string) map[string][]string {
	out := map[string][]string{}
	for _, rec := range strings.Split(s, ";") {
		fs := strings.Fields(rec)
		if len(fs) != 2 {
			continue
		}
		host := strings.ToLower(fs[0])
		ips := strings.Split(fs[1], ",")
		out[host] = append(out[host], ips...)
	}
	return out
}

func parseFront(s string) map[string]string {
	m := map[string]string{}
	for _, pair := range strings.Split(s, ",") {
		kv := strings.SplitN(pair, "=", 2)
		if len(kv) != 2 {
			continue
		}
		k := strings.ToLower(strings.TrimSpace(kv[0]))
		v := strings.ToLower(strings.TrimSpace(kv[1]))
		if k != "" && v != "" {
			m[k] = v
		}
	}
	return m
}

func frontFor(host string) string {
	if f, ok := frontMap[host]; ok && f != "" {
		return f
	}
	return host
}

func fatal(f string, a ...any) {
	fmt.Fprintf(os.Stderr, f+"\n", a...)
	os.Exit(1)
}
