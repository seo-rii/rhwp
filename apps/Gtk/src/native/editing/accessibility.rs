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
    #[serde(default)]
    regions: Vec<Region>,
}

/// Headers, notes, text boxes, captions, pictures and equations. They are
/// read-only text without an editing position.
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Region {
    kind: String,
    /// Number of page nodes read before this region.
    node_index: usize,
    label: Option<String>,
    #[serde(default)]
    items: Vec<RegionItem>,
    anchor: Option<RegionAnchor>,
    form: Option<FormState>,
}

#[derive(Clone, Deserialize)]
struct RegionAnchor {
    position: Position,
    control: u32,
}

#[derive(Clone, Copy, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum FormType {
    PushButton,
    CheckBox,
    ComboBox,
    RadioButton,
    Edit,
}

#[derive(Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FormState {
    #[serde(rename = "type")]
    pub kind: FormType,
    /// 0 off, 1 on, 2 mixed.
    pub value: Option<i32>,
    /// A password arrives masked.
    pub text: Option<String>,
    pub enabled: bool,
    pub read_only: bool,
    pub password: bool,
    #[serde(default)]
    pub items: Vec<String>,
}

/// A form control of the page and the change to apply to it.
#[derive(Clone)]
pub struct FormEdit {
    pub(super) position: Position,
    control: u32,
    change: Value,
}

impl FormEdit {
    pub(super) fn command(&self) -> Value {
        json!({"op": "executeCommand", "command": {"command": "setFormControl",
            "form": {"position": self.position, "control": self.control},
            "change": self.change}})
    }
}

#[derive(Deserialize)]
struct RegionItem {
    text: String,
}

impl Region {
    fn name(&self) -> &'static str {
        match self.kind.as_str() {
            "masterPage" => "바탕쪽",
            "header" => "머리말",
            "footer" => "꼬리말",
            "footnotes" => "각주",
            "endnotes" => "미주",
            "noteReference" => "주석 번호",
            "textBox" => "글상자",
            "caption" => "캡션",
            "table" => "표 설명",
            "picture" => "그림",
            "equation" => "수식",
            "drawing" => "그리기 개체",
            "form" => match self.form.as_ref().map(|form| form.kind) {
                Some(FormType::PushButton) => "단추",
                Some(FormType::CheckBox) => "선택 상자",
                Some(FormType::ComboBox) => "목록 상자",
                Some(FormType::RadioButton) => "라디오 단추",
                Some(FormType::Edit) => "입력 상자",
                None => "양식 개체",
            },
            _ => "개체",
        }
    }

    fn text(&self) -> String {
        if let Some(form) = &self.form {
            let state = match (form.kind, form.value) {
                (FormType::CheckBox | FormType::RadioButton, Some(1)) => "선택함",
                (FormType::CheckBox | FormType::RadioButton, Some(2)) => "일부 선택함",
                (FormType::CheckBox | FormType::RadioButton, _) => "선택 안 함",
                _ => form.text.as_deref().unwrap_or_default(),
            };
            let disabled = if form.enabled {
                ""
            } else {
                "사용할 수 없음"
            };
            return [self.label.as_deref().unwrap_or_default(), state, disabled]
                .into_iter()
                .filter(|part| !part.is_empty())
                .collect::<Vec<_>>()
                .join(", ");
        }
        self.label
            .as_deref()
            .into_iter()
            .chain(self.items.iter().map(|item| match item.text.as_str() {
                "" => "그림",
                text => text,
            }))
            .collect::<Vec<_>>()
            .join(" ")
    }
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
    heading_level: Option<u8>,
    marker: Option<String>,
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
    Page { cell_layout: bool, semantics: bool },
    Structural,
    Unavailable,
}

