//! Named versions of a document kept on this computer, and their comparison
//! with the open document. A version holds the paragraphs that Native reports
//! for comparison and a full copy of the document.

use super::super::Target;
use super::recovery::{RecoveryFormat, checksum, claim, private_directory};
use super::{EditReceipt, EditorInfo, Page, Worker};
use crate::file_store::MAX_DOCUMENT_BYTES;
use anyhow::{Context, Result, ensure};
use gtk::glib;
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::collections::{BTreeSet, HashMap, HashSet, VecDeque};
use std::fs::{self, File, OpenOptions};
use std::io::{self, Read, Write};
use std::os::unix::fs::{MetadataExt, OpenOptionsExt};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};

const MAGIC: &[u8] = b"RHWP-GTK-HISTORY-1\n";
const EXTENSION: &str = "rhwp-history";
const MAX_HEADER_BYTES: usize = 8 * 1024;
const MAX_ROWS_BYTES: u64 = 128 * 1024 * 1024;
/// The oldest versions are removed beyond this many.
const CAPACITY: usize = 24;
pub const MAX_LABEL_CHARS: usize = 160;

#[derive(Clone, Debug, Deserialize, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
struct Control {
    kind: String,
    slot: u32,
    hash: String,
    preview: String,
}

#[derive(Clone, Debug, Deserialize, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
struct Paragraph {
    section: u32,
    paragraph: u32,
    identity: String,
    text: String,
    text_hash: String,
    format_hash: String,
    controls: Vec<Control>,
}

#[derive(Clone, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
struct Header {
    label: String,
    source: String,
    /// Seconds since 1970.
    created: i64,
    rows_length: u64,
    format: RecoveryFormat,
    document_length: u64,
    document_checksum: String,
}

/// A recorded version.
#[derive(Clone)]
pub struct Version {
    path: PathBuf,
    header: Header,
}

impl Version {
    pub fn label(&self) -> &str {
        &self.header.label
    }

    pub fn source(&self) -> &str {
        &self.header.source
    }

    pub fn created(&self) -> i64 {
        self.header.created
    }

    pub fn document_bytes(&self) -> u64 {
        self.header.document_length
    }

    /// A file name for the restored copy.
    pub fn restored_name(&self) -> PathBuf {
        let stem = Path::new(&self.header.source)
            .file_stem()
            .and_then(|stem| stem.to_str())
            .unwrap_or("문서");
        let label = self.header.label.replace(['/', '\0'], "_");
        PathBuf::from(format!(
            "{stem} ({label}).{}",
            match self.header.format {
                RecoveryFormat::Hwpx => "hwpx",
                RecoveryFormat::Hwp => "hwp",
            }
        ))
    }
}

/// One change between a version and the open document.
#[derive(Clone, Debug, PartialEq)]
pub struct Difference {
    pub what: &'static str,
    pub change: &'static str,
    pub before: String,
    pub after: String,
    /// Section, paragraph and, for a table, its control in the open document.
    pub place: Option<(u32, u32, Option<u32>)>,
}

/// Versions in one directory.
pub struct History {
    directory: PathBuf,
}

impl History {
    pub fn open() -> Result<Self> {
        Ok(Self {
            directory: private_directory("history")?,
        })
    }

    fn lock(&self) -> Result<File> {
        claim(&self.directory.join("history.lock"))?
            .context("다른 RHWP 창에서 문서 이력을 쓰고 있습니다. 잠시 뒤 다시 시도해 주세요.")
    }

    fn files(&self) -> Result<Vec<PathBuf>> {
        let mut files = Vec::new();
        for entry in fs::read_dir(&self.directory)? {
            let entry = entry?;
            let path = entry.path();
            if entry.file_type()?.is_file()
                && path.extension().is_some_and(|ext| ext == EXTENSION)
                && path
                    .file_name()
                    .and_then(|name| name.to_str())
                    .is_some_and(|name| name.starts_with("version-"))
            {
                files.push(path);
            }
        }
        Ok(files)
    }

