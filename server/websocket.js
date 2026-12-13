'use strict';

const crypto = require('crypto');
const EventEmitter = require('events');

const WS_GUID = '258EAFA5-E914-47DA-95CA-C5AB0DC85B11';

const OPCODE = Object.freeze({
    CONTINUATION: 0x0,
    TEXT: 0x1,
    BINARY: 0x2,
    CLOSE: 0x8,
    PING: 0x9,
    PONG: 0xA
});

const CLOSE_CODE = Object.freeze({
    NORMAL: 1000,
    GOING_AWAY: 1001,
    PROTOCOL_ERROR: 1002,
    UNSUPPORTED_DATA: 1003,
    INVALID_PAYLOAD: 1007,
    POLICY_VIOLATION: 1008,
    MESSAGE_TOO_BIG: 1009,
    INTERNAL_ERROR: 1011
});

const VALID_DATA_OR_CONTROL_OPCODES = new Set([
    OPCODE.CONTINUATION,
    OPCODE.TEXT,
    OPCODE.BINARY,
    OPCODE.CLOSE,
    OPCODE.PING,
    OPCODE.PONG
]);

const DEFAULT_MAX_PAYLOAD_BYTES = 1024 * 1024; // 1 MiB
const VALID_WS_KEY_RE = /^[A-Za-z0-9+/]{21}[AQgw]==$/;

/**
 * Compute RFC 6455 Sec-WebSocket-Accept header value from Sec-WebSocket-Key.
 */
function computeAcceptKey(secWebSocketKey) {
    return crypto
        .createHash('sha1')
        .update(secWebSocketKey + WS_GUID, 'ascii')
        .digest('base64');
}

/**
 * Unmask (or mask) a Buffer in-place using a 4-byte masking key.
 */
function applyMask(buf, maskKey) {
    const len = buf.length;
    const m0 = maskKey[0];
    const m1 = maskKey[1];
    const m2 = maskKey[2];
    const m3 = maskKey[3];
    let i = 0;
    for (; i + 3 < len; i += 4) {
        buf[i] ^= m0;
        buf[i + 1] ^= m1;
        buf[i + 2] ^= m2;
        buf[i + 3] ^= m3;
    }
    if (i < len) buf[i] ^= m0;
    if (i + 1 < len) buf[i + 1] ^= m1;
    if (i + 2 < len) buf[i + 2] ^= m2;
}

/**
 * Encode a single RFC 6455 WebSocket frame.
 */
function encodeFrame(opcode, payload, options) {
    const opts = options || {};
    const fin = opts.fin !== false;
    const mask = Boolean(opts.mask);
    const data = Buffer.isBuffer(payload)
        ? payload
        : Buffer.from(payload == null ? '' : String(payload), 'utf8');

    const len = data.length;
    let extLenBytes = 0;
    if (len >= 126 && len <= 0xffff) {
        extLenBytes = 2;
    } else if (len > 0xffff) {
        extLenBytes = 8;
    }

    const maskBytes = mask ? 4 : 0;
    const headerLen = 2 + extLenBytes + maskBytes;
    const frame = Buffer.allocUnsafe(headerLen + len);

    frame[0] = (fin ? 0x80 : 0x00) | (opcode & 0x0f);

    if (extLenBytes === 0) {
        frame[1] = (mask ? 0x80 : 0x00) | len;
    } else if (extLenBytes === 2) {
        frame[1] = (mask ? 0x80 : 0x00) | 126;
        frame.writeUInt16BE(len, 2);
    } else {
        frame[1] = (mask ? 0x80 : 0x00) | 127;
        frame.writeBigUInt64BE(BigInt(len), 2);
    }

    if (mask) {
        const maskKey = Buffer.isBuffer(opts.maskKey) && opts.maskKey.length === 4
            ? opts.maskKey
            : crypto.randomBytes(4);
        maskKey.copy(frame, 2 + extLenBytes);
        data.copy(frame, headerLen);
        applyMask(frame.subarray(headerLen), maskKey);
    } else if (len > 0) {
        data.copy(frame, headerLen);
    }

    return frame;
}

function isValidWireCloseCode(code) {
    if (code >= 1000 && code <= 1003) return true;
    if (code >= 1007 && code <= 1014) return true;
    if (code >= 3000 && code <= 4999) return true;
    return false;
}

