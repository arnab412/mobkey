const TAP_MAX_DURATION_MS = 230;
const TAP_MAX_DIST_PX = 9;
const TWO_TAP_MAX_DIST_PX = 14;
const DOUBLE_TAP_WINDOW_MS = 175;
const DRAG_HOLD_MS = 160;
const DRAG_MOVE_THRESHOLD_PX = 6;

const MOVE_SPEED_TAU_MS = 24;
const SCROLL_SPEED_TAU_MS = 32;
const INERTIA_TAU_MS = 220;
const INERTIA_START_MIN_VEL = 0.14;
const INERTIA_STOP_VEL = 0.04;
const INERTIA_MAX_VEL = 18;
const INERTIA_STALE_MS = 120;

const MOD_VKS = Object.freeze([
  [1, 0x11], // Ctrl
  [2, 0x12], // Alt
  [4, 0x10], // Shift
  [8, 0x5b]  // Win
]);

function oneEuroAlpha(dtMs, cutoffHz) {
  if (!(cutoffHz > 0) || !(dtMs > 0)) return 1;
  const te = dtMs * 0.001;
  const tau = 1 / (2 * Math.PI * cutoffHz);
  return 1 / (1 + tau / te);
}

function getEventTime(ev, fallbackTime) {
  if (ev && typeof ev.timeStamp === 'number' && Number.isFinite(ev.timeStamp) && ev.timeStamp > 0) {
    return ev.timeStamp;
  }
  if (typeof fallbackTime === 'number' && Number.isFinite(fallbackTime) && fallbackTime > 0) {
    return fallbackTime;
  }
  return performance.now();
}

export class TrackpadController {
  constructor({ surface, touchRipple, dragBadge, mouseButtons, getTransport, isAuthenticated, getSettings, getModMask, consumeMods, vibrate }) {
    this._surface = surface;
    this._touchRipple = touchRipple ?? surface?.querySelector?.('#touch-ripple') ?? null;
    this._dragBadge = dragBadge ?? null;
    this._mouseButtons = mouseButtons ?? [];
    this._getTransport = getTransport;
    this._isAuthenticated = isAuthenticated;
    this._getSettings = getSettings;
    this._getModMask = getModMask ?? (() => 0);
    this._consumeMods = consumeMods ?? (() => 0);
    this._vibrate = vibrate;

    this._pointers = new Map();
    this._btnPointers = new Map();
    this._dragModMask = 0;
    this._maxPointers = 0;
    this._gestureMode = 'none';
    this._surfaceRect = null;

    this._remX = 0;
    this._remY = 0;
    this._lastMoveTime = 0;
    this._emaSpeed = 0;
    this._rawX = 0;
    this._rawY = 0;
    this._filtX = 0;
    this._filtY = 0;
    this._pendingMoveFlush = false;

    this._twoStartMid = { x: 0, y: 0 };
    this._twoPrevMid = { x: 0, y: 0 };
    this._twoStartDist = 0;
    this._twoPrevDist = 0;
    this._filtMidX = 0;
    this._filtMidY = 0;
    this._lastScrollTime = 0;
    this._lastScrollActiveTime = 0;
    this._scrollVelX = 0;
    this._scrollVelY = 0;
    this._scrollSpeedEma = 0;
    this._scrollRemX = 0;
    this._scrollRemY = 0;
    this._pinchRem = 0;
    this._pendingTwoFlush = false;
    this._pendingTwoTime = 0;

    this._inertiaActive = false;
    this._inertiaVx = 0;
    this._inertiaVy = 0;
    this._inertiaLastTime = 0;

    this._rippleX = 0;
    this._rippleY = 0;
    this._rippleDirty = false;

    this._rafId = null;
    this._rafIsTimeout = false;

    this._pendingTapTimer = null;
    this._dragArmTimer = null;

    this._bindEvents();
  }

  _canSend() {
    const t = this._getTransport();
    return Boolean(t && t.isConnected() && this._isAuthenticated());
  }

