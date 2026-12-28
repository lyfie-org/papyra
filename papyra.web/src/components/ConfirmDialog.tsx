import { useEffect, useRef, useState } from 'react';
import { createPortal } from 'react-dom';
import { AlertTriangle } from 'lucide-react';
import { useDialogFocus } from '../hooks/useDialogFocus';
import './ConfirmDialog.css';

interface Props {
  title: string;
  /** What will happen, and what cannot be undone. */
  body: string;
  /** Names the action, not "OK" — the button should read as the thing it does. */
  confirmLabel: string;
  cancelLabel?: string;
  /** Red treatment for anything unrecoverable. */
  destructive?: boolean;
  remember?: { label: string; onRemember: () => void };
  onConfirm: () => void;
  onCancel: () => void;
}

/**
 * Papyra's own confirmation, replacing `window.confirm`.
 *
 * The browser dialog cannot be styled, cannot explain itself beyond one string,
 * blocks the whole tab, and renders in a typeface that has nothing to do with the
 * rest of the app. It also gave a delete-to-Trash the same weight as an
 * unrecoverable purge, which trains people to dismiss it without reading.
 *
 * So this is deliberately scarce: reversible actions get a toast instead, and
 * only genuinely destructive ones reach here — where the wording can say exactly
 * what is lost.
 */
export default function ConfirmDialog({
  title, body, confirmLabel, cancelLabel = 'Cancel', destructive, remember, onConfirm, onCancel,
}: Props) {
  const [remembered, setRemembered] = useState(false);
  const ref = useRef<HTMLDivElement | null>(null);
  useDialogFocus(ref);
  const confirmRef = useRef<HTMLButtonElement | null>(null);

  useEffect(() => {
    // Capture phase, and the event stops here: this dialog owns Escape while
    // it is open. Listening in the bubble phase let the note underneath (whose
    // own Escape handler was registered first) close as well.
    const onKey = (e: KeyboardEvent) => {
      if (e.key !== 'Escape') return;
      e.preventDefault();
      e.stopImmediatePropagation();
      onCancel();
    };
    window.addEventListener('keydown', onKey, true);
    return () => window.removeEventListener('keydown', onKey, true);
  }, [onCancel]);

  // Focus Cancel, not Confirm: a stray Enter should not destroy anything.
  useEffect(() => { confirmRef.current?.focus(); }, []);

  // Portalled to <body>. Opened from a card, this used to render inside the
  // grid cell, and the cell is positioned with a CSS transform — which makes it
  // the containing block for anything `position: fixed` inside it. The
  // "full-screen" overlay was clipped to one column. Pointer events are stopped
  // at the root because React still bubbles them up the component tree, where
  // the card's drag handle would read a click in the dialog as a drag.
  return createPortal(
    <div
      className="confirm"
      onMouseDown={e => { if (e.target === e.currentTarget) onCancel(); }}
      onPointerDown={e => e.stopPropagation()}
      onClick={e => e.stopPropagation()}
    >
      <div
        ref={ref}
        className="confirm__box"
        role="alertdialog"
        aria-modal="true"
        aria-labelledby="confirm-title"
        aria-describedby="confirm-body"
      >
        {destructive && <AlertTriangle className="confirm__icon" size={20} aria-hidden="true" />}
        <h2 className="confirm__title" id="confirm-title">{title}</h2>
        <p className="confirm__body" id="confirm-body">{body}</p>
        {remember && (
          <label className="confirm__remember">
            <input type="checkbox" checked={remembered} onChange={e => setRemembered(e.target.checked)} />
            {remember.label}
          </label>
        )}
        <div className="confirm__actions">
          <button ref={confirmRef} type="button" className="confirm__btn" onClick={onCancel}>
            {cancelLabel}
          </button>
          <button
            type="button"
            className={`confirm__btn confirm__btn--go${destructive ? ' confirm__btn--danger' : ''}`}
            onClick={() => {
              if (remembered) remember?.onRemember();
              onConfirm();
            }}
          >
            {confirmLabel}
          </button>
        </div>
      </div>
    </div>,
    document.body,
  );
}
