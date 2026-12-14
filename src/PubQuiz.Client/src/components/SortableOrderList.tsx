import React, { useEffect, useRef, useState } from 'react';
import { Reorder, useDragControls } from 'framer-motion';
import { GripVertical } from 'lucide-react';
import { formatTemplate, useI18n } from '../i18n/I18nContext';

interface SortableOrderListProps {
  items: string[];
  onChange: (nextItems: string[]) => void;
  disabled?: boolean;
  instructions?: string;
}

const AUTO_SCROLL_EDGE_PX = 84;
const AUTO_SCROLL_MAX_SPEED = 11;

function triggerHaptic(durationMs: number) {
  try {
    if (typeof navigator !== 'undefined' && typeof navigator.vibrate === 'function') {
      navigator.vibrate(durationMs);
    }
  } catch {
    // Ignore unsupported or restricted vibration
  }
}

interface SortableRowProps {
  item: string;
  index: number;
  total: number;
  disabled: boolean;
  isDragging: boolean;
  onDragStateChange: (dragging: boolean) => void;
  onKeyboardMove: (fromIndex: number, toIndex: number) => void;
}

function SortableRow({
  item,
  index,
  total,
  disabled,
  isDragging,
  onDragStateChange,
  onKeyboardMove
}: SortableRowProps) {
  const { t } = useI18n();
  const controls = useDragControls();
  const handleRef = useRef<HTMLButtonElement | null>(null);

  const handleCardPointerDown = (e: React.PointerEvent<HTMLLIElement>) => {
    if (disabled) return;
    // On desktop mouse, allow grabbing anywhere on the row; on touch/pen, let the text area scroll natively
    if (e.pointerType === 'mouse' && e.button === 0) {
      e.preventDefault();
      controls.start(e);
    }
  };

  const handleGripPointerDown = (e: React.PointerEvent<HTMLButtonElement>) => {
    if (disabled) return;
    // Prevent iOS Safari text selection / scroll takeover when dragging via the handle
    e.preventDefault();
    e.stopPropagation();
    controls.start(e);
  };

  const handleGripKeyDown = (e: React.KeyboardEvent<HTMLButtonElement>) => {
    if (disabled) return;
    let targetIndex: number | null = null;
    if (e.key === 'ArrowUp' && index > 0) {
      targetIndex = index - 1;
    } else if (e.key === 'ArrowDown' && index < total - 1) {
      targetIndex = index + 1;
    } else if (e.key === 'Home' && index > 0) {
      targetIndex = 0;
    } else if (e.key === 'End' && index < total - 1) {
      targetIndex = total - 1;
    }

    if (targetIndex !== null) {
      e.preventDefault();
      onKeyboardMove(index, targetIndex);
      // Keep focus on the moved handle after React reconciles the list order
      window.requestAnimationFrame(() => {
        handleRef.current?.focus();
      });
    }
  };

  return (
    <Reorder.Item
      value={item}
      drag={disabled ? false : 'y'}
      dragListener={false}
      dragControls={controls}
      layout="position"
      transition={{ layout: { type: 'spring', stiffness: 520, damping: 36 } }}
      whileDrag={{
        scale: 1.03,
        zIndex: 40,
        boxShadow: '0 14px 32px rgba(0, 0, 0, 0.22)'
      }}
      onDragStart={() => {
        onDragStateChange(true);
        triggerHaptic(10);
      }}
      onDragEnd={() => {
        onDragStateChange(false);
      }}
      onPointerDown={handleCardPointerDown}
      style={{ touchAction: 'pan-y' }}
      className={`relative rounded-2xl border-2 flex items-center justify-between gap-2.5 pl-3.5 pr-2 py-2 min-h-[60px] select-none transition-colors ${
        disabled ? 'opacity-65' : 'sm:cursor-grab sm:active:cursor-grabbing'
      } ${
        isDragging
          ? 'bg-[var(--accent-soft)] border-[var(--accent)] ring-2 ring-[var(--accent)]/25'
          : 'bg-[var(--bg-elevated)] border-[var(--border-default)]'
      }`}
    >
      {/* Left + Center: Rank badge and text label — freely scrollable by touch swipe */}
      <div className="flex items-center gap-3 min-w-0 flex-1 py-1.5" style={{ touchAction: 'pan-y' }}>
        <span
          className={`w-8 h-8 rounded-full font-black text-sm flex items-center justify-center shrink-0 tabular-nums transition-colors ${
            isDragging
              ? 'bg-[var(--accent)] text-[var(--accent-text)] scale-110'
              : 'bg-[var(--accent)] text-[var(--accent-text)]'
          }`}
          aria-hidden="true"
        >
          {index + 1}
        </span>
        <span className="font-bold text-base leading-snug break-words">{item}</span>
      </div>

      {/* Right: Dedicated touch drag handle with isolated touch-action: none */}
      <button
        ref={handleRef}
        type="button"
        disabled={disabled}
        onPointerDown={handleGripPointerDown}
        onKeyDown={handleGripKeyDown}
        onContextMenu={(e) => e.preventDefault()}
        aria-label={formatTemplate(t.play.dragHandleAria, {
          item,
          position: index + 1,
          total
        })}
        style={{
          touchAction: 'none',
          WebkitUserSelect: 'none',
          userSelect: 'none',
          WebkitTouchCallout: 'none'
        }}
        className={`shrink-0 min-w-[50px] min-h-[48px] self-stretch rounded-xl border flex items-center justify-center transition-colors ${
          disabled
            ? 'bg-[var(--bg-surface)]/60 border-[var(--border-subtle)] text-[var(--text-muted)] cursor-not-allowed'
            : isDragging
              ? 'bg-[var(--accent)] border-[var(--accent)] text-[var(--accent-text)] cursor-grabbing'
              : 'bg-[var(--bg-surface)] border-[var(--border-default)] text-[var(--text-secondary)] hover:border-[var(--accent)] hover:text-[var(--accent)] cursor-grab active:cursor-grabbing'
        }`}
      >
        <GripVertical className="w-5 h-5" aria-hidden="true" />
      </button>
    </Reorder.Item>
  );
}

