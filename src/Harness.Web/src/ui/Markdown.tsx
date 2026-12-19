import { useEffect, useState } from 'react';
import { call } from '../bridge';

/**
 * Safe Markdown view of agent reports and messages: headings, paragraphs, lists, tables, code, emphasis, links
 * and images. Everything is built from React elements (no HTML injection). Images are fetched by the host
 * (media.image) and shown as data URLs, so the page never loads anything from outside by itself.
 */
export function Markdown({ text }: { text: string | null | undefined }) {
  const lines = (text ?? '').replace(/\r\n/g, '\n').split('\n');
  const blocks: React.ReactNode[] = [];
  let i = 0;
  while (i < lines.length) {
    const line = lines[i];
    const fence = /^```(\w*)/.exec(line);
    if (fence) {
      const code: string[] = [];
      i++;
      while (i < lines.length && !lines[i].startsWith('```')) code.push(lines[i++]);
      i++;
      blocks.push(<pre key={blocks.length} className="md-code mono">{code.join('\n')}</pre>);
      continue;
    }
    const heading = /^(#{1,6})\s+(.*)$/.exec(line);
    if (heading) {
      const level = Math.min(heading[1].length + 2, 6);
      const Tag = `h${level}` as 'h3';
      blocks.push(<Tag key={blocks.length} className="md-h">{inline(heading[2])}</Tag>);
      i++;
      continue;
    }
    if (/^\s*\|/.test(line)) {
      const rows: string[][] = [];
      while (i < lines.length && /^\s*\|/.test(lines[i])) {
        const cells = lines[i].trim().replace(/^\||\|$/g, '').split('|').map((c) => c.trim());
        if (!cells.every((c) => /^:?-{2,}:?$/.test(c))) rows.push(cells);
        i++;
      }
      blocks.push(
        <table key={blocks.length} className="md-table"><tbody>
          {rows.map((r, ri) => <tr key={ri}>{r.map((c, ci) => ri === 0 ? <th key={ci}>{inline(c)}</th> : <td key={ci}>{inline(c)}</td>)}</tr>)}
        </tbody></table>);
      continue;
    }
    if (/^\s*([-*]|\d+[.)])\s+/.test(line)) {
      const ordered = /^\s*\d+[.)]/.test(line);
      const items: string[] = [];
      while (i < lines.length && /^\s*([-*]|\d+[.)])\s+/.test(lines[i])) items.push(lines[i++].replace(/^\s*([-*]|\d+[.)])\s+/, ''));
      const List = ordered ? 'ol' : 'ul';
      blocks.push(<List key={blocks.length}>{items.map((it, n) => <li key={n}>{inline(it)}</li>)}</List>);
      continue;
    }
    if (line.trim() === '') {
      i++;
      continue;
    }
    const para: string[] = [];
    while (i < lines.length && lines[i].trim() !== '' && !/^(```|#{1,6}\s|\s*\||\s*([-*]|\d+[.)])\s+)/.test(lines[i])) para.push(lines[i++]);
    blocks.push(<p key={blocks.length} className="md-p">{inline(para.join('\n'))}</p>);
  }
  return <div className="md">{blocks}</div>;
}

/** Inline markup: images, links, bold, inline code. Unknown markup stays as text. */
function inline(text: string): React.ReactNode[] {
  const out: React.ReactNode[] = [];
  const pattern = /!\[([^\]]*)\]\(([^)\s]+)(?:\s+"[^"]*")?\)|\[([^\]]+)\]\(([^)\s]+)\)|\*\*([^*]+)\*\*|`([^`]+)`/g;
  let last = 0;
  let m: RegExpExecArray | null;
  while ((m = pattern.exec(text)) !== null) {
    if (m.index > last) out.push(text.slice(last, m.index));
    if (m[2] !== undefined) out.push(<MdImage key={out.length} alt={m[1]} source={m[2]} />);
    else if (m[4] !== undefined) out.push(<span key={out.length} className="md-link" title={m[4]}>{m[3]}</span>);
    else if (m[5] !== undefined) out.push(<b key={out.length}>{m[5]}</b>);
    else out.push(<code key={out.length} className="mono">{m[6]}</code>);
    last = pattern.lastIndex;
  }
  if (last < text.length) out.push(text.slice(last));
  return out;
}

function MdImage({ alt, source }: { alt: string; source: string }) {
  const [state, setState] = useState<{ url?: string; error?: string }>({});
  useEffect(() => {
    let alive = true;
    call<{ dataUrl: string }>('media.image', { source })
      .then((r) => { if (alive) setState({ url: r.dataUrl }); })
      .catch((e: unknown) => { if (alive) setState({ error: e instanceof Error ? e.message : String(e) }); });
    return () => { alive = false; };
  }, [source]);
  return (
    <figure className="md-figure">
      {state.url ? <img src={state.url} alt={alt} /> : <div className="small muted">{state.error ? `Изображение не загрузилось: ${state.error}` : 'Загрузка изображения...'}</div>}
      {alt && <figcaption className="small muted">{alt}</figcaption>}
      {state.error && <div className="small mono muted">{source}</div>}
    </figure>
  );
}
