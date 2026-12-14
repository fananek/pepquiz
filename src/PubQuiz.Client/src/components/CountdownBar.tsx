import { useEffect, useState } from 'react';
import { Clock, Pause, Zap } from 'lucide-react';
import { formatTemplate, useI18n } from '../i18n/I18nContext';

interface CountdownBarProps {
  endsAtUtc?: string | null;
  timeLimitSeconds: number;
  gracePeriodSeconds: number;
  isPaused: boolean;
  pausedRemainingSeconds?: number | null;
  clockOffsetMs: number;
  basePoints?: number;
  speedBonusMax?: number;
  jokerActive?: boolean;
  large?: boolean;
}

/**
 * Mirrors server-side AnswerEvaluator.CalculateScore for real-time points feedback:
 * - Full speedBonusMax during gracePeriodSeconds
 * - Linear decay from speedBonusMax to 0 over (timeLimitSeconds - gracePeriodSeconds)
 * - 2x multiplier when Final Round Joker is active
 */
export function computeLivePoints(
  basePoints: number,
  speedBonusMax: number,
  gracePeriodSeconds: number,
  timeLimitSeconds: number,
  remainingSeconds: number,
  jokerActive = false
): { base: number; bonus: number; subtotal: number; total: number } {
  const safeLimit = Math.max(0.1, timeLimitSeconds);
  const clampedElapsed = Math.max(0, Math.min(safeLimit, safeLimit - Math.max(0, remainingSeconds)));

  let bonus = 0;
  if (speedBonusMax > 0) {
    if (clampedElapsed <= gracePeriodSeconds || safeLimit <= gracePeriodSeconds) {
      bonus = speedBonusMax;
    } else {
      const decayWindow = safeLimit - gracePeriodSeconds;
      const remainingFraction = Math.max(0, Math.min(1, (safeLimit - clampedElapsed) / decayWindow));
      bonus = Math.round(speedBonusMax * remainingFraction);
    }
  }

  const subtotal = basePoints + bonus;
  const total = jokerActive ? subtotal * 2 : subtotal;
  return { base: basePoints, bonus, subtotal, total };
}

