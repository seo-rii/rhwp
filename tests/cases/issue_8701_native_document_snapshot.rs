//! 관계형 검사. 독립 저장 토큰, 워커 소유권, 일괄 편집 실행 취소와 글꼴 세대를 검증한다.
//! 주석 갱신 2026-12-01T00:35:19+09:00. 직전 파일 커밋 2026-12-01T00:32:32+09:00, f9cb14aefa.
//! 빈 문서에 두 번 쓴 뒤 원본 워커를 닫고 같은 스냅샷을 다른 스레드에서 열었다.
//! Skia 1.5배율에서 글자 영역의 크기, stride와 RGBA 바이트가 같았다. 독립 한컴 Print
//! PDF와의 조판 일치율은 이 워커 소유권 검사의 측정 대상 밖이다.
#![cfg(not(target_arch = "wasm32"))]

use rhwp::document_core::native_interaction::{NativeTextPosition, NativeTextSelection};
use rhwp::native_host::document_snapshot::NativeDocumentSnapshot;
use rhwp::native_host::runtime::{
    NativeRuntime, NativeRuntimeCommand as Command, NativeRuntimeFailure, NativeRuntimeInfo,
    NativeRuntimeOutput as Output, NativeRuntimeTarget as Target,
};
use rhwp::native_host::save::NativeSaveFormat;
use rhwp::native_host::NativeDocumentSession;
use std::{sync::Arc, time::Duration};

fn caret() -> NativeTextSelection {
    let position = NativeTextPosition {
        section: 0,
        paragraph: 0,
        scalar_offset: 0,
        inline_affinity: 0,
        cell_path: vec![],
    };
    NativeTextSelection {
        anchor: position.clone(),
        focus: position,
    }
}

fn submit(
    worker: &mut NativeRuntime,
    command: Command,
) -> Result<Output, Box<NativeRuntimeFailure>> {
    let id = worker.try_submit(command).unwrap();
    let completed = worker
        .recv_timeout(Duration::from_secs(30))
        .unwrap()
        .expect("worker completion");
    assert_eq!(completed.request_id, id);
    completed.result.map_err(Box::new)
}
fn info(worker: &mut NativeRuntime, command: Command) -> NativeRuntimeInfo {
    let Output::Info(info) = submit(worker, command).unwrap() else {
        panic!("expected document info")
    };
    info
}
fn snapshot(worker: &mut NativeRuntime, target: Target) -> Arc<NativeDocumentSnapshot> {
    let Output::DocumentSnapshot {
        snapshot,
        target: actual,
        ..
    } = submit(worker, Command::ExportDocumentSnapshot { target }).unwrap()
    else {
        panic!("expected a document snapshot")
    };
    assert_eq!(actual, target);
    snapshot
}
fn text(worker: &mut NativeRuntime, target: Target) -> String {
    let Output::ImeContext(context) = submit(worker, Command::ImeContext { target }).unwrap()
    else {
        panic!("expected committed text");
    };
    context.text
}

#[test]
fn recovery_export_preserves_pending_save_bytes_and_token() {
    let mut source = NativeDocumentSession::new_blank().unwrap();
    let pending = source.prepare_save(NativeSaveFormat::Hwpx).unwrap();
    let before = (
        source.revision(),
        source.is_dirty(),
        source.font_state().clone(),
    );
    let copy = source
        .export_recovery_snapshot(0, NativeSaveFormat::Hwpx)
        .unwrap();
    assert!(!copy.bytes().is_empty());
    assert_eq!(copy.bytes(), pending.bytes());
    assert_eq!(
        before,
        (
            source.revision(),
            source.is_dirty(),
            source.font_state().clone()
        )
    );
    let status = source.acknowledge_save(pending.token()).unwrap();
    assert_eq!(status.saved_revision, Some(0));
    assert!(!status.dirty);
}

