import {
  Children, cloneElement, createContext, isValidElement, useCallback, useContext, useEffect, useId, useRef, useState, Fragment,
  type ReactNode, type ReactElement, type InputHTMLAttributes, type SelectHTMLAttributes, type TextareaHTMLAttributes,
} from 'react';

/* ---------- History layers (phone back button / swipe closes the top overlay) ---------- */
let layerSeq = 0;
let pendingBacks = 0;
let idleQueue: (() => void)[] = [];
function flushIdle() {
  if (pendingBacks > 0) return;
  const q = idleQueue; idleQueue = [];
  q.forEach((fn) => fn());
}
if (typeof window !== 'undefined') {
  window.addEventListener('popstate', () => {
    if (pendingBacks > 0) pendingBacks--;
    setTimeout(flushIdle, 0);
  });
}
/** Run fn once every history.back() started by a closing overlay has landed (so a following navigate is not undone). */
export function whenHistoryIdle(fn: () => void) {
  setTimeout(() => { idleQueue.push(fn); flushIdle(); }, 0);
}

/**
 * While active, adds a same-URL history entry so the browser/phone Back gesture closes this overlay
 * instead of leaving the page. onBack may return false to refuse (e.g. the user kept unsaved changes).
 */
export function useHistoryLayer(active: boolean, onBack: () => boolean | void) {
  const cb = useRef(onBack);
  cb.current = onBack;
  useEffect(() => {
    if (!active) return;
    const id = `layer-${++layerSeq}`;
    let pushed = false;
    const push = () => {
      window.history.pushState({ ...(window.history.state ?? {}), __layer: id }, '');
      pushed = true;
    };
    const t = window.setTimeout(push, 0);
    const onPop = () => {
      if (!pushed || window.history.state?.__layer === id) return;
      pushed = false;
      if (cb.current() === false) push();
    };
    window.addEventListener('popstate', onPop);
    return () => {
      window.clearTimeout(t);
      window.removeEventListener('popstate', onPop);
      if (pushed && window.history.state?.__layer === id) {
        pendingBacks++;
        window.history.back();
      }
    };
  }, [active]);
}

/* ---------- Body scroll lock ---------- */
let locks = 0;
export function useScrollLock(active = true) {
  useEffect(() => {
    if (!active) return;
    const root = document.documentElement;
    if (locks++ === 0) {
      const gap = window.innerWidth - root.clientWidth;
      root.style.setProperty('--scroll-gap', `${Math.max(0, gap)}px`);
      root.classList.add('scroll-locked');
    }
    return () => {
      if (--locks === 0) { root.classList.remove('scroll-locked'); root.style.removeProperty('--scroll-gap'); }
    };
  }, [active]);
}

/* ---------- Focus helpers ---------- */
const FIELD_SEL = 'input:not([type=hidden]):not([disabled]):not([readonly]), select:not([disabled]), textarea:not([disabled]):not([readonly])';
const FOCUSABLE_SEL = 'a[href], button:not([disabled]), input:not([type=hidden]):not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])';

/** After a failed submit: open any collapsed section holding the first invalid field, scroll it into view and focus it. */
export function focusFirstInvalid(root?: Element | null) {
  requestAnimationFrame(() => requestAnimationFrame(() => {
    const el = (root ?? document).querySelector<HTMLElement>('[aria-invalid="true"]');
    if (!el) return;
    const det = el.closest('details');
    if (det && !det.open) det.open = true;
    el.scrollIntoView({ block: 'center', behavior: 'smooth' });
    el.focus({ preventScroll: true });
  }));
}

/* ---------- Modal ---------- */
const modalStack: string[] = [];