export function CountdownBar({
  endsAtUtc,
  timeLimitSeconds,
  gracePeriodSeconds,
  isPaused,
  pausedRemainingSeconds,
  clockOffsetMs,
  basePoints,
  speedBonusMax = 0,
  jokerActive = false,
  large = false
}: CountdownBarProps) {
  const { lang, t } = useI18n();
  const locale = lang === 'cs' ? 'cs-CZ' : 'en-US';

  const computeRemaining = () => {
    if (isPaused) {
      return Math.max(0, pausedRemainingSeconds ?? timeLimitSeconds);
    }
    if (!endsAtUtc) return 0;
    const serverNow = Date.now() + clockOffsetMs;
    const endMs = Date.parse(endsAtUtc);
    return Math.max(0, (endMs - serverNow) / 1000);
  };

  const [remaining, setRemaining] = useState<number>(computeRemaining);

  useEffect(() => {
    setRemaining(computeRemaining());
    if (isPaused || !endsAtUtc) return;

    const id = window.setInterval(() => {
      setRemaining(computeRemaining());
    }, 100);
    return () => window.clearInterval(id);
  }, [endsAtUtc, isPaused, pausedRemainingSeconds, clockOffsetMs, timeLimitSeconds]);

  const safeLimit = Math.max(1, timeLimitSeconds);
  const pct = Math.max(0, Math.min(100, (remaining / safeLimit) * 100));
  const elapsed = safeLimit - remaining;
  const inGrace = elapsed <= gracePeriodSeconds && !isPaused && remaining > 0;
  const urgent = remaining <= 5 && remaining > 0 && !isPaused;
  const displaySeconds = Math.ceil(remaining);

  const livePoints =
    basePoints !== undefined
      ? computeLivePoints(
          basePoints,
          speedBonusMax,
          gracePeriodSeconds,
          safeLimit,
          remaining,
          jokerActive
        )
      : null;

  const barColor = isPaused
    ? 'var(--warning)'
    : urgent
      ? 'var(--danger)'
      : inGrace
        ? 'var(--success)'
        : 'var(--accent)';

  return (
    <div className="w-full" role="timer" aria-label={`${t.app.remainingTimeAria} ${displaySeconds} s`}>
      <div className="flex flex-wrap items-center justify-between gap-2 mb-2">
        <div className="flex items-center gap-2 font-bold">
          {isPaused ? (
            <Pause className={large ? 'w-7 h-7 text-[var(--warning)]' : 'w-5 h-5 text-[var(--warning)]'} aria-hidden="true" />
          ) : (
            <Clock
              className={`${large ? 'w-7 h-7' : 'w-5 h-5'} ${urgent ? 'text-[var(--danger)]' : 'text-[var(--accent)]'}`}
              aria-hidden="true"
            />
          )}
          <span
            className={`tabular-nums ${large ? 'text-3xl sm:text-4xl' : 'text-xl'} ${
              urgent ? 'text-[var(--danger)]' : ''
            }`}
          >
            {displaySeconds} s
          </span>
          {isPaused && (
            <span
              className={`px-2.5 py-0.5 rounded-full bg-[var(--warning-soft)] text-[var(--warning)] font-bold ${
                large ? 'text-base' : 'text-xs'
              }`}
            >
              {t.app.pausedBadge}
            </span>
          )}
        </div>

        <div className="flex flex-wrap items-center justify-end gap-2 font-semibold">
          {livePoints ? (
            <div
              className={`inline-flex items-baseline gap-2 rounded-xl tabular-nums ${
                large ? 'border-2 px-5 py-2 shadow-sm' : 'border px-2.5 py-1'
              } ${
                jokerActive
                  ? 'bg-[var(--accent)] text-[var(--accent-text)] border-[var(--accent)]'
                  : inGrace && speedBonusMax > 0
                    ? 'bg-[var(--success-soft)] text-[var(--success)] border-[var(--success)]/50'
                    : 'bg-[var(--bg-elevated)] text-[var(--text-primary)] border-[var(--border-default)]'
              }`}
              aria-label={formatTemplate(t.app.livePointsAria, {
                total: livePoints.total.toLocaleString(locale),
                base: livePoints.base.toLocaleString(locale),
                bonus: livePoints.bonus.toLocaleString(locale)
              })}
            >
              {inGrace && speedBonusMax > 0 && (
                <Zap
                  className={`${large ? 'w-6 h-6' : 'w-3.5 h-3.5'} self-center shrink-0`}
                  aria-hidden="true"
                />
              )}
              <span className={`font-black ${large ? 'text-2xl sm:text-4xl' : 'text-base sm:text-lg'}`}>
                {livePoints.total.toLocaleString(locale)} {t.app.ptsUnit}
              </span>
              {speedBonusMax > 0 && (
                <span
                  className={`font-bold ${large ? 'text-base sm:text-xl' : 'text-xs'} ${
                    jokerActive || inGrace
                      ? 'opacity-90'
                      : livePoints.bonus > 0
                        ? 'text-[var(--accent)]'
                        : 'text-[var(--text-muted)]'
                  }`}
                >
                  ({livePoints.base.toLocaleString(locale)} + {livePoints.bonus.toLocaleString(locale)}
                  {jokerActive ? ' × 2' : ''})
                </span>
              )}
              {speedBonusMax === 0 && jokerActive && (
                <span className={`font-extrabold ${large ? 'text-base sm:text-xl' : 'text-xs'} opacity-90`}>
                  (2×)
                </span>
              )}
            </div>
          ) : (
            inGrace && gracePeriodSeconds > 0 && (
              <span className="inline-flex items-center gap-1 px-2.5 py-1 rounded-full bg-[var(--success-soft)] text-[var(--success)] text-sm">
                <Zap className="w-3.5 h-3.5" aria-hidden="true" />
                {t.app.fullBonusBadge}
              </span>
            )
          )}
        </div>
      </div>

      <div
        className={`w-full rounded-full overflow-hidden bg-[var(--bg-subtle)] ${large ? 'h-5' : 'h-3'}`}
        aria-hidden="true"
      >
        <div
          className="h-full rounded-full transition-[width] duration-100 ease-linear"
          style={{ width: `${pct}%`, backgroundColor: barColor }}
        />
      </div>
    </div>
  );
}