#[test]
fn two_worker_edits_commit_once_keep_save_ownership_and_survive_source_close() {
    let mut live = NativeRuntime::spawn(Default::default()).unwrap();
    let target = info(&mut live, Command::New { replace: None }).target();
    submit(
        &mut live,
        Command::BeginEdit {
            target,
            selection: caret(),
        },
    )
    .unwrap();
    let Output::PreparedSave { prepared, .. } = submit(
        &mut live,
        Command::PrepareSave {
            target,
            format: NativeSaveFormat::Hwpx,
        },
    )
    .unwrap() else {
        panic!("expected save checkpoint")
    };
    let before = info(&mut live, Command::Info {});
    let original = snapshot(&mut live, target);
    assert_eq!(original.origin().document_id, target.document_id.as_u64());
    assert_eq!(original.origin().font_generation, before.font_generation);
    assert!(!original.edited());
    let mut fork = NativeRuntime::spawn(Default::default()).unwrap();
    let mut fork_target = info(
        &mut fork,
        Command::OpenDocumentSnapshot {
            replace: None,
            snapshot: Arc::clone(&original),
        },
    )
    .target();
    assert_ne!(fork_target.document_id, target.document_id);
    submit(
        &mut fork,
        Command::BeginEdit {
            target: fork_target,
            selection: caret(),
        },
    )
    .unwrap();
    for segment in ["앞😀", " 뒤"] {
        let Output::Edited(edit) = submit(
            &mut fork,
            Command::Replace {
                target: fork_target,
                text: segment.to_string(),
            },
        )
        .unwrap() else {
            panic!("expected an edit")
        };
        assert!(edit.document_changed);
        fork_target.revision = edit.revision;
    }
    let proposal = snapshot(&mut fork, fork_target);
    assert!(proposal.edited());
    assert_eq!(proposal.origin(), original.origin());
    assert_eq!(info(&mut live, Command::Info {}), before);
    assert!(text(&mut live, target).is_empty());
    let Output::PageSize { size, .. } = submit(
        &mut fork,
        Command::PageSize {
            target: fork_target,
            page: 0,
        },
    )
    .unwrap() else {
        panic!("expected page size")
    };
    #[cfg(feature = "native-skia")]
    let (region, pixels) = {
        use rhwp::native_host::runtime::NativeRuntimeRegion;
        let Output::CaretRect {
            caret: Some(at), ..
        } = submit(
            &mut fork,
            Command::CaretRect {
                target: fork_target,
                position: caret().focus,
                page: None,
            },
        )
        .unwrap()
        else {
            panic!("expected text geometry")
        };
        let region = NativeRuntimeRegion {
            x: at.x - 2.0,
            y: at.y - 2.0,
            width: 160.0,
            height: at.height + 4.0,
        };
        let Output::Frame { frame, .. } = submit(
            &mut fork,
            Command::RenderRegion {
                target: fork_target,
                font_generation: before.font_generation,
                page: 0,
                region,
                scale: 1.5,
            },
        )
        .unwrap() else {
            panic!("expected a raster frame")
        };
        assert!(frame
            .pixels
            .bytes
            .chunks_exact(4)
            .any(|p| p[0] < 128 && p[3] > 0));
        (region, frame.pixels)
    };
    submit(
        &mut fork,
        Command::CloseDocument {
            target: fork_target,
        },
    )
    .unwrap();
    drop(fork);

    let commit = |target| Command::CommitDocumentSnapshot {
        target,
        snapshot: Arc::clone(&proposal),
        selection: caret(),
    };
    let Output::Edited(edit) = submit(&mut live, commit(target)).unwrap() else {
        panic!("expected batch commit")
    };
    assert_eq!(edit.revision, 1);
    let committed = Target {
        revision: edit.revision,
        ..target
    };
    assert_eq!(text(&mut live, committed), "앞😀 뒤");
    submit(&mut live, Command::Undo { target: committed }).unwrap();
    let undone = info(&mut live, Command::Info {});
    assert!(!undone.can_undo && undone.can_redo);
    assert!(text(&mut live, undone.target()).is_empty());
    submit(
        &mut live,
        Command::Redo {
            target: undone.target(),
        },
    )
    .unwrap();
    let redone = info(&mut live, Command::Info {});
    assert_eq!(text(&mut live, redone.target()), "앞😀 뒤");
    assert_eq!(
        submit(&mut live, commit(target)).unwrap_err().code,
        "staleRevision"
    );
    assert_eq!(
        submit(&mut live, commit(redone.target())).unwrap_err().code,
        "invalidArgument"
    );
    assert_eq!(info(&mut live, Command::Info {}), redone);
    let Output::SaveStatus { status, .. } = submit(
        &mut live,
        Command::AcknowledgeSave {
            document_id: target.document_id,
            token: prepared.token,
        },
    )
    .unwrap() else {
        panic!("expected save acknowledgement")
    };
    assert!(status.dirty);
    assert_eq!(status.saved_revision, Some(0));
    submit(
        &mut live,
        Command::CloseDocument {
            target: redone.target(),
        },
    )
    .unwrap();
    drop(live);

    std::thread::spawn(move || {
        let document = proposal.create_session().unwrap();
        assert_eq!(document.page_size(0).unwrap(), size);
        assert_eq!(
            document.font_generation(),
            proposal.origin().font_generation
        );
        assert_eq!(
            document.document().document().sections[0].paragraphs[0].text,
            "앞😀 뒤"
        );
        #[cfg(feature = "native-skia")]
        {
            use rhwp::native_host::editor::NativeEditor;
            use rhwp::renderer::font_environment::FontEnvironment;
            let rendered = document
                .render_region(0, region.into(), 1.5)
                .unwrap()
                .pixels;
            assert_eq!(
                (rendered.width, rendered.height, rendered.stride),
                (pixels.width, pixels.height, pixels.stride)
            );
            assert_eq!(rendered.bytes, pixels.bytes);
            let mut original = original.create_session().unwrap();
            let changed =
                FontEnvironment::from_json(r#"{"id":"snapshot-test-changed","substitutions":{}}"#)
                    .unwrap();
            assert!(original.set_font_sources(&[], Some(changed)).unwrap());
            assert_ne!(
                original.font_generation(),
                proposal.origin().font_generation
            );
            let mut editor = NativeEditor::new(original, caret()).unwrap();
            assert!(editor.commit_document_snapshot(0, &proposal).is_err());
            assert!(!editor.can_undo());
            assert_eq!(editor.session().revision(), 0);
            assert!(editor.ime_context(0).unwrap().text.is_empty());
        }
    })
    .join()
    .unwrap();
}
