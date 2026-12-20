const textEncoder = new TextEncoder();

export const OPCODE = Object.freeze({
  MOUSE_MOVE: 0x01,
  MOUSE_BUTTON: 0x02,
  WHEEL: 0x03,
  KEY: 0x04,
  TEXT: 0x05,
  SPECIAL: 0x06,
  CONFIG: 0x07,
  GAMEPAD: 0x08,
  GAMEPAD_ENABLE: 0x09,
  AUTH: 0x10,
  PING: 0x11,
  AUTH_TOKEN: 0x12,
  TRUST_REQUEST: 0x13,
  AUTH_STATUS: 0x80,
  PONG: 0x81,
  NOTICE: 0x82,
  TRUST_TOKEN: 0x83
});

export const AUTH_STATUS = Object.freeze({
  NEED_PIN: 0,
  OK: 1,
  BAD_PIN: 2,
  LOCKED_OUT: 3
});

export function clampInt16(value) {
  const n = Math.round(value);
  if (Number.isNaN(n)) return 0;
  if (n < -32768) return -32768;
  if (n > 32767) return 32767;
  return n;
}

export function encodeMouseMove(dx, dy) {
  const buf = new Uint8Array(5);
  const view = new DataView(buf.buffer);
  view.setUint8(0, OPCODE.MOUSE_MOVE);
  view.setInt16(1, clampInt16(dx), true);
  view.setInt16(3, clampInt16(dy), true);
  return buf;
}

export function encodeMouseButton(btn, action) {
  return new Uint8Array([OPCODE.MOUSE_BUTTON, btn & 0xff, action & 0xff]);
}

export function encodeWheel(dx, dy, ctrlZoom = false) {
  const buf = new Uint8Array(6);
  const view = new DataView(buf.buffer);
  view.setUint8(0, OPCODE.WHEEL);
  view.setInt16(1, clampInt16(dx), true);
  view.setInt16(3, clampInt16(dy), true);
  view.setUint8(5, ctrlZoom ? 1 : 0);
  return buf;
}

export function encodeKey(vk, action, mods = 0) {
  const buf = new Uint8Array(5);
  const view = new DataView(buf.buffer);
  view.setUint8(0, OPCODE.KEY);
  view.setUint16(1, vk & 0xffff, true);
  view.setUint8(3, action & 0xff);
  view.setUint8(4, mods & 0x0f);
  return buf;
}

export function encodeSpecial(code) {
  return new Uint8Array([OPCODE.SPECIAL, code & 0xff]);
}

export function encodeConfig(smoothingPct) {
  const n = Number(smoothingPct);
  const clamped = Number.isFinite(n) ? Math.max(0, Math.min(100, Math.round(n))) : 55;
  return new Uint8Array([OPCODE.CONFIG, clamped]);
}

export function encodeGamepadState(buttons, lt, rt, lx, ly, rx, ry) {
  const buf = new Uint8Array(13);
  const view = new DataView(buf.buffer);
  view.setUint8(0, OPCODE.GAMEPAD);
  view.setUint16(1, buttons & 0xffff, true);
  view.setUint8(3, Math.max(0, Math.min(255, Math.round(lt))) & 0xff);
  view.setUint8(4, Math.max(0, Math.min(255, Math.round(rt))) & 0xff);
  view.setInt16(5, clampInt16(lx), true);
  view.setInt16(7, clampInt16(ly), true);
  view.setInt16(9, clampInt16(rx), true);
  view.setInt16(11, clampInt16(ry), true);
  return buf;
}

export function encodeGamepadEnable(enabled) {
  return new Uint8Array([OPCODE.GAMEPAD_ENABLE, enabled ? 1 : 0]);
}

export function encodePing(seq) {
  const buf = new Uint8Array(5);
  const view = new DataView(buf.buffer);
  view.setUint8(0, OPCODE.PING);
  view.setUint32(1, seq >>> 0, true);
  return buf;
}

/**
 * Encodes UTF-8 text into [0x05, ...utf8] packets, splitting cleanly on Unicode
 * codepoint boundaries so every emitted packet is <= maxPacketBytes.
 */
