import {
  OPCODE,
  clampInt16,
  decodeServerPacket,
  encodeAuth,
  encodeConfig,
  encodeKey,
  encodeMouseButton,
  encodeMouseMove,
  encodePing,
  encodeSpecial,
  encodeTextPackets,
  encodeTokenAuth,
  encodeTrustRequest,
  encodeWheel
} from './transport-ws.js';

export const BLE_SERVICE_UUID = '7d2e0001-8a4c-4f1b-9c3a-5e7f1a2b3c4d';
export const BLE_RX_CHAR_UUID = '7d2e0002-8a4c-4f1b-9c3a-5e7f1a2b3c4d';
export const BLE_TX_CHAR_UUID = '7d2e0003-8a4c-4f1b-9c3a-5e7f1a2b3c4d';
const BLE_MAX_PACKET_BYTES = 18;

export class BleTransport {
  constructor(handlers = {}) {
    this.id = 'ble';
    this.label = 'Bluetooth LE';
    this._handlers = handlers;
    this._device = null;
    this._server = null;
    this._rxChar = null;
    this._txChar = null;
    this._queue = [];
    this._draining = false;
    this._pendingMoveX = 0;
    this._pendingMoveY = 0;
    this._hasPendingMove = false;
    this._pendingWheelX = 0;
    this._pendingWheelY = 0;
    this._pendingWheelZoom = false;
    this._hasPendingWheel = false;
    this._gotAuthNotify = false;
    this._opened = false;
    this._pendingPackets = [];
    this._authReadTimer = null;
    this._onDisconnectedBound = () => this._handleRemoteDisconnect();
    this._onTxNotifyBound = (ev) => this._handleTxNotify(ev);
  }

  static isSupported() {
    return typeof navigator !== 'undefined' &&
      Boolean(navigator.bluetooth && typeof navigator.bluetooth.requestDevice === 'function');
  }

  isConnected() {
    return Boolean(this._device?.gatt?.connected && this._rxChar && this._txChar);
  }

  async connect() {
    if (!BleTransport.isSupported()) {
      const err = new Error('Web Bluetooth is not supported in this browser. Use Android Chrome or switch to Wi-Fi / BT Tethering.');
      this._handlers.onError?.(err.message);
      throw err;
    }

    this.disconnect();

    let device;
    try {
      device = await navigator.bluetooth.requestDevice({
        filters: [{ services: [BLE_SERVICE_UUID] }]
      });
    } catch (err) {
      const msg = err?.name === 'NotFoundError'
        ? 'No MobKey Bluetooth device selected (ensure PC Bluetooth adapter supports Peripheral role, or use BT Tethering).'
        : (err?.message || 'Bluetooth pairing cancelled.');
      this._handlers.onError?.(msg);
      throw err;
    }

    this._device = device;
    device.addEventListener('gattserverdisconnected', this._onDisconnectedBound);

    try {
      const server = await device.gatt.connect();
      this._server = server;

      const service = await server.getPrimaryService(BLE_SERVICE_UUID);
      const rxChar = await service.getCharacteristic(BLE_RX_CHAR_UUID);
      const txChar = await service.getCharacteristic(BLE_TX_CHAR_UUID);

      this._rxChar = rxChar;
      this._txChar = txChar;

      txChar.addEventListener('characteristicvaluechanged', this._onTxNotifyBound);
      await txChar.startNotifications();

      this._opened = true;
      this._handlers.onOpen?.();

      while (this._pendingPackets.length > 0) {
        const queuedPkt = this._pendingPackets.shift();
        this._handlers.onPacket?.(queuedPkt);
      }

      // Fallback status check in case initial NeedPin notification occurred during subscription setup
      this._authReadTimer = setTimeout(() => {
        this._authReadTimer = null;
        if (!this._gotAuthNotify && this.isConnected() && this._txChar?.properties?.read) {
          this._txChar.readValue()
            .then((val) => {
              if (this._gotAuthNotify || !this.isConnected()) return;
              const pkt = decodeServerPacket(val);
              if (pkt) {
                if (pkt.type === 'auth') this._gotAuthNotify = true;
                this._handlers.onPacket?.(pkt);
              }
            })
            .catch(() => {});
        }
      }, 250);
    } catch (err) {
      this.disconnect();
      const msg = `Bluetooth GATT setup failed: ${err?.message || 'Connection error'}`;
      this._handlers.onError?.(msg);
      throw err;
    }
  }

