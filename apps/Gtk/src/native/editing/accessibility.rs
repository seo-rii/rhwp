use super::super::Target;
use super::*;

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct PageSnapshot {
    revision: u64,
    font_generation: u64,
    page: Option<u32>,
    complete: bool,
    nodes: Vec<TextNode>,
    #[serde(default)]
    limitations: Vec<String>,
    next_node_offset: Option<usize>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct TextNode {
    start: Position,
    end: Position,
    text: String,
    #[serde(default = "complete")]
    text_complete: bool,
    cell_layout: Option<CellLayout>,
    geometry: Option<NodeGeometry>,
}

fn complete() -> bool {
    true
}

#[derive(Deserialize)]
struct CellLayout {
    row: u16,
    column: u16,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct NodeGeometry {
    start_caret: Option<Caret>,
    end_caret: Option<Caret>,
}

#[derive(Clone, Copy)]
pub enum Capabilities {
    Page { cell_layout: bool },
    Structural,
    Unavailable,
}

impl Capabilities {
    pub fn from_reply(reply: &Value) -> Self {
        if reply["accessibilityPageSnapshots"] == true {
            Self::Page {
                cell_layout: reply["accessibilityCellLayout"] == true,
            }
        } else if reply["accessibilitySnapshots"] == true {
            Self::Structural
        } else {
            Self::Unavailable
        }
    }
}

pub struct PageText {
    nodes: Vec<TextNode>,
    complete: bool,
}

impl TextNode {
    fn same_paragraph(&self, pos: &Position) -> bool {
        self.start.section == pos.section
            && self.start.paragraph == pos.paragraph
            && self.start.cell_path == pos.cell_path
    }

    fn contains(&self, pos: &Position) -> bool {
        self.same_paragraph(pos)
            && (self.start.scalar_offset..=self.end.scalar_offset).contains(&pos.scalar_offset)
    }

    fn position(&self, offset: i32) -> Option<Position> {
        let scalar_offset = self
            .start
            .scalar_offset
            .checked_add(u32::try_from(offset).ok()?)?;
        (scalar_offset <= self.end.scalar_offset).then(|| Position {
            scalar_offset,
            ..self.start.clone()
        })
    }
}

impl PageText {
    pub fn description(&self) -> String {
        let mut lines = Vec::new();
        for node in &self.nodes {
            let text = node.text.trim();
            if text.is_empty() {
                continue;
            }
            if let Some(cell) = &node.cell_layout {
                lines.push(format!(
                    "표 {}행 {}열. {text}",
                    u32::from(cell.row) + 1,
                    u32::from(cell.column) + 1
                ));
            } else {
                lines.push(text.to_owned());
            }
        }
        if !self.complete {
            lines.push("현재 쪽의 일부 내용을 화면 읽기로 제공하지 않습니다.".into());
        }
        lines.join("\n")
    }

    pub fn titles(&self) -> Vec<String> {
        self.nodes
            .iter()
            .enumerate()
            .map(|(index, node)| {
                let sample: String = node.text.trim().chars().take(28).collect();
                if let Some(cell) = &node.cell_layout {
                    format!(
                        "표 {}행 {}열 · {sample}",
                        u32::from(cell.row) + 1,
                        u32::from(cell.column) + 1
                    )
                } else {
                    format!("문단 {} · {sample}", index + 1)
                }
            })
            .collect()
    }

    pub fn text(&self, index: usize) -> Option<&str> {
        self.nodes.get(index).map(|n| n.text.as_str())
    }
    pub fn focused(&self, selection: &Selection) -> Option<usize> {
        self.nodes.iter().position(|n| n.contains(&selection.focus))
    }
    pub fn selection(&self, index: usize, anchor: i32, focus: i32) -> Option<Selection> {
        let node = self.nodes.get(index)?;
        Some(Selection {
            anchor: node.position(anchor)?,
            focus: node.position(focus)?,
        })
    }
    pub fn offsets(&self, index: usize, selection: &Selection) -> Option<(i32, i32)> {
        let node = self.nodes.get(index)?;
        let local = |pos: &Position| {
            if node.same_paragraph(pos) {
                // A paragraph split between pages has one node per page. Keep
                // the part of the selection that this page shows.
                return i32::try_from(
                    pos.scalar_offset
                        .clamp(node.start.scalar_offset, node.end.scalar_offset)
                        - node.start.scalar_offset,
                )
                .ok();
            }
            // A selection extending across body paragraphs covers the portion
            // of this paragraph between its two endpoints.
            if !node.start.cell_path.is_empty() || !pos.cell_path.is_empty() {
                return None;
            }
            match (pos.section, pos.paragraph).cmp(&(node.start.section, node.start.paragraph)) {
                std::cmp::Ordering::Less => Some(0),
                std::cmp::Ordering::Greater => {
                    i32::try_from(node.end.scalar_offset - node.start.scalar_offset).ok()
                }
                std::cmp::Ordering::Equal => None,
            }
        };
        let offsets = (local(&selection.anchor)?, local(&selection.focus)?);
        // A selection elsewhere in the paragraph is not at this node's edge.
        (offsets.0 != offsets.1 || node.contains(&selection.focus)).then_some(offsets)
    }
}

impl Worker {
    pub fn accessibility_page(&mut self, page: Page, stop: &AtomicBool) -> Result<PageText> {
        // Requests stay bounded so that input is not held up; a page continues
        // from `nextNodeOffset` until its text ends or the total is reached.
        const MAX_NODES: usize = 128;
        const MAX_TEXT_BYTES: usize = 256 * 1024;
        const MAX_BATCHES: usize = 16;
        let document = self.feature_document(page, stop)?.document;
        let mut request =
            json!({"maxNodes": MAX_NODES,"maxTextBytes": MAX_TEXT_BYTES,"maxDepth":8});
        let structural = matches!(self.accessibility, Capabilities::Structural);
        match self.accessibility {
            Capabilities::Unavailable => bail!("이 문서 엔진은 화면 읽기를 지원하지 않습니다."),
            Capabilities::Page { cell_layout } => {
                request["page"] = json!(page.index);
                if cell_layout {
                    request["includeCellLayout"] = json!(true);
                }
            }
            Capabilities::Structural => {
                // Older libraries provide structural ranges and page-numbered
                // carets. Restrict work to the hit-tested body paragraphs and
                // only expose nodes whose geometry actually intersects this page.
                let hit = |worker: &mut Self, x, y| -> Option<Position> {
                    let r = worker
                        .current(json!({"op":"hitTest","page":page.index,"x":x,"y":y}), stop)
                        .ok()?;
                    serde_json::from_value(r["hit"]["position"].clone()).ok()
                };
                let first = hit(self, 0., 0.);
                let last = hit(self, page.size.width, page.size.height);
                if let (Some(first), Some(last)) = (first, last)
                    && first.section == last.section
                {
                    request["range"] = json!({"section":first.section,"startParagraph":first.paragraph.min(last.paragraph),
                        "endParagraph":first.paragraph.max(last.paragraph).saturating_add(1)});
                }
                request["geometry"] = json!(true);
            }
        }
        let mut nodes = Vec::new();
        let mut complete = true;
        for batch in 1.. {
            let mut response = self.current(
                json!({"op":"accessibility","request":request.clone()}),
                stop,
            )?;
            ensure!(
                response["kind"] == "accessibility"
                    && serde_json::from_value::<Target>(response["target"].take())?
                        == document.target,
                "화면 읽기 응답이 문서 버전과 일치하지 않습니다."
            );
            let snapshot: PageSnapshot = serde_json::from_value(response["snapshot"].take())?;
            ensure!(
                snapshot.page == if structural { None } else { Some(page.index) }
                    && snapshot.revision == document.target.revision
                    && snapshot.font_generation == document.font_generation
                    && snapshot.nodes.len() <= MAX_NODES
                    && snapshot
                        .nodes
                        .iter()
                        .map(|node| node.text.len())
                        .sum::<usize>()
                        <= MAX_TEXT_BYTES,
                "화면 읽기 응답의 범위가 올바르지 않습니다."
            );
            for node in &snapshot.nodes {
                ensure!(
                    node.same_paragraph(&node.end)
                        && node.end.scalar_offset.checked_sub(node.start.scalar_offset)
                            == Some(node.text.chars().count() as u32),
                    "화면 읽기 문단의 문자 범위가 올바르지 않습니다."
                );
            }
            let next = snapshot.next_node_offset;
            // Reaching the batch limit is not an omission when the rest follows.
            complete &= snapshot.complete
                || (next.is_some()
                    && snapshot
                        .limitations
                        .iter()
                        .all(|value| matches!(value.as_str(), "nodeLimit" | "textLimit")));
            complete &= snapshot.nodes.iter().all(|node| node.text_complete);
            nodes.extend(snapshot.nodes);
            let Some(next) = next else { break };
            if batch == MAX_BATCHES || next != nodes.len() {
                complete = false;
                break;
            }
            request["nodeOffset"] = json!(next);
        }
        if structural {
            nodes.retain(|node: &TextNode| {
                let Some(geometry) = &node.geometry else {
                    return false;
                };
                let (Some(first), Some(last)) = (geometry.start_caret, geometry.end_caret) else {
                    return false;
                };
                (first.page..=last.page).contains(&page.index)
            });
            // Geometry and structural bounds are a partial page description.
            complete = false;
        }
        Ok(PageText { nodes, complete })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn gtk_offsets_preserve_unicode_and_nested_cell_identity() {
        let position = json!({"section":1,"paragraph":2,"scalarOffset":4,
            "cellPath":[{"control":1,"cell":3,"paragraph":0},{"control":2,"cell":1,"paragraph":1}]});
        let mut end = position.clone();
        end["scalarOffset"] = json!(9);
        let node: TextNode = serde_json::from_value(
            json!({"text":" 한😀글 ","start":position,"end":end,"cellLayout":{"row":2,"column":1}}),
        )
        .unwrap();
        let page = PageText {
            nodes: vec![node],
            complete: true,
        };
        let selection = page.selection(0, 4, 1).unwrap();
        assert_eq!(selection.anchor.scalar_offset, 8);
        assert_eq!(selection.focus.scalar_offset, 5);
        assert_eq!(selection.focus.cell_path.len(), 2);
        assert_eq!(page.focused(&selection), Some(0));
        assert_eq!(page.offsets(0, &selection), Some((4, 1)));
        assert!(page.selection(0, 0, 6).is_none());
        assert!(page.selection(0, -1, 2).is_none());
        let mut unrelated = selection;
        unrelated.focus.cell_path[1].cell = 0;
        assert!(page.focused(&unrelated).is_none());
        assert!(page.offsets(0, &unrelated).is_none());
    }

    #[test]
    fn a_selection_across_pages_is_clipped_to_the_visible_fragment() {
        let position =
            |offset: u32| json!({"section":0,"paragraph":0,"scalarOffset":offset,"cellPath":[]});
        let selection = |anchor, focus| Selection {
            anchor: serde_json::from_value(position(anchor)).unwrap(),
            focus: serde_json::from_value(position(focus)).unwrap(),
        };
        let page = PageText {
            nodes: vec![
                serde_json::from_value(
                    json!({"text":"둘째쪽","start":position(10),"end":position(13)}),
                )
                .unwrap(),
            ],
            complete: true,
        };
        assert_eq!(page.offsets(0, &selection(4, 12)), Some((0, 2)));
        assert_eq!(page.offsets(0, &selection(20, 11)), Some((3, 1)));
        assert_eq!(page.offsets(0, &selection(13, 13)), Some((3, 3)));
        assert_eq!(page.offsets(0, &selection(4, 4)), None);
        assert_eq!(page.offsets(0, &selection(2, 10)), Some((0, 0)));
        assert_eq!(page.selection(0, 0, 3).unwrap(), selection(10, 13));
    }
}
