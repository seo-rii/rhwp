export interface ProofreadingRequest {
  readonly schemaVersion: 1;
  readonly language: string;
  readonly text: string;
}

export interface ProofreadingDiagnostic {
  /** 원문에서 유니코드 스칼라로 센 0부터 시작하는 반열림 구간. */
  readonly start: number;
  readonly end: number;
  readonly original: string;
  readonly replacements: readonly string[];
  readonly ruleId?: string | null;
  readonly message?: string | null;
}

export interface ProofreadingResponse {
  readonly schemaVersion: 1;
  readonly diagnostics: readonly ProofreadingDiagnostic[];
}

export interface ProofreadingCheckOptions {
  /** 생략하면 ko-KR로 요청한다. */
  language?: string;
  signal?: AbortSignal;
}

export type ProofreadingEngine = (
  request: ProofreadingRequest,
  options: { signal?: AbortSignal },
) => ProofreadingResponse | Promise<ProofreadingResponse>;

/** 호출 시점의 원문을 검사하고, 범위와 교정 후보를 검증한다. */
export function checkProofreading(
  engine: ProofreadingEngine,
  text: string,
  options?: ProofreadingCheckOptions,
): Promise<ProofreadingResponse>;

/** JSON 요청과 응답을 사용하는 HTTP 검사 엔진을 연결한다. */
export function createHttpProofreadingEngine(
  endpoint: string | URL,
  options?: { fetch?: typeof globalThis.fetch },
): ProofreadingEngine;