  _getSmoothing(settings) {
    const raw = settings?.smoothing;
    if (typeof raw !== 'number' || !Number.isFinite(raw)) return 0.55;
    return Math.max(0, Math.min(1, raw));
  }

  _isInertialScrollEnabled(settings) {
    return typeof settings?.inertialScroll === 'boolean' ? settings.inertialScroll : true;
  }

  _bindEvents() {
    const s = this._surface;
    s.addEventListener('pointerdown', (e) => this._onPointerDown(e));
    s.addEventListener('pointermove', (e) => this._onPointerMove(e));
    s.addEventListener('pointerup', (e) => this._onPointerEnd(e, false));
    s.addEventListener('pointercancel', (e) => this._onPointerEnd(e, true));
    s.addEventListener('contextmenu', (e) => e.preventDefault());
    s.addEventListener('selectstart', (e) => e.preventDefault());

    for (const btnEl of this._mouseButtons) {
      btnEl.addEventListener('pointerdown', (e) => this._onMouseBtnDown(e, btnEl));
      btnEl.addEventListener('pointerup', (e) => this._onMouseBtnUp(e, btnEl));
      btnEl.addEventListener('pointercancel', (e) => this._onMouseBtnUp(e, btnEl));
      btnEl.addEventListener('contextmenu', (e) => e.preventDefault());
    }
  }

  _pressModMask(mask) {
    if (!mask || !this._canSend()) return;
    const t = this._getTransport();
    for (const [bit, vk] of MOD_VKS) {
      if ((mask & bit) !== 0) {
        t.sendKey(vk, 1, 0);
      }
    }
  }

  _releaseModMask(mask) {
    if (!mask || !this._canSend()) return;
    const t = this._getTransport();
    for (let i = MOD_VKS.length - 1; i >= 0; i--) {
      const [bit, vk] = MOD_VKS[i];
      if ((mask & bit) !== 0) {
        t.sendKey(vk, 0, 0);
      }
    }
  }

  _sendMouseClickWithMods(btn, action) {
    if (!this._canSend()) return;
    const mods = this._consumeMods();
    if (mods) this._pressModMask(mods);
    this._getTransport().sendMouseButton(btn, action);
    if (mods) this._releaseModMask(mods);
  }

  reset() {
    this._clearTimers();
    this._cancelInertia();
    this._cancelFrame();
    if (this._gestureMode === 'dragging' && this._canSend()) {
      this._getTransport().sendMouseButton(0, 0);
    }
    if (this._dragModMask) {
      this._releaseModMask(this._dragModMask);
      this._dragModMask = 0;
    }
    for (const entry of this._btnPointers.values()) {
      entry.el.classList.remove('pressed');
      if (entry.modMask) {
        this._releaseModMask(entry.modMask);
      }
    }
    this._btnPointers.clear();
    this._pointers.clear();
    this._maxPointers = 0;
    this._gestureMode = 'none';
    this._remX = 0;
    this._remY = 0;
    this._emaSpeed = 0;
    this._pendingMoveFlush = false;
    this._pendingTwoFlush = false;
    this._pinchRem = 0;
    this._rippleDirty = false;
    this._surface.classList.remove('touching', 'dragging');
    this._touchRipple?.classList.remove('active');
    this._surfaceRect = null;
    if (this._dragBadge) this._dragBadge.hidden = true;
  }

  _updateRipplePosition(clientX, clientY, immediate = false) {
    if (!this._touchRipple || !this._surfaceRect) return;
    this._rippleX = clientX - this._surfaceRect.left;
    this._rippleY = clientY - this._surfaceRect.top;
    if (immediate) {
      this._applyRippleTransform();
    } else {
      this._rippleDirty = true;
    }
  }

  _applyRippleTransform() {
    this._rippleDirty = false;
    if (this._touchRipple?.style) {
      this._touchRipple.style.transform = `translate3d(${this._rippleX.toFixed(1)}px, ${this._rippleY.toFixed(1)}px, 0)`;
    }
  }