  disconnect() {
    this._resetQueues();

    const txChar = this._txChar;
    this._txChar = null;
    this._rxChar = null;
    if (txChar) {
      txChar.removeEventListener('characteristicvaluechanged', this._onTxNotifyBound);
      try { txChar.stopNotifications().catch(() => {}); } catch {}
    }

    const device = this._device;
    this._device = null;
    this._server = null;
    if (device) {
      device.removeEventListener('gattserverdisconnected', this._onDisconnectedBound);
      try {
        if (device.gatt?.connected) {
          device.gatt.disconnect();
        }
      } catch {}
    }
  }

  _handleRemoteDisconnect() {
    const hadDevice = Boolean(this._device);
    this.disconnect();
    if (hadDevice) {
      this._handlers.onClose?.({ code: 1006, reason: 'Bluetooth disconnected', wasClean: false });
    }
  }

  _handleTxNotify(event) {
    const view = event?.target?.value;
    if (!view) return;
    const pkt = decodeServerPacket(view);
    if (pkt) {
      if (pkt.type === 'auth') this._gotAuthNotify = true;
      if (!this._opened) {
        this._pendingPackets.push(pkt);
      } else {
        this._handlers.onPacket?.(pkt);
      }
    }
  }

  _resetQueues() {
    if (this._authReadTimer) {
      clearTimeout(this._authReadTimer);
      this._authReadTimer = null;
    }
    this._queue.length = 0;
    this._pendingMoveX = 0;
    this._pendingMoveY = 0;
    this._hasPendingMove = false;
    this._pendingWheelX = 0;
    this._pendingWheelY = 0;
    this._pendingWheelZoom = false;
    this._hasPendingWheel = false;
    this._gotAuthNotify = false;
    this._opened = false;
    this._pendingPackets.length = 0;
    this._draining = false;
  }

  _enqueue(bytes, withoutResponse = false, droppable = false) {
    if (!this.isConnected()) return;
    if (this._queue.length >= 120) {
      const idx = this._queue.findIndex((item) => item.droppable);
      if (idx >= 0) {
        this._queue.splice(idx, 1);
      } else if (droppable) {
        return;
      }
    }
    this._queue.push({ bytes, withoutResponse, droppable });
    this._scheduleDrain();
  }

  _scheduleDrain() {
    if (this._draining) return;
    this._draining = true;
    this._drain();
  }

  async _drain() {
    try {
      while (this.isConnected()) {
        let next = null;
        if (this._queue.length > 0) {
          next = this._queue.shift();
        } else if (this._hasPendingMove) {
          const dx = clampInt16(this._pendingMoveX);
          const dy = clampInt16(this._pendingMoveY);
          this._pendingMoveX -= dx;
          this._pendingMoveY -= dy;
          if (this._pendingMoveX === 0 && this._pendingMoveY === 0) {
            this._hasPendingMove = false;
          }
          if (dx === 0 && dy === 0) continue;
          next = { bytes: encodeMouseMove(dx, dy), withoutResponse: true };
        } else if (this._hasPendingWheel) {
          const dx = clampInt16(this._pendingWheelX);
          const dy = clampInt16(this._pendingWheelY);
          const zoom = this._pendingWheelZoom;
          this._pendingWheelX -= dx;
          this._pendingWheelY -= dy;
          if (this._pendingWheelX === 0 && this._pendingWheelY === 0) {
            this._hasPendingWheel = false;
            this._pendingWheelZoom = false;
          }
          if (dx === 0 && dy === 0) continue;
          next = { bytes: encodeWheel(dx, dy, zoom), withoutResponse: true };
        }

        if (!next) break;
        await this._writeCharacteristic(next.bytes, next.withoutResponse);
      }
    } catch (err) {
      if (this.isConnected()) {
        this._handlers.onError?.(`BLE write error: ${err?.message || 'failed'}`);
      }
    } finally {
      this._draining = false;
      if (this.isConnected() && (this._queue.length > 0 || this._hasPendingMove || this._hasPendingWheel)) {
        this._scheduleDrain();
      }
    }
  }

