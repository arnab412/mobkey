'use strict';

const crypto = require('crypto');
const fs = require('fs');
const http = require('http');
const https = require('https');
const os = require('os');
const path = require('path');
const readline = require('readline');

const { WebSocketServer, rejectUpgrade } = require('./websocket');

const AUTH_STATUS = Object.freeze({
    NEED_PIN: 0,
    OK: 1,
    BAD_PIN: 2,
    LOCKED_OUT: 3
});

const MIME_TYPES = Object.freeze({
    '.html': 'text/html; charset=utf-8',
    '.css': 'text/css; charset=utf-8',
    '.js': 'application/javascript; charset=utf-8',
    '.mjs': 'application/javascript; charset=utf-8',
    '.webmanifest': 'application/manifest+json; charset=utf-8',
    '.json': 'application/json; charset=utf-8',
    '.svg': 'image/svg+xml',
    '.png': 'image/png',
    '.ico': 'image/x-icon',
    '.txt': 'text/plain; charset=utf-8',
    '.crt': 'application/x-x509-ca-cert'
});

const MAX_STANDALONE_ATTEMPTS = 5;
const STANDALONE_LOCKOUT_MS = 30000;

function parsePort(rawValue, fallbackPort) {
    if (rawValue === undefined || rawValue === null || String(rawValue).trim() === '') {
        return fallbackPort;
    }
    const parsed = Number.parseInt(String(rawValue).trim(), 10);
    if (!Number.isInteger(parsed) || parsed < 0 || parsed > 65535) {
        return fallbackPort;
    }
    return parsed;
}

const config = {
    httpsPort: parsePort(process.env.MOBKEY_HTTPS_PORT, 8443),
    httpPort: parsePort(process.env.MOBKEY_HTTP_PORT, 8440),
    rootDir: path.resolve(process.env.MOBKEY_ROOT || path.resolve(__dirname, '..')),
    certPfxPass: process.env.MOBKEY_CERT_PFX_PASS !== undefined
        ? process.env.MOBKEY_CERT_PFX_PASS
        : 'mobkey-local-cert-pass',
    standalonePin: process.env.MOBKEY_STANDALONE_PIN
        ? String(process.env.MOBKEY_STANDALONE_PIN).trim()
        : ''
};

const webDir = path.join(config.rootDir, 'web');
const certsDir = path.join(config.rootDir, 'certs');
const serverPfxPath = path.join(certsDir, 'server.pfx');
const caCrtPath = path.join(certsDir, 'mobkey-ca.crt');

function loadPfxBuffer() {
    if (!fs.existsSync(serverPfxPath)) {
        throw new Error(`TLS certificate bundle not found: ${serverPfxPath}`);
    }
    const pfx = fs.readFileSync(serverPfxPath);
    if (!pfx || pfx.length === 0) {
        throw new Error(`TLS certificate bundle is empty: ${serverPfxPath}`);
    }
    return pfx;
}

function classifyInterfaceKind(name) {
    const lower = String(name || '').toLowerCase();
    if (lower.includes('bluetooth') || lower.includes('personal area network')) {
        return 'bluetooth-pan';
    }
    if (lower.includes('wi-fi') || lower.includes('wifi') || lower.includes('wlan')) {
        return 'wifi';
    }
    if (
        lower.includes('vethernet') ||
        lower.includes('wsl') ||
        lower.includes('hyper-v') ||
        lower.includes('vmware') ||
        lower.includes('virtual') ||
        lower.includes('vbox')
    ) {
        return 'virtual';
    }
    return 'lan';
}

