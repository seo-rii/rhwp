const SCHEMA_VERSION = 1;
const UNPAIRED_SURROGATE = /[\uD800-\uDFFF]/u;

function isUnicodeText(value) {
  return typeof value === 'string' && !UNPAIRED_SURROGATE.test(value);
}

function isDiagnostic(diagnostic, text, offsets) {
  if (diagnostic === null || typeof diagnostic !== 'object' || Array.isArray(diagnostic)) return false;
  const { start, end, original, replacements, ruleId, message } = diagnostic;
  if (!Number.isSafeInteger(start) || !Number.isSafeInteger(end)
    || start < 0 || end < start || end >= offsets.length
    || text.slice(offsets[start], offsets[end]) !== original
    || !Array.isArray(replacements)
    || (ruleId != null && typeof ruleId !== 'string')
    || (message != null && typeof message !== 'string')) return false;

  for (const replacement of replacements) {
    if (!isUnicodeText(replacement)) return false;
  }
  return true;
}

/**
 * 검사 엔진에 정확한 원문을 전달하고, 해당 원문에 대해 검증된 진단을 돌려준다.
 * 오프셋은 UTF-16 코드 유닛 대신 유니코드 스칼라 기준이다.
 */
export async function checkProofreading(engine, text, { language = 'ko-KR', signal } = {}) {
  signal?.throwIfAborted();
  if (typeof engine !== 'function') throw new TypeError('A proofreading engine is required.');
  if (!isUnicodeText(text) || typeof language !== 'string' || !language.trim()) {
    throw new TypeError('Proofreading requires valid Unicode text and a language.');
  }

  const response = await engine({ schemaVersion: SCHEMA_VERSION, language, text }, { signal });
  signal?.throwIfAborted();
  if (response === null || typeof response !== 'object' || Array.isArray(response)
    || response.schemaVersion !== SCHEMA_VERSION || !Array.isArray(response.diagnostics)) {
    throw new TypeError('Invalid proofreading response.');
  }
  if (response.diagnostics.length === 0) return response;

  const offsets = [0];
  for (const scalar of text) offsets.push(offsets[offsets.length - 1] + scalar.length);
  for (const diagnostic of response.diagnostics) {
    if (!isDiagnostic(diagnostic, text, offsets)) {
      throw new TypeError('Proofreading diagnostic does not match the request text.');
    }
  }
  return response;
}

/** 지정한 HTTP 엔드포인트에 JSON 요청을 보내는 검사 엔진을 만든다. */
export function createHttpProofreadingEngine(endpoint, { fetch: fetchImpl = globalThis.fetch } = {}) {
  if (typeof fetchImpl !== 'function') throw new TypeError('A fetch implementation is required.');

  return async (request, { signal } = {}) => {
    signal?.throwIfAborted();
    let response;
    try {
      response = await fetchImpl(endpoint, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', Accept: 'application/json' },
        body: JSON.stringify(request),
        signal,
      });
    } catch {
      signal?.throwIfAborted();
      throw new Error('Proofreading HTTP request failed.');
    }
    if (!response.ok) throw new Error(`Proofreading HTTP request failed (status ${response.status}).`);
    try {
      const body = new TextDecoder('utf-8', { fatal: true }).decode(await response.arrayBuffer());
      return JSON.parse(body);
    } catch {
      signal?.throwIfAborted();
      throw new TypeError('Invalid proofreading response.');
    }
  };
}