export function Modal({
  title, onClose, children, footer, wide, dirty, history = true,
}: {
  title: string; onClose: () => void; children: ReactNode; footer?: ReactNode; wide?: boolean;
  /** Ask before discarding when closed by Escape, backdrop, the close button or the phone Back gesture. */
  dirty?: boolean;
  /** Let the browser Back gesture close this dialog (default true). */
  history?: boolean;
}) {
  const ref = useRef<HTMLDivElement>(null);
  const titleId = useId();
  const closeRef = useRef(onClose);
  closeRef.current = onClose;
  const dirtyRef = useRef(!!dirty);
  dirtyRef.current = !!dirty;

  const requestClose = useCallback(() => {
    if (dirtyRef.current && !window.confirm('Discard your changes?')) return false;
    closeRef.current();
    return true;
  }, []);

  useHistoryLayer(history, requestClose);
  useScrollLock();

  useEffect(() => {
    const el = ref.current!;
    const prev = document.activeElement as HTMLElement | null;
    modalStack.push(titleId);
    const firstField = () => el.querySelector<HTMLElement>(`.modal-body :is(${FIELD_SEL})`);
    let observer: MutationObserver | null = null;
    if (!el.contains(document.activeElement)) {
      const f = firstField() ?? el.querySelector<HTMLElement>('.modal-foot button:not([disabled])');
      if (f) f.focus({ preventScroll: true });
      else {
        el.focus({ preventScroll: true });
        // Content that loads after opening (e.g. a form waiting for options): move focus to its first field once.
        observer = new MutationObserver(() => {
          if (document.activeElement !== el) { observer?.disconnect(); return; }
          const ff = firstField();
          if (ff) { ff.focus({ preventScroll: true }); observer?.disconnect(); }
        });
        observer.observe(el, { childList: true, subtree: true });
      }
    }
    const onKey = (e: KeyboardEvent) => {
      if (modalStack[modalStack.length - 1] !== titleId) return;
      if (e.key === 'Escape') { e.preventDefault(); requestClose(); return; }
      if (e.key !== 'Tab') return;
      const items = Array.from(el.querySelectorAll<HTMLElement>(FOCUSABLE_SEL)).filter((x) => x.offsetParent !== null);
      if (!items.length) { e.preventDefault(); return; }
      const first = items[0], last = items[items.length - 1], act = document.activeElement;
      if (e.shiftKey && (act === first || act === el)) { e.preventDefault(); last.focus(); }
      else if (!e.shiftKey && act === last) { e.preventDefault(); first.focus(); }
      else if (!el.contains(act)) { e.preventDefault(); first.focus(); }
    };
    document.addEventListener('keydown', onKey);
    return () => {
      observer?.disconnect();
      document.removeEventListener('keydown', onKey);
      const i = modalStack.lastIndexOf(titleId);
      if (i >= 0) modalStack.splice(i, 1);
      if (prev && document.contains(prev)) prev.focus({ preventScroll: true });
    };
  }, [titleId, requestClose]);

  return (
    <div className="modal-backdrop" onMouseDown={(e) => e.target === e.currentTarget && requestClose()}>
      <div ref={ref} tabIndex={-1} className={'modal' + (wide ? ' wide' : '')} role="dialog" aria-modal="true" aria-labelledby={titleId}>
        <div className="modal-head">
          <h2 id={titleId}>{title}</h2>
          <button type="button" className="btn ghost sm modal-x" onClick={() => requestClose()} aria-label="Close">✕</button>
        </div>
        <div className="modal-body">{children}</div>
        {footer && <div className="modal-foot">{footer}</div>}
      </div>
    </div>
  );
}

export function ConfirmDialog({
  title, message, confirmLabel = 'Delete', danger = true, onConfirm, onClose,
}: { title: string; message: ReactNode; confirmLabel?: string; danger?: boolean; onConfirm: () => void | Promise<void>; onClose: () => void }) {
  const [busy, setBusy] = useState(false);
  return (
    <Modal
      title={title}
      onClose={onClose}
      // A confirm's own result often navigates (e.g. closing a ?open= drawer), so it leaves history alone.
      history={false}
      footer={
        <>
          <button type="button" className="btn" onClick={onClose}>Cancel</button>
          <button
            type="button"
            className={'btn ' + (danger ? 'danger' : 'primary')}
            disabled={busy}
            onClick={async () => { setBusy(true); try { await onConfirm(); } finally { setBusy(false); } }}
          >{busy ? 'Working…' : confirmLabel}</button>
        </>
      }
    >
      <p className="confirm-msg">{message}</p>
    </Modal>
  );
}

/* ---------- Toasts ---------- */
type Tone = 'ok' | 'bad' | 'info';
interface Toast { id: number; tone: Tone; text: string }
const ToastCtx = createContext<(text: string, tone?: Tone) => void>(() => {});

export function ToastProvider({ children }: { children: ReactNode }) {
  const [items, setItems] = useState<Toast[]>([]);
  const next = useRef(1);
  const push = useCallback((text: string, tone: Tone = 'ok') => {
    const id = next.current++;
    setItems((l) => [...l, { id, tone, text }]);
    setTimeout(() => setItems((l) => l.filter((t) => t.id !== id)), tone === 'bad' ? 7000 : 3500);
  }, []);
  return (
    <ToastCtx.Provider value={push}>
      {children}
      <div className="toasts" role="status" aria-live="polite">
        {items.map((t) => <div key={t.id} className={`toast ${t.tone}`}>{t.text}</div>)}
      </div>
    </ToastCtx.Provider>
  );
}
/** toast('Saved'), toast(err.message, 'bad') */
export const useToast = () => useContext(ToastCtx);