  _scheduleFrame() {
    if (this._rafId !== null) return;
    const raf = globalThis.requestAnimationFrame;
    if (typeof raf === 'function') {
      this._rafIsTimeout = false;
      this._rafId = raf((ts) => this._onFrame(ts));
    } else {
      this._rafIsTimeout = true;
      this._rafId = setTimeout(() => this._onFrame(performance.now()), 16);
    }
  }

  _cancelFrame() {
    if (this._rafId === null) return;
    if (this._rafIsTimeout) {
      clearTimeout(this._rafId);
    } else if (typeof globalThis.cancelAnimationFrame === 'function') {
      globalThis.cancelAnimationFrame(this._rafId);
    }
    this._rafId = null;
    this._rafIsTimeout = false;
  }

  _cancelInertia() {
    this._inertiaActive = false;
    this._inertiaVx = 0;
    this._inertiaVy = 0;
    this._scrollVelX = 0;
    this._scrollVelY = 0;
    this._scrollSpeedEma = 0;
    this._scrollRemX = 0;
    this._scrollRemY = 0;
  }

  _clearTimers() {
    if (this._pendingTapTimer) {
      clearTimeout(this._pendingTapTimer);
      this._pendingTapTimer = null;
    }
    if (this._dragArmTimer) {
      clearTimeout(this._dragArmTimer);
      this._dragArmTimer = null;
    }
  }

  _beginDragging() {
    if (this._gestureMode === 'dragging') return;
    if (this._dragArmTimer) {
      clearTimeout(this._dragArmTimer);
      this._dragArmTimer = null;
    }
    this._gestureMode = 'dragging';
    this._surface.classList.add('dragging');
    if (this._dragBadge) this._dragBadge.hidden = false;
    if (this._canSend()) {
      const mods = this._consumeMods();
      this._dragModMask = mods;
      if (mods) this._pressModMask(mods);
      this._getTransport().sendMouseButton(0, 1);
      this._vibrate?.(10);
    }
  }

  _onPointerDown(e) {
    if (e.pointerType === 'mouse' && e.button !== 0) return;
    e.preventDefault();
    try { this._surface.setPointerCapture(e.pointerId); } catch {}

    this._cancelInertia();
    this._cancelFrame();

    const now = getEventTime(e);
    this._pointers.set(e.pointerId, {
      x: e.clientX,
      y: e.clientY,
      prevX: e.clientX,
      prevY: e.clientY,
      startX: e.clientX,
      startY: e.clientY,
      downTime: now
    });

    this._maxPointers = Math.max(this._maxPointers, this._pointers.size);
    this._surface.classList.add('touching');
    this._surfaceRect = this._surface.getBoundingClientRect();

    const settings = this._getSettings();

    if (this._pointers.size === 1) {
      this._remX = 0;
      this._remY = 0;
      this._emaSpeed = 0;
      this._rawX = e.clientX;
      this._rawY = e.clientY;
      this._filtX = e.clientX;
      this._filtY = e.clientY;
      this._pendingMoveFlush = false;
      this._pendingTwoFlush = false;
      this._lastMoveTime = now;

      if (this._pendingTapTimer && settings.tapToClick) {
        clearTimeout(this._pendingTapTimer);
        this._pendingTapTimer = null;
        this._gestureMode = 'tap-pending-drag';
        this._dragArmTimer = setTimeout(() => {
          this._dragArmTimer = null;
          if (this._gestureMode === 'tap-pending-drag' && this._pointers.size === 1) {
            this._beginDragging();
          }
        }, DRAG_HOLD_MS);
      } else {
        this._gestureMode = 'move';
      }
      this._updateRipplePosition(e.clientX, e.clientY, true);
      this._touchRipple?.classList.add('active');
      return;
    }

    if (this._pointers.size === 2) {
      this._clearTimers();
      if (this._gestureMode === 'dragging') {
        if (this._canSend()) this._getTransport().sendMouseButton(0, 0);
        if (this._dragModMask) {
          this._releaseModMask(this._dragModMask);
          this._dragModMask = 0;
        }
        this._surface.classList.remove('dragging');
        if (this._dragBadge) this._dragBadge.hidden = true;
      }

      const [p1, p2] = this._pointers.values();
      this._twoStartMid = { x: (p1.x + p2.x) * 0.5, y: (p1.y + p2.y) * 0.5 };
      this._twoPrevMid = { ...this._twoStartMid };
      this._twoStartDist = Math.hypot(p2.x - p1.x, p2.y - p1.y);
      this._twoPrevDist = this._twoStartDist;
      this._filtMidX = this._twoStartMid.x;
      this._filtMidY = this._twoStartMid.y;
      this._lastScrollTime = now;
      this._lastScrollActiveTime = now;
      this._scrollVelX = 0;
      this._scrollVelY = 0;
      this._scrollSpeedEma = 0;
      this._scrollRemX = 0;
      this._scrollRemY = 0;
      this._pinchRem = 0;
      this._pendingMoveFlush = false;
      this._pendingTwoFlush = false;
      this._pendingTwoTime = now;
      this._gestureMode = 'two-wait';
      this._updateRipplePosition(this._twoStartMid.x, this._twoStartMid.y, true);
      this._touchRipple?.classList.add('active');
      return;
    }

    this._clearTimers();
    this._pendingMoveFlush = false;
    this._pendingTwoFlush = false;
    this._gestureMode = 'none';
    this._updateRipplePosition(e.clientX, e.clientY, true);
    this._touchRipple?.classList.add('active');
  }