    /// Newest first. Damaged files are left out.
    pub fn versions(&self) -> Result<Vec<Version>> {
        let mut versions: Vec<_> = self
            .files()?
            .into_iter()
            .filter_map(|path| {
                let (_, header) = read_header(&path).ok()?;
                Some(Version { path, header })
            })
            .collect();
        versions.sort_by(|a, b| (b.header.created, &b.path).cmp(&(a.header.created, &a.path)));
        Ok(versions)
    }

    fn save(
        &self,
        label: &str,
        source: &str,
        rows: &[Paragraph],
        (format, document): (RecoveryFormat, &[u8]),
        stop: &AtomicBool,
    ) -> Result<()> {
        let now = glib::DateTime::now_local()?;
        let label = match label.trim() {
            "" => now.format("%Y-%m-%d %H:%M")?.into(),
            label => label.to_owned(),
        };
        ensure!(
            label.chars().count() <= MAX_LABEL_CHARS && !label.chars().any(char::is_control),
            "이력 이름은 160자까지 입력할 수 있습니다."
        );
        let rows = serde_json::to_vec(rows)?;
        ensure!(
            rows.len() as u64 <= MAX_ROWS_BYTES,
            "문서가 너무 커서 이력에 기록할 수 없습니다."
        );
        let header = serde_json::to_vec(&Header {
            label,
            source: source.to_owned(),
            created: now.to_unix(),
            rows_length: rows.len() as u64,
            format,
            document_length: document.len() as u64,
            document_checksum: checksum(document)?,
        })?;
        ensure!(
            header.len() <= MAX_HEADER_BYTES,
            "문서 이력의 정보가 너무 깁니다."
        );
        let _lock = self.lock()?;
        let mut temporary = tempfile::Builder::new()
            .prefix(".saving-")
            .tempfile_in(&self.directory)?;
        for part in [
            MAGIC,
            &(header.len() as u32).to_le_bytes(),
            &header,
            &rows,
            document,
        ] {
            temporary.write_all(part)?;
        }
        temporary.as_file().sync_all()?;
        ensure!(
            !stop.load(Ordering::Relaxed),
            "문서 이력 기록을 취소했습니다."
        );
        // The random part keeps two versions of one second apart.
        let unique: String = temporary
            .path()
            .file_name()
            .and_then(|name| name.to_str())
            .and_then(|name| name.strip_prefix(".saving-"))
            .context("문서 이력 파일의 이름을 만들 수 없습니다.")?
            .into();
        let name = format!("version-{}-{unique}.{EXTENSION}", now.to_unix());
        temporary
            .persist_noclobber(self.directory.join(name))
            .context("문서 이력을 기록할 수 없습니다.")?;
        File::open(&self.directory)?.sync_all()?;
        for expired in self.versions()?.iter().skip(CAPACITY) {
            fs::remove_file(&expired.path)?;
        }
        Ok(())
    }

    fn read(&self, version: &Version) -> Result<(Vec<Paragraph>, Vec<u8>)> {
        let _lock = self.lock()?;
        let (mut file, header) = read_header(&version.path)?;
        let mut rows = vec![0; header.rows_length as usize];
        file.read_exact(&mut rows)?;
        let mut document = vec![0; header.document_length as usize];
        file.read_exact(&mut document)?;
        ensure!(
            header.format.matches_bytes(&document)
                && checksum(&document)? == header.document_checksum,
            "문서 이력의 사본이 손상되었습니다."
        );
        let rows = serde_json::from_slice(&rows).context("문서 이력의 본문이 손상되었습니다.")?;
        Ok((rows, document))
    }

    pub fn delete(&self, version: &Version) -> Result<()> {
        let _lock = self.lock()?;
        remove(&version.path)
    }

    pub fn clear(&self) -> Result<()> {
        let _lock = self.lock()?;
        self.files()?.iter().try_for_each(|path| remove(path))
    }
}

fn remove(path: &Path) -> Result<()> {
    match fs::remove_file(path) {
        Err(error) if error.kind() != io::ErrorKind::NotFound => {
            Err(error).context("문서 이력을 지울 수 없습니다.")
        }
        _ => Ok(()),
    }
}