function getLocalNetworkInfo(activeHttpsPort, activeHttpPort) {
    const ifaces = os.networkInterfaces();
    const endpoints = [];
    const seenIps = new Set();

    for (const [ifName, entries] of Object.entries(ifaces)) {
        if (!Array.isArray(entries)) continue;
        const kind = classifyInterfaceKind(ifName);

        for (const entry of entries) {
            if (!entry || entry.internal) continue;
            const isV4 = entry.family === 'IPv4' || entry.family === 4;
            if (!isV4) continue;
            const ip = String(entry.address || '').trim();
            if (!ip || ip.startsWith('127.') || ip.startsWith('169.254.')) continue;
            if (seenIps.has(ip)) continue;
            seenIps.add(ip);

            endpoints.push({
                name: ifName,
                ip,
                kind
            });
        }
    }

    const nonVirtual = endpoints.filter((e) => e.kind !== 'virtual');
    const selected = nonVirtual.length > 0 ? nonVirtual : endpoints;

    const priority = { wifi: 0, 'bluetooth-pan': 1, lan: 2, virtual: 3 };
    selected.sort((a, b) => {
        const pa = priority[a.kind] ?? 4;
        const pb = priority[b.kind] ?? 4;
        if (pa !== pb) return pa - pb;
        return a.ip.localeCompare(b.ip);
    });

    const hostname = os.hostname();
    const ips = selected.map((e) => e.ip);

    return {
        hostname,
        httpsPort: activeHttpsPort,
        httpPort: activeHttpPort,
        ips,
        interfaces: selected,
        urls: {
            https: ips.map((ip) => `https://${ip}:${activeHttpsPort}/`),
            httpsHostname: hostname ? `https://${hostname}.local:${activeHttpsPort}/` : null,
            setup: ips.map((ip) => `http://${ip}:${activeHttpPort}/setup`),
            caCert: '/ca.crt'
        }
    };
}

function sendTextResponse(req, res, statusCode, text, extraHeaders) {
    const body = Buffer.from(text, 'utf8');
    const headers = Object.assign(
        {
            'Content-Type': 'text/plain; charset=utf-8',
            'Content-Length': body.length,
            'X-Content-Type-Options': 'nosniff'
        },
        extraHeaders || {}
    );
    res.writeHead(statusCode, headers);
    res.end(req.method === 'HEAD' ? undefined : body);
}

function sendJsonResponse(req, res, statusCode, obj) {
    const body = Buffer.from(JSON.stringify(obj), 'utf8');
    res.writeHead(statusCode, {
        'Content-Type': 'application/json; charset=utf-8',
        'Content-Length': body.length,
        'Cache-Control': 'no-store',
        'X-Content-Type-Options': 'nosniff'
    });
    res.end(req.method === 'HEAD' ? undefined : body);
}

async function serveFile(req, res, filePath, contentType, extraHeaders) {
    let stat;
    try {
        stat = await fs.promises.stat(filePath);
    } catch (_) {
        sendTextResponse(req, res, 404, 'Not Found');
        return;
    }

    if (!stat.isFile()) {
        sendTextResponse(req, res, 404, 'Not Found');
        return;
    }

    let data;
    try {
        data = await fs.promises.readFile(filePath);
    } catch (_) {
        sendTextResponse(req, res, 500, 'Failed to read file');
        return;
    }

    const headers = Object.assign(
        {
            'Content-Type': contentType,
            'Content-Length': data.length,
            'X-Content-Type-Options': 'nosniff'
        },
        extraHeaders || {}
    );

    res.writeHead(200, headers);
    if (req.method === 'HEAD') {
        res.end();
    } else {
        res.end(data);
    }
}

function resolveSafeWebPath(urlPath) {
    if (!urlPath || urlPath.includes('\0')) return null;

    let decoded;
    try {
        decoded = decodeURIComponent(urlPath);
    } catch (_) {
        return 'BAD_REQUEST';
    }

    if (decoded.includes('\0')) return null;
    const rel = decoded === '/' ? 'index.html' : decoded.replace(/^\/+/, '');
    if (!rel) return null;

    const baseDir = path.resolve(webDir);
    const basePrefix = baseDir.endsWith(path.sep) ? baseDir : baseDir + path.sep;
    const resolved = path.resolve(baseDir, rel);

    if (!resolved.toLowerCase().startsWith(basePrefix.toLowerCase())) {
        return null;
    }
    return resolved;
}

function getMimeType(filePath) {
    const ext = path.extname(filePath).toLowerCase();
    return MIME_TYPES[ext] || 'application/octet-stream';
}