  _onPointerMove(e) {
    const pt = this._pointers.get(e.pointerId);
    if (!pt) return;
    e.preventDefault();

    const coalesced = typeof e.getCoalescedEvents === 'function' ? e.getCoalescedEvents() : null;
    const samples = coalesced && coalesced.length > 0 ? coalesced : [e];
    const eventTs = getEventTime(e);
    const settings = this._getSettings();

    if (this._pointers.size === 1) {
      let hasDistinctTimes = false;
      if (samples.length > 1) {
        const firstTs = samples[0]?.timeStamp;
        for (let i = 1; i < samples.length; i++) {
          const ts = samples[i]?.timeStamp;
          if (typeof ts === 'number' && typeof firstTs === 'number' && ts > firstTs) {
            hasDistinctTimes = true;
            break;
          }
        }
      }

      const fallbackSpanDt = Math.max(4 * samples.length, Math.min(50, Math.max(0, eventTs - this._lastMoveTime)));
      const fallbackPerSampleDt = fallbackSpanDt / samples.length;

      for (let i = 0; i < samples.length; i++) {
        const sample = samples[i];
        const sx = sample.clientX;
        const sy = sample.clientY;
        const dx = sx - pt.x;
        const dy = sy - pt.y;
        pt.prevX = pt.x;
        pt.prevY = pt.y;
        pt.x = sx;
        pt.y = sy;

        const sampleTs = hasDistinctTimes ? getEventTime(sample, eventTs) : eventTs;

        if (this._gestureMode === 'tap-pending-drag') {
          if (Math.hypot(sx - pt.startX, sy - pt.startY) >= DRAG_MOVE_THRESHOLD_PX) {
            this._beginDragging();
          } else {
            this._rawX = sx;
            this._rawY = sy;
            this._filtX = sx;
            this._filtY = sy;
            this._lastMoveTime = sampleTs;
            continue;
          }
        }

        if ((this._gestureMode === 'move' || this._gestureMode === 'dragging') && this._maxPointers === 1) {
          let rawDt;
          let dt;
          if (samples.length === 1 || hasDistinctTimes) {
            rawDt = sampleTs - this._lastMoveTime;
            dt = (samples.length > 1 && rawDt >= 2)
              ? Math.min(50, rawDt)
              : Math.max(4, Math.min(50, rawDt));
            this._lastMoveTime = sampleTs > this._lastMoveTime ? sampleTs : this._lastMoveTime;
          } else {
            rawDt = i === 0 ? Math.max(0, eventTs - this._lastMoveTime) : fallbackPerSampleDt;
            dt = fallbackPerSampleDt;
            if (i === samples.length - 1) {
              this._lastMoveTime = eventTs > this._lastMoveTime ? eventTs : this._lastMoveTime;
            }
          }

          if (this._canSend()) {
            this._processMoveSample(dx, dy, dt, rawDt, settings);
          } else {
            this._rawX += dx;
            this._rawY += dy;
            this._filtX = this._rawX;
            this._filtY = this._rawY;
          }
        }
      }

      this._updateRipplePosition(pt.x, pt.y, false);
      this._scheduleFrame();
      return;
    }

    if (this._pointers.size === 2) {
      const lastSample = samples[samples.length - 1];
      pt.prevX = pt.x;
      pt.prevY = pt.y;
      pt.x = lastSample.clientX;
      pt.y = lastSample.clientY;

      if (this._gestureMode === 'two-wait' || this._gestureMode === 'scroll' || this._gestureMode === 'pinch') {
        this._pendingTwoFlush = true;
        this._pendingTwoTime = getEventTime(lastSample, eventTs);
      }

      const [p1, p2] = this._pointers.values();
      const midX = (p1.x + p2.x) * 0.5;
      const midY = (p1.y + p2.y) * 0.5;
      this._updateRipplePosition(midX, midY, false);
      this._scheduleFrame();
    }
  }

