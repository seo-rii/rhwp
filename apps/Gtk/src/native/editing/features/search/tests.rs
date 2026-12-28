use super::super::SearchMatch;
use super::*;
use crate::native::Edit;
use std::path::Path;

const EXACT: SearchOptions = SearchOptions {
    case_sensitive: true,
    stories: false,
};

fn span(start: usize, end: usize) -> Selection {
    serde_json::from_value(json!({
        "anchor": {"section":0, "paragraph":0, "scalarOffset":start, "cellPath":[]},
        "focus": {"section":0, "paragraph":0, "scalarOffset":end, "cellPath":[]}
    }))
    .unwrap()
}

fn window(count: usize, offset: usize) -> SearchPage {
    let end = count.min(offset + MAX_SEARCH_MATCHES);
    SearchPage {
        offset,
        matches: (offset..end)
            .map(|i| SearchMatch {
                selection: span(i, i + 1),
                editable: true,
            })
            .collect(),
        truncated: count > end,
        omitted_content: false,
    }
}

fn results(count: usize, paging: bool) -> SearchResult {
    SearchResult::new(
        Page::fixture(7, 3, 1, true).document.target,
        json!({"query":"x","caseSensitive":true,"maxMatches":128}),
        Arc::default(),
        window(count, 0),
        paging,
    )
}

#[test]
fn navigation_reuses_the_boundary_windows_and_counts_read_only_hits() -> Result<()> {
    let count = 100 * MAX_SEARCH_MATCHES + 7;
    let mut result = results(count, true);
    let mut calls = vec![];
    result.advance(true, |offset| {
        calls.push(offset);
        Ok(window(count, offset))
    })?;
    assert_eq!(result.found, count);
    assert_eq!(result.current, Some(6));
    assert!(calls.len() < 20);
    for i in 0..MAX_SEARCH_MATCHES {
        result.advance(false, |_| panic!("first page already cached"))?;
        assert_eq!(result.current, Some(i));
    }
    result.advance(false, |offset| {
        assert_eq!(offset, 128);
        let mut page = window(count, offset);
        page.matches[0].editable = false;
        page.omitted_content = true;
        Ok(page)
    })?;
    assert_eq!(result.current, Some(1));
    assert!(result.summary().contains("현재 130"));
    assert!(result.omitted_content);
    assert!(result.editable_match(0).is_err());
    result.advance(true, |_| panic!("first page already cached"))?;
    assert_eq!(result.current, Some(127));
    assert!(result.omitted_content);
    Ok(())
}

#[test]
fn exact_page_end_and_empty_truncated_continuations_wrap_to_first() -> Result<()> {
    for limited in [false, true] {
        let mut result = results(256, true);
        let mut calls = vec![];
        for i in 1..=256 {
            result.advance(false, |offset| {
                calls.push(offset);
                let mut page = window(256, offset);
                page.truncated |= limited;
                Ok(page)
            })?;
            assert_eq!(result.page.offset + result.current.unwrap(), i % 256);
        }
        assert_eq!(calls, if limited { vec![128, 256] } else { vec![128] });
        assert_eq!(result.summary().contains("결과 일부"), limited);
        result.advance(true, |_| panic!("last page already cached"))?;
        assert_eq!(result.page.offset, 128);
        assert_eq!(result.current, Some(127));
        assert!(result.first.truncated);
    }
    Ok(())
}

#[test]
fn old_workers_are_limited_to_the_first_page_and_empty_results_have_no_cursor() -> Result<()> {
    let mut legacy = results(239, false);
    legacy.advance(true, |_| panic!("no searchTextPage"))?;
    assert_eq!(legacy.current, Some(127));
    assert!(legacy.summary().contains("결과 일부"));
    legacy.advance(false, |_| panic!("no searchTextPage"))?;
    assert_eq!(legacy.current, Some(0));

    let mut empty = results(0, true);
    empty.advance(true, |_| panic!("no more matches"))?;
    assert!(empty.is_empty());
    assert_eq!(empty.current, None);
    Ok(())
}

#[test]
fn read_only_pages_are_bounded_and_resume_on_the_next_request() -> Result<()> {
    let count = (MAX_WINDOWS_PER_STEP + 2) * MAX_SEARCH_MATCHES;
    let mut result = results(count, true);
    result.current = Some(127);
    let mut calls = 0;
    result.advance(false, |offset| {
        calls += 1;
        let mut page = window(count, offset);
        for hit in &mut page.matches {
            hit.editable = false;
        }
        Ok(page)
    })?;
    assert_eq!(calls, MAX_WINDOWS_PER_STEP);
    assert_eq!(result.current, None);
    assert!(result.summary().contains("읽기 전용"));
    result.advance(false, |offset| Ok(window(count, offset)))?;
    assert_eq!(result.current, Some(0));
    assert_eq!(result.page.end(), count);
    Ok(())
}

