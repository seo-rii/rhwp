use super::{
    MAX_CELL_PATH_DEPTH, MAX_SEARCH_MATCHES, MAX_SEARCH_QUERY_BYTES, Page, SearchOptions,
    SearchPage, SearchResult, Selection, Target, Worker, check_target,
};
use anyhow::{Result, ensure};
use serde_json::{Value, json};
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};

// Native indexes at most 256 KiB and a match consumes at least one byte.
// Count read-only matches too. Only the choice of selection skips them.
const MAX_HITS: usize = 256 * 1024;
// Yield to the UI rather than occupying the sole worker on a protected document.
const MAX_WINDOWS_PER_STEP: usize = 4;

impl SearchPage {
    fn end(&self) -> usize {
        self.offset + self.matches.len()
    }

    fn is_last(&self) -> bool {
        !self.truncated || self.matches.len() < MAX_SEARCH_MATCHES || self.end() == MAX_HITS
    }

    fn editable(&self, current: Option<usize>, backwards: bool) -> Option<usize> {
        if backwards {
            let end = current.unwrap_or(self.matches.len());
            self.matches[..end].iter().rposition(|hit| hit.editable)
        } else {
            let start = current.map_or(0, |i| i + 1);
            (start..self.matches.len()).find(|&i| self.matches[i].editable)
        }
    }
}

impl SearchResult {
    pub(super) fn new(
        target: Target,
        request: Value,
        cancelled: Arc<AtomicBool>,
        first: SearchPage,
        paging: bool,
    ) -> Self {
        let first = Arc::new(first);
        Self {
            target,
            request,
            cancelled,
            page: first.clone(),
            last: (!paging || first.is_last()).then(|| first.clone()),
            current: first.editable(None, false),
            found: first.end(),
            omitted_content: first.omitted_content,
            first,
        }
    }

    pub fn is_empty(&self) -> bool {
        self.found == 0
    }

    pub fn summary(&self) -> String {
        let mut message = if self.last.is_none() {
            format!("{}개 이상 찾음", self.found)
        } else {
            format!("{}개 찾음", self.found)
        };
        if let Some(index) = self.current {
            message.push_str(&format!(" · 현재 {}", self.page.offset + index + 1));
        }
        if self.last.as_ref().is_some_and(|page| page.truncated) {
            message.push_str(" · 결과 일부");
        }
        let read_only = self.page.matches.iter().filter(|hit| !hit.editable).count();
        if read_only > 0 {
            message.push_str(&format!(" · 이 구간에서 읽기 전용 {read_only}개"));
            if self.current.is_none() && self.first.truncated {
                message.push_str(&format!(" ({}~{})", self.page.offset + 1, self.page.end()));
            }
        }
        message
    }

    fn read(
        &mut self,
        offset: usize,
        load: &mut impl FnMut(usize) -> Result<SearchPage>,
    ) -> Result<Arc<SearchPage>> {
        if offset == 0 {
            return Ok(self.first.clone());
        }
        if let Some(last) = &self.last
            && last.offset == offset
        {
            return Ok(last.clone());
        }
        ensure!(offset < MAX_HITS, "검색 범위를 벗어났습니다.");
        ensure!(
            !self.cancelled.load(Ordering::Acquire),
            "검색 조건이 바뀌었습니다."
        );
        let page = load(offset)?;
        ensure!(
            !self.cancelled.load(Ordering::Acquire),
            "검색 조건이 바뀌었습니다."
        );
        // A previously seen full page cannot turn into a short page in the same revision.
        ensure!(
            offset >= self.found || !page.is_last(),
            "검색 결과의 개수가 바뀌었습니다. 다시 검색해 주세요."
        );
        self.omitted_content |= page.omitted_content;
        Ok(Arc::new(page))
    }

    fn find_last(
        &mut self,
        load: &mut impl FnMut(usize) -> Result<SearchPage>,
    ) -> Result<Arc<SearchPage>> {
        if let Some(last) = &self.last {
            return Ok(last.clone());
        }
        // Previous from the first hit. Probe powers of two, then bisect the gap.
        // A traversal limit can leave even the last nonempty page truncated.
        let mut lower = self.first.clone();
        let limit = MAX_HITS / MAX_SEARCH_MATCHES;
        let mut upper = limit;
        let mut next = 1;
        while next < upper {
            let page = self.read(next * MAX_SEARCH_MATCHES, load)?;
            if page.matches.is_empty() {
                upper = next;
            } else if page.is_last() {
                return Ok(page);
            } else {
                lower = page;
            }
            let index = lower.offset / MAX_SEARCH_MATCHES;
            next = if upper == limit && index * 2 < limit {
                index * 2
            } else {
                (index + upper).div_ceil(2)
            };
        }
        Ok(lower)
    }