function constantTimeEqual(expected, candidate) {
    const a = Buffer.from(expected, 'utf8');
    const b = Buffer.from(candidate, 'utf8');
    if (a.length === 0 || a.length !== b.length) {
        if (a.length > 0) {
            crypto.timingSafeEqual(a, Buffer.alloc(a.length));
        }
        return false;
    }
    return crypto.timingSafeEqual(a, b);
}

// Isolated self-test PIN verifier (only active when MOBKEY_STANDALONE_PIN is set)
const standaloneFailures = new Map();
const standaloneLockouts = new Map();

function verifyStandalonePin(clientIp, candidatePin) {
    const key = 'ws:' + (clientIp || 'unknown');
    const now = Date.now();
    const lockedUntil = standaloneLockouts.get(key);
    if (lockedUntil !== undefined) {
        if (now < lockedUntil) {
            const remaining = Math.min(255, Math.max(1, Math.ceil((lockedUntil - now) / 1000)));
            return { status: AUTH_STATUS.LOCKED_OUT, detail: remaining };
        }
        standaloneLockouts.delete(key);
        standaloneFailures.set(key, 0);
    }

    if (constantTimeEqual(config.standalonePin, candidatePin)) {
        standaloneFailures.delete(key);
        standaloneLockouts.delete(key);
        return { status: AUTH_STATUS.OK, detail: 0 };
    }

    const fails = (standaloneFailures.get(key) || 0) + 1;
    standaloneFailures.set(key, fails);

    if (fails >= MAX_STANDALONE_ATTEMPTS) {
        standaloneLockouts.set(key, now + STANDALONE_LOCKOUT_MS);
        standaloneFailures.set(key, 0);
        return { status: AUTH_STATUS.LOCKED_OUT, detail: Math.floor(STANDALONE_LOCKOUT_MS / 1000) };
    }

    return { status: AUTH_STATUS.BAD_PIN, detail: MAX_STANDALONE_ATTEMPTS - fails };
}