/**
 * Compact FIFO queue of incoming Buffers supporting zero-copy peeks and exact-slice reads.
 */
class ChunkQueue {
    constructor() {
        this._chunks = [];
        this._headOffset = 0;
        this.totalLength = 0;
    }

    push(buf) {
        if (!buf || buf.length === 0) return;
        this._chunks.push(buf);
        this.totalLength += buf.length;
    }

    peekUInt8(relOffset) {
        let pos = this._headOffset + relOffset;
        for (let i = 0; i < this._chunks.length; i++) {
            const chunk = this._chunks[i];
            if (pos < chunk.length) {
                return chunk[pos];
            }
            pos -= chunk.length;
        }
        throw new RangeError('ChunkQueue peekUInt8 out of bounds');
    }

    peekBytes(relOffset, count) {
        const out = Buffer.allocUnsafe(count);
        let remaining = count;
        let outPos = 0;
        let skip = this._headOffset + relOffset;

        for (let i = 0; i < this._chunks.length && remaining > 0; i++) {
            const chunk = this._chunks[i];
            if (skip >= chunk.length) {
                skip -= chunk.length;
                continue;
            }
            const avail = chunk.length - skip;
            const take = avail < remaining ? avail : remaining;
            chunk.copy(out, outPos, skip, skip + take);
            outPos += take;
            remaining -= take;
            skip = 0;
        }
        return out;
    }

    peekUInt16BE(relOffset) {
        const b0 = this.peekUInt8(relOffset);
        const b1 = this.peekUInt8(relOffset + 1);
        return (b0 << 8) | b1;
    }

    peekUInt32BE(relOffset) {
        const b0 = this.peekUInt8(relOffset);
        const b1 = this.peekUInt8(relOffset + 1);
        const b2 = this.peekUInt8(relOffset + 2);
        const b3 = this.peekUInt8(relOffset + 3);
        return (((b0 << 24) | (b1 << 16) | (b2 << 8) | b3) >>> 0);
    }

    discard(count) {
        let remaining = count;
        this.totalLength -= count;
        while (remaining > 0 && this._chunks.length > 0) {
            const head = this._chunks[0];
            const avail = head.length - this._headOffset;
            if (avail <= remaining) {
                remaining -= avail;
                this._chunks.shift();
                this._headOffset = 0;
            } else {
                this._headOffset += remaining;
                remaining = 0;
            }
        }
    }

    consumeCopy(count) {
        if (count === 0) return Buffer.alloc(0);
        const out = Buffer.allocUnsafe(count);
        let remaining = count;
        let outPos = 0;
        this.totalLength -= count;

        while (remaining > 0 && this._chunks.length > 0) {
            const head = this._chunks[0];
            const avail = head.length - this._headOffset;
            const take = avail < remaining ? avail : remaining;
            head.copy(out, outPos, this._headOffset, this._headOffset + take);
            outPos += take;
            remaining -= take;
            if (take === avail) {
                this._chunks.shift();
                this._headOffset = 0;
            } else {
                this._headOffset += take;
            }
        }
        return out;
    }

    clear() {
        this._chunks.length = 0;
        this._headOffset = 0;
        this.totalLength = 0;
    }
}

class WebSocketConnection extends EventEmitter {
    constructor(socket, req, options) {
        super();
        const opts = options || {};
        this.socket = socket;
        this.request = req;
        this.remoteAddress = normalizeRemoteAddress(socket && socket.remoteAddress);
        this.maxPayloadBytes = typeof opts.maxPayloadBytes === 'number' && opts.maxPayloadBytes > 0
            ? opts.maxPayloadBytes
            : DEFAULT_MAX_PAYLOAD_BYTES;
        this.requireMask = opts.requireMask !== false;

        this._queue = new ChunkQueue();
        this._utf8Decoder = new TextDecoder('utf-8', { fatal: true });
        this._fragmentOpcode = null;
        this._fragments = [];
        this._fragmentTotalBytes = 0;

        this._closeSent = false;
        this._closeReceived = false;
        this._closed = false;
        this._closeTimer = null;

        this.readyState = WebSocketConnection.OPEN;

        this._onData = (chunk) => this._handleData(chunk);
        this._onEnd = () => this._handleTransportEnd();
        this._onClose = () => this._finalizeClose(1006, '');
        this._onError = (err) => this._handleSocketError(err);

        if (this.socket) {
            try {
                if (typeof this.socket.setNoDelay === 'function') {
                    this.socket.setNoDelay(true);
                }
                if (typeof this.socket.setKeepAlive === 'function') {
                    this.socket.setKeepAlive(true, 30000);
                }
            } catch (_) {
            }

            this.socket.on('data', this._onData);
            this.socket.on('end', this._onEnd);
            this.socket.on('close', this._onClose);
            this.socket.on('error', this._onError);
        }
    }