#[test]
fn a_cancelled_continuation_cannot_change_the_selected_hit() {
    let mut result = results(129, true);
    result.current = Some(127);
    let cancelled = result.cancelled.clone();
    let moved = result.advance(false, |offset| {
        cancelled.store(true, Ordering::Release);
        Ok(window(129, offset))
    });
    assert!(moved.is_err());
    assert_eq!(result.current, Some(127));
    assert_eq!(result.page.offset, 0);
    assert!(!result.current_for(result.target));
}

#[test]
#[ignore = "requires RHWP_NATIVE_LIBRARY with workerSearchTextPage"]
fn search_worker_reopens_and_edits_only_the_129th_match() -> Result<()> {
    let stop = AtomicBool::new(false);
    let temp = tempfile::tempdir()?;
    let path = temp.path().join("search.hwpx");
    {
        let mut writer = Worker::create()?;
        let blank = writer.new_blank(&stop)?;
        let begin = writer.edit(Edit::Accessible(blank, span(0, 0)), 0, &stop)?;
        assert_eq!(begin.error, None);
        let text = "x".repeat(239) + &"a".repeat(128);
        let edit = writer.edit(Edit::Insert(text), 0, &stop)?;
        assert_eq!(edit.error, None);
        let saved = writer.save(Some(&path), 0, &stop)?;
        assert_eq!(saved.error, None);
    }
    let mut worker = Worker::create()?;
    let page = worker.open(&path, &stop)?;
    let mut hits = worker.search(page, "x", EXACT, Arc::default(), false, &stop)?;
    assert_eq!(hits.first.matches.len(), 128);
    assert!(hits.last.is_none());
    for _ in 0..128 {
        worker.advance_search(page, &mut hits, false, &stop)?;
    }
    assert_eq!(hits.page.offset, 128);
    assert_eq!(hits.page.matches.len(), 111);
    assert_eq!(hits.current, Some(0));
    assert_eq!(hits.found, 239);
    let selected = worker.select_match(page, &hits, 0, &stop)?;
    assert_eq!(selected.editor.selection, Some(span(128, 129)));
    assert!(!selected.editor.overlay.rects.is_empty());
    assert!(
        worker
            .replace_all(selected.page, &hits, "z", &stop)
            .is_err()
    );
    let changed = worker.replace_match(selected.page, &hits, 0, "y", &stop)?;
    assert!(
        worker
            .advance_search(changed.page, &mut hits, true, &stop)
            .is_err()
    );
    let changed_hit = worker.search(changed.page, "y", EXACT, Arc::default(), false, &stop)?;
    assert_eq!(changed_hit.found, 1);
    assert_eq!(changed_hit.editable_match(0)?, &span(128, 129));
    let remaining = worker.search(changed.page, "x", EXACT, Arc::default(), true, &stop)?;
    assert_eq!(remaining.found, 238);
    assert_eq!(remaining.current, Some(109));

    let exact = worker.search(changed.page, "a", EXACT, Arc::default(), false, &stop)?;
    assert_eq!(exact.found, 128);
    assert!(!exact.first.truncated);
    let all = worker.replace_all(changed.page, &exact, "b", &stop)?;
    assert_eq!(all.replaced_count, 128);
    assert_eq!(all.skipped_read_only, 0);
    Ok(())
}

#[test]
#[ignore = "requires RHWP_NATIVE_LIBRARY with workerSearchTextPage and the #5714 sample"]
fn search_worker_paginates_issue5714() -> Result<()> {
    let stop = AtomicBool::new(false);
    let path = Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../samples/issue5714/1490000-200800034_vietnam_labor_report.hwp");
    let mut worker = Worker::create()?;
    let page = worker.open(&path, &stop)?;
    let result = worker.search(
        page,
        "이",
        SearchOptions::default(),
        Arc::default(),
        true,
        &stop,
    )?;
    assert_eq!(result.first.matches.len(), 128);
    let tail = result
        .last
        .as_ref()
        .expect("previous discovers the last window");
    assert_eq!(tail.offset, 128);
    assert_eq!(tail.matches.len(), 111);
    assert_eq!(result.found, 239);
    Ok(())
}
