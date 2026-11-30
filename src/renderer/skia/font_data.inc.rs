/// CoreText-backed Skia may reject a valid nonzero TTC index. Repack only that
/// face's SFNT container; table bytes (including outlines, cmap and metrics) stay
/// unchanged except head.checkSumAdjustment, which belongs to the container.
/// The copy cannot exceed the original bounded input, so catalog retained-byte
/// accounting remains an upper bound even for overlapping malicious tables.
fn standalone_collection_face(bytes: &[u8], face_index: u32) -> Option<Vec<u8>> {
    ttf_parser::fonts_in_collection(bytes)?;
    let face = ttf_parser::Face::parse(bytes, face_index).ok()?;
    let records = face.raw_face().table_records;
    let count = records.len();
    let directory_len = 12usize.checked_add(usize::from(count).checked_mul(16)?)?;
    if directory_len > bytes.len() {
        return None;
    }
    let offset_index = 12usize.checked_add(usize::try_from(face_index).ok()?.checked_mul(4)?)?;
    let source_offset = usize::try_from(u32::from_be_bytes(
        bytes
            .get(offset_index..offset_index.checked_add(4)?)?
            .try_into()
            .ok()?,
    ))
    .ok()?;
    let mut output = bytes
        .get(source_offset..source_offset.checked_add(12)?)?
        .to_vec();
    output.resize(directory_len, 0);
    let mut head_offset = None;
    for (index, record) in records.into_iter().enumerate() {
        let start = usize::try_from(record.offset).ok()?;
        let length = usize::try_from(record.length).ok()?;
        let source = bytes.get(start..start.checked_add(length)?)?;
        let offset = output.len();
        let padded_end = offset.checked_add(length)?.checked_add(3)? & !3;
        if padded_end > bytes.len() {
            return None;
        }
        output.extend_from_slice(source);
        output.resize(padded_end, 0);
        if record.tag == ttf_parser::Tag::from_bytes(b"head") {
            if length < 12 {
                return None;
            }
            output[offset + 8..offset + 12].fill(0);
            head_offset = Some(offset);
        }
        let checksum = output[offset..padded_end]
            .chunks_exact(4)
            .fold(0u32, |sum, chunk| {
                sum.wrapping_add(u32::from_be_bytes(chunk.try_into().unwrap()))
            });
        let entry = 12 + index * 16;
        output[entry..entry + 4].copy_from_slice(&record.tag.to_bytes());
        output[entry + 4..entry + 8].copy_from_slice(&checksum.to_be_bytes());
        output[entry + 8..entry + 12].copy_from_slice(&u32::try_from(offset).ok()?.to_be_bytes());
        output[entry + 12..entry + 16].copy_from_slice(&record.length.to_be_bytes());
    }
    let sum = output.chunks_exact(4).fold(0u32, |sum, chunk| {
        sum.wrapping_add(u32::from_be_bytes(chunk.try_into().unwrap()))
    });
    let offset = head_offset?.checked_add(8)?;
    output[offset..offset + 4].copy_from_slice(&0xB1B0_AFBAu32.wrapping_sub(sum).to_be_bytes());
    Some(output)
}

pub(super) fn typeface_from_data(
    font_mgr: &FontMgr,
    bytes: &[u8],
    face_index: u32,
) -> Option<Typeface> {
    open_font_data(font_mgr, Data::new_copy(bytes), face_index, |standalone| {
        Data::new_with_owner(standalone.into_boxed_slice())
    })
}

fn open_font_data(
    font_mgr: &FontMgr,
    data: Data,
    face_index: u32,
    standalone_data: impl FnOnce(Vec<u8>) -> Data,
) -> Option<Typeface> {
    font_mgr
        .new_from_data(data.clone(), Some(face_index))
        .or_else(|| {
            let standalone = standalone_collection_face(data.as_bytes(), face_index)?;
            font_mgr.new_from_data(standalone_data(standalone), Some(0))
        })
}

struct SystemFontBytes(Arc<Box<[u8]>>);

impl AsRef<[u8]> for SystemFontBytes {
    fn as_ref(&self) -> &[u8] {
        &self.0
    }
}

static LIVE_SYSTEM_PROGRAMS: LazyLock<Mutex<HashMap<blake3::Hash, Weak<Box<[u8]>>>>> =
    LazyLock::new(|| Mutex::new(HashMap::new()));

/// Skia's glyph cache can retain a typeface after its document worker has exited.
/// Multiple workers may then reopen the same font. Share only the immutable
/// program bytes, leaving face indices, variation coordinates and OS matching local.
fn shared_system_font_data(bytes: Vec<u8>) -> Data {
    let digest = blake3::hash(&bytes);
    let program = {
        let mut programs = LIVE_SYSTEM_PROGRAMS
            .lock()
            .unwrap_or_else(|error| error.into_inner());
        match programs.get(&digest).and_then(Weak::upgrade) {
            Some(program) if program.as_ref().as_ref() == bytes.as_slice() => program,
            _ => {
                if programs.len() >= MAX_FONT_FILES {
                    programs.retain(|_, entry| entry.strong_count() != 0);
                }
                let program = Arc::new(bytes.into_boxed_slice());
                if programs.len() < MAX_FONT_FILES {
                    programs.insert(digest, Arc::downgrade(&program));
                }
                program
            }
        }
    };
    Data::new_with_owner(SystemFontBytes(program))
}

pub(super) fn typeface_from_system_program(
    font_mgr: &FontMgr,
    bytes: Vec<u8>,
    face_index: u32,
) -> Option<Typeface> {
    open_font_data(
        font_mgr,
        shared_system_font_data(bytes),
        face_index,
        shared_system_font_data,
    )
}
