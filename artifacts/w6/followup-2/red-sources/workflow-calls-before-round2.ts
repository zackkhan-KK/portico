// The workflow-directories finder as it was in 123fe9e (followup-1 blocker 1): a FIXED list of prefixes and no `./` form. Written in the new module's shape
// (topLevelEntries / repoRelativeCalls) so the spec can import it with FINDER_MODULE=<this file>. Used only to record the red run of round 2, item 3.
export function topLevelEntries(_repoRoot: string): string[] {
  return ['bin', 'db', 'artifacts', '.github', 'deploy', 'docs', 'src', 'tests'];   // the new spec asserts these exist; the old finder ignored them
}

export function repoRelativeCalls(script: string, _prefixes: string[]): string[] {
  const hits: string[] = [];
  for (const line of script.split('\n')) {
    const code = line.replace(/(^|\s)#.*$/, '');
    for (const m of code.matchAll(/(?<![\w./-])((?:bin|db|artifacts|\.github|deploy)\/[\w./-]+)/g)) hits.push(m[1]!);
  }
  return hits;
}