  async _writeCharacteristic(bytes, preferWithoutResponse) {
    const rx = this._rxChar;
    if (!rx || !this.isConnected()) return;
    const props = rx.properties || {};

    if (preferWithoutResponse && props.writeWithoutResponse && typeof rx.writeValueWithoutResponse === 'function') {
      await rx.writeValueWithoutResponse(bytes);
      return;
    }
    if (!preferWithoutResponse && props.write && typeof rx.writeValueWithResponse === 'function') {
      await rx.writeValueWithResponse(bytes);
      return;
    }
    if (typeof rx.writeValueWithoutResponse === 'function' && props.writeWithoutResponse) {
      await rx.writeValueWithoutResponse(bytes);
      return;
    }
    if (typeof rx.writeValueWithResponse === 'function' && props.write) {
      await rx.writeValueWithResponse(bytes);
      return;
    }
    await rx.writeValue(bytes);
  }

  sendMouseMove(dx, dy) {
    if (!this.isConnected()) return;
    const rx = Number.isFinite(dx) ? Math.round(dx) : 0;
    const ry = Number.isFinite(dy) ? Math.round(dy) : 0;
    if (rx === 0 && ry === 0) return;
    this._pendingMoveX += rx;
    this._pendingMoveY += ry;
    this._hasPendingMove = true;
    this._scheduleDrain();
  }

  sendMouseButton(btn, action) {
    this._enqueue(encodeMouseButton(btn, action), false, false);
  }

  sendWheel(dx, dy, ctrlZoom = false) {
    if (!this.isConnected()) return;
    const rx = Number.isFinite(dx) ? Math.round(dx) : 0;
    const ry = Number.isFinite(dy) ? Math.round(dy) : 0;
    if (rx === 0 && ry === 0) return;
    const zoom = Boolean(ctrlZoom);
    if (this._hasPendingWheel && this._pendingWheelZoom !== zoom) {
      const fx = clampInt16(this._pendingWheelX);
      const fy = clampInt16(this._pendingWheelY);
      const prevZoom = this._pendingWheelZoom;
      this._pendingWheelX = 0;
      this._pendingWheelY = 0;
      this._hasPendingWheel = false;
      this._pendingWheelZoom = false;
      if (fx !== 0 || fy !== 0) {
        this._enqueue(encodeWheel(fx, fy, prevZoom), true, true);
      }
    }
    this._pendingWheelX += rx;
    this._pendingWheelY += ry;
    this._pendingWheelZoom = zoom;
    this._hasPendingWheel = true;
    this._scheduleDrain();
  }

  sendKey(vk, action, mods = 0) {
    this._enqueue(encodeKey(vk, action, mods), false, false);
  }

  sendText(text) {
    for (const pkt of encodeTextPackets(text, BLE_MAX_PACKET_BYTES)) {
      this._enqueue(pkt, false, false);
    }
  }

  sendSpecial(code) {
    this._enqueue(encodeSpecial(code), false, false);
  }

  sendConfig(smoothingPct) {
    if (!this.isConnected()) return;
    const pkt = encodeConfig(smoothingPct);
    const existing = this._queue.find((item) => item.bytes?.[0] === OPCODE.CONFIG);
    if (existing) {
      existing.bytes = pkt;
      this._scheduleDrain();
      return;
    }
    this._enqueue(pkt, false, false);
  }

  sendAuth(pin, deviceName) {
    this._enqueue(encodeAuth(pin, deviceName, BLE_MAX_PACKET_BYTES), false, false);
  }

  sendTokenAuth(tokenBytes, deviceName) {
    this._enqueue(encodeTokenAuth(tokenBytes, deviceName, BLE_MAX_PACKET_BYTES), false, false);
  }

  sendTrustRequest(deviceName) {
    this._enqueue(encodeTrustRequest(deviceName, BLE_MAX_PACKET_BYTES), false, false);
  }

  sendPing(seq) {
    this._enqueue(encodePing(seq), true, true);
  }
}