  _processMoveSample(dx, dy, dt, rawDt, settings) {
    this._rawX += dx;
    this._rawY += dy;

    if (rawDt > 60) {
      this._emaSpeed *= Math.exp(-(rawDt - 40) / 30);
    }

    const dist = Math.hypot(dx, dy);
    if (dist <= 0) return;

    const instSpeed = dist / dt;
    const vAlpha = 1 - Math.exp(-dt / MOVE_SPEED_TAU_MS);
    this._emaSpeed += (instSpeed - this._emaSpeed) * vAlpha;

    const smoothing = this._getSmoothing(settings);
    let filtDx = dx;
    let filtDy = dy;

    if (smoothing > 0.001) {
      // Adaptive One-Euro cutoff: damp slow jitter while tracking fast swipes tightly
      const minCutoff = 12 - 9.5 * smoothing;
      const beta = 45 * (1.15 - 0.55 * smoothing);
      const cutoff = minCutoff + beta * this._emaSpeed;
      const alpha = oneEuroAlpha(dt, cutoff);
      const nextFiltX = this._filtX + alpha * (this._rawX - this._filtX);
      const nextFiltY = this._filtY + alpha * (this._rawY - this._filtY);
      filtDx = nextFiltX - this._filtX;
      filtDy = nextFiltY - this._filtY;
      this._filtX = nextFiltX;
      this._filtY = nextFiltY;
    } else {
      this._filtX = this._rawX;
      this._filtY = this._rawY;
    }

    const gain = settings.sensitivity * (1 + settings.acceleration * Math.pow(Math.min(this._emaSpeed, 3.0), 1.35));
    this._remX += filtDx * gain;
    this._remY += filtDy * gain;
    this._pendingMoveFlush = true;
  }

  _flushMoveResidual(settings) {
    const lagX = this._rawX - this._filtX;
    const lagY = this._rawY - this._filtY;
    if (lagX === 0 && lagY === 0) return;
    this._filtX = this._rawX;
    this._filtY = this._rawY;
    const gain = settings.sensitivity * (1 + settings.acceleration * Math.pow(Math.min(this._emaSpeed, 3.0), 1.35));
    this._remX += lagX * gain;
    this._remY += lagY * gain;
    this._pendingMoveFlush = true;
  }

  _flushMoveOutput() {
    this._pendingMoveFlush = false;
    if (!this._canSend()) return;
    const outX = Math.trunc(this._remX);
    const outY = Math.trunc(this._remY);
    if (outX !== 0 || outY !== 0) {
      this._remX -= outX;
      this._remY -= outY;
      this._getTransport().sendMouseMove(outX, outY);
    }
  }

