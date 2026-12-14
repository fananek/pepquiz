/**
 * Keeps mobile device screens awake during a live quiz session.
 *
 * Strategy:
 * 1. Primary: Native Screen Wake Lock API (`navigator.wakeLock.request('screen')`)
 *    in secure contexts (HTTPS / localhost). Audio-safe and OS power-aware.
 * 2. Fallback: Tiny muted, video-only H.264 MP4 (`/keep-awake.mp4`, no audio track)
 *    for environments where native Wake Lock is unavailable (e.g. plain HTTP LAN,
 *    older iOS < 16.4) or rejected during a user gesture (e.g. iOS PWA quirks).
 * 3. Lifecycle: Automatically re-acquires on `visibilitychange`, `pageshow`, `focus`,
 *    and (when needed) on the next user tap/key gesture; releases cleanly when hidden,
 *    disabled, or unmounted.
 */

export type WakeLockMode = 'none' | 'native' | 'video';
export type WakeLockStatus = 'off' | 'active' | 'pending' | 'unsupported';

export interface WakeLockSnapshot {
  status: WakeLockStatus;
  mode: WakeLockMode;
  nativeSupported: boolean;
}

const FALLBACK_VIDEO_SRC = '/keep-awake.mp4';
const GESTURE_EVENTS: ReadonlyArray<keyof WindowEventMap> = ['pointerdown', 'touchend', 'keydown'];

export function isNativeWakeLockSupported(): boolean {
  return (
    typeof window !== 'undefined' &&
    window.isSecureContext &&
    typeof navigator !== 'undefined' &&
    'wakeLock' in navigator &&
    typeof navigator.wakeLock?.request === 'function'
  );
}

export class ScreenWakeLockController {
  private enabled = false;
  private disposed = false;
  private sentinel: WakeLockSentinel | null = null;
  private videoEl: HTMLVideoElement | null = null;
  private acquiring: Promise<boolean> | null = null;
  private lifecycleAttached = false;
  private gestureAttached = false;
  private snapshot: WakeLockSnapshot = {
    status: 'off',
    mode: 'none',
    nativeSupported: isNativeWakeLockSupported()
  };
  private readonly listeners = new Set<() => void>();

  getSnapshot(): WakeLockSnapshot {
    return this.snapshot;
  }

  subscribe(listener: () => void): () => void {
    this.listeners.add(listener);
    return () => {
      this.listeners.delete(listener);
    };
  }

  setEnabled(nextEnabled: boolean, fromGesture = false): void {
    if (this.disposed) return;
    const prev = this.enabled;
    this.enabled = nextEnabled;

    if (!nextEnabled) {
      this.detachLifecycleListeners();
      this.detachGestureListeners();
      void this.releaseAll('off');
      return;
    }

    this.attachLifecycleListeners();

    if (!prev || this.snapshot.status !== 'active') {
      if (this.snapshot.status === 'off') {
        this.updateSnapshot('pending', 'none');
      }
      void this.acquire(fromGesture);
    }
  }

  /**
   * Call directly inside a user interaction handler (click/tap/submit)
   * to satisfy browsers that require a user gesture to engage wake lock.
   */
  acquireFromGesture(): Promise<boolean> {
    if (this.disposed || !this.enabled) {
      return Promise.resolve(false);
    }
    return this.acquire(true);
  }

  dispose(): void {
    this.disposed = true;
    this.enabled = false;
    this.detachLifecycleListeners();
    this.detachGestureListeners();
    void this.releaseAll('off');
    this.listeners.clear();
  }

  private updateSnapshot(status: WakeLockStatus, mode: WakeLockMode): void {
    if (this.snapshot.status === status && this.snapshot.mode === mode) return;
    this.snapshot = {
      status,
      mode,
      nativeSupported: isNativeWakeLockSupported()
    };
    for (const listener of this.listeners) {
      listener();
    }
  }

  private isCurrentlyActive(): boolean {
    if (this.sentinel && !this.sentinel.released) return true;
    if (this.videoEl && !this.videoEl.paused && this.snapshot.mode === 'video') return true;
    return false;
  }

  private async acquire(fromGesture: boolean): Promise<boolean> {
    if (this.disposed || !this.enabled) return false;
    if (typeof document === 'undefined' || document.visibilityState !== 'visible') {
      this.updateSnapshot('pending', 'none');
      return false;
    }
    if (this.isCurrentlyActive()) {
      return true;
    }
    if (this.acquiring) {
      return this.acquiring;
    }

    const task = this.acquireInternal(fromGesture).finally(() => {
      if (this.acquiring === task) {
        this.acquiring = null;
      }
    });
    this.acquiring = task;
    return task;
  }