fn read_header(path: &Path) -> Result<(File, Header)> {
    let mut file = OpenOptions::new()
        .read(true)
        .custom_flags(libc::O_NOFOLLOW | libc::O_NONBLOCK)
        .open(path)?;
    let info = file.metadata()?;
    ensure!(
        info.is_file() && info.mode() & 0o077 == 0,
        "문서 이력 파일의 권한이 올바르지 않습니다."
    );
    let mut start = [0; MAGIC.len() + 4];
    file.read_exact(&mut start)?;
    let (magic, size) = start.split_at(MAGIC.len());
    let size = u32::from_le_bytes(size.try_into()?) as usize;
    ensure!(
        magic == MAGIC && (1..=MAX_HEADER_BYTES).contains(&size),
        "문서 이력의 형식이 올바르지 않습니다."
    );
    let mut json = vec![0; size];
    file.read_exact(&mut json)?;
    let header: Header = serde_json::from_slice(&json)?;
    ensure!(
        (1..=MAX_ROWS_BYTES).contains(&header.rows_length)
            && (1..=MAX_DOCUMENT_BYTES).contains(&header.document_length)
            && (start.len() + size) as u64 + header.rows_length + header.document_length
                == info.len(),
        "문서 이력의 길이가 올바르지 않습니다."
    );
    Ok((file, header))
}

impl Worker {
    fn history_rows(&self, info: &EditorInfo, stop: &AtomicBool) -> Result<Vec<Paragraph>> {
        let target = info.document.target;
        let mut rows = Vec::new();
        let (mut section, mut start) = (0u32, 0u32);
        loop {
            let mut reply = self.current(
                json!({"op": "documentHistory", "section": section, "start": start}),
                stop,
            )?;
            ensure!(
                reply["kind"] == "documentHistory"
                    && serde_json::from_value::<Target>(reply["target"].clone())? == target,
                "이력을 읽는 동안 문서가 바뀌었습니다."
            );
            let batch: Vec<Paragraph> = serde_json::from_value(reply["paragraphs"].take())?;
            let total = reply["paragraphCount"].as_u64().unwrap_or(0);
            for row in batch.iter() {
                ensure!(
                    row.section == section && row.paragraph == start,
                    "문서 이력의 문단 주소가 올바르지 않습니다."
                );
                start += 1;
            }
            ensure!(
                u64::from(start) <= total && (!batch.is_empty() || u64::from(start) == total),
                "문서 이력의 문단 범위가 올바르지 않습니다."
            );
            rows.extend(batch);
            if u64::from(start) == total {
                (section, start) = (section + 1, 0);
                if u64::from(section) >= reply["sectionCount"].as_u64().unwrap_or(0) {
                    return Ok(rows);
                }
            }
        }
    }

    pub fn record_version(
        &mut self,
        page: Page,
        label: &str,
        source: &str,
        stop: &AtomicBool,
    ) -> Result<()> {
        let info = self.feature_document(page, stop)?;
        let rows = self.history_rows(&info, stop)?;
        let (format, bytes) = self.document_copy(&info, stop)?;
        History::open()?.save(label, source, &rows, (format, &bytes), stop)
    }

    /// Changes from `version` to the open document.
    pub fn compare_version(
        &mut self,
        page: Page,
        version: &Version,
        stop: &AtomicBool,
    ) -> Result<Vec<Difference>> {
        let info = self.feature_document(page, stop)?;
        let current = self.history_rows(&info, stop)?;
        let (previous, _) = History::open()?.read(version)?;
        Ok(compare(&previous, &current))
    }

    pub fn open_version(&mut self, version: &Version, stop: &AtomicBool) -> Result<EditReceipt> {
        let (_, document) = History::open()?.read(version)?;
        self.open_copy(&document, stop)
    }

    /// Puts the caret where a difference is.
    pub fn show_difference(
        &mut self,
        page: Page,
        difference: &Difference,
        stop: &AtomicBool,
    ) -> Result<EditReceipt> {
        let (section, paragraph, table) = difference
            .place
            .context("현재 문서에 남아 있는 위치가 없습니다.")?;
        self.feature_document(page, stop)?;
        let place = |cell_path: Value| {
            json!({"section": section, "paragraph": paragraph, "scalarOffset": 0,
                "cellPath": cell_path})
        };
        let cell =
            table.map(|control| place(json!([{"control": control, "cell": 0, "paragraph": 0}])));
        self.cells = None;
        let mut select = |position: Value| {
            self.edit_command(
                json!({"op": "setSelection",
                    "selection": {"anchor": position, "focus": position}}),
                stop,
            )
        };
        if cell.is_none_or(|cell| select(cell).is_err()) {
            select(place(json!([])))?;
        }
        self.preferred_x = None;
        self.editor_receipt(page.index, false, stop)
    }
}

