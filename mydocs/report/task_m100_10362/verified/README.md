# #10362 제출판의 편람 383쪽 비교

- 기준 커밋은 `6f56a1df7d747dfd74f68f636d54139c49a0d971`이다. [기준판 쪽별 결과](before.tsv)에 기록했다.
- 검증 커밋은 `3610995d22b46d22f4dd9c61340fdfbed81e8379`이다. [제출판 쪽별 결과](after.tsv)에 기록했다.
- Linux x86-64, Rust 1.93.1, skia-safe 0.158.0, Poppler 22.12.0에서 실행했다. 문서의 모든 쪽을 기본 Direct PDF 경로로 내보냈다. 쪽별 표에는 원문과 그림 대신 UTF-8 바이트 수, 픽셀 크기와 SHA-256을 기록했다.

공개 마스킹 HWPX 36382471_masked.hwpx의 한컴 인쇄본 대조 2쪽은 별도로 native-masked.tsv와 wasm-masked.tsv에 있다. 각 쪽의 review와 overlay는 동일한 PNG 쌍에서 얻었다. Native가 자동으로 선택한 공개 웹 글꼴 8개와 같은 글꼴 환경 JSON을 WASM에 명시적으로 공급했다. 한컴 원본 글꼴이 없는 Linux에서의 대체 글꼴 비교다.

[공개 문서 4종의 15쪽별 텍스트 대조](page-coverage.tsv)는 별도 검사다. export-text, 직접 출력한 PDF와 한컴 인쇄본의 pdftotext -enc UTF-8 -layout 결과에서 가–힣, a–z, A–Z, 0–9만 비교했다. same_counts는 해당 문자별 등장 횟수, same_order는 문자열이 일치하면 1이다. lost는 기준보다 횟수가 줄어든 문자 수다. SHA-256은 각 쪽에서 구분 문자(FF)만 제외한 정규화 전 추출 UTF-8을 대상으로 했다. 기호와 공백, 읽기 순서를 완전히 보존한다는 의미는 아니다.

## 편람 재현

PR에 명시한 Native 빌드 두 개를 각각 bin으로 지정한다. file은 비교용으로 서로 다른 경로를 지정한다. 저장소의 공개 글꼴을 사용하고 시스템 글꼴은 격리한다.

```bash
export RHWP_FONT_PATH="$PWD/ttfs/opensource"
"$bin" export-pdf 'samples/2025 행정업무운영 편람(최종).hwp' --backend direct --profile print -o "$file"
python3 - "$file" <<'PY'
import subprocess,sys,hashlib
pdf=sys.argv[1]
text=subprocess.check_output(['pdftotext','-enc','UTF-8',pdf,'-'])
pages=text.split(b'\x0c')
assert pages.pop()==b"" and len(pages)==383,len(pages)
p=subprocess.Popen(['pdftoppm','-r','96',pdf],stdout=subprocess.PIPE)
def sha(s):return hashlib.sha256(s).hexdigest()
with open(pdf+'.tsv','w') as f:
 f.write('page\twidth\theight\ttext_bytes\ttext_sha256\trgb_sha256\n')
 for i,words in enumerate(pages):
  assert p.stdout.readline()==b"P6\n"
  w,h=map(int,p.stdout.readline().split())
  assert 0<w*h<8_000_000 and p.stdout.readline()==b"255\n"
  data=p.stdout.read(w*h*3)
  assert len(data)==w*h*3
  print(i+1,w,h,len(words),sha(words),sha(data),sep='\t',file=f)
 assert p.stdout.read(1)==b'' and p.wait()==0
print('pages',len(pages),'text',sha(text),'empty pages',[i+1 for i,q in enumerate(pages) if not q.strip()][:15])
PY
```