export function encodeTextPackets(text, maxPacketBytes = 4096) {
  if (!text) return [];
  const maxPayload = Math.max(4, maxPacketBytes - 1);
  const packets = [];
  let chunk = [];

  for (const codePoint of text) {
    const encoded = textEncoder.encode(codePoint);
    if (chunk.length + encoded.length > maxPayload && chunk.length > 0) {
      const pkt = new Uint8Array(1 + chunk.length);
      pkt[0] = OPCODE.TEXT;
      pkt.set(chunk, 1);
      packets.push(pkt);
      chunk = [];
    }
    for (let i = 0; i < encoded.length; i++) {
      chunk.push(encoded[i]);
    }
  }

  if (chunk.length > 0) {
    const pkt = new Uint8Array(1 + chunk.length);
    pkt[0] = OPCODE.TEXT;
    pkt.set(chunk, 1);
    packets.push(pkt);
  }

  return packets;
}

/**
 * Encodes Auth packet [0x10, ...utf8 "pin|deviceName"] with codepoint-safe truncation
 * to fit within maxPacketBytes (e.g., 18 bytes for BLE ATT MTU safety).
 */
export function encodeAuth(pin, deviceName, maxPacketBytes = 64) {
  const cleanPin = String(pin ?? '').replace(/[^0-9]/g, '').slice(0, 6);
  const cleanName = String(deviceName ?? 'Phone')
    .replace(/[\r\n|]/g, ' ')
    .trim() || 'Phone';

  const prefix = `${cleanPin}|`;
  const prefixBytes = textEncoder.encode(prefix);
  const maxNameBytes = Math.max(0, maxPacketBytes - 1 - prefixBytes.length);

  const nameBytes = [];
  for (const cp of cleanName) {
    const encoded = textEncoder.encode(cp);
    if (nameBytes.length + encoded.length > maxNameBytes) break;
    for (let i = 0; i < encoded.length; i++) {
      nameBytes.push(encoded[i]);
    }
  }

  const pkt = new Uint8Array(1 + prefixBytes.length + nameBytes.length);
  pkt[0] = OPCODE.AUTH;
  pkt.set(prefixBytes, 1);
  pkt.set(nameBytes, 1 + prefixBytes.length);
  return pkt;
}

export function bytesToHex(bytes) {
  let out = '';
  for (let i = 0; i < bytes.length; i++) {
    out += bytes[i].toString(16).padStart(2, '0');
  }
  return out;
}

export function hexToBytes(hex) {
  if (typeof hex !== 'string' || hex.length === 0 || (hex.length & 1) !== 0 || !/^[0-9a-fA-F]+$/.test(hex)) {
    return null;
  }
  const out = new Uint8Array(hex.length / 2);
  for (let i = 0; i < out.length; i++) {
    out[i] = Number.parseInt(hex.slice(i * 2, i * 2 + 2), 16);
  }
  return out;
}

function encodeTruncatedName(deviceName, maxBytes) {
  if (maxBytes <= 0) return [];
  const cleanName = String(deviceName ?? 'Phone')
    .replace(/[\r\n\0|]/g, ' ')
    .trim() || 'Phone';
  const nameBytes = [];
  for (const cp of cleanName) {
    const encoded = textEncoder.encode(cp);
    if (nameBytes.length + encoded.length > maxBytes) break;
    for (let i = 0; i < encoded.length; i++) {
      nameBytes.push(encoded[i]);
    }
  }
  return nameBytes;
}

/**
 * Encodes Token Auth packet [0x12, ...16-byte token, ...optional utf8 deviceName].
 * For BLE (maxPacketBytes = 18), emits exactly 17 bytes [0x12, ...16-byte token].
 */
export function encodeTokenAuth(tokenBytes, deviceName = '', maxPacketBytes = 64) {
  if (!(tokenBytes instanceof Uint8Array) || tokenBytes.length !== 16) {
    throw new Error('Invalid trust token');
  }
  const maxNameBytes = maxPacketBytes <= 18 ? 0 : Math.max(0, maxPacketBytes - 1 - 16);
  const nameBytes = deviceName ? encodeTruncatedName(deviceName, maxNameBytes) : [];
  const pkt = new Uint8Array(1 + 16 + nameBytes.length);
  pkt[0] = OPCODE.AUTH_TOKEN;
  pkt.set(tokenBytes, 1);
  if (nameBytes.length > 0) {
    pkt.set(nameBytes, 17);
  }
  return pkt;
}

/**
 * Encodes Trust Request packet [0x13, ...optional utf8 deviceName].
 */
