# #10361 제출판의 편람 383쪽 비교

- 기준 커밋은 `e759875cbac55a5851e6b7ae91244a4818892b26`이다. [기준판 쪽별 결과](before.tsv)에 기록했다.
- 검증 커밋은 `6f56a1df7d747dfd74f68f636d54139c49a0d971`이다. [제출판 쪽별 결과](after.tsv)에 기록했다.
- Linux x86-64, Rust 1.93.1, skia-safe 0.158.0, Poppler 22.12.0에서 실행했다. 문서의 모든 쪽을 기본 Direct PDF 경로로 내보냈다. 쪽별 표에는 원문과 그림 대신 UTF-8 바이트 수, 픽셀 크기와 SHA-256을 기록했다.

[쪽 단위 사전 검사](preflight.tsv)의 각 줄은 입력 번호, 쪽 번호, 통과 여부, 검사 항목 수, 잘림 여부, 문제 수, 한도 도달 사유다. 383쪽을 각각 검사한 결과이며 문서 전체를 한 번에 사전 검사하면 기본 검사항목 한도가 적용된다.

추가로 SVG 3쪽, WMF 15쪽, OLE 미리보기 1쪽의 Native 및 WASM 실루엣 TSV를 담았다. #10375와 같은 입력과 호환 모드로 검사했다.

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
