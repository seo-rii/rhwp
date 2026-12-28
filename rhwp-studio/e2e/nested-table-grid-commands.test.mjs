// 관계형·고정형. 중첩 표 편집 후 부모 표·선택·Undo의 보존을 비교하고, 명령별 행·열·셀 수를 고정한다.
// 주석 갱신 2026-12-01 03:35:38 KST (UTC+09:00). 직전 파일 변경 432f3dc41e5469e56a122a2304cc34dc5707ca9a, 2026-11-30 11:08:06 KST.
// 2026-12-01 03:34:18~03:34:37 KST, 0c9fec516dae의 fresh WASM과 Chromium 156.0.8078.114에서 통과했다.
// 이 실행의 rhwp_bg.wasm SHA-256은 0473e4d25bc68f60267e60d9415c4440a1c0e6b1906543d9d55069b5c1b439d8이다.
// 근거 입력은 bindings/Native/tests/fixtures/의 nested-cell-retained-rule.hwpx와 nested-cell-nonmatching-pen.hwpx이다.
// 파일 입력으로 각각 열고 렌더된 캐럿 좌표를 읽어 셀을 클릭한다. 표 메뉴·대화상자와 F5/방향키로 9개 편집을 시도한다.
// 첫 입력은 안쪽 2×2 표에 행 2개를 넣으면 4×2·8셀이 되고, 둘째 입력은 거부 후 모델·커서·선택·이력이 보존된다.
// HWP/HWPX 재열기와 키보드 Undo/Redo로 모델을 다시 읽는다. 화면 좌표는 포인터 입력을 만드는 데만 쓰며 픽셀·DPI·raw 일치율은 측정 대상 밖이다.
// 재현 명령은 rhwp-studio에서 node e2e/run-with-vite.mjs -- node e2e/nested-table-grid-commands.test.mjs --mode=headless 이다.
import assert from 'node:assert/strict';
import { fileURLToPath } from 'node:url';
import { runTest } from './helpers.mjs';

const outer = { controlIndex: 2, cellIndex: 0, cellParaIndex: 0 };
const inner = { controlIndex: 0, cellIndex: 0, cellParaIndex: 0 };
const twoCells = { startRow: 0, startCol: 0, endRow: 0, endCol: 1 };
const settle = page => page.evaluate(() => new Promise(resolve =>
  requestAnimationFrame(() => requestAnimationFrame(resolve))));

async function shortcut(page, key, shift = false) {
  await page.keyboard.down('Control');
  if (shift) await page.keyboard.down('Shift');
  try { await page.keyboard.press(key); }
  finally {
    if (shift) await page.keyboard.up('Shift');
    await page.keyboard.up('Control');
  }
}

async function openFixture(page, name) {
  const file = 'nested-cell-' + name + '.hwpx';
  const local = fileURLToPath(new URL('../../bindings/Native/tests/fixtures/' + file, import.meta.url));
  const input = await page.$('#file-input');
  await input.uploadFile(local);
  await page.waitForFunction(file => {
    const prompt = [...document.querySelectorAll('.modal-overlay button')]
      .find(b => ['대체 글꼴로 보기', 'View with substitute fonts', '저장 안 함', "Don't Save"].includes(b.textContent.trim()));
    if (prompt) { prompt.click(); return false; }
    return window.__wasm.fileName === file && document.querySelector('#sb-message')?.textContent.includes(file) &&
      !!document.querySelector('#scroll-container canvas');
  }, { timeout: 30000 }, file);
  await settle(page);
}

async function clickCell(page, path) {
  const { x, y } = await page.evaluate(path => {
    const ih = window.__inputHandler, sc = ih.container.querySelector('#scroll-content');
    const rect = sc.getBoundingClientRect(), zoom = ih.viewportManager.getZoom();
    const caret = window.__wasm.getCursorRectByPath(0, 0, JSON.stringify(path), 2);
    return {
      x: rect.left + ih.virtualScroll.getPageLeftResolved(caret.pageIndex, sc.clientWidth) + (caret.x + 1) * zoom,
      y: rect.top + ih.virtualScroll.getPageOffset(caret.pageIndex) + (caret.y + caret.height / 2) * zoom,
    };
  }, path);
  await page.mouse.click(x, y);
  await page.waitForFunction(path => {
    const ih = window.__inputHandler;
    return !ih.isInTableObjectSelection() && JSON.stringify(ih.getCursorPosition().cellPath) === JSON.stringify(path);
  }, {}, path);
}

async function snapshot(page, roundTrip = false) {
  return page.evaluate(({ outer, inner, roundTrip }) => {
    const wasm = window.__wasm, ih = window.__inputHandler;
    const paths = [[outer], [outer, inner]].map(p => JSON.stringify(p));
    const dimensions = read => paths.map(path => {
      const s = read(path);
      return [s.rowCount, s.colCount, s.cellCount];
    });
    const model = dimensions(path => wasm.getTableDimensionsByPath(0, 0, path));
    const saved = {};
    if (roundTrip) {
      for (const [name, bytes] of [['hwp', wasm.exportHwp()], ['hwpx', wasm.exportHwpx()]]) {
        const reopened = new wasm.doc.constructor(bytes);
        try { saved[name] = dimensions(path => JSON.parse(reopened.getTableDimensionsByPath(0, 0, path))); }
        finally { reopened.free(); }
      }
    }
    const pos = ih.getCursorPosition();
    return { model, saved, path: pos.cellPath, offset: pos.charOffset, range: ih.getSelectedCellRange(), undo: ih.canUndo(), redo: ih.canRedo() };
  }, { outer, inner, roundTrip });
}

