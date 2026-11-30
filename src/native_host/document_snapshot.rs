//! Read-only snapshots are independent from user save checkpoints.

use super::save::NativeSaveFormat;
use super::{NativeDocumentSession, NativeHostError};
use crate::document_core::native_interaction::NativeTextSelection;
use crate::document_core::native_snapshot::NativeCoreSnapshot;
use crate::serializer::SerializedDocument;
use std::sync::{Arc, Mutex};

pub const MAX_DOCUMENT_SNAPSHOT_BYTES: usize = 128 * 1024 * 1024;
static SNAPSHOT_BUDGET: Mutex<(usize, usize)> = Mutex::new((0, 0));
struct SnapshotBudget(usize);
impl SnapshotBudget {
    fn reserve() -> Result<Self, NativeHostError> {
        let mut budget = SNAPSHOT_BUDGET.lock().map_err(|_| {
            NativeHostError::Unsupported("document snapshot budget is poisoned".into())
        })?;
        if budget.0 >= 4 || budget.1 > 256 * 1024 * 1024 - MAX_DOCUMENT_SNAPSHOT_BYTES {
            return Err(NativeHostError::LimitExceeded(
                "document snapshot creation budget exhausted".into(),
            ));
        }
        budget.0 += 1;
        budget.1 += MAX_DOCUMENT_SNAPSHOT_BYTES;
        Ok(Self(MAX_DOCUMENT_SNAPSHOT_BYTES))
    }
    fn shrink(&mut self, bytes: usize) {
        if let Ok(mut budget) = SNAPSHOT_BUDGET.lock() {
            budget.1 -= self.0 - bytes;
            self.0 = bytes;
        }
    }
}
impl Drop for SnapshotBudget {
    fn drop(&mut self) {
        if let Ok(mut budget) = SNAPSHOT_BUDGET.lock() {
            budget.0 -= 1;
            budget.1 -= self.0;
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct NativeSnapshotOrigin {
    pub document_id: u64,
    pub revision: u64,
    pub font_generation: u64,
}

/// Owned, immutable model/source/font inputs. This carries no native session,
/// renderer, core owner, save token, undo history or device context.
pub struct NativeDocumentSnapshot {
    core: NativeCoreSnapshot,
    fonts: super::fonts::NativeFontState,
    font_data: Arc<[Vec<u8>]>,
    font_generation: u64,
    origin: NativeSnapshotOrigin,
    selection: Option<NativeTextSelection>,
    edited: bool,
    bytes: usize,
    _budget: SnapshotBudget,
}

const _: fn() = || {
    fn assert_send_sync<T: Send + Sync>() {}
    assert_send_sync::<NativeDocumentSnapshot>();
};

impl NativeDocumentSnapshot {
    pub fn origin(&self) -> NativeSnapshotOrigin {
        self.origin
    }
    pub fn retained_bytes(&self) -> usize {
        self.bytes
    }
    pub fn edited(&self) -> bool {
        self.edited
    }

    pub(crate) fn capture(
        session: &NativeDocumentSession,
        origin: NativeSnapshotOrigin,
        selection: Option<NativeTextSelection>,
        edited: bool,
    ) -> Result<Self, NativeHostError> {
        let mut budget = SnapshotBudget::reserve()?;
        let core = session
            .core
            .native_core_snapshot(MAX_DOCUMENT_SNAPSHOT_BYTES)?;
        let bytes = session
            .font_data
            .iter()
            .try_fold(core.bytes(), |n, font| n.checked_add(font.len()))
            .ok_or_else(|| {
                NativeHostError::LimitExceeded("document snapshot input accounting overflow".into())
            })?;
        if bytes > MAX_DOCUMENT_SNAPSHOT_BYTES {
            return Err(NativeHostError::LimitExceeded(
                "document snapshot exceeds 128 MiB logical input budget".into(),
            ));
        }
        budget.shrink(bytes);
        Ok(Self {
            core,
            fonts: session.fonts.clone(),
            font_data: session.font_data.clone(),
            font_generation: session.font_generation,
            origin,
            selection,
            edited,
            bytes,
            _budget: budget,
        })
    }

    /// Rebuild all thread-affine state on its new owner. Explicit font programs
    /// are frozen bytes; caller paths and RHWP_FONT_PATH are not reopened.
    pub fn create_session(&self) -> Result<NativeDocumentSession, NativeHostError> {
        let core = self.core.create_core();
        let mut session = NativeDocumentSession::from_core(core);
        #[cfg(feature = "native-skia")]
        {
            let renderer = crate::renderer::skia::SkiaLayerRenderer::new()
                .with_cache_limits(
                    super::MAX_RENDER_CACHE_ENTRIES,
                    super::MAX_RENDER_CACHE_BYTES,
                )
                .try_with_font_data(&self.font_data)?;
            renderer.prepare_native_otf_fonts(&mut session.core)?;
            session.renderer = std::cell::OnceCell::from(renderer);
        }
        session.fonts = self.fonts.clone();
        session.font_data = self.font_data.clone();
        session.font_generation = self.font_generation;
        session.saved_revision = Some(0);
        Ok(session)
    }
}

impl super::editor::NativeEditor {
    /// Validate a fully built scratch result before entering the existing native
    /// transaction. Its before/after checkpoints produce exactly one undo action.
    pub fn commit_document_snapshot(
        &mut self,
        expected_revision: u64,
        snapshot: &NativeDocumentSnapshot,
    ) -> Result<super::editor::NativeEditOutcome, NativeHostError> {
        self.check_edit_ready(expected_revision)?;
        if snapshot.origin.revision != expected_revision
            || snapshot.origin.font_generation != self.session().font_generation()
            || snapshot.font_generation != snapshot.origin.font_generation
        {
            return Err(NativeHostError::InvalidArgument(
                "the document snapshot has a stale source revision or font environment".into(),
            ));
        }
        if !snapshot.edited {
            return Err(NativeHostError::InvalidArgument(
                "the fork has no document edits".into(),
            ));
        }
        let selected = snapshot.selection.clone().ok_or_else(|| {
            NativeHostError::InvalidArgument("the edited fork has no selection".into())
        })?;
        let prepared = snapshot.core.create_core();
        prepared
            .validate_native_text_position(&selected.anchor)
            .and_then(|_| prepared.validate_native_text_position(&selected.focus))
            .map_err(|error| NativeHostError::InvalidArgument(error.to_string()))?;
        prepared
            .check_native_selection_support(&selected)
            .map_err(|error| NativeHostError::Unsupported(error.to_string()))?;
        self.edit_explicit_ranges_transaction(expected_revision, |core| {
            core.adopt_native_snapshot_model(&prepared);
            Ok(selected)
        })
    }
}

impl NativeDocumentSession {
    /// Export a recovery/history copy without creating or replacing a save token.
    /// Inspect content loss: serialized bytes are not the lossless fork contract.
    pub fn export_recovery_snapshot(
        &self,
        expected_revision: u64,
        format: NativeSaveFormat,
    ) -> Result<SerializedDocument, NativeHostError> {
        self.check_revision(expected_revision)?;
        match format {
            NativeSaveFormat::Hwp => self.core.export_hwp_with_adapter_snapshot_with_report(),
            NativeSaveFormat::Hwpx => self.core.export_hwpx_native_with_report(),
        }
        .map_err(NativeHostError::from)
    }
}