  _flushTwoFingerFrame(now) {
    this._pendingTwoFlush = false;
    if (this._pointers.size !== 2) return;

    const [p1, p2] = this._pointers.values();
    const midX = (p1.x + p2.x) * 0.5;
    const midY = (p1.y + p2.y) * 0.5;
    const dist = Math.hypot(p2.x - p1.x, p2.y - p1.y);

    const dMidX = midX - this._twoPrevMid.x;
    const dMidY = midY - this._twoPrevMid.y;
    const dDist = dist - this._twoPrevDist;

    this._twoPrevMid = { x: midX, y: midY };
    this._twoPrevDist = dist;

    const sampleNow = this._pendingTwoTime || now;

    if (this._gestureMode === 'two-wait') {
      const totalMidMove = Math.hypot(midX - this._twoStartMid.x, midY - this._twoStartMid.y);
      const totalDistDelta = Math.abs(dist - this._twoStartDist);
      if (totalDistDelta > 12 && totalDistDelta > totalMidMove * 1.15) {
        this._gestureMode = 'pinch';
        this._pinchRem = 0;
      } else if (totalMidMove > 8) {
        this._gestureMode = 'scroll';
        this._filtMidX = midX - dMidX;
        this._filtMidY = midY - dMidY;
      } else {
        this._lastScrollTime = sampleNow;
        return;
      }
    }

    if (!this._canSend()) return;

    const settings = this._getSettings();
    if (this._gestureMode === 'scroll') {
      const rawDt = sampleNow - this._lastScrollTime;
      this._lastScrollTime = sampleNow;
      const dt = Math.max(4, Math.min(50, rawDt));

      if (rawDt > 60) {
        const decay = Math.exp(-(rawDt - 40) / 30);
        this._scrollSpeedEma *= decay;
        this._scrollVelX *= decay;
        this._scrollVelY *= decay;
      }

      const instMidSpeed = Math.hypot(dMidX, dMidY) / dt;
      const svAlpha = 1 - Math.exp(-dt / SCROLL_SPEED_TAU_MS);
      this._scrollSpeedEma += (instMidSpeed - this._scrollSpeedEma) * svAlpha;

      const smoothing = this._getSmoothing(settings);
      let sdx = dMidX;
      let sdy = dMidY;
      if (smoothing > 0.001) {
        const minCutoff = 14 - 10 * smoothing;
        const beta = 35 * (1.15 - 0.45 * smoothing);
        const cutoff = minCutoff + beta * this._scrollSpeedEma;
        const alpha = oneEuroAlpha(dt, cutoff);
        const nextFiltMidX = this._filtMidX + alpha * (midX - this._filtMidX);
        const nextFiltMidY = this._filtMidY + alpha * (midY - this._filtMidY);
        sdx = nextFiltMidX - this._filtMidX;
        sdy = nextFiltMidY - this._filtMidY;
        this._filtMidX = nextFiltMidX;
        this._filtMidY = nextFiltMidY;
      } else {
        this._filtMidX = midX;
        this._filtMidY = midY;
      }

      const effX = Math.abs(sdx) < Math.abs(sdy) * 0.25 ? 0 : sdx;
      const effY = Math.abs(sdy) < Math.abs(sdx) * 0.25 ? 0 : sdy;
      const scale = 2.6 * settings.scrollSpeed;
      const dirY = settings.naturalScroll ? 1 : -1;
      const dirX = settings.naturalScroll ? -1 : 1;

      const wheelDx = effX * scale * dirX;
      const wheelDy = effY * scale * dirY;

      this._scrollRemX += wheelDx;
      this._scrollRemY += wheelDy;

      const instVelX = wheelDx / dt;
      const instVelY = wheelDy / dt;
      this._scrollVelX += (instVelX - this._scrollVelX) * svAlpha;
      this._scrollVelY += (instVelY - this._scrollVelY) * svAlpha;
      if (Math.hypot(dMidX, dMidY) > 0.4) {
        this._lastScrollActiveTime = sampleNow;
      }

      const outX = Math.trunc(this._scrollRemX);
      const outY = Math.trunc(this._scrollRemY);
      if (outX !== 0 || outY !== 0) {
        this._scrollRemX -= outX;
        this._scrollRemY -= outY;
        const ctrlZoom = (this._getModMask() & 1) !== 0;
        this._getTransport().sendWheel(outX, outY, ctrlZoom);
      }
    } else if (this._gestureMode === 'pinch') {
      this._pinchRem += dDist * 3.2;
      if (Math.abs(this._pinchRem) >= 12) {
        const zoomDelta = Math.trunc(this._pinchRem);
        this._pinchRem -= zoomDelta;
        this._getTransport().sendWheel(0, zoomDelta, true);
      }
    }
  }