    /**
     * Feed initial trailing bytes (e.g. HTTP upgrade `head` buffer) into the frame parser.
     */
    feed(buf) {
        if (buf && buf.length > 0 && !this._closed) {
            this._handleData(buf);
        }
    }

    send(data) {
        if (typeof data === 'string') {
            return this.sendText(data);
        }
        return this.sendBinary(data);
    }

    sendText(text) {
        const buf = Buffer.isBuffer(text) ? text : Buffer.from(String(text), 'utf8');
        return this._writeFrame(OPCODE.TEXT, buf);
    }

    sendBinary(buf) {
        const data = Buffer.isBuffer(buf) ? buf : Buffer.from(buf);
        return this._writeFrame(OPCODE.BINARY, data);
    }

    ping(data) {
        const buf = data == null ? Buffer.alloc(0) : (Buffer.isBuffer(data) ? data : Buffer.from(String(data)));
        if (buf.length > 125) {
            throw new RangeError('Ping payload must be <= 125 bytes');
        }
        return this._writeFrame(OPCODE.PING, buf);
    }

    pong(data) {
        const buf = data == null ? Buffer.alloc(0) : (Buffer.isBuffer(data) ? data : Buffer.from(String(data)));
        if (buf.length > 125) {
            throw new RangeError('Pong payload must be <= 125 bytes');
        }
        return this._writeFrame(OPCODE.PONG, buf);
    }

    close(code, reason) {
        if (this._closed || this._closeSent) return;

        const closeCode = typeof code === 'number' && isValidWireCloseCode(code)
            ? code
            : CLOSE_CODE.NORMAL;
        const reasonStr = reason ? String(reason) : '';
        this._sendCloseFrame(closeCode, reasonStr);

        try {
            if (this.socket && !this.socket.destroyed) {
                this.socket.end();
            }
        } catch (_) {
        }

        if (!this._closed && !this._closeReceived && !this._closeTimer) {
            this._closeTimer = setTimeout(() => {
                this._closeTimer = null;
                this._finalizeClose(closeCode, reasonStr);
                this._destroySocket();
            }, 500);
            if (typeof this._closeTimer.unref === 'function') {
                this._closeTimer.unref();
            }
        }
    }

    _sendCloseFrame(closeCode, reason) {
        let reasonBuf = reason ? Buffer.from(String(reason), 'utf8') : Buffer.alloc(0);
        if (reasonBuf.length > 123) {
            reasonBuf = reasonBuf.subarray(0, 123);
        }
        const payload = Buffer.allocUnsafe(2 + reasonBuf.length);
        payload.writeUInt16BE(closeCode, 0);
        if (reasonBuf.length > 0) {
            reasonBuf.copy(payload, 2);
        }
        this._closeSent = true;
        this.readyState = WebSocketConnection.CLOSING;
        this._writeRaw(encodeFrame(OPCODE.CLOSE, payload));
    }

    terminate() {
        if (this._closed) return;
        this._destroySocket();
        this._finalizeClose(1006, 'Terminated');
    }

    _writeFrame(opcode, payload) {
        if (this._closed || this._closeSent || !this.socket || this.socket.destroyed || !this.socket.writable) {
            return false;
        }
        return this._writeRaw(encodeFrame(opcode, payload));
    }

    _writeRaw(frameBuf) {
        if (!this.socket || this.socket.destroyed || !this.socket.writable) {
            return false;
        }
        try {
            return this.socket.write(frameBuf);
        } catch (_) {
            return false;
        }
    }

