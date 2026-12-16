import React, {
  createContext,
  useContext,
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
} from 'react';
import { createPortal } from 'react-dom';
import { createRoot } from 'react-dom/client';
import { TourProvider, memoryStorage, useEngine } from '@tourkit/react';
import { chapters } from './chapters.js';
import './guide.css';

const Controls = createContext(null);
const theme = {
  zIndex: 2200,
  accent: '#086749',
  card: { maxWidth: 360 },
  arrow: { show: false },
  ring: { show: false },
  motion: { morph: 0, travel: 0, fade: 0 },
};
const slots = { Card };
const receipt = () => document.querySelector('#receipt');
const launcher = () =>
  document.getElementById(receipt()?.open ? 'receipt-guide' : 'header-guide');

// Read only a safe chapter key. Never read form fields, cookies or identity data.
function snapshot() {
  const main = document.querySelector('main');
  const key = main?.dataset.chapter;
  const modal = receipt()?.open;
  const chapter = modal && key === 'receipt' ? 'finish' : key;
  const busy =
    main?.getAttribute('aria-busy') === 'true' ||
    !key ||
    (modal && chapter !== 'finish');
  return { chapter, busy, modal };
}
function Guide() {
  const [state, update] = useState(snapshot);
  const [mode, change] = useState('off');
  const [missing, warn] = useState(false);
  const { chapter, busy, modal } = state;
  // Repeated owner signatures and status checks each deserve their own explanation.
  const storage = useMemo(() => memoryStorage(), [chapter]);
  const previous = useRef(chapter);
  useEffect(() => {
    // Blazor replaces the prerendered main and dialog on the first circuit.
    const refresh = () => {
      const next = snapshot();
      update((old) =>
        old.chapter === next.chapter &&
        old.busy === next.busy &&
        old.modal === next.modal
          ? old
          : next,
      );
    };
    const observer = new MutationObserver(refresh);
    observer.observe(document.body, {
      childList: true,
      subtree: true,
      attributes: true,
      attributeFilter: ['data-chapter', 'aria-busy', 'open'],
    });
    refresh();
    return () => observer.disconnect();
  }, []);
  useEffect(() => {
    if (busy || previous.current === chapter) return;
    previous.current = chapter;
    warn(false);
    if (mode === 'task') change('tour');
  }, [chapter, busy, mode]);
  const config = useMemo(() => {
    if (!Object.hasOwn(chapters, chapter)) return null;
    const [target, title, explanation, instruction] = chapters[chapter];
    return {
      id: chapter,
      version: 1,
      steps: [
        { id: 'explain', target: null, title, body: explanation },
        {
          id: 'act',
          target,
          title,
          body: instruction,
          interaction: 'block',
          gateTimeoutMs: 1200,
          onGateTimeout: 'abort',
          scroll: { block: 'center', behavior: 'auto' },
        },
      ],
    };
  }, [chapter]);
  const active = mode === 'tour' && !busy && config;
  const target = () => config && document.querySelector(config.steps[1].target);
  const focus = (element) =>
    requestAnimationFrame(() => {
      if (element?.isConnected) {
        element.focus({ preventScroll: true });
        element.scrollIntoView({ block: 'center', behavior: 'instant' });
      }
    });
  function stop(nextMode) {
    change(nextMode);
    warn(false);
    requestAnimationFrame(() =>
      focus(
        launcher()?.querySelector('button') ??
          receipt()?.querySelector('[data-tour-id="close"]'),
      ),
    );
  }
  function unavailable() {
    change('paused');
    warn(true);
  }
  function handOff() {
    const node = target();
    if (!node || !node.getClientRects().length || node.matches(':disabled'))
      return unavailable();
    change(chapter === 'finish' ? 'off' : 'task');
    focus(node);
  }
  function onEvent(event) {
    if (event === 'target:timeout') unavailable();
    if (event === 'tour:complete') handOff();
    if (event === 'tour:abort') stop('paused');
  }
  const host = launcher();
  return (
    <>
      {host &&
        (!modal || (chapter === 'finish' && mode !== 'off')) &&
        createPortal(
          <>
            <div
              className="guide-tools"
              aria-label="Guided preview"
              role="group"
            >
              <button
                disabled={busy || !config}
                onClick={() => {
                  warn(false);
                  change('tour');
                }}
              >
                {mode === 'off' ? 'Start Guided Tour' : 'Resume Tour'}
              </button>
              {mode !== 'off' && (
                <button className="quiet" onClick={() => stop('off')}>
                  End Tour
                </button>
              )}
            </div>
            {missing && (
              <div className="toast guide-error" role="alert">
                Tour control unavailable. Return to the task and resume.
                <button onClick={() => warn(false)}>Dismiss Guide Error</button>
              </div>
            )}
          </>,
          host,
        )}
      {active && (
        <Controls.Provider value={{ stop, handOff, chapter }}>
          <TourProvider
            key={chapter}
            tours={[config]}
            storage={storage}
            theme={theme}
            components={slots}
            container={modal ? receipt() : null}
            onEvent={onEvent}
          >
            <Begin config={config} unavailable={unavailable} />
          </TourProvider>
        </Controls.Provider>
      )}
    </>
  );
}

function Begin({ config, unavailable }) {
  const engine = useEngine();
  useEffect(() => {
    if (!document.querySelector(config.steps[1].target)) return unavailable();
    void engine.start(config.id).catch(unavailable);
  }, [engine, config]);
  return null;
}

function Card({ step, index, total, isLast, next, prev, placement }) {
  const { stop, handOff, chapter } = useContext(Controls);
  const card = useRef(null);
  useLayoutEffect(() => {
    const node = card.current.closest('[data-tourkit="card-wrap"]');
    const fit = () => {
      const rect = node.getBoundingClientRect();
      const clamp = (v, bound) => Math.max(10, Math.min(v, bound - 10)) + 'px';
      node.style.setProperty(
        '--left',
        clamp(placement.left, innerWidth - rect.width),
      );
      node.style.setProperty(
        '--top',
        clamp(placement.top, innerHeight - rect.height),
      );
    };
    const resize = new ResizeObserver(fit);
    resize.observe(node);
    window.addEventListener('resize', fit);
    fit();
    return () => {
      resize.disconnect();
      window.removeEventListener('resize', fit);
    };
  }, [placement.left, placement.top]);
  return (
    <div className="guide-card" data-chapter={chapter} ref={card}>
      <div className="eyebrow">
        Guided Preview · {index + 1} of {total}
      </div>
      <h2>{step.title}</h2>
      <p>{step.body}</p>
      <div className="guide-actions">
        {index > 0 && (
          <button className="secondary" onClick={prev}>
            Back
          </button>
        )}
        <button onClick={isLast ? handOff : next}>
          {!isLast
            ? 'Next'
            : chapter === 'finish'
              ? 'Finish Tour'
              : 'Try This Step'}
        </button>
      </div>
      <div className="guide-actions">
        <button className="quiet" onClick={() => stop('paused')}>
          Pause Tour
        </button>
        <button className="quiet" onClick={() => stop('off')}>
          End Guided Tour
        </button>
      </div>
    </div>
  );
}

createRoot(document.getElementById('preview-guide')).render(<Guide />);
