import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { parse } from 'yaml';
import { REPO_ROOT } from './paths.ts';

export type Operation = { key: string; method: string; path: string; tags: string[]; responses: string[] };

const METHODS = ['get', 'put', 'post', 'delete', 'patch', 'head', 'options'];

export function parseOperations(source: string): Operation[] {
  const doc = parse(source) as { paths?: Record<string, Record<string, { tags?: string[]; responses?: object }>> };
  return Object.entries(doc.paths ?? {}).flatMap(([path, item]) =>
    Object.entries(item)
      .filter(([m]) => METHODS.includes(m))
      .map(([m, op]) => ({
        key: `${m.toUpperCase()} ${path}`,
        method: m.toUpperCase(),
        path,
        tags: op.tags ?? [],
        responses: Object.keys(op.responses ?? {}),
      })),
  );
}

export const OPENAPI_PATH = join(REPO_ROOT, 'api/openapi.yaml');
export const loadOperations = (): Operation[] => parseOperations(readFileSync(OPENAPI_PATH, 'utf8'));