    _handleData(chunk) {
        if (this._closed || this._closeReceived) return;
        this._queue.push(chunk);

        while (!this._closed && !this._closeReceived && this._queue.totalLength >= 2) {
            const b0 = this._queue.peekUInt8(0);
            const b1 = this._queue.peekUInt8(1);

            const fin = (b0 & 0x80) !== 0;
            const rsv = b0 & 0x70;
            const opcode = b0 & 0x0f;
            const masked = (b1 & 0x80) !== 0;
            const len7 = b1 & 0x7f;

            if (rsv !== 0) {
                this._failProtocol(CLOSE_CODE.PROTOCOL_ERROR, 'RSV bits must be 0');
                return;
            }
            if (!VALID_DATA_OR_CONTROL_OPCODES.has(opcode)) {
                this._failProtocol(CLOSE_CODE.PROTOCOL_ERROR, 'Unsupported opcode');
                return;
            }
            if (this.requireMask && !masked) {
                this._failProtocol(CLOSE_CODE.PROTOCOL_ERROR, 'Client frame must be masked');
                return;
            }

            const isControl = (opcode & 0x08) !== 0;
            if (isControl) {
                if (!fin) {
                    this._failProtocol(CLOSE_CODE.PROTOCOL_ERROR, 'Fragmented control frame');
                    return;
                }
                if (len7 > 125) {
                    this._failProtocol(CLOSE_CODE.PROTOCOL_ERROR, 'Control frame payload exceeds 125 bytes');
                    return;
                }
            }

            let headerLen = 2;
            if (len7 === 126) headerLen += 2;
            else if (len7 === 127) headerLen += 8;
            if (masked) headerLen += 4;

            if (this._queue.totalLength < headerLen) {
                return;
            }

            let payloadLen = len7;
            let maskOffset = 2;
            if (len7 === 126) {
                payloadLen = this._queue.peekUInt16BE(2);
                maskOffset = 4;
            } else if (len7 === 127) {
                const hi = this._queue.peekUInt32BE(2);
                const lo = this._queue.peekUInt32BE(6);
                if ((hi & 0x80000000) !== 0) {
                    this._failProtocol(CLOSE_CODE.PROTOCOL_ERROR, 'Invalid 64-bit length MSB');
                    return;
                }
                payloadLen = hi * 0x100000000 + lo;
                maskOffset = 10;
            }

            if (payloadLen > this.maxPayloadBytes) {
                this._failProtocol(CLOSE_CODE.MESSAGE_TOO_BIG, 'Frame payload too large');
                return;
            }
            if (!isControl && this._fragmentTotalBytes + payloadLen > this.maxPayloadBytes) {
                this._failProtocol(CLOSE_CODE.MESSAGE_TOO_BIG, 'Fragmented message too large');
                return;
            }

            if (this._queue.totalLength < headerLen + payloadLen) {
                return;
            }

            const maskKey = masked ? this._queue.peekBytes(maskOffset, 4) : null;
            this._queue.discard(headerLen);

            const payload = this._queue.consumeCopy(payloadLen);
            if (masked && payloadLen > 0) {
                applyMask(payload, maskKey);
            }

            if (isControl) {
                this._dispatchControlFrame(opcode, payload);
            } else {
                this._dispatchDataFrame(opcode, fin, payload);
            }
        }
    }

    _dispatchControlFrame(opcode, payload) {
        if (opcode === OPCODE.PING) {
            if (!this._closeSent && !this._closed) {
                this._writeRaw(encodeFrame(OPCODE.PONG, payload));
            }
            this.emit('ping', payload);
            return;
        }

        if (opcode === OPCODE.PONG) {
            this.emit('pong', payload);
            return;
        }

        if (opcode === OPCODE.CLOSE) {
            this._closeReceived = true;
            let peerCode = 1005;
            let peerReason = '';
            let replyCode = CLOSE_CODE.NORMAL;

            if (payload.length === 1) {
                replyCode = CLOSE_CODE.PROTOCOL_ERROR;
                peerCode = CLOSE_CODE.PROTOCOL_ERROR;
            } else if (payload.length >= 2) {
                peerCode = payload.readUInt16BE(0);
                if (!isValidWireCloseCode(peerCode)) {
                    replyCode = CLOSE_CODE.PROTOCOL_ERROR;
                } else {
                    replyCode = peerCode;
                }
                if (payload.length > 2) {
                    try {
                        peerReason = this._utf8Decoder.decode(payload.subarray(2));
                    } catch (_) {
                        replyCode = CLOSE_CODE.INVALID_PAYLOAD;
                        peerReason = '';
                    }
                }
            }

            if (!this._closeSent) {
                const replyBuf = Buffer.allocUnsafe(2);
                replyBuf.writeUInt16BE(replyCode, 0);
                this._closeSent = true;
                this._writeRaw(encodeFrame(OPCODE.CLOSE, replyBuf));
            }

            try {
                if (this.socket && !this.socket.destroyed) {
                    this.socket.end();
                }
            } catch (_) {
            }

            this._finalizeClose(peerCode, peerReason);
        }
    }