function main() {
    let initialPfx;
    try {
        initialPfx = loadPfxBuffer();
    } catch (err) {
        process.stderr.write((err && err.message ? err.message : String(err)) + '\n');
        process.exit(1);
    }

    let boundHttpsPort = config.httpsPort;
    let boundHttpPort = config.httpPort;

    const wss = new WebSocketServer({ maxPayloadBytes: 1024 * 1024 });
    const wsClients = new Map();
    let nextWsSeq = 1;
    let shuttingDown = false;

    const httpsServer = https.createServer(
        {
            pfx: initialPfx,
            passphrase: config.certPfxPass
        },
        async (req, res) => {
            if (req.method !== 'GET' && req.method !== 'HEAD') {
                sendTextResponse(req, res, 405, 'Method Not Allowed', { Allow: 'GET, HEAD' });
                return;
            }

            const rawPath = (req.url || '/').split('?')[0];
            if (rawPath === '/api/info') {
                sendJsonResponse(req, res, 200, getLocalNetworkInfo(boundHttpsPort, boundHttpPort));
                return;
            }
            const safePath = resolveSafeWebPath(rawPath);
            if (safePath === 'BAD_REQUEST') {
                sendTextResponse(req, res, 400, 'Bad Request');
                return;
            }
            if (!safePath) {
                sendTextResponse(req, res, 404, 'Not Found');
                return;
            }

            const mime = getMimeType(safePath);
            const headers = { 'Cache-Control': 'no-cache' };
            await serveFile(req, res, safePath, mime, headers);
        }
    );

    httpsServer.on('clientError', (_err, socket) => {
        try {
            if (socket && !socket.destroyed) socket.destroy();
        } catch (_) {
        }
    });

    httpsServer.on('upgrade', (req, socket, head) => {
        const rawPath = (req.url || '/').split('?')[0];
        if (rawPath !== '/' && rawPath !== '/ws') {
            rejectUpgrade(socket, 404, 'Not Found');
            return;
        }
        wss.handleUpgrade(req, socket, head);
    });

    wss.on('connection', (ws) => {
        const wsId = `ws${nextWsSeq++}`;
        const ip = (ws.remoteAddress || 'unknown').replace(/[\s\r\n]+/g, '') || 'unknown';
        const client = {
            id: wsId,
            ws,
            ip,
            authenticated: false,
            closedEmitted: false
        };
        wsClients.set(wsId, client);

        // Every new WS connection starts unauthenticated and receives NeedPin [0x80, 0x00, 0x00]
        ws.sendBinary(Buffer.from([0x80, AUTH_STATUS.NEED_PIN, 0x00]));

        ws.on('message', (data, isBinary) => {
            if (!isBinary || !Buffer.isBuffer(data) || data.length === 0) {
                return;
            }

            const opcode = data[0];

            // Latency Ping [0x11, uint32le seq] -> Pong [0x81, ...seqBytes]
            if (opcode === 0x11) {
                if (data.length >= 5) {
                    ws.sendBinary(Buffer.from([0x81, data[1], data[2], data[3], data[4]]));
                }
                return;
            }

            // Authentication [0x10, ...utf8 "pin|deviceName"]
            if (opcode === 0x10) {
                const raw = data.subarray(1).toString('utf8');
                const sep = raw.indexOf('|');
                const rawPin = sep >= 0 ? raw.slice(0, sep) : raw;
                const rawName = sep >= 0 ? raw.slice(sep + 1) : '';

                const pin = rawPin.trim().replace(/[\r\n]+/g, '').replace(/\s+/g, '_');
                const deviceName = rawName.replace(/[\r\n\t]+/g, ' ').trim().slice(0, 64) || 'Phone';

                if (config.standalonePin) {
                    const res = verifyStandalonePin(client.ip, pin);
                    client.authenticated = (res.status === AUTH_STATUS.OK);
                    ws.sendBinary(Buffer.from([0x80, res.status & 0xff, res.detail & 0xff]));
                } else {
                    process.stdout.write(`A ${wsId} ${client.ip} ${pin} ${deviceName}\n`);
                }
                return;
            }

            // Input and config opcodes 0x01..0x07 MUST be strictly rejected unless authenticated === true
            if (opcode >= 0x01 && opcode <= 0x07) {
                if (client.authenticated !== true) {
                    ws.sendBinary(Buffer.from([0x80, AUTH_STATUS.NEED_PIN, 0x00]));
                    return;
                }
                process.stdout.write('P ' + data.toString('base64') + '\n');
                return;
            }
        });

        ws.on('error', () => {
        });

        ws.on('close', () => {
            client.authenticated = false;
            wsClients.delete(wsId);
            if (!client.closedEmitted) {
                client.closedEmitted = true;
                process.stdout.write(`D ${wsId}\n`);
            }
        });
    });

    const httpServer = http.createServer(async (req, res) => {
        if (req.method !== 'GET' && req.method !== 'HEAD') {
            sendTextResponse(req, res, 405, 'Method Not Allowed', { Allow: 'GET, HEAD' });
            return;
        }

        const rawPath = (req.url || '/').split('?')[0];

        if (rawPath === '/' || rawPath === '/setup') {
            const setupPath = path.join(webDir, 'setup.html');
            await serveFile(req, res, setupPath, 'text/html; charset=utf-8', {
                'Cache-Control': 'no-cache'
            });
            return;
        }

        if (rawPath === '/ca.crt') {
            await serveFile(req, res, caCrtPath, 'application/x-x509-ca-cert', {
                'Content-Disposition': 'attachment; filename="mobkey-ca.crt"',
                'Cache-Control': 'no-cache'
            });
            return;
        }

        if (rawPath === '/api/info') {
            sendJsonResponse(req, res, 200, getLocalNetworkInfo(boundHttpsPort, boundHttpPort));
            return;
        }

        sendTextResponse(req, res, 404, 'Not Found');
    });

    httpServer.on('upgrade', (_req, socket) => {
        rejectUpgrade(socket, 403, 'Forbidden');
    });

    httpServer.on('clientError', (_err, socket) => {
        try {
            if (socket && !socket.destroyed) socket.destroy();
        } catch (_) {
        }
    });

    function reloadCertificates(attempt) {
        try {
            const pfx = loadPfxBuffer();
            httpsServer.setSecureContext({
                pfx,
                passphrase: config.certPfxPass
            });
        } catch (err) {
            if (attempt < 1) {
                const retryTimer = setTimeout(() => reloadCertificates(attempt + 1), 200);
                if (typeof retryTimer.unref === 'function') retryTimer.unref();
                return;
            }
            process.stderr.write(`RELOAD_CERTS failed: ${err && err.message ? err.message : err}\n`);
        }
    }

    function kickAllClients() {
        for (const client of Array.from(wsClients.values())) {
            client.authenticated = false;
            client.ws.sendBinary(Buffer.from([0x82, 0x01]));
            client.ws.close(1000, 'Disconnected by host');
        }
    }

    const rl = readline.createInterface({
        input: process.stdin,
        crlfDelay: Infinity
    });

    function shutdown() {
        if (shuttingDown) return;
        shuttingDown = true;

        for (const client of Array.from(wsClients.values())) {
            client.authenticated = false;
            client.ws.close(1001, 'Server shutting down');
        }

        try { rl.close(); } catch (_) {}
        try { process.stdin.destroy(); } catch (_) {}

        let pending = 2;
        const done = () => {
            pending -= 1;
            if (pending <= 0) {
                process.exit(0);
            }
        };

        try { httpsServer.close(done); } catch (_) { done(); }
        try { httpServer.close(done); } catch (_) { done(); }
        try {
            if (typeof httpsServer.closeIdleConnections === 'function') httpsServer.closeIdleConnections();
            if (typeof httpServer.closeIdleConnections === 'function') httpServer.closeIdleConnections();
        } catch (_) {
        }

        const forceTimer = setTimeout(() => process.exit(0), 1000);
        if (typeof forceTimer.unref === 'function') {
            forceTimer.unref();
        }
    }

    rl.on('line', (line) => {
        const trimmed = String(line || '').trim();
        if (!trimmed) return;

        if (trimmed === 'QUIT') {
            shutdown();
            return;
        }

        if (trimmed === 'KICK_ALL') {
            kickAllClients();
            return;
        }

        if (trimmed === 'RELOAD_CERTS') {
            reloadCertificates(0);
            return;
        }

        if (trimmed.startsWith('AR ')) {
            const parts = trimmed.split(/\s+/);
            if (parts.length >= 4) {
                const wsId = parts[1];
                const status = Number.parseInt(parts[2], 10);
                const detail = Number.parseInt(parts[3], 10);
                if (Number.isInteger(status) && Number.isInteger(detail)) {
                    const client = wsClients.get(wsId);
                    if (client) {
                        client.authenticated = (status === AUTH_STATUS.OK);
                        client.ws.sendBinary(Buffer.from([0x80, status & 0xff, detail & 0xff]));
                    }
                }
            }
        }
    });

    rl.on('error', () => {});
    process.stdin.on('error', () => {});
    process.stdout.on('error', () => {});

    process.on('SIGINT', shutdown);
    process.on('SIGTERM', shutdown);

    let httpsReady = false;
    let httpReady = false;

    function maybeEmitReady() {
        if (httpsReady && httpReady) {
            process.stdout.write(`READY ${boundHttpsPort} ${boundHttpPort}\n`);
        }
    }

    httpsServer.on('error', (err) => {
        process.stderr.write(`HTTPS server error: ${err && err.message ? err.message : err}\n`);
        process.exit(1);
    });

    httpServer.on('error', (err) => {
        process.stderr.write(`HTTP setup server error: ${err && err.message ? err.message : err}\n`);
        process.exit(1);
    });

    httpsServer.listen(config.httpsPort, '0.0.0.0', () => {
        const addr = httpsServer.address();
        if (addr && typeof addr === 'object') {
            boundHttpsPort = addr.port;
        }
        httpsReady = true;
        maybeEmitReady();
    });

    httpServer.listen(config.httpPort, '0.0.0.0', () => {
        const addr = httpServer.address();
        if (addr && typeof addr === 'object') {
            boundHttpPort = addr.port;
        }
        httpReady = true;
        maybeEmitReady();
    });
}

main();