export function SortableOrderList({
  items,
  onChange,
  disabled = false,
  instructions
}: SortableOrderListProps) {
  const { t } = useI18n();
  const [draggingItem, setDraggingItem] = useState<string | null>(null);
  const [announcement, setAnnouncement] = useState('');
  const pointerYRef = useRef<number | null>(null);

  // Gently auto-scroll the viewport when dragging near top/bottom edges on small screens
  useEffect(() => {
    if (!draggingItem) {
      pointerYRef.current = null;
      return;
    }

    const handlePointerMove = (e: PointerEvent) => {
      pointerYRef.current = e.clientY;
    };

    let rafId = 0;
    const tick = () => {
      const y = pointerYRef.current;
      if (y !== null) {
        const vh = window.innerHeight;
        if (y < AUTO_SCROLL_EDGE_PX) {
          const ratio = (AUTO_SCROLL_EDGE_PX - y) / AUTO_SCROLL_EDGE_PX;
          window.scrollBy(0, -Math.ceil(ratio * AUTO_SCROLL_MAX_SPEED));
        } else if (y > vh - AUTO_SCROLL_EDGE_PX) {
          const ratio = (y - (vh - AUTO_SCROLL_EDGE_PX)) / AUTO_SCROLL_EDGE_PX;
          window.scrollBy(0, Math.ceil(ratio * AUTO_SCROLL_MAX_SPEED));
        }
      }
      rafId = window.requestAnimationFrame(tick);
    };

    window.addEventListener('pointermove', handlePointerMove, { passive: true });
    rafId = window.requestAnimationFrame(tick);

    return () => {
      window.removeEventListener('pointermove', handlePointerMove);
      window.cancelAnimationFrame(rafId);
    };
  }, [draggingItem]);

  const handleReorder = (nextOrder: string[]) => {
    if (disabled) return;
    if (nextOrder.some((val, idx) => val !== items[idx])) {
      triggerHaptic(6);
      onChange(nextOrder);
    }
  };

  const handleKeyboardMove = (fromIndex: number, toIndex: number) => {
    if (disabled || fromIndex === toIndex || toIndex < 0 || toIndex >= items.length) return;
    const next = [...items];
    const [moved] = next.splice(fromIndex, 1);
    next.splice(toIndex, 0, moved);
    onChange(next);
    setAnnouncement(
      formatTemplate(t.play.orderingMovedAnnouncement, {
        item: moved,
        position: toIndex + 1,
        total: next.length
      })
    );
  };

  return (
    <div className="surface-card p-4 space-y-3">
      <p className="text-sm font-semibold text-[var(--text-secondary)] m-0 leading-snug">
        {instructions ?? t.play.orderingInstructions}
      </p>

      <div className="visually-hidden" role="status" aria-live="polite" aria-atomic="true">
        {announcement}
      </div>

      <Reorder.Group
        as="ol"
        axis="y"
        values={items}
        onReorder={handleReorder}
        className="list-none p-0 m-0 space-y-2.5"
      >
        {items.map((item, idx) => (
          <SortableRow
            key={item}
            item={item}
            index={idx}
            total={items.length}
            disabled={disabled}
            isDragging={draggingItem === item}
            onDragStateChange={(dragging) => {
              setDraggingItem(dragging ? item : (prev) => (prev === item ? null : prev));
            }}
            onKeyboardMove={handleKeyboardMove}
          />
        ))}
      </Reorder.Group>
    </div>
  );
}