  private async acquireInternal(fromGesture: boolean): Promise<boolean> {
    const nativeSupported = isNativeWakeLockSupported();

    // 1. Prefer native Screen Wake Lock API whenever available
    if (nativeSupported) {
      try {
        const sentinel = await navigator.wakeLock.request('screen');
        if (this.disposed || !this.enabled || document.visibilityState !== 'visible') {
          await sentinel.release().catch(() => {});
          this.updateSnapshot(this.enabled && !this.disposed ? 'pending' : 'off', 'none');
          return false;
        }

        this.stopVideoFallback();
        this.sentinel = sentinel;
        sentinel.addEventListener(
          'release',
          () => {
            if (this.sentinel !== sentinel) return;
            this.sentinel = null;
            if (!this.disposed && this.enabled) {
              this.updateSnapshot('pending', 'none');
              this.attachGestureListeners();
            } else {
              this.updateSnapshot('off', 'none');
            }
          },
          { once: true }
        );

        this.detachGestureListeners();
        this.updateSnapshot('active', 'native');
        return true;
      } catch {
        // If this was an automatic (non-gesture) attempt on a browser supporting native wake lock,
        // wait for the first user gesture before trying the video fallback so we stay native-first.
        if (!fromGesture) {
          this.updateSnapshot('pending', 'none');
          this.attachGestureListeners();
          return false;
        }
      }
    }

    // 2. Fallback: muted video-only MP4 loop (covers HTTP LAN, older iOS, or native rejections)
    const videoOk = await this.startVideoFallback();
    if (videoOk) {
      this.detachGestureListeners();
      this.updateSnapshot('active', 'video');
      return true;
    }

    if (fromGesture) {
      // Even during an explicit gesture both native & video fallback were rejected
      this.updateSnapshot('unsupported', 'none');
      this.attachGestureListeners();
    } else {
      this.updateSnapshot('pending', 'none');
      this.attachGestureListeners();
    }
    return false;
  }

  private ensureVideoElement(): HTMLVideoElement | null {
    if (typeof document === 'undefined' || !document.body) return null;
    if (this.videoEl) return this.videoEl;

    const video = document.createElement('video');
    video.src = FALLBACK_VIDEO_SRC;
    video.loop = true;
    video.muted = true;
    video.defaultMuted = true;
    video.playsInline = true;
    video.preload = 'auto';
    video.setAttribute('muted', '');
    video.setAttribute('playsinline', '');
    video.setAttribute('webkit-playsinline', '');
    video.setAttribute('disablepictureinpicture', '');
    video.setAttribute('disableremoteplayback', '');
    video.setAttribute('aria-hidden', 'true');
    video.tabIndex = -1;

    // 1x1px near-zero opacity inside viewport prevents mobile browsers from pausing culled offscreen video
    Object.assign(video.style, {
      position: 'fixed',
      top: '0',
      left: '0',
      width: '1px',
      height: '1px',
      opacity: '0.001',
      pointerEvents: 'none',
      zIndex: '-1'
    });

    video.addEventListener('pause', () => {
      if (this.videoEl === video && this.snapshot.mode === 'video' && this.enabled && !this.disposed) {
        this.updateSnapshot('pending', 'none');
        this.attachGestureListeners();
      }
    });

    document.body.appendChild(video);
    this.videoEl = video;
    return video;
  }

  private async startVideoFallback(): Promise<boolean> {
    if (this.disposed || !this.enabled || document.visibilityState !== 'visible') {
      return false;
    }
    const video = this.ensureVideoElement();
    if (!video) return false;

    try {
      video.muted = true;
      await video.play();
      if (this.disposed || !this.enabled || document.visibilityState !== 'visible') {
        this.stopVideoFallback();
        return false;
      }
      return true;
    } catch {
      return false;
    }
  }

  private stopVideoFallback(): void {
    const video = this.videoEl;
    if (!video) return;
    this.videoEl = null;
    try {
      video.pause();
      video.removeAttribute('src');
      video.load();
      video.remove();
    } catch {
      // Best-effort cleanup
    }
  }

  private async releaseAll(targetStatus: WakeLockStatus): Promise<void> {
    const sentinel = this.sentinel;
    this.sentinel = null;
    this.stopVideoFallback();
    this.updateSnapshot(targetStatus, 'none');

    if (sentinel && !sentinel.released) {
      try {
        await sentinel.release();
      } catch {
        // Ignore already-released sentinel errors
      }
    }
  }

  private readonly handleVisibilityChange = (): void => {
    if (this.disposed || !this.enabled) return;
    if (document.visibilityState === 'visible') {
      void this.acquire(false);
    } else {
      // Pause video fallback while backgrounded to save battery
      if (this.videoEl) {
        this.stopVideoFallback();
      }
      if (this.snapshot.status === 'active') {
        this.updateSnapshot('pending', 'none');
      }
    }
  };

  private readonly handleResume = (): void => {
    if (this.disposed || !this.enabled) return;
    if (document.visibilityState === 'visible' && !this.isCurrentlyActive()) {
      void this.acquire(false);
    }
  };

  private readonly handleGesture = (): void => {
    if (this.disposed || !this.enabled) return;
    if (document.visibilityState === 'visible' && !this.isCurrentlyActive()) {
      void this.acquire(true);
    }
  };

  private attachLifecycleListeners(): void {
    if (this.lifecycleAttached || typeof document === 'undefined' || typeof window === 'undefined') return;
    this.lifecycleAttached = true;
    document.addEventListener('visibilitychange', this.handleVisibilityChange);
    window.addEventListener('pageshow', this.handleResume);
    window.addEventListener('focus', this.handleResume);
  }

  private detachLifecycleListeners(): void {
    if (!this.lifecycleAttached || typeof document === 'undefined' || typeof window === 'undefined') return;
    this.lifecycleAttached = false;
    document.removeEventListener('visibilitychange', this.handleVisibilityChange);
    window.removeEventListener('pageshow', this.handleResume);
    window.removeEventListener('focus', this.handleResume);
  }

  private attachGestureListeners(): void {
    if (this.gestureAttached || typeof window === 'undefined') return;
    this.gestureAttached = true;
    for (const evt of GESTURE_EVENTS) {
      window.addEventListener(evt, this.handleGesture, { passive: true, capture: true });
    }
  }

  private detachGestureListeners(): void {
    if (!this.gestureAttached || typeof window === 'undefined') return;
    this.gestureAttached = false;
    for (const evt of GESTURE_EVENTS) {
      window.removeEventListener(evt, this.handleGesture, { capture: true });
    }
  }
}
