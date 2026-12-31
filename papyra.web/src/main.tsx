// MUST be first. @lexical/code (via @lyfie/luthor) pulls in prismjs language
// components that read a bare `Prism` global, but prism's core only publishes
// that global from its own CommonJS factory. In a Rollup prod build the factory
// is lazy while the components are hoisted to top level, so they evaluated
// first and the bundle threw `ReferenceError: Prism is not defined` before
// React ever mounted (white screen — dev was unaffected). Importing the core
// here forces it to run, and publish `globalThis.Prism`, ahead of them.
import 'prismjs';
import { BASE, withBase } from './lib/basePath.ts';

import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import { BrowserRouter } from 'react-router-dom';
import { QueryClientProvider } from '@tanstack/react-query';
import { queryClient } from './lib/queryClient.ts';
import { ThemeProvider } from './hooks/ThemeProvider.tsx';
import { ToastProvider } from './components/ToastProvider.tsx';
import { ConfirmProvider } from './components/ConfirmProvider.tsx';
import { ShareOfferProvider } from './components/ShareOfferProvider.tsx';
import './index.css';
import App from './App.tsx';
import TopProgressBar from './components/TopProgressBar.tsx';
import ActivityDock from './components/ActivityDock.tsx';
import ErrorBoundary from './components/ErrorBoundary.tsx';
import ErrorScreen from './components/ErrorScreen.tsx';
import { crashActions } from './lib/errorActions.ts';
import ServerErrorNotices from './components/ServerErrorNotices.tsx';
import TooltipLayer from './components/TooltipLayer.tsx';
import DocumentPreviewHost from './components/DocumentPreview.tsx';
import { installServerErrorWatch } from './lib/errorReport.ts';
import { installSenderMark } from './lib/liveConnection.ts';
import { installClientErrorLog } from './lib/clientLog.ts';
import { installSelectionGuards } from './lib/selectionGuards.ts';
import { installResumeRefresh } from './lib/resume.ts';
import { initLocale } from './i18n/store.ts';
import { installChecklistRoles } from './lib/checklistRoles.ts';
import { trimAudioControls } from './lib/audioControls.ts';

// Before anything fetches: a server 500 anywhere surfaces its reference.
installServerErrorWatch();
installSenderMark();
// Browser crashes reach the admin's Settings → Logs (scrubbed; see clientLog).
installClientErrorLog();
// Selection menus: hidden mid-drag, docked above the keyboard on a phone.
installSelectionGuards();
// A checklist is a group of checkboxes, not a list (axe and screen readers both ask).
installChecklistRoles();
// The browser player's "more options" button clashes with the page's own media bar.
trimAudioControls(document.body);

// The language (?lang=, the saved choice, or the browser's) is set before the first paint, so nothing flashes in English.
// With no language file besides English this does nothing and loads nothing.
await initLocale();

// Demo mode: stand up the in-browser fake server BEFORE React mounts, so the
// very first request the app makes (the /api/auth/me session probe) is already
// answered. Dynamic import keeps every byte of src/demo out of the real build.
if (import.meta.env.VITE_DEMO) {
  const { startDemo } = await import('./demo');
  await startDemo();
}

// Coming back from the background: catch up on what the hub couldn't tell us.
if (!import.meta.env.VITE_DEMO) installResumeRefresh(queryClient);

// Offline shell + read cache. Only registered for the built app: in dev the
// module graph is served unbundled and a caching worker would fight HMR.
// Skipped in the demo — a worker caching synthetic responses would serve stale
// answers back to a backend that only exists in memory.
if (import.meta.env.PROD && !import.meta.env.VITE_DEMO && 'serviceWorker' in navigator) {
  window.addEventListener('load', () => {
    void navigator.serviceWorker.register(withBase('/sw.js'), { scope: `${BASE}/` }).catch(() => {
      /* offline support is an enhancement — a failed registration is not fatal */
    });
  });

  // A new worker that has claimed this page means a new build is live. Without
  // this an already-open tab kept running the previous bundle off the cached
  // shell until it was closed — an upgrade that never arrives.
  //
  // Only when a worker was ALREADY in charge: on a first visit the worker
  // installs and claims the page too, and reloading then is pure cost — it
  // reloaded every first-time visitor, and on a one-view share link that
  // second load spent the only view ("This link has reached its view limit"
  // a second after the note appeared).
  const hadController = !!navigator.serviceWorker.controller;
  let reloading = false;
  navigator.serviceWorker.addEventListener('controllerchange', () => {
    if (!hadController || reloading) return;
    reloading = true;
    window.location.reload();
  });
}

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    {/* Last line of defence: a crash anywhere shows what broke, not a blank page. */}
    <ErrorBoundary fallback={(info) => <ErrorScreen info={info} actions={crashActions} />}>
    <QueryClientProvider client={queryClient}>
      <ThemeProvider>
        <TopProgressBar />
        {/* Named long-running work (backup, restore, jobs), as a card in the corner. */}
        <ActivityDock />
        {/* The one tooltip: any element with data-tooltip (or a plain title, or an icon-only aria-label) gets it. */}
        <TooltipLayer />
        {/* A document opened from a note (PDF, text), over whatever page. */}
        <DocumentPreviewHost />
        <ToastProvider>
          <ServerErrorNotices />
          <ConfirmProvider>
            <ShareOfferProvider>
              <BrowserRouter basename={import.meta.env.VITE_DEMO ? import.meta.env.BASE_URL : BASE || '/'}>
                <App />
              </BrowserRouter>
            </ShareOfferProvider>
          </ConfirmProvider>
        </ToastProvider>
      </ThemeProvider>
    </QueryClientProvider>
    </ErrorBoundary>
  </StrictMode>,
);
