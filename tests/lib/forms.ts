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