async function tableMenu(page, id) {
  await page.click('[data-menu="table"] > .menu-title');
  await page.click('[data-menu="table"] .md-item:not(.disabled)[data-cmd="' + id + '"]');
}

async function apply(page, test) {
  if (test.range) {
    await page.keyboard.press('F5');
    await page.keyboard.press('F5');
    await page.keyboard.press('ArrowRight');
    assert.deepEqual((await snapshot(page)).range, twoCells);
  }
  if (test.mode) {
    const insert = test.mode.includes('-');
    await tableMenu(page, insert ? 'table:insert-row-col' : 'table:delete-row-col');
    await page.click('input[type=radio][value="' + test.mode + '"]');
    if (test.count) {
      const number = await page.$('.dialog-body input[type="number"]');
      await number.focus();
      await shortcut(page, 'a');
      await page.keyboard.type(String(test.count));
      assert.equal(await number.evaluate(input => input.valueAsNumber), test.count);
    }
  } else {
    await tableMenu(page, test.split ? 'table:cell-split' : 'table:cell-merge');
    if (test.split) {
      await page.click('#csd-row-check');
      await page.click('#csd-col-check');
      await page.click('#csd-eq-check');
      if (test.mergeFirst) await page.click('#csd-mf-check:not(:disabled)');
    }
  }
  if (test.mode || test.split) {
    await page.click('.dialog-btn-primary');
    await page.waitForSelector('.modal-overlay .dialog-btn-primary', { hidden: true });
  }
  await settle(page);
}

const cases = [
  { mode: 'row-above', count: 2, expected: [4, 2, 8] },
  { mode: 'row-below', expected: [3, 2, 6] },
  { mode: 'col-left', expected: [2, 3, 6] },
  { mode: 'col-right', count: 2, expected: [2, 4, 8] },
  { mode: 'row', expected: [1, 2, 2] },
  { mode: 'col', expected: [2, 1, 2] },
  { range: true, expected: [2, 2, 3] },
  { split: true, expected: [3, 2, 5] },
  { range: true, split: true, expected: [3, 2, 6] },
];

runTest('중첩 표 안의 줄·칸 추가/삭제, 셀 병합/분할 및 되돌리기', async ({ page }) => {
  for (const fixture of ['retained-rule', 'nonmatching-pen']) {
    await openFixture(page, fixture);
    for (const test of cases) {
      console.log(fixture, JSON.stringify(test));
      await clickCell(page, [outer, inner]);
      const before = await snapshot(page);
      assert.deepEqual(before.model, [[1, 2, 2], [2, 2, 4]]);
      await apply(page, test);
      const after = await snapshot(page, true);
      const expected = fixture === 'retained-rule' ? [before.model[0], test.expected] : before.model;
      assert.deepEqual(after.model, expected, fixture + ' ' + JSON.stringify(test));
      assert.deepEqual(after.saved.hwp, expected);
      assert.deepEqual(after.saved.hwpx, expected);
      assert.equal(after.path.length, 2);
      assert.deepEqual(after.path[0], outer);
      if (fixture === 'retained-rule') {
        if (test.mode?.includes('-')) assert.equal(after.offset, before.offset);
        await shortcut(page, 'z');
        const undo = await snapshot(page);
        assert.deepEqual(undo.model, before.model);
        assert.deepEqual(undo.path, before.path);
        assert.equal(undo.offset, before.offset);
        assert.deepEqual(undo.range, test.range ? twoCells : null);
        await shortcut(page, 'z', true);
        assert.deepEqual((await snapshot(page)).model, expected);
        await shortcut(page, 'z');
      } else {
        assert.equal(after.undo, false);
        assert.equal(after.offset, before.offset);
        assert.deepEqual(after.path, before.path);
        assert.deepEqual(after.range, test.range ? twoCells : null);
      }
      await page.keyboard.press('Escape');
    }
    if (fixture === 'retained-rule') {
      await clickCell(page, [outer, inner]);
      await apply(page, { range: true });
      await clickCell(page, [outer, inner]);
      await apply(page, { split: true, mergeFirst: true });
      const split = await snapshot(page, true);
      assert.deepEqual(split.model, [[1, 2, 2], [3, 2, 5]]);
      assert.deepEqual(split.saved.hwp, split.model);
      assert.deepEqual(split.saved.hwpx, split.model);
      await shortcut(page, 'z');
      assert.deepEqual((await snapshot(page)).model, [[1, 2, 2], [2, 2, 3]]);
      await shortcut(page, 'z');
      await page.keyboard.press('Escape');
    }
    // The sibling of the cell containing the nested grid is an ordinary outer cell.
    await clickCell(page, [{ ...outer, cellIndex: 1 }]);
    await apply(page, { mode: 'row-below' });
    const changedOuter = [[2, 2, 4], [2, 2, 4]];
    assert.deepEqual((await snapshot(page)).model, changedOuter);
    await shortcut(page, 'z');
    if (fixture === 'nonmatching-pen') {
      await clickCell(page, [outer, inner]);
      await apply(page, { mode: 'row-below' });
      const denied = await snapshot(page);
      assert.deepEqual(denied.model, [[1, 2, 2], [2, 2, 4]]);
      assert.equal(denied.undo, false);
      assert.equal(denied.redo, true);
      await shortcut(page, 'z', true);
      assert.deepEqual((await snapshot(page)).model, changedOuter);
    }
  }
});
