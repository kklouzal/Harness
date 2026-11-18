// One authoritative wire definition (src/Harness.Companion/protocol/protocol.json) generates
// the C# and Rust definitions, so the two ends cannot drift. `--check` fails if either is stale.
import assert from 'node:assert/strict';
import { readFile, writeFile, mkdir } from 'node:fs/promises';

const spec = JSON.parse(await readFile(new URL('../src/Harness.Companion/protocol/protocol.json', import.meta.url), 'utf8'));
const csTarget = new URL('../src/Harness.Server/CompanionProtocol.g.cs', import.meta.url);
const rsTarget = new URL('../src/Harness.Companion/crates/protocol/src/generated.rs', import.meta.url);
assert.ok(process.argv.slice(2).every(value => value === '--check'), 'Only --check is supported');

const pascal = name => name.split(/[_.]/).map(part => part[0].toUpperCase() + part.slice(1)).join('');
const parse = raw => {
  const optional = raw.endsWith('?');
  let base = optional ? raw.slice(0, -1) : raw;
  const list = base.endsWith('[]');
  if (list) base = base.slice(0, -2);
  return { base, list, optional };
};
const csBase = { string: 'string', int: 'int', long: 'long', bool: 'bool', double: 'double', json: 'System.Text.Json.JsonElement', map: 'Dictionary<string, string>' };
const rsBase = { string: 'String', int: 'i32', long: 'i64', bool: 'bool', double: 'f64', json: 'serde_json::Value', map: 'std::collections::BTreeMap<String, String>' };
const known = new Set([...Object.keys(spec.structs), ...Object.keys(csBase)]);
for (const fields of [...Object.values(spec.structs), ...Object.values(spec.frames)])
  for (const raw of Object.values(fields)) assert.ok(known.has(parse(raw).base), `Unknown type ${raw}`);
for (const method of Object.values(spec.methods))
  for (const name of [method.params, method.result]) assert.ok(name === null || known.has(name), `Unknown type ${name}`);

const csType = raw => {
  const { base, list, optional } = parse(raw);
  const element = csBase[base] ?? `Companion${base}`;
  return (list ? `IReadOnlyList<${element}>` : element) + (optional ? '?' : '');
};
const rsType = raw => {
  const { base, list, optional } = parse(raw);
  let type = rsBase[base] ?? base;
  if (list) type = `Vec<${type}>`;
  return optional ? `Option<${type}>` : type;
};
// Trailing optional fields default to null, so an additive field (optional, appended) needs no change where the record is built.
const csRecord = (name, fields) => {
  const entries = Object.entries(fields);
  let tail = entries.length;
  while (tail > 0 && parse(entries[tail - 1][1]).optional) tail--;
  return `internal sealed record ${name}(\n` + entries.map(([field, raw], index) =>
    `    [property: JsonPropertyName("${field}")] ${csType(raw)} ${pascal(field)}${index >= tail ? ' = null' : ''}`).join(',\n') + ');\n';
};
const rsKeywords = new Set(['type', 'override', 'ref', 'match']);
const rsStruct = (name, fields) => '#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]\n' + `pub struct ${name} {\n`
  + Object.entries(fields).map(([field, raw]) => {
    const skip = parse(raw).optional ? '    #[serde(default, skip_serializing_if = "Option::is_none")]\n' : '';
    return `${skip}    pub ${rsKeywords.has(field) ? 'r#' + field : field}: ${rsType(raw)},\n`;
  }).join('') + '}\n';

const header = '// Generated from src/Harness.Companion/protocol/protocol.json by scripts/generate-companion-protocol.mjs; do not edit.\n';
const constantsCs = Object.entries(spec.constants).map(([k, v]) => `    internal const ${typeof v === 'string' ? 'string' : 'long'} ${pascal(k.toLowerCase())} = ${JSON.stringify(v)};`).join('\n');
const cs = header + '#nullable enable\nusing System.Text.Json.Serialization;\n\ninternal static class CompanionProtocol\n{\n'
  + `    internal const int Revision = ${spec.revision};\n    internal const int MinimumRevision = ${spec.minimum_revision};\n${constantsCs}\n\n`
  + '    internal static class Errors\n    {\n' + spec.errors.map(e => `        internal const string ${pascal(e)} = "${e}";`).join('\n') + '\n    }\n\n'
  + '    internal static class Methods\n    {\n' + Object.keys(spec.methods).map(m => `        internal const string ${pascal(m)} = "${m}";`).join('\n') + '\n    }\n\n'
  + '    internal static readonly IReadOnlySet<string> EffectfulMethods = new HashSet<string>(StringComparer.Ordinal)\n    {\n'
  + Object.entries(spec.methods).filter(([, m]) => m.effectful).map(([n]) => `        "${n}",`).join('\n') + '\n    };\n}\n\n'
  + Object.entries(spec.structs).map(([n, f]) => csRecord(`Companion${n}`, f)).join('\n') + '\n'
  + Object.entries(spec.frames).map(([n, f]) => csRecord(`Companion${pascal(n)}Frame`, f)).join('\n');
const rs = header + 'use serde::{Deserialize, Serialize};\n\n'
  + `pub const REVISION: i32 = ${spec.revision};\npub const MINIMUM_REVISION: i32 = ${spec.minimum_revision};\n`
  + Object.entries(spec.constants).map(([k, v]) => `pub const ${k}: ${typeof v === 'string' ? '&str' : 'i64'} = ${JSON.stringify(v)};`).join('\n') + '\n\n'
  + 'pub mod errors {\n' + spec.errors.map(e => `    pub const ${e.toUpperCase()}: &str = "${e}";`).join('\n') + '\n}\n\n'
  + 'pub mod methods {\n' + Object.keys(spec.methods).map(m => `    pub const ${m.replace('.', '_').toUpperCase()}: &str = "${m}";`).join('\n') + '\n}\n\n'
  + 'pub const EFFECTFUL_METHODS: &[&str] = &[' + Object.entries(spec.methods).filter(([, m]) => m.effectful).map(([n]) => `"${n}"`).join(', ') + '];\n\n'
  + Object.entries(spec.structs).map(([n, f]) => rsStruct(n, f)).join('\n') + '\n'
  + Object.entries(spec.frames).map(([n, f]) => rsStruct(`${pascal(n)}Frame`, f)).join('\n') + '\n'
  + '#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]\n#[serde(tag = "type", rename_all = "snake_case")]\npub enum Frame {\n'
  + Object.keys(spec.frames).map(n => `    ${pascal(n)}(${pascal(n)}Frame),`).join('\n') + '\n}\n';

if (process.argv.includes('--check')) {
  assert.equal(await readFile(csTarget, 'utf8'), cs, 'Run node scripts/generate-companion-protocol.mjs');
  assert.equal(await readFile(rsTarget, 'utf8'), rs, 'Run node scripts/generate-companion-protocol.mjs');
} else {
  await mkdir(new URL('.', rsTarget), { recursive: true });
  await writeFile(csTarget, cs);
  await writeFile(rsTarget, rs);
}