fn control_name(kind: &str) -> &'static str {
    match kind {
        "table" => "표",
        "image" => "그림",
        "shape" => "도형",
        "chart" => "차트",
        _ => "개체",
    }
}

fn compare(before: &[Paragraph], after: &[Paragraph]) -> Vec<Difference> {
    let sections: BTreeSet<_> = before.iter().chain(after).map(|row| row.section).collect();
    let mut differences = Vec::new();
    for section in sections {
        let of_section = |rows: &'_ [Paragraph]| -> Vec<Paragraph> {
            rows.iter()
                .filter(|row| row.section == section)
                .cloned()
                .collect()
        };
        let (left, right) = (of_section(before), of_section(after));
        let matches = align(&left, &right);
        let place = |row: &Paragraph| (row.section, row.paragraph, None);
        // A removed paragraph is shown where the text after it now stands.
        let mut next = right
            .last()
            .or_else(|| after.iter().find(|row| row.section > section))
            .or_else(|| after.last())
            .map(place);
        let mut anchors = vec![None; left.len()];
        for (anchor, matched) in anchors.iter_mut().zip(&matches).rev() {
            if let Some(at) = matched {
                next = Some(place(&right[*at]));
            }
            *anchor = next;
        }
        let mut used = vec![false; right.len()];
        for ((old, matched), anchor) in left.iter().zip(&matches).zip(anchors) {
            let Some(at) = *matched else {
                differences.push(Difference {
                    what: "문단",
                    change: "삭제",
                    before: old.text.clone(),
                    after: String::new(),
                    place: anchor,
                });
                continue;
            };
            used[at] = true;
            let current = &right[at];
            for (what, changed) in [
                ("본문", old.text_hash != current.text_hash),
                ("문단 서식", old.format_hash != current.format_hash),
            ] {
                if changed {
                    differences.push(Difference {
                        what,
                        change: "변경",
                        before: old.text.clone(),
                        after: current.text.clone(),
                        place: Some(place(current)),
                    });
                }
            }
            compare_controls(old, current, &mut differences);
        }
        for (row, _) in right.iter().zip(used).filter(|(_, used)| !used) {
            differences.push(Difference {
                what: "문단",
                change: "추가",
                before: String::new(),
                after: row.text.clone(),
                place: Some(place(row)),
            });
        }
    }
    differences.sort_by_key(|difference| {
        difference
            .place
            .map(|(section, paragraph, _)| (section, paragraph))
    });
    differences
}

fn compare_controls(old: &Paragraph, current: &Paragraph, differences: &mut Vec<Difference>) {
    let same = |a: &Control, b: &Control| a.kind == b.kind && a.slot == b.slot;
    for control in &current.controls {
        let previous = old.controls.iter().find(|other| same(control, other));
        if previous.is_none_or(|previous| previous.hash != control.hash) {
            let table = (control.kind == "table").then_some(control.slot);
            differences.push(Difference {
                what: control_name(&control.kind),
                change: if previous.is_none() {
                    "추가"
                } else {
                    "변경"
                },
                before: previous.map_or_else(String::new, |previous| previous.preview.clone()),
                after: control.preview.clone(),
                place: Some((current.section, current.paragraph, table)),
            });
        }
    }
    for control in &old.controls {
        if !current.controls.iter().any(|other| same(control, other)) {
            differences.push(Difference {
                what: control_name(&control.kind),
                change: "삭제",
                before: control.preview.clone(),
                after: String::new(),
                place: Some((current.section, current.paragraph, None)),
            });
        }
    }
}

