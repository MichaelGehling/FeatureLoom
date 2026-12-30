# Strict mode for the JSON deserializer (C57, C58) — decision proposal

Status: **implemented with the recommended defaults** (chosen while the user was unavailable; may be revisited): C58 → E153, C57 → E155, Option A for both. The sections below describe the state before the fix.

Today `JsonDeserializer.Settings.strict` only affects numbers/values in strings and empty strings. Its XML doc ("Enables stricter parsing/validation behavior") and the docs (`02-settings-model.md`, `migration-from-stj.md`) don't promise more, so C57/C58 extend the meaning of the flag.

## Current behavior (verified by reading the code)

| Case | Arrays | Objects / dictionaries |
|---|---|---|
| Missing comma (`[1 2]`, `{"a":1 "b":2}`) | rejected in all modes (`else if (b != ']') throw`) | **accepted in all modes** (no `else` branch after `if (b == ',')`) |
| Trailing comma (`[1,]`, `{"a":1,}`) | accepted in all modes | accepted in all modes |
| Invalid escape (`"\x"`, `"\u00"`) | — | kept literally by `Utf8Converter.HandleEscapeSequence` (lenient by design, shared helper) |
| Raw control character in string (`"a<LF>b"`) | — | accepted; the string scan only looks for `"` and `\` (`IndexOfAny`, vectorized) |

Comma handling is spread over ~36 sites: `TypeReaderCreation` (14), `Parsing` (7), `ReaderStrategies` (4), `CachedTypeReader` (4), `NumberArrayReading` (3), `CustomTypeReader` (1), `ExtensionApi` (1), plus `SkipValue` for unknown fields.

## C58 — commas

**Option A (recommended): restructure the element loops, checks only off the per-element path**
- After a value: `if (b == ',') next; else if (b == close) break; else throw;` — the new `else` is only reached once per container (at the end), so it costs nothing per element.
- Loop head: `if (b == close) { if (strict && count > 0) throw; break; }` — after the restructuring, the loop head can only see the closing bracket after the first element via a trailing comma. Object loops without a counter need a cheap marker (first iteration peeled or a local flag).
- Missing commas in objects would then be rejected **in all modes** (consistent with arrays; malformed JSON). Decide: OK, or keep accepting them in non-strict mode?
- Trailing commas stay accepted in non-strict mode (common in hand-written JSON).
- Cost: one predictable branch per container; benchmark the object/array suites before/after.

**Option B: strict-specific reader variants** selected at type-reader creation. Zero cost in non-strict mode, but duplicates the loop code; not recommended.

## C57 — strings

**Option A (recommended): strict-only validation after the string has been located**
- In `ReadStringBytes`/`TryReadStringBytes` (fast and slow path, field names included): `if (settings.strict) ValidateStrictString(bytes);` — one predictable branch per string in non-strict mode.
- `ValidateStrictString`: control characters via `IndexOfAnyInRange(0x00, 0x1F)` (vectorized on modern .NET, loop on netstandard2.0); escapes only if the segment contains `\` (already known in the slow path): allowed are `" \ / b f n r t` and `u` + 4 hex digits.
- `Utf8Converter` stays lenient (shared helper, also used outside JSON).
- Decide: should non-strict mode keep accepting invalid escapes literally (current behavior), or reject them as well? Rejecting in all modes would be free (escape path only), raw control characters would stay accepted in non-strict mode.

**Option B: extend the search set** to `"`, `\` and 0x00–0x1F in strict mode (`SearchValues`). Slower search for strict mode only; more code paths in the scanner. Not recommended.

## Questions for the user (answered with the defaults)

1. C58: reject missing commas in objects in all modes (recommended) or only in strict mode? → **all modes**; trailing commas only in strict mode.
2. C57: reject invalid escapes in all modes or only in strict mode? → **strict mode only** (non-strict keeps them literally); raw control characters also strict mode only.
3. Confirm that `strict` may be extended to syntax validation (update XML doc + `02-settings-model.md`). → **done** (XML doc, `02-settings-model.md`, `migration-from-stj.md`).