impl Capabilities {
    pub fn from_reply(reply: &Value) -> Self {
        if reply["accessibilityPageSnapshots"] == true {
            Self::Page {
                cell_layout: reply["accessibilityCellLayout"] == true,
                semantics: reply["accessibilitySemantics"] == true,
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
    regions: Vec<Region>,
    complete: bool,
}

enum Entry<'a> {
    Node(&'a TextNode),
    Region(&'a Region),
}

impl TextNode {
    fn same_paragraph(&self, pos: &Position) -> bool {
        self.start.section == pos.section
            && self.start.paragraph == pos.paragraph
            && self.start.cell_path == pos.cell_path
    }

    fn place(&self) -> Option<String> {
        if let Some(cell) = &self.cell_layout {
            return Some(format!(
                "표 {}행 {}열",
                u32::from(cell.row) + 1,
                u32::from(cell.column) + 1
            ));
        }
        self.heading_level.map(|level| format!("제목 {level}수준"))
    }

    fn spoken(&self) -> String {
        let text = self.text.trim();
        match self.marker.as_deref() {
            Some(marker) if !text.is_empty() => format!("{marker} {text}"),
            _ => text.to_owned(),
        }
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
            inline_affinity: None,
            ..self.start.clone()
        })
    }
}

impl PageText {
    /// Paragraphs and regions in reading order.
    fn entries(&self) -> Vec<Entry<'_>> {
        let mut entries = Vec::with_capacity(self.nodes.len() + self.regions.len());
        let mut regions = self.regions.iter().peekable();
        for (index, node) in self.nodes.iter().enumerate() {
            while let Some(region) = regions.next_if(|region| region.node_index <= index) {
                entries.push(Entry::Region(region));
            }
            entries.push(Entry::Node(node));
        }
        entries.extend(regions.map(Entry::Region));
        entries
    }

    fn node(&self, index: usize) -> Option<&TextNode> {
        match self.entries().into_iter().nth(index)? {
            Entry::Node(node) => Some(node),
            Entry::Region(_) => None,
        }
    }

    pub fn description(&self) -> String {
        let mut lines = Vec::new();
        for entry in self.entries() {
            let (place, text) = match entry {
                Entry::Node(node) if node.text.trim().is_empty() => continue,
                Entry::Node(node) => (node.place(), node.spoken()),
                Entry::Region(region) => (Some(region.name().to_owned()), region.text()),
            };
            lines.push(match place {
                Some(place) if text.is_empty() => place,
                Some(place) => format!("{place}. {text}"),
                None => text,
            });
        }
        if !self.complete {
            lines.push("현재 쪽의 일부 내용을 화면 읽기로 제공하지 않습니다.".into());
        }
        lines.join("\n")
    }

    pub fn titles(&self) -> Vec<String> {
        let mut paragraph = 0;
        self.entries()
            .into_iter()
            .map(|entry| {
                let (place, text) = match entry {
                    Entry::Node(node) => {
                        paragraph += 1;
                        let place = node.place().unwrap_or_else(|| format!("문단 {paragraph}"));
                        (place, node.spoken())
                    }
                    Entry::Region(region) => (region.name().to_owned(), region.text()),
                };
                let sample: String = text.chars().take(28).collect();
                format!("{place} · {sample}")
            })
            .collect()
    }

    pub fn text(&self, index: usize) -> Option<String> {
        Some(match self.entries().into_iter().nth(index)? {
            Entry::Node(node) => node.text.clone(),
            Entry::Region(region) => region.text(),
        })
    }
    pub fn form(&self, index: usize) -> Option<(&str, &FormState)> {
        match self.entries().into_iter().nth(index)? {
            Entry::Region(region) => {
                let name = region.label.as_deref().unwrap_or_else(|| region.name());
                Some((name, region.form.as_ref()?))
            }
            Entry::Node(_) => None,
        }
    }
    /// Header, footer and text box controls have no address and stay read-only.
    pub fn form_edit(&self, index: usize, change: Value) -> Option<FormEdit> {
        let Entry::Region(region) = self.entries().into_iter().nth(index)? else {
            return None;
        };
        let RegionAnchor { position, control } = region.anchor.clone()?;
        region.form.as_ref()?;
        Some(FormEdit {
            position,
            control,
            change,
        })
    }
    pub fn focused(&self, selection: &Selection) -> Option<usize> {
        self.entries()
            .iter()
            .position(|entry| matches!(entry, Entry::Node(n) if n.contains(&selection.focus)))
    }
    pub fn selection(&self, index: usize, anchor: i32, focus: i32) -> Option<Selection> {
        let node = self.node(index)?;
        Some(Selection {
            anchor: node.position(anchor)?,
            focus: node.position(focus)?,
        })
    }
    pub fn offsets(&self, index: usize, selection: &Selection) -> Option<(i32, i32)> {
        let node = self.node(index)?;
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
            Capabilities::Page {
                cell_layout,
                semantics,
            } => {
                request["page"] = json!(page.index);
                if cell_layout {
                    request["includeCellLayout"] = json!(true);
                }
                if semantics {
                    request["includeSemantics"] = json!(true);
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
        let mut regions = Vec::new();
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
            regions.extend(snapshot.regions);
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
        Ok(PageText {
            nodes,
            regions,
            complete,
        })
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
            regions: vec![],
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
            regions: vec![],
            complete: true,
        };
        assert_eq!(page.offsets(0, &selection(4, 12)), Some((0, 2)));
        assert_eq!(page.offsets(0, &selection(20, 11)), Some((3, 1)));
        assert_eq!(page.offsets(0, &selection(13, 13)), Some((3, 3)));
        assert_eq!(page.offsets(0, &selection(4, 4)), None);
        assert_eq!(page.offsets(0, &selection(2, 10)), Some((0, 0)));
        assert_eq!(page.selection(0, 0, 3).unwrap(), selection(10, 13));
    }

    #[test]
    fn regions_are_read_between_paragraphs_without_an_editing_position() {
        let node = |paragraph: u32, text: &str| {
            let position = |offset: usize| json!({"section":0,"paragraph":paragraph,"scalarOffset":offset,"cellPath":[]});
            json!({"text":text,"start":position(0),"end":position(text.chars().count()),
                "headingLevel": (paragraph == 0).then_some(1),"marker": (paragraph == 0).then_some("1.")})
        };
        let page = PageText {
            nodes: serde_json::from_value(json!([node(0, "제목"), node(1, "본문")])).unwrap(),
            regions: serde_json::from_value(json!([
                {"kind":"header","nodeIndex":0,"items":[{"text":"머리글"}]},
                {"kind":"picture","nodeIndex":1,"items":[]},
                {"kind":"equation","nodeIndex":1,"label":"x over y","items":[]},
                {"kind":"footer","nodeIndex":2,"items":[{"text":"- 1 -"}]},
            ]))
            .unwrap(),
            complete: true,
        };
        assert_eq!(
            page.description(),
            "머리말. 머리글\n제목 1수준. 1. 제목\n그림\n수식. x over y\n본문\n꼬리말. - 1 -"
        );
        assert_eq!(page.titles()[4], "문단 2 · 본문");
        assert_eq!(page.text(3).as_deref(), Some("x over y"));
        assert!(page.selection(3, 0, 0).is_none());
        let selection = page.selection(4, 0, 2).unwrap();
        assert_eq!(selection.focus.paragraph, 1);
        assert_eq!(page.focused(&selection), Some(4));
    }

    #[test]
    fn a_form_control_reads_its_state_and_addresses_its_change() {
        let anchor = json!({"position":{"section":0,"paragraph":3,"scalarOffset":1,"cellPath":[]},
            "control":2,"inline":true,"cellLayouts":[]});
        let state = |kind: &str, extra: Value| {
            let mut form = json!({"type":kind,"enabled":true,"readOnly":false,"password":false,"multiLine":false});
            form.as_object_mut()
                .unwrap()
                .extend(extra.as_object().unwrap().clone());
            form
        };
        let page = PageText {
            nodes: vec![],
            regions: serde_json::from_value(json!([
                {"kind":"form","nodeIndex":0,"label":"동의","anchor":anchor,
                    "form":state("checkBox", json!({"value":1}))},
                {"kind":"form","nodeIndex":0,
                    "form":state("comboBox", json!({"text":"나","items":["가","나"],"enabled":false}))},
            ]))
            .unwrap(),
            complete: true,
        };
        assert_eq!(
            page.description(),
            "선택 상자. 동의, 선택함\n목록 상자. 나, 사용할 수 없음"
        );
        assert_eq!(page.form(0).unwrap().0, "동의");
        assert_eq!(page.form(1).unwrap().1.items.len(), 2);
        let edit = page.form_edit(0, json!({"value":0})).unwrap();
        assert_eq!(
            edit.command()["command"],
            json!({"command":"setFormControl","change":{"value":0},
                "form":{"position":anchor["position"],"control":2}})
        );
        assert!(page.form_edit(1, json!({"text":"가"})).is_none());
    }
}