export function encodeTrustRequest(deviceName = 'Phone', maxPacketBytes = 64) {
  const maxNameBytes = Math.max(0, maxPacketBytes - 1);
  const nameBytes = encodeTruncatedName(deviceName, maxNameBytes);
  const pkt = new Uint8Array(1 + nameBytes.length);
  pkt[0] = OPCODE.TRUST_REQUEST;
  if (nameBytes.length > 0) {
    pkt.set(nameBytes, 1);
  }
  return pkt;
}

export function decodeServerPacket(bufferOrView) {
  const view = bufferOrView instanceof DataView
    ? bufferOrView
    : new DataView(bufferOrView.buffer, bufferOrView.byteOffset, bufferOrView.byteLength);

  if (view.byteLength < 1) return null;
  const op = view.getUint8(0);

  if (op === OPCODE.AUTH_STATUS) {
    let serverId = '';
    if (view.byteLength >= 11) {
      const sidBytes = new Uint8Array(view.buffer, view.byteOffset + 3, 8);
      serverId = bytesToHex(sidBytes);
    }
    return {
      type: 'auth',
      status: view.byteLength >= 2 ? view.getUint8(1) : AUTH_STATUS.NEED_PIN,
      detail: view.byteLength >= 3 ? view.getUint8(2) : 0,
      serverId
    };
  }
  if (op === OPCODE.TRUST_TOKEN && view.byteLength >= 17) {
    const raw = new Uint8Array(view.buffer, view.byteOffset + 1, 16);
    return {
      type: 'trustToken',
      token: new Uint8Array(raw)
    };
  }
  if (op === OPCODE.PONG && view.byteLength >= 5) {
    return {
      type: 'pong',
      seq: view.getUint32(1, true)
    };
  }
  if (op === OPCODE.NOTICE) {
    return {
      type: 'notice',
      code: view.byteLength >= 2 ? view.getUint8(1) : 0
    };
  }
  return null;
}

