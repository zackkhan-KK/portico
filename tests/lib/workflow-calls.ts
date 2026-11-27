import { execFileSync } from 'node:child_process';

/**
 * Repository-relative script paths in a shell script: a path whose first component is one of the repository's own top-level entries, written without `../`, with or
 * without a leading `./` (from another directory `./bin/x` is that directory's bin/x, which does not exist: it is root-relative by intent and wrong by effect).
 * Not matched: `../bin/x`, an absolute path, a word character or dot in front, anything in a comment.
 */
export function topLevelEntries(repoRoot: string): string[] {
  const out = execFileSync('git', ['ls-files', '-z', '--cached', '--others', '--exclude-standard'], { cwd: repoRoot, maxBuffer: 1 << 28 }).toString('utf8');
  const dirs = new Set<string>();
  for (const f of out.split('\0')) { const i = f.indexOf('/'); if (i > 0) dirs.add(f.slice(0, i)); }   // only entries that are directories (have something under them)
  return [...dirs].sort();
}

export function repoRelativeCalls(script: string, prefixes: string[]): string[] {
  if (prefixes.length === 0) throw new Error('no top-level directories: refusing to judge a script against nothing');
  const alt = prefixes.map((p) => p.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')).join('|');
  const re = new RegExp(`(?<![\\w./-])(?:\\./)?((?:${alt})/[\\w./-]+)`, 'g');
  const hits: string[] = [];
  for (const line of script.split('\n')) {
    const code = line.replace(/(^|\s)#.*$/, '');
    for (const m of code.matchAll(re)) hits.push(m[0]);
  }
  return hits;
}
