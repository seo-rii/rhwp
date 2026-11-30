//! Transferable immutable model handles. Worker/session/buffer handles stay thread-affine.

use rhwp_core::native_host::document_snapshot::NativeDocumentSnapshot;
use rhwp_core::native_host::NativeHostError;
use std::collections::HashMap;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex, OnceLock};

const MAX_HANDLES: usize = 4;
const MAX_BYTES: usize = 256 * 1024 * 1024;
static NEXT_ID: AtomicU64 = AtomicU64::new(1);
#[derive(Default)]
struct Registry {
    snapshots: HashMap<u64, Arc<NativeDocumentSnapshot>>,
    bytes: usize,
}
static REGISTRY: OnceLock<Mutex<Registry>> = OnceLock::new();

fn registry() -> Result<std::sync::MutexGuard<'static, Registry>, NativeHostError> {
    REGISTRY
        .get_or_init(|| Mutex::new(Registry::default()))
        .lock()
        .map_err(|_| NativeHostError::Unsupported("document snapshot registry is poisoned".into()))
}

pub(crate) fn retain(snapshot: Arc<NativeDocumentSnapshot>) -> Result<u64, NativeHostError> {
    let mut registry = registry()?;
    let bytes = registry
        .bytes
        .checked_add(snapshot.retained_bytes())
        .filter(|n| *n <= MAX_BYTES)
        .ok_or_else(|| {
            NativeHostError::LimitExceeded("document snapshot logical byte budget exhausted".into())
        })?;
    if registry.snapshots.len() >= MAX_HANDLES {
        return Err(NativeHostError::LimitExceeded(
            "release document snapshots before creating more (max 4)".into(),
        ));
    }
    let id = rhwp_codec_resource::atomic::try_update_u64(
        &NEXT_ID,
        Ordering::Relaxed,
        Ordering::Relaxed,
        |n| n.checked_add(1),
    )
    .map_err(|_| {
        NativeHostError::LimitExceeded("document snapshot handle space exhausted".into())
    })?;
    registry.snapshots.insert(id, snapshot);
    registry.bytes = bytes;
    Ok(id)
}

pub(crate) fn get(id: u64) -> Result<Arc<NativeDocumentSnapshot>, NativeHostError> {
    registry()?.snapshots.get(&id).cloned().ok_or_else(|| {
        NativeHostError::InvalidArgument("unknown or released document snapshot".into())
    })
}

pub(crate) fn release(id: u64) -> Result<(), NativeHostError> {
    let mut registry = registry()?;
    let value = registry.snapshots.remove(&id).ok_or_else(|| {
        NativeHostError::InvalidArgument("unknown or released document snapshot".into())
    })?;
    registry.bytes -= value.retained_bytes();
    Ok(())
}
