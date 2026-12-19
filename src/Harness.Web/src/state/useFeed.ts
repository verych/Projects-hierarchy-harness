import { useCallback, useEffect, useRef, useState } from 'react';
import { call, onPush } from '../bridge';
import type { Detail, EventDto } from '../types';
import { FeedReader, type FeedPage } from './FeedReader';

export interface FeedFilter {
  teamId: string | null;
  agentId?: string | null;
  ticketId?: string | null;
  detail: Detail;
  onlyErrors: boolean;
  search: string;
  types: string;
}

/** Database filtering is authoritative for historical pages and committed push notifications. */
export function useFeed(filter: FeedFilter) {
  const [events, setEvents] = useState<EventDto[]>([]);
  const [hasOlder, setHasOlder] = useState(true);
  const reader = useRef<FeedReader | null>(null);
  const key = JSON.stringify(filter);

  useEffect(() => {
    const f = JSON.parse(key) as FeedFilter;
    const current = new FeedReader(extra => call<FeedPage>('runtime.events', {
      teamId: f.teamId, agentId: f.agentId ?? null, ticketId: f.ticketId ?? null, detail: f.detail,
      onlyErrors: f.onlyErrors, search: f.search || null, types: f.types || null, limit: 200, ...extra,
    }), () => {
      setEvents(current.events);
      setHasOlder(current.hasOlder);
    });
    reader.current = current;
    setEvents([]);
    setHasOlder(true);
    const refresh = () => { void current.refresh().catch(() => undefined); };
    // Coalesce bursts; the cursor never jumps past a lost push or an unfinished page request.
    let pushTimer: number | undefined;
    const off = onPush(() => {
      if (pushTimer !== undefined) return;
      pushTimer = window.setTimeout(() => { pushTimer = undefined; refresh(); }, 50);
    });
    refresh();
    const timer = window.setInterval(refresh, 5000);
    return () => {
      current.dispose();
      off();
      window.clearTimeout(pushTimer);
      window.clearInterval(timer);
    };
  }, [key]);

  const loadOlder = useCallback(async () => {
    await reader.current?.loadOlder().catch(() => undefined);
  }, []);

  return { events, hasOlder, loadOlder };
}
