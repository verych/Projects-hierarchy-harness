import type { EventDto } from '../types';

export interface FeedPage { events: EventDto[]; maxSequence: number }
type Query = (extra: object) => Promise<FeedPage>;

/** One filter's lifetime. Only database pages advance the cursor; push merely requests catch-up. */
export class FeedReader {
  events: EventDto[] = [];
  hasOlder = true;
  private cursor = 0;
  private initialized = false;
  private disposed = false;
  private reading = false;
  private requested = false;
  private loadingOlder = false;

  constructor(private query: Query, private changed: () => void, private capacity = 3000) {}

  dispose() { this.disposed = true; }

  async refresh(): Promise<void> {
    this.requested = true;
    if (this.reading || this.disposed) return;
    this.reading = true;
    try {
      do {
        this.requested = false;
        const initial = !this.initialized;
        const page = await this.query(initial ? {} : { afterSequence: String(this.cursor) });
        if (this.disposed) return;
        this.merge(page.events, false);
        if (initial) {
          this.initialized = true;
          this.hasOlder = page.events.length === 200;
        }
        // A full forward page may leave more matching events before maxSequence.
        this.cursor = initial || page.events.length < 200
          ? page.maxSequence : page.events[page.events.length - 1].sequence;
        this.requested ||= !initial && page.events.length === 200;
        this.changed();
      } while (this.requested && !this.disposed);
    } finally {
      this.reading = false;
    }
  }

  async loadOlder(): Promise<void> {
    const first = this.events[0]?.sequence;
    if (!first || this.loadingOlder || this.disposed) return;
    this.loadingOlder = true;
    try {
      const page = await this.query({ beforeSequence: String(first) });
      if (this.disposed) return;
      this.merge(page.events, true);
      this.hasOlder = page.events.length === 200;
      this.changed();
    } finally {
      this.loadingOlder = false;
    }
  }

  private merge(incoming: EventDto[], prepend: boolean) {
    // Dedupe only the retained window: discarded pages must remain reloadable.
    const unique = new Map(this.events.map(e => [e.id, e]));
    incoming.forEach(e => unique.set(e.id, e));
    const all = [...unique.values()].sort((a, b) => a.sequence - b.sequence);
    if (all.length > this.capacity && !prepend) this.hasOlder = true;
    this.events = prepend ? all.slice(0, this.capacity) : all.slice(-this.capacity);
  }
}