/// The row of `right` for each row of `left`. Identities can be missing or repeated
/// in imported HWP, so unique ones are matched first, then unchanged contents, and
/// what remains between two matches is paired in order.
fn align(left: &[Paragraph], right: &[Paragraph]) -> Vec<Option<usize>> {
    let mut matches = vec![None; left.len()];
    let mut used = vec![false; right.len()];
    let contents = |row: &Paragraph| {
        let controls: Vec<_> = row.controls.iter().map(|c| c.hash.as_str()).collect();
        format!("{}/{}", row.text_hash, controls.join("/"))
    };
    for unique in [true, false] {
        let key = |row: &Paragraph| {
            if unique {
                row.identity.clone()
            } else {
                contents(row)
            }
        };
        let mut candidates: HashMap<String, VecDeque<usize>> = HashMap::new();
        for (at, row) in right.iter().enumerate().filter(|(at, _)| !used[*at]) {
            candidates.entry(key(row)).or_default().push_back(at);
        }
        candidates.remove("");
        if unique {
            candidates.retain(|_, rows| rows.len() == 1);
            let mut seen = HashSet::new();
            for repeated in left.iter().map(key).filter(|key| !seen.insert(key.clone())) {
                candidates.remove(&repeated);
            }
        }
        for (at, row) in left.iter().enumerate() {
            if matches[at].is_none()
                && let Some(found) = candidates.get_mut(&key(row)).and_then(VecDeque::pop_front)
            {
                matches[at] = Some(found);
                used[found] = true;
            }
        }
    }
    let mut cursor = 0;
    let mut at = 0;
    while at < left.len() {
        if let Some(matched) = matches[at] {
            cursor = cursor.max(matched + 1);
            at += 1;
            continue;
        }
        let end = (at..left.len())
            .find(|&next| matches[next].is_some())
            .unwrap_or(left.len());
        let limit = matches.get(end).copied().flatten().unwrap_or(right.len());
        for row in &mut matches[at..end] {
            while cursor < limit && used[cursor] {
                cursor += 1;
            }
            if cursor < limit {
                used[cursor] = true;
                *row = Some(cursor);
                cursor += 1;
            }
        }
        at = end;
    }
    matches
}

#[cfg(test)]
mod tests {
    use super::*;

    fn row(paragraph: u32, identity: &str, text: &str) -> Paragraph {
        Paragraph {
            section: 0,
            paragraph,
            identity: identity.into(),
            text: text.into(),
            text_hash: text.into(),
            format_hash: "보통".into(),
            controls: Vec::new(),
        }
    }

    fn summary(before: &[Paragraph], after: &[Paragraph]) -> Vec<(String, Option<u32>)> {
        compare(before, after)
            .into_iter()
            .map(|change| {
                (
                    format!(
                        "{} {}:{}>{}",
                        change.what, change.change, change.before, change.after
                    ),
                    change.place.map(|(_, paragraph, _)| paragraph),
                )
            })
            .collect()
    }

    #[test]
    fn an_inserted_paragraph_does_not_change_the_ones_after_it() {
        let before = [row(0, "1", "가"), row(1, "2", "나"), row(2, "3", "다")];
        let after = [
            row(0, "1", "가"),
            row(1, "9", "새"),
            row(2, "2", "나"),
            row(3, "3", "다!"),
        ];
        assert_eq!(
            summary(&before, &after),
            [
                ("문단 추가:>새".to_owned(), Some(1)),
                ("본문 변경:다>다!".to_owned(), Some(3)),
            ]
        );
        assert_eq!(
            summary(&after, &before),
            [
                ("문단 삭제:새>".to_owned(), Some(1)),
                ("본문 변경:다!>다".to_owned(), Some(2)),
            ]
        );
    }

    #[test]
    fn repeated_identities_fall_back_to_the_contents() {
        let before = [row(0, "0", "가"), row(1, "0", "나"), row(2, "", "다")];
        let after = [row(0, "0", "나"), row(1, "0", "다")];
        assert_eq!(
            summary(&before, &after),
            [("문단 삭제:가>".to_owned(), Some(0))]
        );
    }

