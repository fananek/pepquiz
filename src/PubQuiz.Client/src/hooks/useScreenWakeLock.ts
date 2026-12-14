import { useCallback, useEffect, useRef, useState } from 'react';
import {
  ScreenWakeLockController,
  type WakeLockMode,
  type WakeLockSnapshot,
  type WakeLockStatus
} from '../services/wakeLock';

const KEEP_AWAKE_PREF_KEY = 'pubquiz-keep-awake';

function loadKeepAwakePreference(): boolean {
  try {
    const raw = localStorage.getItem(KEEP_AWAKE_PREF_KEY);
    if (raw === '0' || raw === 'false') return false;
    return true;
  } catch {
    return true;
  }
}

function saveKeepAwakePreference(enabled: boolean): void {
  try {
    localStorage.setItem(KEEP_AWAKE_PREF_KEY, enabled ? '1' : '0');
  } catch {
    // Ignore restricted storage
  }
}

export interface UseScreenWakeLockResult {
  /** User preference (persisted in localStorage, defaults to true). */
  preferred: boolean;
  /** Whether wake lock should currently be engaged (preferred && activeSession). */
  engaged: boolean;
  status: WakeLockStatus;
  mode: WakeLockMode;
  nativeSupported: boolean;
  toggle: () => void;
  /** Call inside a click/submit handler to satisfy gesture requirements immediately. */
  acquireFromGesture: () => void;
  /** Re-syncs controller enabled state with current `shouldKeepAwake && preferred` (e.g. if join fails). */
  resync: () => void;
}

/**
 * Manages screen wake lock while `shouldKeepAwake` is true (e.g. team is in an active game)
 * and the user has not disabled the keep-awake preference.
 */
export function useScreenWakeLock(shouldKeepAwake: boolean): UseScreenWakeLockResult {
  const [preferred, setPreferred] = useState<boolean>(loadKeepAwakePreference);
  const controllerRef = useRef<ScreenWakeLockController | null>(null);
  if (controllerRef.current === null) {
    controllerRef.current = new ScreenWakeLockController();
  }

  const [snapshot, setSnapshot] = useState<WakeLockSnapshot>(() =>
    controllerRef.current!.getSnapshot()
  );

  const engaged = shouldKeepAwake && preferred;
  const engagedRef = useRef(engaged);
  engagedRef.current = engaged;

  useEffect(() => {
    const controller = controllerRef.current!;
    const unsubscribe = controller.subscribe(() => {
      setSnapshot(controller.getSnapshot());
    });
    setSnapshot(controller.getSnapshot());
    controller.setEnabled(engagedRef.current, false);
    return () => {
      unsubscribe();
      controller.setEnabled(false, false);
    };
  }, []);

  useEffect(() => {
    controllerRef.current?.setEnabled(engaged, false);
  }, [engaged]);

  const toggle = useCallback(() => {
    setPreferred((prev) => {
      const next = !prev;
      saveKeepAwakePreference(next);
      controllerRef.current?.setEnabled(shouldKeepAwake && next, true);
      return next;
    });
  }, [shouldKeepAwake]);

  const acquireFromGesture = useCallback(() => {
    if (!preferred) return;
    const controller = controllerRef.current;
    if (!controller) return;
    // Engage immediately from this user gesture (e.g., Join / Rejoin submit button)
    controller.setEnabled(true, true);
    void controller.acquireFromGesture();
  }, [preferred]);

  const resync = useCallback(() => {
    controllerRef.current?.setEnabled(engagedRef.current, false);
  }, []);

  return {
    preferred,
    engaged,
    status: snapshot.status,
    mode: snapshot.mode,
    nativeSupported: snapshot.nativeSupported,
    toggle,
    acquireFromGesture,
    resync
  };
}