/* ---------- Form fields ---------- */
export function Field({ label, hint, error, children }: { label: string; hint?: string; error?: string | null; children: ReactNode }) {
  const id = useId();
  const only = Children.count(children) === 1 && isValidElement(children) && children.type !== Fragment ? children as ReactElement<Record<string, unknown>> : null;
  const control = only && error
    ? cloneElement(only, { 'aria-invalid': true, 'aria-describedby': `${id}-err` })
    : only && hint ? cloneElement(only, { 'aria-describedby': `${id}-hint` }) : children;
  return (
    <label className="field">
      <span className="field-label">{label}</span>
      {control}
      {hint && !error && <span className="field-hint" id={`${id}-hint`}>{hint}</span>}
      {error && <span className="field-error" id={`${id}-err`}>{error}</span>}
    </label>
  );
}

/** Keyboard/autocorrect hints for technical text fields (phones otherwise capitalise and "correct" them). */
const plain = { autoCapitalize: 'none', autoCorrect: 'off', spellCheck: false, autoComplete: 'off' } as const;
export const inputHints = {
  ip: { ...plain, inputMode: 'decimal' },
  cidr: { ...plain, inputMode: 'url' },
  mac: plain,
  hostname: plain,
  url: { ...plain, inputMode: 'url' },
  username: { autoCapitalize: 'none', autoCorrect: 'off', spellCheck: false },
  numeric: { inputMode: 'numeric' },
} as const;

/** Field errors from an API error body: { errors: { field: msg } } or { field, error }. */
export function apiFieldErrors(err: unknown): Record<string, string> | null {
  const d = (err as { details?: unknown } | null)?.details as { errors?: Record<string, string>; field?: string; error?: string } | undefined;
  if (!d || typeof d !== 'object') return null;
  if (d.errors && typeof d.errors === 'object' && Object.keys(d.errors).length) return d.errors;
  if (typeof d.field === 'string' && d.field) return { [d.field]: String(d.error ?? 'Invalid value.') };
  return null;
}
export const TextInput = (p: InputHTMLAttributes<HTMLInputElement>) => <input {...p} />;
export const Select = (p: SelectHTMLAttributes<HTMLSelectElement>) => <select className="select" {...p} />;
export const Textarea = (p: TextareaHTMLAttributes<HTMLTextAreaElement>) => <textarea className="textarea" rows={3} {...p} />;

export function Switch({ checked, onChange, label }: { checked: boolean; onChange: (v: boolean) => void; label: string }) {
  return (
    <label className="switch">
      <input type="checkbox" checked={checked} onChange={(e) => onChange(e.target.checked)} />
      <span className="track" aria-hidden />
      <span>{label}</span>
    </label>
  );
}

/* ---------- Misc ---------- */
export function Badge({ tone = 'neutral', children }: { tone?: 'neutral' | 'ok' | 'warn' | 'bad' | 'info'; children: ReactNode }) {
  return <span className={`badge ${tone}`}>{children}</span>;
}

export function Tabs<T extends string>({ value, onChange, tabs }: { value: T; onChange: (v: T) => void; tabs: { id: T; label: string; count?: number }[] }) {
  return (
    <div className="tabs" role="tablist">
      {tabs.map((t) => (
        <button key={t.id} role="tab" aria-selected={value === t.id} className={value === t.id ? 'on' : ''} onClick={() => onChange(t.id)}>
          {t.label}{t.count !== undefined && <span className="tab-count">{t.count}</span>}
        </button>
      ))}
    </div>
  );
}

export function Spinner({ label = 'Loading…' }: { label?: string }) {
  return <div className="muted spinner">{label}</div>;
}

export function ErrorNote({ error }: { error: unknown }) {
  return <div className="error" role="alert">{error instanceof Error ? error.message : String(error)}</div>;
}

export function useDebounced<T>(value: T, ms = 250) {
  const [v, setV] = useState(value);
  useEffect(() => { const t = setTimeout(() => setV(value), ms); return () => clearTimeout(t); }, [value, ms]);
  return v;
}

/** Relative time like "5m ago" from an ISO timestamp (UTC if no zone given). */
export function timeAgo(iso: string | null | undefined): string {
  if (!iso) return '—';
  const t = new Date(/[zZ]|[+-]\d\d:?\d\d$/.test(iso) ? iso : iso + 'Z').getTime();
  const s = Math.max(0, Math.round((Date.now() - t) / 1000));
  if (s < 60) return 'just now';
  if (s < 3600) return `${Math.floor(s / 60)}m ago`;
  if (s < 86400) return `${Math.floor(s / 3600)}h ago`;
  return `${Math.floor(s / 86400)}d ago`;
}
