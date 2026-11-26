/** Read captured outbound mail from Mailpit (https://mailpit.axllent.org) at $PORTICO_MAILPIT_URL. */
type Summary = { ID: string; Created: string };

export async function waitForMailTo(to: string, since: Date, timeoutMs = 30_000): Promise<{ text: string; html: string }> {
  const base = process.env.PORTICO_MAILPIT_URL;
  if (!base) throw new Error('PORTICO_MAILPIT_URL not set');
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    const res = await fetch(new URL(`/api/v1/search?query=${encodeURIComponent(`to:"${to}"`)}`, base));
    const { messages } = (await res.json()) as { messages: Summary[] };
    const fresh = messages.find((m) => new Date(m.Created) >= since);
    if (fresh) {
      const msg = (await (await fetch(new URL(`/api/v1/message/${fresh.ID}`, base))).json()) as { Text: string; HTML: string };
      return { text: msg.Text, html: msg.HTML };
    }
    await new Promise((r) => setTimeout(r, 500));
  }
  throw new Error(`no mail to ${to} within ${timeoutMs} ms`);
}

export function firstLink(text: string, pathFragment: string): string {
  const m = new RegExp(`https?://[^\\s"'<>]*${pathFragment.replace(/[/?]/g, '\\$&')}[^\\s"'<>]*`).exec(text);
  if (!m) throw new Error(`no link containing ${pathFragment} in message`);
  return m[0];
}
