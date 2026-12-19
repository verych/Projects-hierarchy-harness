import { useEffect, useRef, useState, type ReactNode } from 'react';

interface Props<T> {
  items: T[];
  rowHeight: number;
  render(item: T): ReactNode;
  keyOf(item: T): string;
  onNearTop?(): void;
  /** Follow new items while the user stays at the bottom; stop when they scroll up. */
  follow: boolean;
  onFollowChange(follow: boolean): void;
}

/** Fixed-height windowed list: the DOM contains only the visible window plus a small overscan. */
export function VirtualList<T>({ items, rowHeight, render, keyOf, onNearTop, follow, onFollowChange }: Props<T>) {
  const ref = useRef<HTMLDivElement>(null);
  const [scrollTop, setScrollTop] = useState(0);
  const [height, setHeight] = useState(400);
  const previousKeys = useRef(items.map(keyOf));

  useEffect(() => {
    const el = ref.current;
    if (!el) return;
    const ro = new ResizeObserver(() => setHeight(el.clientHeight));
    ro.observe(el);
    return () => ro.disconnect();
  }, []);

  useEffect(() => {
    const el = ref.current;
    if (!el) return;
    if (follow) {
      el.scrollTop = el.scrollHeight;
    } else {
      // Anchor by identity, including when a full cache drops the opposite end of the list.
      const oldIndex = Math.floor(el.scrollTop / rowHeight);
      const anchor = previousKeys.current[oldIndex];
      const newIndex = anchor ? items.findIndex(item => keyOf(item) === anchor) : -1;
      if (newIndex >= 0) el.scrollTop += (newIndex - oldIndex) * rowHeight;
    }
    setScrollTop(el.scrollTop);
    previousKeys.current = items.map(keyOf);
  }, [items, follow, rowHeight, keyOf]);

  const onScroll = () => {
    const el = ref.current!;
    setScrollTop(el.scrollTop);
    const atBottom = el.scrollHeight - el.scrollTop - el.clientHeight < rowHeight * 2;
    if (atBottom !== follow) onFollowChange(atBottom);
    if (el.scrollTop < rowHeight * 5) onNearTop?.();
  };

  const overscan = 10;
  const start = Math.max(0, Math.floor(scrollTop / rowHeight) - overscan);
  const end = Math.min(items.length, Math.ceil((scrollTop + height) / rowHeight) + overscan);
  return (
    <div ref={ref} onScroll={onScroll} style={{ overflow: 'auto', height: '100%', position: 'relative' }} tabIndex={0}>
      <div style={{ height: items.length * rowHeight, position: 'relative' }}>
        {items.slice(start, end).map((item, i) => (
          <div key={keyOf(item)} style={{ position: 'absolute', top: (start + i) * rowHeight, left: 0, right: 0, height: rowHeight }}>
            {render(item)}
          </div>
        ))}
      </div>
    </div>
  );
}