    _dispatchDataFrame(opcode, fin, payload) {
        if (this._closeSent) return;
        if (opcode === OPCODE.CONTINUATION) {
            if (this._fragmentOpcode === null) {
                this._failProtocol(CLOSE_CODE.PROTOCOL_ERROR, 'Unexpected continuation frame');
                return;
            }
            if (payload.length > 0) {
                this._fragments.push(payload);
                this._fragmentTotalBytes += payload.length;
            }
            if (!fin) return;

            const finalOpcode = this._fragmentOpcode;
            const fullPayload = this._fragments.length === 0
                ? Buffer.alloc(0)
                : (this._fragments.length === 1
                    ? this._fragments[0]
                    : Buffer.concat(this._fragments, this._fragmentTotalBytes));

            this._fragmentOpcode = null;
            this._fragments = [];
            this._fragmentTotalBytes = 0;

            this._deliverMessage(finalOpcode, fullPayload);
            return;
        }

        if (this._fragmentOpcode !== null) {
            this._failProtocol(CLOSE_CODE.PROTOCOL_ERROR, 'Incomplete fragmented frame sequence');
            return;
        }

        if (!fin) {
            this._fragmentOpcode = opcode;
            this._fragments = payload.length > 0 ? [payload] : [];
            this._fragmentTotalBytes = payload.length;
            return;
        }

        this._deliverMessage(opcode, payload);
    }

    _deliverMessage(opcode, fullPayload) {
        if (opcode === OPCODE.TEXT) {
            let text;
            try {
                text = this._utf8Decoder.decode(fullPayload);
            } catch (_) {
                this._failProtocol(CLOSE_CODE.INVALID_PAYLOAD, 'Invalid UTF-8 in text frame');
                return;
            }
            this.emit('message', fullPayload, false);
            this.emit('text', text);
            return;
        }

        this.emit('message', fullPayload, true);
        this.emit('binary', fullPayload);
    }

    _failProtocol(closeCode, reason) {
        if (!this._closed && !this._closeSent) {
            this._sendCloseFrame(closeCode, reason);
        }
        this._finalizeClose(closeCode, reason);
        this._destroySocket();
    }

    _handleTransportEnd() {
        if (!this._closed && !this._closeSent) {
            try {
                if (this.socket && !this.socket.destroyed) {
                    this.socket.end();
                }
            } catch (_) {
            }
        }
    }

    _handleSocketError(err) {
        if (this.listenerCount('error') > 0) {
            this.emit('error', err);
        }
        this._destroySocket();
        this._finalizeClose(1006, err && err.message ? err.message : 'Socket error');
    }

    _destroySocket() {
        try {
            if (this.socket && !this.socket.destroyed) {
                this.socket.destroy();
            }
        } catch (_) {
        }
    }

    _finalizeClose(code, reason) {
        if (this._closed) return;
        this._closed = true;
        this.readyState = WebSocketConnection.CLOSED;

        if (this._closeTimer) {
            clearTimeout(this._closeTimer);
            this._closeTimer = null;
        }

        this._queue.clear();
        this._fragments = [];
        this._fragmentTotalBytes = 0;

        if (this.socket) {
            this.socket.removeListener('data', this._onData);
            this.socket.removeListener('end', this._onEnd);
            this.socket.removeListener('close', this._onClose);
            this.socket.removeListener('error', this._onError);
        }

        this.emit('close', code, reason);
    }
}

WebSocketConnection.OPEN = 1;
WebSocketConnection.CLOSING = 2;
WebSocketConnection.CLOSED = 3;