export function buildWssUrl(endpoint) {
  let raw = String(endpoint || '').trim();
  raw = raw.replace(/^wss?:\/\//i, '').replace(/^https?:\/\//i, '').replace(/\/.*$/, '');
  if (!raw) {
    throw new Error('Enter PC IP address or hostname');
  }

  let host = raw;
  let port = '8443';

  if (raw.startsWith('[')) {
    const closeIdx = raw.indexOf(']');
    if (closeIdx === -1) throw new Error('Invalid IPv6 host');
    host = raw.slice(0, closeIdx + 1);
    const rest = raw.slice(closeIdx + 1);
    if (rest.startsWith(':')) {
      port = rest.slice(1) || '8443';
    }
  } else {
    const colonIdx = raw.lastIndexOf(':');
    if (colonIdx > 0) {
      host = raw.slice(0, colonIdx);
      port = raw.slice(colonIdx + 1) || '8443';
    }
  }

  if (!/^\d+$/.test(port)) {
    throw new Error('Port must be numeric');
  }
  return `wss://${host}:${port}/ws`;
}

export class WsTransport {
  constructor(handlers = {}) {
    this.id = 'ws';
    this.label = 'Wi-Fi / WSS';
    this._handlers = handlers;
    this._ws = null;
    this._connectTimer = null;
    this._cancelPendingConnect = null;

    // Pre-allocated buffers avoid per-frame GC churn at 120Hz+
    this._moveBuf = new Uint8Array(5);
    this._moveView = new DataView(this._moveBuf.buffer);
    this._moveView.setUint8(0, OPCODE.MOUSE_MOVE);

    this._wheelBuf = new Uint8Array(6);
    this._wheelView = new DataView(this._wheelBuf.buffer);
    this._wheelView.setUint8(0, OPCODE.WHEEL);
  }

  isConnected() {
    return Boolean(this._ws && this._ws.readyState === WebSocket.OPEN);
  }

  connect({ endpoint }) {
    this.disconnect();

    let url;
    try {
      url = buildWssUrl(endpoint);
    } catch (err) {
      this._handlers.onError?.(err.message);
      return Promise.reject(err);
    }

    return new Promise((resolve, reject) => {
      let settled = false;
      const ws = new WebSocket(url);
      ws.binaryType = 'arraybuffer';
      this._ws = ws;

      this._cancelPendingConnect = () => {
        if (!settled) {
          settled = true;
          this._cancelPendingConnect = null;
          reject(new Error('Connection cancelled'));
        }
      };

      this._connectTimer = setTimeout(() => {
        if (!settled && ws.readyState !== WebSocket.OPEN) {
          settled = true;
          this._cancelPendingConnect = null;
          try { ws.close(); } catch {}
          const msg = `Connection timed out (${url}). Verify PC IP, firewall, and trusted CA.`;
          this._handlers.onError?.(msg);
          reject(new Error(msg));
        }
      }, 8000);

      ws.onopen = () => {
        if (this._connectTimer) {
          clearTimeout(this._connectTimer);
          this._connectTimer = null;
        }
        settled = true;
        this._cancelPendingConnect = null;
        this._handlers.onOpen?.();
        resolve();
      };

      ws.onmessage = (event) => {
        if (event.data instanceof ArrayBuffer) {
          const pkt = decodeServerPacket(new Uint8Array(event.data));
          if (pkt) this._handlers.onPacket?.(pkt);
        }
      };

      ws.onerror = () => {
        if (!settled) {
          if (this._connectTimer) {
            clearTimeout(this._connectTimer);
            this._connectTimer = null;
          }
          settled = true;
          this._cancelPendingConnect = null;
          const msg = `Cannot open ${url}. Ensure MobKey is running and Root CA (:8440/setup) is installed.`;
          this._handlers.onError?.(msg);
          reject(new Error(msg));
        }
      };

      ws.onclose = (ev) => {
        if (this._connectTimer) {
          clearTimeout(this._connectTimer);
          this._connectTimer = null;
        }
        if (this._ws === ws) {
          this._ws = null;
        }
        if (!settled) {
          settled = true;
          this._cancelPendingConnect = null;
          const msg = `Connection closed (${ev.code || 1006}). Check Root CA or PC server.`;
          this._handlers.onError?.(msg);
          reject(new Error(msg));
          return;
        }
        this._handlers.onClose?.({ code: ev.code, reason: ev.reason, wasClean: ev.wasClean });
      };
    });
  }

  disconnect() {
    if (this._connectTimer) {
      clearTimeout(this._connectTimer);
      this._connectTimer = null;
    }
    const cancel = this._cancelPendingConnect;
    this._cancelPendingConnect = null;
    const ws = this._ws;
    this._ws = null;
    if (ws) {
      ws.onopen = null;
      ws.onmessage = null;
      ws.onerror = null;
      ws.onclose = null;
      try {
        if (ws.readyState === WebSocket.OPEN || ws.readyState === WebSocket.CONNECTING) {
          ws.close(1000, 'Client disconnect');
        }
      } catch {}
    }
    if (cancel) cancel();
  }

  _send(bytes) {
    if (!this._ws || this._ws.readyState !== WebSocket.OPEN) return false;
    try {
      this._ws.send(bytes);
      return true;
    } catch {
      return false;
    }
  }

  sendMouseMove(dx, dy) {
    const x = clampInt16(dx);
    const y = clampInt16(dy);
    if (x === 0 && y === 0) return;
    this._moveView.setInt16(1, x, true);
    this._moveView.setInt16(3, y, true);
    this._send(this._moveBuf);
  }

  sendMouseButton(btn, action) {
    this._send(encodeMouseButton(btn, action));
  }

  sendWheel(dx, dy, ctrlZoom = false) {
    const x = clampInt16(dx);
    const y = clampInt16(dy);
    if (x === 0 && y === 0) return;
    this._wheelView.setInt16(1, x, true);
    this._wheelView.setInt16(3, y, true);
    this._wheelView.setUint8(5, ctrlZoom ? 1 : 0);
    this._send(this._wheelBuf);
  }

  sendKey(vk, action, mods = 0) {
    this._send(encodeKey(vk, action, mods));
  }

  sendText(text) {
    for (const pkt of encodeTextPackets(text, 4096)) {
      this._send(pkt);
    }
  }

  sendSpecial(code) {
    this._send(encodeSpecial(code));
  }

  sendConfig(smoothingPct) {
    this._send(encodeConfig(smoothingPct));
  }

  sendAuth(pin, deviceName) {
    this._send(encodeAuth(pin, deviceName, 64));
  }

  sendTokenAuth(tokenBytes, deviceName) {
    this._send(encodeTokenAuth(tokenBytes, deviceName, 64));
  }

  sendTrustRequest(deviceName) {
    this._send(encodeTrustRequest(deviceName, 64));
  }

  sendPing(seq) {
    this._send(encodePing(seq));
  }
}