  _stepInertia(now) {
    if (!this._inertiaActive) return;
    const settings = this._getSettings();
    if (!this._canSend() || !this._isInertialScrollEnabled(settings)) {
      this._cancelInertia();
      return;
    }

    const rawDt = now - this._inertiaLastTime;
    this._inertiaLastTime = now;
    const dt = Math.max(1, Math.min(50, rawDt > 0 ? rawDt : 16));
    const decay = Math.exp(-dt / INERTIA_TAU_MS);
    const integralMs = INERTIA_TAU_MS * (1 - decay);

    this._scrollRemX += this._inertiaVx * integralMs;
    this._scrollRemY += this._inertiaVy * integralMs;

    this._inertiaVx *= decay;
    this._inertiaVy *= decay;

    const outX = Math.trunc(this._scrollRemX);
    const outY = Math.trunc(this._scrollRemY);
    if (outX !== 0 || outY !== 0) {
      this._scrollRemX -= outX;
      this._scrollRemY -= outY;
      this._getTransport().sendWheel(outX, outY, false);
    }

    if (Math.hypot(this._inertiaVx, this._inertiaVy) < INERTIA_STOP_VEL) {
      this._cancelInertia();
      return;
    }

    this._scheduleFrame();
  }

  _onFrame(frameNow) {
    this._rafId = null;
    this._rafIsTimeout = false;

    const now = typeof frameNow === 'number' && Number.isFinite(frameNow) ? frameNow : performance.now();

    if (this._rippleDirty) {
      this._applyRippleTransform();
    }

    if (this._pendingMoveFlush) {
      this._flushMoveOutput();
    }

    if (this._pendingTwoFlush) {
      this._flushTwoFingerFrame(now);
    }

    if (this._inertiaActive) {
      this._stepInertia(now);
    }
  }