function normalizeRemoteAddress(addr) {
    if (!addr) return 'unknown';
    const clean = String(addr).trim();
    if (clean.startsWith('::ffff:')) {
        return clean.slice(7);
    }
    return clean;
}

function rejectUpgrade(socket, statusCode, statusText, extraHeaders) {
    try {
        if (socket && !socket.destroyed && socket.writable) {
            let resp = `HTTP/1.1 ${statusCode} ${statusText}\r\nConnection: close\r\nContent-Length: 0\r\n`;
            if (extraHeaders) {
                for (const [k, v] of Object.entries(extraHeaders)) {
                    resp += `${k}: ${v}\r\n`;
                }
            }
            resp += '\r\n';
            socket.end(resp);
        } else if (socket && !socket.destroyed) {
            socket.destroy();
        }
    } catch (_) {
        try {
            if (socket && !socket.destroyed) socket.destroy();
        } catch (__) {
        }
    }
}

class WebSocketServer extends EventEmitter {
    constructor(options) {
        super();
        const opts = options || {};
        this.maxPayloadBytes = typeof opts.maxPayloadBytes === 'number' && opts.maxPayloadBytes > 0
            ? opts.maxPayloadBytes
            : DEFAULT_MAX_PAYLOAD_BYTES;
        this.clients = new Set();
    }

    /**
     * Validate and complete an HTTP/1.1 Upgrade request into a WebSocketConnection.
     * Returns the WebSocketConnection or null if the upgrade request was invalid/rejected.
     */
    handleUpgrade(req, socket, head) {
        if (!socket || socket.destroyed || !socket.writable) {
            return null;
        }

        const earlyErrorGuard = () => {};
        socket.on('error', earlyErrorGuard);

        if (!req || req.method !== 'GET') {
            rejectUpgrade(socket, 405, 'Method Not Allowed');
            return null;
        }

        const headers = req.headers || {};
        const upgradeHdr = typeof headers.upgrade === 'string' ? headers.upgrade.trim().toLowerCase() : '';
        const connHdr = typeof headers.connection === 'string' ? headers.connection.toLowerCase() : '';
        const hasUpgradeToken = connHdr.split(',').some((t) => t.trim() === 'upgrade');

        if (upgradeHdr !== 'websocket' || !hasUpgradeToken) {
            rejectUpgrade(socket, 400, 'Bad Request');
            return null;
        }

        const version = typeof headers['sec-websocket-version'] === 'string'
            ? headers['sec-websocket-version'].trim()
            : '';
        if (version !== '13') {
            rejectUpgrade(socket, 426, 'Upgrade Required', { 'Sec-WebSocket-Version': '13' });
            return null;
        }

        const rawKey = typeof headers['sec-websocket-key'] === 'string'
            ? headers['sec-websocket-key'].trim()
            : '';
        if (!rawKey || /[\r\n]/.test(rawKey) || !VALID_WS_KEY_RE.test(rawKey)) {
            rejectUpgrade(socket, 400, 'Bad Request');
            return null;
        }

        const acceptKey = computeAcceptKey(rawKey);
        const responseHeaders =
            'HTTP/1.1 101 Switching Protocols\r\n' +
            'Upgrade: websocket\r\n' +
            'Connection: Upgrade\r\n' +
            `Sec-WebSocket-Accept: ${acceptKey}\r\n\r\n`;

        try {
            socket.write(responseHeaders, 'ascii');
        } catch (_) {
            try { socket.destroy(); } catch (__) {}
            return null;
        }

        socket.removeListener('error', earlyErrorGuard);

        const ws = new WebSocketConnection(socket, req, {
            maxPayloadBytes: this.maxPayloadBytes,
            requireMask: true
        });
        this.clients.add(ws);
        ws.once('close', () => {
            this.clients.delete(ws);
        });

        this.emit('connection', ws, req);

        if (head && head.length > 0) {
            ws.feed(head);
        }

        return ws;
    }

    closeAll(code, reason) {
        for (const ws of Array.from(this.clients)) {
            ws.close(code, reason);
        }
    }
}

module.exports = {
    OPCODE,
    CLOSE_CODE,
    computeAcceptKey,
    applyMask,
    encodeFrame,
    rejectUpgrade,
    WebSocketConnection,
    WebSocketServer
};