    #[test]
    fn objects_are_compared_by_their_place_in_the_paragraph() {
        let control = |kind: &str, slot, hash: &str| Control {
            kind: kind.into(),
            slot,
            hash: hash.into(),
            preview: hash.into(),
        };
        let mut before = row(0, "1", "가");
        before.controls = vec![control("table", 2, "a"), control("image", 3, "b")];
        let mut after = row(0, "1", "가");
        after.controls = vec![control("table", 2, "c"), control("chart", 4, "d")];
        let changes = compare(&[before], &[after]);
        let found: Vec<_> = changes
            .iter()
            .map(|change| (change.what, change.change, change.place))
            .collect();
        assert_eq!(
            found,
            [
                ("표", "변경", Some((0, 0, Some(2)))),
                ("차트", "추가", Some((0, 0, None))),
                ("그림", "삭제", Some((0, 0, None))),
            ]
        );
    }

    #[test]
    #[ignore = "requires RHWP_NATIVE_LIBRARY"]
    fn editing_worker_restores_and_compares_a_version() -> Result<()> {
        let stop = AtomicBool::new(false);
        let directory = tempfile::tempdir()?;
        let history = History {
            directory: directory.path().into(),
        };
        let mut worker = Worker::create()?;
        super::super::live_tests::open_blank(&mut worker)?;
        let insert = |worker: &mut Worker, text: &str| -> Result<Page> {
            let edited = worker.edit(super::super::Edit::Insert(text.into()), 0, &stop)?;
            assert_eq!(edited.error, None);
            Ok(edited.page)
        };
        let page = insert(&mut worker, "처음")?;
        let info = worker.feature_document(page, &stop)?;
        let rows = worker.history_rows(&info, &stop)?;
        let (format, bytes) = worker.document_copy(&info, &stop)?;
        history.save("", "새 문서.hwpx", &rows, (format, &bytes), &stop)?;
        let version = history.versions()?.remove(0);

        let page = insert(&mut worker, " 고침")?;
        let info = worker.feature_document(page, &stop)?;
        let (previous, document) = history.read(&version)?;
        let changes = compare(&previous, &worker.history_rows(&info, &stop)?);
        assert_eq!(changes.len(), 1);
        assert_eq!(changes[0].after, "처음 고침");
        let shown = worker.show_difference(page, &changes[0], &stop)?;
        assert!(shown.editor.has_selection);

        let restored = worker.open_copy(&document, &stop)?;
        assert!(restored.editor.dirty);
        let info = worker.feature_document(restored.page, &stop)?;
        // A saved and reopened paragraph gets an identity, so only its text is compared.
        let reopened = worker.history_rows(&info, &stop)?;
        assert_eq!(reopened.len(), previous.len());
        assert_eq!(reopened[0].text_hash, previous[0].text_hash);
        Ok(())
    }

    #[test]
    fn versions_are_kept_listed_and_removed() {
        let directory = tempfile::tempdir().unwrap();
        let history = History {
            directory: directory.path().into(),
        };
        let rows = [row(0, "1", "가")];
        let stop = AtomicBool::new(false);
        let document = b"PK\x03\x04 document";
        for at in 0..CAPACITY + 2 {
            history
                .save(
                    &format!("판 {at}"),
                    "보고서.hwpx",
                    &rows,
                    (RecoveryFormat::Hwpx, document),
                    &stop,
                )
                .unwrap();
        }
        let versions = history.versions().unwrap();
        assert_eq!(versions.len(), CAPACITY);
        let version = &versions[0];
        assert_eq!(version.source(), "보고서.hwpx");
        assert_eq!(
            version.restored_name(),
            PathBuf::from(format!("보고서 ({}).hwpx", version.label()))
        );
        let (read, copy) = history.read(version).unwrap();
        assert_eq!(
            (read.as_slice(), copy.as_slice()),
            (&rows[..], &document[..])
        );

        let mut damaged = fs::read(&version.path).unwrap();
        *damaged.last_mut().unwrap() ^= 1;
        fs::write(&version.path, damaged).unwrap();
        assert!(history.read(version).is_err());
        history.delete(version).unwrap();
        assert_eq!(history.versions().unwrap().len(), CAPACITY - 1);
        history.clear().unwrap();
        assert!(history.versions().unwrap().is_empty());
    }
}