  _onPointerEnd(e, isCancel) {
    const pt = this._pointers.get(e.pointerId);
    if (!pt) return;

    const now = getEventTime(e);
    const settings = this._getSettings();
    const travel = Math.hypot(pt.x - pt.startX, pt.y - pt.startY);
    const duration = now - pt.downTime;

    if (!isCancel) {
      if (this._pointers.size === 1 && (this._gestureMode === 'move' || this._gestureMode === 'dragging') && this._maxPointers === 1) {
        const isTap = settings.tapToClick && this._gestureMode === 'move' && travel < TAP_MAX_DIST_PX && duration < TAP_MAX_DURATION_MS;
        if (!isTap && this._canSend()) {
          this._flushMoveResidual(settings);
        }
        if (this._pendingMoveFlush) {
          this._flushMoveOutput();
        }
      } else if (this._pointers.size === 2 && this._pendingTwoFlush) {
        this._flushTwoFingerFrame(now);
      }
    } else {
      this._pendingMoveFlush = false;
      this._pendingTwoFlush = false;
    }

    this._pointers.delete(e.pointerId);

    if (this._pointers.size === 0) {
      if (this._dragArmTimer) {
        clearTimeout(this._dragArmTimer);
        this._dragArmTimer = null;
      }

      if (this._gestureMode === 'dragging') {
        if (this._canSend()) {
          this._getTransport().sendMouseButton(0, 0);
          this._vibrate?.(8);
        }
        if (this._dragModMask) {
          this._releaseModMask(this._dragModMask);
          this._dragModMask = 0;
        }
      } else if (!isCancel && settings.tapToClick && this._canSend()) {
        if (this._gestureMode === 'tap-pending-drag') {
          if (travel < TAP_MAX_DIST_PX && duration < TAP_MAX_DURATION_MS) {
            this._sendMouseClickWithMods(0, 3);
            this._vibrate?.(10);
          } else {
            this._sendMouseClickWithMods(0, 2);
            this._vibrate?.(8);
          }
        } else if (this._gestureMode === 'move' && this._maxPointers === 1) {
          if (travel < TAP_MAX_DIST_PX && duration < TAP_MAX_DURATION_MS) {
            this._pendingTapTimer = setTimeout(() => {
              this._pendingTapTimer = null;
              if (this._canSend()) {
                this._sendMouseClickWithMods(0, 2);
                this._vibrate?.(8);
              }
            }, DOUBLE_TAP_WINDOW_MS);
          }
        } else if (this._gestureMode === 'two-wait' && this._maxPointers === 2) {
          if (travel < TWO_TAP_MAX_DIST_PX && duration < TAP_MAX_DURATION_MS + 40) {
            this._sendMouseClickWithMods(1, 2);
            this._vibrate?.(10);
          }
        }
      }

      if (!isCancel && this._gestureMode === 'scroll' && this._isInertialScrollEnabled(settings) && this._canSend()) {
        const velMag = Math.hypot(this._scrollVelX, this._scrollVelY);
        const idleSinceMove = now - this._lastScrollActiveTime;
        if (velMag >= INERTIA_START_MIN_VEL && idleSinceMove <= INERTIA_STALE_MS) {
          const clampScale = velMag > INERTIA_MAX_VEL ? (INERTIA_MAX_VEL / velMag) : 1;
          this._inertiaVx = this._scrollVelX * clampScale;
          this._inertiaVy = this._scrollVelY * clampScale;
          this._inertiaActive = true;
          this._inertiaLastTime = performance.now();
          this._scheduleFrame();
        }
      }

      this._surface.classList.remove('touching', 'dragging');
      this._touchRipple?.classList.remove('active');
      this._surfaceRect = null;
      if (this._dragBadge) this._dragBadge.hidden = true;
      this._maxPointers = 0;
      this._gestureMode = 'none';
      this._pendingMoveFlush = false;
      this._pendingTwoFlush = false;
      this._rippleDirty = false;
      if (!this._inertiaActive) {
        this._cancelFrame();
      }
    } else if (this._pointers.size === 1) {
      const [rem] = this._pointers.values();
      this._updateRipplePosition(rem.x, rem.y, true);
    }
  }

  _onMouseBtnDown(e, btnEl) {
    e.preventDefault();
    this._cancelInertia();
    if (!this._pendingMoveFlush && !this._pendingTwoFlush && !this._rippleDirty) {
      this._cancelFrame();
    }
    const btn = Number(btnEl.dataset.btn);
    if (Number.isNaN(btn)) return;
    try { btnEl.setPointerCapture(e.pointerId); } catch {}
    const modMask = this._canSend() ? this._consumeMods() : 0;
    this._btnPointers.set(e.pointerId, { btn, el: btnEl, modMask });
    btnEl.classList.add('pressed');
    if (this._canSend()) {
      if (modMask) this._pressModMask(modMask);
      this._getTransport().sendMouseButton(btn, 1);
      this._vibrate?.(8);
    }
  }

  _onMouseBtnUp(e, btnEl) {
    const entry = this._btnPointers.get(e.pointerId);
    if (!entry) return;
    this._btnPointers.delete(e.pointerId);
    btnEl.classList.remove('pressed');
    if (this._canSend()) {
      this._getTransport().sendMouseButton(entry.btn, 0);
      if (entry.modMask) this._releaseModMask(entry.modMask);
    }
  }
}