    fn advance(
        &mut self,
        backwards: bool,
        mut load: impl FnMut(usize) -> Result<SearchPage>,
    ) -> Result<()> {
        ensure!(
            !self.cancelled.load(Ordering::Acquire),
            "검색 조건이 바뀌었습니다."
        );
        if let Some(index) = self.page.editable(self.current, backwards) {
            self.current = Some(index);
            return Ok(());
        }
        let start = self.page.offset;
        for _ in 0..MAX_WINDOWS_PER_STEP {
            let next = if backwards {
                if self.page.offset == 0 {
                    let last = self.find_last(&mut load)?;
                    self.last = Some(last.clone());
                    last
                } else {
                    self.read(self.page.offset - MAX_SEARCH_MATCHES, &mut load)?
                }
            } else if self
                .last
                .as_ref()
                .is_some_and(|last| last.offset == self.page.offset)
            {
                self.first.clone()
            } else {
                let next = self.read(self.page.end(), &mut load)?;
                if next.matches.is_empty() {
                    self.last = Some(self.page.clone());
                    self.first.clone()
                } else {
                    if next.is_last() {
                        self.last = Some(next.clone());
                    }
                    next
                }
            };
            self.found = self.found.max(next.end());
            self.current = next.editable(None, backwards);
            self.page = next;
            if self.current.is_some() || self.page.offset == start {
                break;
            }
        }
        Ok(())
    }
}

impl Worker {
    fn search_page(
        &self,
        target: Target,
        request: &Value,
        offset: usize,
        stop: &AtomicBool,
    ) -> Result<SearchPage> {
        ensure!(!stop.load(Ordering::Relaxed), "검색을 취소했습니다.");
        let command = if offset == 0 {
            json!({"op": "searchText", "request": request})
        } else {
            json!({"op": "searchTextPage", "request": request, "offset": offset})
        };
        let mut response = self.current(command, stop)?;
        check_target(&response, "searchText", target)?;
        let mut page: SearchPage = serde_json::from_value(response["result"].take())?;
        page.offset = offset;
        ensure!(
            page.matches.len() <= MAX_SEARCH_MATCHES
                && page.matches.iter().all(|matched| {
                    let Selection { anchor, focus } = &matched.selection;
                    anchor.section == focus.section
                        && anchor.paragraph == focus.paragraph
                        && anchor.cell_path.len() <= MAX_CELL_PATH_DEPTH
                        && anchor.cell_path == focus.cell_path
                        && anchor.scalar_offset < focus.scalar_offset
                }),
            "Native 검색 결과의 범위가 올바르지 않습니다."
        );
        Ok(page)
    }

    pub fn search(
        &mut self,
        page: Page,
        query: &str,
        options: SearchOptions,
        cancelled: Arc<AtomicBool>,
        backwards: bool,
        stop: &AtomicBool,
    ) -> Result<SearchResult> {
        ensure!(
            (1..=MAX_SEARCH_QUERY_BYTES).contains(&query.len()),
            "검색어는 UTF-8 기준 1~256바이트여야 합니다."
        );
        let target = self.feature_document(page, stop)?.document.target;
        let mut request = json!({"query": query, "caseSensitive": options.case_sensitive,
            "maxMatches": MAX_SEARCH_MATCHES});
        if options.stories {
            request["includeStories"] = true.into();
        }
        ensure!(
            !cancelled.load(Ordering::Acquire),
            "검색 조건이 바뀌었습니다."
        );
        let first = self.search_page(target, &request, 0, stop)?;
        let paging = !first.is_last()
            && self.api.response(unsafe { (self.api.capabilities)() })?["workerSearchTextPage"]
                == true;
        let mut result = SearchResult::new(target, request, cancelled, first, paging);
        if backwards || result.current.is_none() {
            self.advance_search(page, &mut result, backwards, stop)?;
        }
        Ok(result)
    }

    pub fn advance_search(
        &self,
        page: Page,
        result: &mut SearchResult,
        backwards: bool,
        stop: &AtomicBool,
    ) -> Result<()> {
        let target = page.document.target;
        ensure!(
            result.current_for(target)
                && self
                    .active
                    .is_some_and(|document| document.same_source(page.document)),
            "문서나 검색 조건이 바뀌었습니다. 다시 검색해 주세요."
        );
        let request = result.request.clone();
        result.advance(backwards, |offset| {
            self.search_page(target, &request, offset, stop)
        })
    }
}

#[cfg(test)]
mod tests;
