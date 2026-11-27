export type FormField = {
  key: string;
  label: string;
  type: string;
  required?: boolean;
  options?: string[];
  accept?: string[];
  max_files?: number;
  max_bytes?: number;
  default?: unknown;
  maps_to?: string;
  min?: number;
};
export type FormDefinition = { key: string; version: number; schema: { sections: { title: string; fields: FormField[] }[] } };

/** Parse `insert into form_definition ... select id, '<key>', <version>, ... $json$...$json$` statements. */
export function readFormDefinitions(sql: string): FormDefinition[] {
  const re = /select\s+id\s*,\s*'([^']+)'\s*,\s*(\d+)\s*,[\s\S]*?\$json\$([\s\S]*?)\$json\$/gi;
  return [...sql.matchAll(re)].map((m) => ({ key: m[1]!, version: Number(m[2]), schema: JSON.parse(m[3]!) }));
}

export const formFields = (f: FormDefinition): FormField[] => f.schema.sections.flatMap((s) => s.fields);

/** Unique, obviously synthetic values for one run. */
export function syntheticValues(fields: FormField[], run = Date.now().toString(36)): Record<string, string | boolean> {
  const v: Record<string, string | boolean> = {};
  for (const f of fields) {
    switch (f.type) {
      case 'select': v[f.key] = f.options![0]!; break;
      case 'checkbox': v[f.key] = true; break;
      case 'email': v[f.key] = `e2e-${run}@portico-e2e.example`; break;
      case 'phone': v[f.key] = '(949) 555-0142'; break;
      case 'url': v[f.key] = `https://e2e-${run}.example`; break;
      case 'date': v[f.key] = '2025-06-01'; break;
      case 'number': v[f.key] = '3'; break;
      case 'file_multi': break;
      default:
        v[f.key] = f.key === 'legal_name' ? `Zanivo E2E ${run} LLC` : f.key === 'postal_code' ? '92630' : `Synthetic ${f.label} ${run}`;
    }
  }
  return v;
}
