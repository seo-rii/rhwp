thread_local! {
    static SYSTEM_PROGRAM_FACES: RefCell<SystemProgramFaces> = RefCell::new(SystemProgramFaces::default());
}

#[derive(Default)]
struct SystemProgramFaces {
    faces: HashMap<u32, Option<SystemProgramFace>>,
    bytes: usize,
}

#[derive(Clone)]
struct SystemProgramFace {
    face: Typeface,
    static_truetype: bool,
}

/// 시스템 face의 조회 메트릭과 실제 paint가 같은 프로그램을 소비하게 한다.
/// 등록된 같은 이름의 여러 버전에서 OS face의 cmap과 그리기 프로그램이 어긋나도
/// 선택한 face가 제공하는 바이트를 다시 열면 같은 glyph 번호·윤곽을 함께 소유한다.
fn system_program_face(font_mgr: &FontMgr, original: &Typeface) -> Option<SystemProgramFace> {
    const MAX_FACES: usize = 256;
    const MAX_SOURCE_BYTES: usize = 32 * 1024 * 1024;
    const MAX_RETAINED_BYTES: usize = 64 * 1024 * 1024;
    let id = original.unique_id();
    if let Some(found) = SYSTEM_PROGRAM_FACES.with(|cache| cache.borrow().faces.get(&id).cloned()) {
        return found;
    }
    let prepared = (|| {
        let (bytes, index) = original.to_font_bytes()?;
        if bytes.len() > MAX_SOURCE_BYTES {
            return None;
        }
        let index = u32::try_from(index).ok()?;
        let retained = bytes.len();
        let collection = bytes.starts_with(b"ttcf");
        let mut face = typeface_from_system_program(font_mgr, bytes, index)?;
        let coordinates = original.variation_design_position().unwrap_or_default();
        if !coordinates.is_empty() {
            let mut arguments =
                FontArguments::new().set_variation_design_position(VariationPosition {
                    coordinates: &coordinates,
                });
            // nonzero TTC face를 독립 SFNT로 복구한 경우의 실제 index도 보존한다.
            let physical_index = face
                .to_existing_font_data()
                .and_then(|(_, index)| usize::try_from(index).ok())
                .unwrap_or(usize::try_from(index).ok()?);
            arguments.set_collection_index(physical_index);
            face = face.clone_with_arguments(&arguments)?;
        }
        let static_truetype = index == 0
            && !collection
            && original.font_style() == face.font_style()
            && original.read_table_tags().is_some_and(|tags| {
                tags.contains(&u32::from_be_bytes(*b"glyf"))
                    && [
                        *b"fvar", *b"COLR", *b"SVG ", *b"sbix", *b"CBLC", *b"CBDT", *b"EBLC",
                        *b"EBDT",
                    ]
                    .iter()
                    .all(|tag| !tags.contains(&u32::from_be_bytes(*tag)))
            });
        Some((
            SystemProgramFace {
                face,
                static_truetype,
            },
            retained,
        ))
    })();
    let retained = prepared.as_ref().map_or(0, |(_, bytes)| *bytes);
    let face = prepared.map(|(face, _)| face);
    SYSTEM_PROGRAM_FACES.with(|cache| {
        let mut cache = cache.borrow_mut();
        if cache.faces.len() >= MAX_FACES
            || cache.bytes.saturating_add(retained) > MAX_RETAINED_BYTES
        {
            cache.faces.clear();
            cache.bytes = 0;
        }
        cache.bytes += retained;
        cache.faces.insert(id, face.clone());
    });
    face
}
