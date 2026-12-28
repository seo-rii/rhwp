//! Native worker가 소유하는 문서·명령 실행과 completion 수명 처리.

use super::*;
use crate::native_host::form_control::form_edit_selection;

#[path = "background.rs"]
mod background;
pub(super) use background::WorkerEvent;

enum DocumentOwner {
    Viewer(Box<NativeDocumentSession>),
    Editor(Box<NativeEditor>),
}
struct OwnedDocument {
    id: NativeRequestId,
    owner: DocumentOwner,
    snapshot_origin: Option<NativeSnapshotOrigin>,
}
/// Turns the viewer into an editor. The document stays as it was on failure.
fn begin_edit(
    owner: &mut Option<OwnedDocument>,
    selection: NativeTextSelection,
) -> Result<(), NativeHostError> {
    let doc = document(owner)?;
    if matches!(&doc.owner, DocumentOwner::Editor(_)) {
        return Err(invalid("editor already active"));
    }
    doc.finish_layout();
    let OwnedDocument {
        id,
        owner: viewer,
        snapshot_origin,
    } = owner.take().expect("validated document");
    let DocumentOwner::Viewer(session) = viewer else {
        unreachable!("validated viewer");
    };
    let (next, result) = match NativeEditor::try_new(*session, selection) {
        Ok(editor) => (DocumentOwner::Editor(Box::new(editor)), Ok(())),
        Err(failed) => {
            let (session, error) = *failed;
            (DocumentOwner::Viewer(Box::new(session)), Err(error))
        }
    };
    *owner = Some(OwnedDocument {
        id,
        owner: next,
        snapshot_origin,
    });
    result
}

impl OwnedDocument {
    fn session(&self) -> &NativeDocumentSession {
        match &self.owner {
            DocumentOwner::Viewer(session) => session,
            DocumentOwner::Editor(editor) => editor.session(),
        }
    }
    fn editor(&mut self) -> Result<&mut NativeEditor, NativeHostError> {
        match &mut self.owner {
            DocumentOwner::Editor(editor) => Ok(editor),
            _ => Err(NativeHostError::Unsupported("beginEdit is required".into())),
        }
    }
    fn check(&self, target: NativeRuntimeTarget) -> Result<(), NativeHostError> {
        self.check_id(target.document_id)?;
        self.session().check_revision(target.revision)
    }
    fn check_id(&self, id: NativeRequestId) -> Result<(), NativeHostError> {
        if id == self.id {
            Ok(())
        } else {
            Err(NativeHostError::InvalidArgument(
                "stale or foreign document ID".into(),
            ))
        }
    }
    // Cross-page geometry, editing and exports require a settled document.
    // Always validate the target before spending work on the viewer's tail.
    fn finish_layout(&mut self) {
        if let DocumentOwner::Viewer(session) = &mut self.owner {
            session.finish_layout();
        }
    }
    fn layout_progress(&self) -> NativeRuntimeLayoutProgress {
        let session = self.session();
        let page_count_complete = !session.layout_pending();
        let page_count = if page_count_complete {
            session.document().page_count()
        } else {
            session.document().viewport_progress().ready_pages as u32
        };
        NativeRuntimeLayoutProgress {
            page_count,
            page_count_complete,
            layout_generation: session.layout_generation(),
        }
    }
    fn stamp(&self) -> Stamp {
        Stamp {
            target: NativeRuntimeTarget {
                document_id: self.id,
                revision: self.session().revision(),
            },
            font_generation: self.session().font_generation(),
            layout: self.layout_progress(),
        }
    }
    fn info(&self) -> NativeRuntimeInfo {
        let layout = self.layout_progress();
        let editor = match &self.owner {
            DocumentOwner::Editor(editor) => Some(editor.as_ref()),
            _ => None,
        };
        NativeRuntimeInfo {
            document_id: self.id,
            revision: self.session().revision(),
            font_generation: self.session().font_generation(),
            page_count: layout.page_count,
            page_count_complete: layout.page_count_complete,
            layout_generation: layout.layout_generation,
            dirty: self.session().is_dirty(),
            editing: editor.is_some(),
            selection: editor.map(|e| e.selection().clone()),
            composition_id: editor.and_then(NativeEditor::composition_id),
            can_undo: editor.is_some_and(NativeEditor::can_undo),
            can_redo: editor.is_some_and(NativeEditor::can_redo),
        }
    }
    fn cancel_save(&mut self, token: NativeSaveToken) -> Result<NativeSaveStatus, NativeHostError> {
        match &mut self.owner {
            DocumentOwner::Viewer(session) => session.cancel_save(token),
            DocumentOwner::Editor(editor) => editor.cancel_save(token),
        }
    }
}

fn invalid(message: &str) -> NativeHostError {
    NativeHostError::InvalidArgument(message.into())
}
fn document(owner: &mut Option<OwnedDocument>) -> Result<&mut OwnedDocument, NativeHostError> {
    owner.as_mut().ok_or_else(|| invalid("no document is open"))
}
fn replacement(
    owner: &Option<OwnedDocument>,
    target: Option<NativeRuntimeTarget>,
) -> Result<(), NativeHostError> {
    match (owner, target) {
        (None, None) => Ok(()),
        (Some(owner), Some(target)) => owner.check(target),
        _ => Err(invalid(
            "replacement must name the current document revision",
        )),
    }
}

fn publish_open(
    owner: &mut Option<OwnedDocument>,
    id: NativeRequestId,
    session: NativeDocumentSession,
    phase: &RequestPhase,
) -> NativeRuntimeOutput {
    // Once the replacement wins, cancellation must report TooLate so the host
    // can still receive and adopt the newly published document.
    if !phase.try_publish() {
        return NativeRuntimeOutput::Cancelled;
    }
    let document = owner.insert(OwnedDocument {
        id,
        owner: DocumentOwner::Viewer(Box::new(session)),
        snapshot_origin: None,
    });
    NativeRuntimeOutput::Info(document.info())
}

fn compact_clipboard_payload(payload: NativeClipboardPayload) -> NativeClipboardPayload {
    // NativeEditor checks the combined UTF-8 length before cut mutates the
    // document. Remove allocator slack so the unread output fits its reservation.
    NativeClipboardPayload {
        plain_text: payload.plain_text.into_boxed_str().into_string(),
        html: payload.html.map(|html| html.into_boxed_str().into_string()),
    }
}

fn search(
    owner: &mut Option<OwnedDocument>,
    target: NativeRuntimeTarget,
    request: NativeSearchRequest,
    offset: usize,
) -> Result<NativeRuntimeOutput, NativeHostError> {
    let doc = document(owner)?;
    doc.check(target)?;
    doc.finish_layout();
    if matches!(
        &doc.owner,
        DocumentOwner::Editor(editor) if editor.composition_id().is_some()
    ) {
        return Err(NativeHostError::Unsupported(
            "finish or cancel composition before searching".into(),
        ));
    }
    Ok(NativeRuntimeOutput::SearchText {
        target,
        result: doc.session().search_text_page(&request, offset)?,
    })
}
fn execute(
    owner: &mut Option<OwnedDocument>,
    id: NativeRequestId,
    command: NativeRuntimeCommand,
    shared: &Shared,
    phase: &RequestPhase,
    reservation: &ByteReservation,
    pdf_progress: Option<&NativePdfProgressObserver>,
) -> Result<NativeRuntimeOutput, NativeHostError> {
    use NativeRuntimeCommand as C;
    use NativeRuntimeOutput as O;
    let keep_opening =
        || !phase.is_cancelled() && shared.lifecycle.load(Ordering::Acquire) == RUNNING;
    match command {
        C::New { replace } => {
            replacement(owner, replace)?;
            let session = NativeDocumentSession::new_blank()?;
            *owner = Some(OwnedDocument {
                id,
                owner: DocumentOwner::Viewer(Box::new(session)),
                snapshot_origin: None,
            });
            Ok(O::Info(document(owner)?.info()))
        }
        C::Open {
            replace,
            bytes,
            password,
            pdf_layout,
        } => {
            replacement(owner, replace)?;
            let opened = match pdf_layout {
                Some(layout) if keep_opening() => Some(NativeDocumentSession::open_pdf_bytes(
                    &bytes,
                    password.as_deref(),
                    layout,
                )?),
                Some(_) => None,
                None => NativeDocumentSession::open_bytes_while(
                    &bytes,
                    password.as_deref(),
                    &keep_opening,
                )?,
            };
            let Some(session) = opened else {
                return Ok(O::Cancelled);
            };
            Ok(publish_open(owner, id, session, phase))
        }
        C::OpenRecovery { replace, bytes } => {
            replacement(owner, replace)?;
            let Some(session) =
                NativeDocumentSession::open_recovery_bytes_while(&bytes, &keep_opening)?
            else {
                return Ok(O::Cancelled);
            };
            Ok(publish_open(owner, id, session, phase))
        }
        C::OpenDocumentSnapshot { replace, snapshot } => {
            replacement(owner, replace)?;
            let session = snapshot.create_session()?;
            *owner = Some(OwnedDocument {
                id,
                owner: DocumentOwner::Viewer(Box::new(session)),
                snapshot_origin: Some(snapshot.origin()),
            });
            Ok(O::Info(document(owner)?.info()))
        }
        C::OpenViewport {
            replace,
            bytes,
            password,
        } => {
            replacement(owner, replace)?;
            let session =
                NativeDocumentSession::open_viewport_bytes(&bytes, password.as_deref(), || {
                    !keep_opening()
                })?;
            let Some(session) = session else {
                return Ok(O::Cancelled);
            };
            Ok(publish_open(owner, id, session, phase))
        }
        C::ExportDocumentSnapshot { target } => {
            let doc = document(owner)?;
            doc.check(target)?;
            doc.finish_layout();
            if matches!(&doc.owner, DocumentOwner::Editor(editor) if editor.composition_id().is_some())
            {
                return Err(invalid(
                    "finish composition before taking a document snapshot",
                ));
            }
            let origin = doc.snapshot_origin.unwrap_or(NativeSnapshotOrigin {
                document_id: doc.id.as_u64(),
                revision: target.revision,
                font_generation: doc.session().font_generation(),
            });
            let selected = match &doc.owner {
                DocumentOwner::Editor(editor) => Some(editor.selection().clone()),
                _ => None,
            };
            let snapshot = Arc::new(NativeDocumentSnapshot::capture(
                doc.session(),
                origin,
                selected,
                doc.snapshot_origin.is_some() && doc.session().revision() != 0,
            )?);
            Ok(O::DocumentSnapshot {
                target,
                font_generation: doc.session().font_generation(),
                snapshot,
            })
        }
        C::CommitDocumentSnapshot {
            target,
            snapshot,
            selection,
        } => {
            let doc = document(owner)?;
            doc.check(target)?;
            if snapshot.origin()
                != (NativeSnapshotOrigin {
                    document_id: doc.id.as_u64(),
                    revision: target.revision,
                    font_generation: doc.session().font_generation(),
                })
            {
                return Err(invalid("the document snapshot belongs to a different document, revision or font environment"));
            }
            if let DocumentOwner::Editor(editor) = &mut doc.owner {
                return editor
                    .commit_document_snapshot(target.revision, &snapshot)
                    .map(O::Edited);
            }
            let previous = owner.take().expect("validated document");
            let DocumentOwner::Viewer(session) = previous.owner else {
                unreachable!("validated viewer")
            };
            let mut editor = match NativeEditor::try_new(*session, selection) {
                Ok(editor) => editor,
                Err(failed) => {
                    let (session, error) = *failed;
                    *owner = Some(OwnedDocument {
                        id: previous.id,
                        owner: DocumentOwner::Viewer(Box::new(session)),
                        snapshot_origin: previous.snapshot_origin,
                    });
                    return Err(error);
                }
            };
            let result = editor.commit_document_snapshot(target.revision, &snapshot);
            let restored = match result {
                Ok(outcome) => {
                    *owner = Some(OwnedDocument {
                        id: previous.id,
                        owner: DocumentOwner::Editor(Box::new(editor)),
                        snapshot_origin: previous.snapshot_origin,
                    });
                    return Ok(O::Edited(outcome));
                }
                Err(error) => error,
            };
            let session = editor
                .into_session()
                .unwrap_or_else(|_| unreachable!("fork commit cannot begin composition"));
            *owner = Some(OwnedDocument {
                id: previous.id,
                owner: DocumentOwner::Viewer(Box::new(session)),
                snapshot_origin: previous.snapshot_origin,
            });
            Err(restored)
        }
        C::Info {} => Ok(O::Info(document(owner)?.info())),
        C::ExecuteCommand { target, command } => {
            let doc = document(owner)?;
            doc.check(target)?;
            // A form control is changed without a caret, so it may be the first edit.
            if let NativeEditCommand::SetFormControl { form, .. } = &command {
                if matches!(&doc.owner, DocumentOwner::Viewer(_)) {
                    doc.finish_layout();
                    let selection = form_edit_selection(doc.session(), form)?;
                    begin_edit(owner, selection)?;
                }
            }
            let (result, moved) = document(owner)?
                .editor()?
                .execute_command_with_picture(target.revision, command)?;
            Ok(match moved {
                Some(address) => O::PictureMoved { result, address },
                None => O::CommandExecuted(result),
            })
        }
        C::InsertPicture { target, bytes } => {
            let doc = document(owner)?;
            doc.check(target)?;
            doc.editor()?
                .insert_picture(target.revision, &bytes)
                .map(O::Edited)
        }
        C::InsertPictureAt {
            target,
            bytes,
            options,
        } => {
            let doc = document(owner)?;
            doc.check(target)?;
            doc.editor()?
                .insert_picture_at(target.revision, &bytes, options)
                .map(O::Edited)
        }
        C::ShapeObject { target, address } => {
            let doc = document(owner)?;
            doc.check(target)?;
            Ok(O::ShapeObject {
                target,
                shape: doc.session().shape_object(target.revision, &address)?,
            })
        }
        C::ExportPictureOriginal {
            target,
            address,
            max_output_bytes,
        } => {
            let doc = document(owner)?;
            doc.check(target)?;
            let original = doc.session().picture_original(
                target.revision,
                &address,
                max_output_bytes.unwrap_or(MAX_DOCUMENT_BYTES),
                |bytes| reservation.grow_to(bytes),
            )?;
            Ok(O::PictureOriginal { target, original })
        }
        C::PictureObjectAt {
            target,
            page,
            x,
            y,
            include_shapes,
            include_equations,
        } => {
            let doc = document(owner)?;
            doc.check(target)?;
            let session = doc.session();
            use crate::native_host::picture_object::DrawingObjectHit;
            let (picture, shape, equation) = if include_shapes || include_equations {
                match session.drawing_object_at(
                    target.revision,
                    page,
                    x,
                    y,
                    include_shapes,
                    include_equations,
                )? {
                    Some(DrawingObjectHit::Picture(picture)) => {
                        (Some(picture.into_object()), None, None)
                    }
                    Some(DrawingObjectHit::Shape(shape)) => (None, Some(shape), None),
                    Some(DrawingObjectHit::Equation(mut equation)) => {
                        if equation.editable && matches!(&doc.owner, DocumentOwner::Viewer(_)) {
                            equation.editable = session
                                .page_setup(target.revision, None, Some(equation.address.section))?
                                .start_position
                                .is_some();
                        }
                        (None, None, Some(equation))
                    }
                    None => (None, None, None),
                }
            } else {
                (
                    session.picture_object_at(target.revision, page, x, y)?,
                    None,
                    None,
                )
            };
            Ok(O::PictureObject {
                target,
                font_generation: session.font_generation(),
                page,
                picture,
                shape,
                equation,
            })
        }
        C::PictureObject {
            target,
            page,
            address,
        } => {
            let doc = document(owner)?;
            doc.check(target)?;
            let session = doc.session();
            Ok(O::PictureObject {
                target,
                font_generation: session.font_generation(),
                page,
                picture: session.picture_object(target.revision, page, address)?,
                shape: None,
                equation: None,
            })
        }
        C::SelectionFormatting {
            target,
            font_generation,
            selection,
        } => {
            let doc = document(owner)?;
            doc.check(target)?;
            let formatting =
                doc.editor()?
                    .selection_formatting(target.revision, font_generation, &selection)?;
            Ok(O::SelectionFormatting {
                target,
                font_generation,
                selection,
                formatting,
            })
        }
        C::DocumentHistory {
            target,
            section,
            start,
        } => {
            let doc = document(owner)?;
            doc.check(target)?;
            Ok(O::DocumentHistory {
                target,
                history: doc
                    .session()
                    .document_history(target.revision, section, start)?,
            })
        }
        C::AgentInspect { target, query } => {
            let doc = document(owner)?;
            doc.check(target)?;
            doc.finish_layout();
            let report = doc.session().agent_inspect(target.revision, query)?;
            Ok(O::AgentInspection { target, report })
        }
        C::ParagraphStyles { target, selection } => {
            let doc = document(owner)?;
            doc.check(target)?;
            let paragraph_styles = doc
                .editor()?
                .paragraph_styles(target.revision, &selection)?;
            Ok(O::ParagraphStyles {
                target,
                selection,
                paragraph_styles,
            })
        }
        C::DocumentQuery { target, query } => {
            let doc = document(owner)?;
            doc.check(target)?;
            doc.finish_layout();
            let data = doc.session().document_query(target.revision, query)?;
            Ok(O::DocumentQuery { target, data })
        }
        C::HeaderFooter {
            target,
            page,
            is_header,
        } => {
            let doc = document(owner)?;
            doc.check(target)?;
            let header_footer = doc
                .session()
                .header_footer(target.revision, page, is_header)?;
            Ok(O::HeaderFooter {
                target,
                header_footer,
            })
        }
        C::Watermark { target, page } => {
            let doc = document(owner)?;
            doc.check(target)?;
            let watermark = doc.session().watermark(target.revision, page)?;
            Ok(O::Watermark { target, watermark })
        }
        C::PageBorderFill { target, page } => {
            let doc = document(owner)?;
            doc.check(target)?;
            let border_fill = doc.session().page_border_fill(target.revision, page)?;
            Ok(O::PageBorderFill {
                target,
                border_fill,
            })
        }
        C::PageSetup {
            target,
            page,
            section,
        } => {
            let doc = document(owner)?;
            doc.check(target)?;
            let page_setup = doc.session().page_setup(target.revision, page, section)?;
            Ok(O::PageSetup { target, page_setup })
        }
        C::TableResizeEdge {
            target,
            font_generation,
            page,
            point,
            tolerance,
        } => {
            let doc = document(owner)?;
            doc.check(target)?;
            let edge = doc.session().table_resize_edge(
                target.revision,
                font_generation,
                page,
                point,
                tolerance,
            )?;
            Ok(O::TableResizeEdge {
                target,
                font_generation,
                page,
                edge,
            })
        }
        C::TableObject {
            target,
            position,
            page,
        } => {
            let doc = document(owner)?;
            doc.check(target)?;
            let session = doc.session();
            Ok(O::TableObject {
                target,
                font_generation: session.font_generation(),
                page,
                table: session.table_object(target.revision, &position, page)?,
            })
        }
        C::TextShape {
            target,
            selection,
            cell_block,
            cells,
        } => {
            let doc = document(owner)?;
            doc.check(target)?;
            let (values, editable) = doc.editor()?.text_shape_for_cells(
                target.revision,
                &selection,
                cell_block,
                &cells,
            )?;
            Ok(O::TextShape {
                target,
                values,
                editable,
            })
        }
        C::TableCellAppearance {
            target,
            selection,
            all,
            cells,
        } => {
            let doc = document(owner)?;
            doc.check(target)?;
            Ok(O::TableCellAppearance {
                target,
                appearance: doc.session().table_cell_appearance_for_cells(
                    target.revision,
                    &selection,
                    all,
                    &cells,
                )?,
            })
        }
        C::TableCellSelection {
            target,
            font_generation,
            page,
            anchor,
            focus,
            point,
            grid_range,
            summary_only,
            outer_border_tolerance,
            movement,
            extend,
            all,
            cells,
        } => {
            let doc = document(owner)?;
            doc.check(target)?;
            let selection = doc.session().table_cell_selection(
                target.revision,
                crate::native_host::table_cell_selection::NativeTableCellQuery {
                    font_generation,
                    page,
                    anchor,
                    focus,
                    point,
                    grid_range,
                    summary_only,
                    outer_border_tolerance,
                    movement,
                    extend,
                    all,
                    cells,
                },
            )?;
            Ok(O::TableCellSelection {
                target,
                font_generation,
                page,
                selection,
            })
        }
        C::SystemFontFamilies { target } => {
            let doc = document(owner)?;
            doc.check(target)?;
            let families = doc.session().system_font_families(target.revision)?;
            Ok(O::SystemFontFamilies { target, families })
        }
        C::ImeContext { target } => {
            let doc = document(owner)?;
            doc.check(target)?;
            doc.editor()?
                .ime_context(target.revision)
                .map(O::ImeContext)
        }
        C::ImeEditContext { target } => {
            let doc = document(owner)?;
            doc.check(target)?;
            doc.editor()?
                .ime_edit_context(target.revision)
                .map(|context| O::ImeEditContext(Box::new(context)))
        }
        C::ApplyImeEdit {
            target,
            expected,
            edit,
        } => {
            let doc = document(owner)?;
            doc.check(target)?;
            doc.editor()?
                .apply_ime_edit(target.revision, &expected, edit)
                .map(O::Edited)
        }
        C::CopyFragment { target, source } => {
            let doc = document(owner)?;
            doc.check(target)?;
            if let DocumentOwner::Editor(editor) = &doc.owner {
                editor.check_edit_ready(target.revision)?;
            }
            let (payload, bytes) = doc.session().copy_fragment(target.revision, &source)?;
            Ok(O::ClipboardFragment {
                target,
                payload: compact_clipboard_payload(payload),
                bytes: bytes.into_boxed_slice(),
            })
        }
        C::RemoveFragment { target, source } => {
            let doc = document(owner)?;
            doc.check(target)?;
            doc.editor()?
                .remove_fragment(target.revision, source)
                .map(O::Edited)
        }
        C::PasteFragment { target, bytes } => {
            let doc = document(owner)?;
            doc.check(target)?;
            doc.editor()?
                .paste_fragment(target.revision, &bytes)
                .map(O::Edited)
        }
        C::CopySelection { target } => {
            let doc = document(owner)?;
            doc.check(target)?;
            let payload = doc.editor()?.copy_selection(target.revision)?;
            Ok(O::Clipboard {
                payload: compact_clipboard_payload(payload),
                outcome: None,
            })
        }
        C::CutSelection { target } => {
            let doc = document(owner)?;
            doc.check(target)?;
            let (payload, outcome) = doc.editor()?.cut_selection(target.revision)?;
            Ok(O::Clipboard {
                payload: compact_clipboard_payload(payload),
                outcome: Some(outcome),
            })
        }
        C::PasteText { target, text } => {
            let doc = document(owner)?;
            doc.check(target)?;
            doc.editor()?
                .paste_text(target.revision, &text)
                .map(O::Edited)
        }
        C::PasteTextRange {
            target,
            selection,
            text,
        } => {
            let doc = document(owner)?;
            doc.check(target)?;
            doc.editor()?
                .paste_text_range(target.revision, &selection, &text)
                .map(O::Edited)
        }
        C::PasteHtml { target, html } => {
            let doc = document(owner)?;
            doc.check(target)?;
            doc.editor()?
                .paste_html(target.revision, &html)
                .map(O::Edited)
        }
        C::PasteHtmlObjects { target, html } => {
            let doc = document(owner)?;
            doc.check(target)?;
            doc.editor()?
                .paste_html_objects(target.revision, &html)
                .map(O::Edited)
        }
        C::PageSize { target, page } => {
            let doc = document(owner)?;
            doc.check(target)?;
            doc.session()
                .page_size(page)
                .map(|size| O::PageSize { target, page, size })
        }
        C::PageDimensions { target, page_count } => {
            let doc = document(owner)?;
            doc.check(target)?;
            doc.finish_layout();
            let pages = doc.session().page_dimensions(page_count)?;
            Ok(O::PageDimensions { target, pages })
        }
        C::PageSizes {
            target,
            first_page,
            page_count,
        } => {
            let doc = document(owner)?;
            doc.check(target)?;
            Ok(O::PageSizes {
                target,
                first_page,
                sizes: doc.session().page_sizes(first_page, page_count)?,
            })
        }
        C::CaretRect {
            target,
            position,
            page,
        } => {
            let doc = document(owner)?;
            doc.check(target)?;
            doc.finish_layout();
            Ok(O::CaretRect {
                target,
                caret: Some(
                    doc.session()
                        .document()
                        .native_caret_rect_on(&position, page)?,
                ),
            })
        }
        C::HitTest {
            target,
            page,
            x,
            y,
            header_footer,
            within,
        } => {
            let doc = document(owner)?;
            doc.check(target)?;
            let core = doc.session().document();
            let story = match within {
                Some(position) => core.native_story_hit_test(&position, page, x, y)?,
                None if header_footer => core.native_header_footer_hit_test(page, x, y)?,
                None => None,
            };
            let hit = match story {
                Some(hit) => hit,
                None => core.native_hit_test(page, x, y)?,
            };
            Ok(O::HitTest { target, hit })
        }
        C::SelectionRects {
            target,
            selection,
            page,
        } => {
            let doc = document(owner)?;
            doc.check(target)?;
            doc.finish_layout();
            Ok(O::SelectionRects {
                target,
                rects: doc
                    .session()
                    .document()
                    .native_selection_rects_on(&selection, page)?,
            })
        }
        C::CloseDocument { target } => {
            document(owner)?.check(target)?;
            *owner = None;
            Ok(O::DocumentClosed)
        }
        C::ReplaceAllMatches {
            target,
            request,
            text,
        } => {
            let doc = document(owner)?;
            doc.check(target)?;
            let result = doc
                .editor()?
                .replace_all_matches(target.revision, &request, &text)?;
            Ok(O::ReplaceAllMatches { target, result })
        }
        C::SearchText { target, request } => search(owner, target, request, 0),
        C::SearchTextPage {
            target,
            request,
            offset,
        } => search(owner, target, request, offset),
        C::Accessibility { target, request } => {
            let doc = document(owner)?;
            doc.check(target)?;
            doc.finish_layout();
            let selection = match &doc.owner {
                DocumentOwner::Editor(editor) => Some(editor.selection()),
                DocumentOwner::Viewer(_) => None,
            };
            Ok(O::Accessibility {
                target,
                snapshot: doc.session().accessibility_snapshot(&request, selection)?,
            })
        }
        C::ExportRenderSnapshot {
            target,
            font_generation,
            page,
            profile,
            mut limits,
        } => {
            let doc = document(owner)?;
            doc.check(target)?;
            if doc.session().font_generation() != font_generation {
                return Err(invalid("stale font generation"));
            }
            // Presentation snapshots can outlive the worker queue. Their
            // immutable stamp has no provisional layout generation.
            doc.finish_layout();
            limits.max_payload_bytes = limits.max_payload_bytes.min(shared.budget.max_bytes);
            let snapshot = doc
                .session()
                .render_snapshot_with_limits(page, profile, limits)?;
            Ok(O::RenderSnapshot {
                document_id: doc.id,
                snapshot: Arc::new(snapshot),
            })
        }
        C::ExportDocumentMarkup {
            target,
            format,
            max_output_bytes,
        } => {
            let doc = document(owner)?;
            doc.check(target)?;
            doc.finish_layout();
            if matches!(&doc.owner, DocumentOwner::Editor(editor) if editor.composition_id().is_some())
            {
                return Err(NativeHostError::Unsupported(
                    "complete the active composition before exporting document markup".into(),
                ));
            }
            let is_active =
                || !phase.is_cancelled() && shared.lifecycle.load(Ordering::Acquire) == RUNNING;
            let document = doc.session().document();
            let bytes = match format {
                NativeMarkupFormat::Docx => document
                    .export_docx(max_output_bytes, || !is_active())?
                    .map(Vec::into_boxed_slice),
                NativeMarkupFormat::Html | NativeMarkupFormat::WordHtml => document
                    .export_document_markup(
                        format == NativeMarkupFormat::WordHtml,
                        max_output_bytes,
                        is_active,
                    )?,
            };
            Ok(match bytes {
                Some(bytes) => O::ExportedDocumentMarkup {
                    target,
                    format,
                    bytes,
                },
                None => O::Cancelled,
            })
        }
        C::ExportPdf {
            target,
            font_generation,
            max_output_bytes,
            ..
        }
        | C::ExportDocumentPdf {
            target,
            font_generation,
            max_output_bytes,
        } => {
            let doc = document(owner)?;
            doc.check(target)?;
            if doc.session().font_generation() != font_generation {
                return Err(invalid("stale font generation"));
            }
            #[cfg(feature = "native-skia")]
            {
                doc.finish_layout();
                if matches!(&doc.owner, DocumentOwner::Editor(editor) if editor.composition_id().is_some())
                {
                    return Err(NativeHostError::Unsupported(
                        "complete the active composition before exporting PDF".into(),
                    ));
                }
                let session = doc.session();
                let (first_page, page_count, tagged) = if let C::ExportPdf {
                    first_page,
                    page_count,
                    tagged,
                    ..
                } = command
                {
                    (first_page, page_count, tagged)
                } else {
                    (0, session.document().page_count(), false)
                };
                let bytes = session.export_pdf(
                    first_page,
                    page_count,
                    tagged,
                    max_output_bytes,
                    || !phase.is_cancelled() && shared.lifecycle.load(Ordering::Acquire) == RUNNING,
                    |completed, total| {
                        if let Some(progress) = pdf_progress {
                            progress.report(completed, total);
                        }
                    },
                )?;
                Ok(match bytes {
                    Some(bytes) => O::ExportedPdf {
                        target,
                        font_generation,
                        first_page,
                        page_count,
                        bytes,
                    },
                    None => O::Cancelled,
                })
            }
            #[cfg(not(feature = "native-skia"))]
            {
                let _ = (command, max_output_bytes, pdf_progress);
                Err(NativeHostError::FeatureDisabled)
            }
        }
        C::CachedTiledPreview {
            target,
            font_generation,
            layout_generation,
            page,
            region,
            scale,
        } => {
            let doc = document(owner)?;
            doc.check(target)?;
            let session = doc.session();
            if session.font_generation() != font_generation
                || session.layout_generation() != layout_generation
            {
                return Err(invalid("stale preview generation"));
            }
            #[cfg(feature = "native-skia")]
            {
                let preview = session.cached_tiled_preview_cancellable(
                    page,
                    region.into(),
                    scale,
                    |bytes| reservation.grow_to(bytes),
                    || {
                        !phase.is_cancelled()
                            && shared.lifecycle.load(Ordering::Acquire) == RUNNING
                            && !shared.superseded(id)
                    },
                )?;
                Ok(O::CachedTiledPreview {
                    document_id: doc.id,
                    layout_generation,
                    page,
                    requested_scale: scale,
                    preview,
                })
            }
            #[cfg(not(feature = "native-skia"))]
            {
                let _ = (page, region, scale);
                Err(NativeHostError::FeatureDisabled)
            }
        }
        C::RenderRegion {
            target,
            font_generation,
            page,
            region,
            scale,
        }
        | C::RenderPatch {
            target,
            font_generation,
            page,
            region,
            scale,
        }
        | C::RenderTiledRegion {
            target,
            font_generation,
            page,
            region,
            scale,
            ..
        } => {
            let doc = document(owner)?;
            doc.check(target)?;
            let session = doc.session();
            if session.font_generation() != font_generation {
                return Err(invalid("stale font generation"));
            }
            let region = region.into();
            #[cfg(feature = "native-skia")]
            let frame = {
                let should_continue = || {
                    !phase.is_cancelled()
                        && shared.lifecycle.load(Ordering::Acquire) == RUNNING
                        && !shared.superseded(id)
                };
                match command {
                    C::RenderRegion { .. } => {
                        session.render_region_cancellable(page, region, scale, should_continue)
                    }
                    C::RenderPatch { .. } => {
                        session.render_patch_cancellable(page, region, scale, should_continue)
                    }
                    C::RenderTiledRegion {
                        sampling_border, ..
                    } => session.render_display_tile_cancellable(
                        page,
                        region,
                        scale,
                        sampling_border,
                        should_continue,
                    ),
                    _ => unreachable!("render command"),
                }
            }?;
            // Preserve the synchronous entry points' validation order when
            // Skia is unavailable, including the tiled feature-disabled error.
            #[cfg(not(feature = "native-skia"))]
            let frame = match command {
                C::RenderRegion { .. } => session.render_region(page, region, scale),
                C::RenderPatch { .. } => session.render_patch(page, region, scale),
                _ => Err(NativeHostError::FeatureDisabled),
            }
            .map(Some)?;
            match frame {
                Some(frame) => Ok(O::Frame {
                    document_id: doc.id,
                    layout_generation: session.layout_generation(),
                    frame,
                }),
                None if phase.is_cancelled() => Ok(O::Cancelled),
                None => Ok(O::Skipped(NativeRuntimeSkipReason::SupersededRender)),
            }
        }
        C::ClearCaches { target } => {
            let doc = document(owner)?;
            doc.check(target)?;
            doc.session().clear_caches();
            Ok(O::CachesCleared { target })
        }
        C::SetRasterCacheLimit { target, max_bytes } => {
            let doc = document(owner)?;
            doc.check(target)?;
            #[cfg(feature = "native-skia")]
            {
                doc.session().set_region_cache_limit(max_bytes)?;
                Ok(O::RasterCacheLimit { target, max_bytes })
            }
            #[cfg(not(feature = "native-skia"))]
            {
                let _ = max_bytes;
                Err(NativeHostError::FeatureDisabled)
            }
        }
        C::RasterCacheStats { target } => {
            let doc = document(owner)?;
            doc.check(target)?;
            #[cfg(feature = "native-skia")]
            {
                Ok(O::RasterCacheStats {
                    target,
                    stats: doc.session().region_cache_stats(),
                })
            }
            #[cfg(not(feature = "native-skia"))]
            {
                Err(NativeHostError::FeatureDisabled)
            }
        }
        C::SetEditorViewMarks {
            target,
            paragraph_marks,
            control_codes,
            transparent_borders,
        } => {
            let doc = document(owner)?;
            doc.check(target)?;
            let session = match &mut doc.owner {
                DocumentOwner::Viewer(session) => session.as_mut(),
                DocumentOwner::Editor(editor) => editor.session_mut(),
            };
            session.set_editor_view_marks(paragraph_marks, control_codes, transparent_borders);
            Ok(O::Info(doc.info()))
        }
        C::BeginEdit { target, selection } => {
            document(owner)?.check(target)?;
            begin_edit(owner, selection)?;
            Ok(O::Info(document(owner)?.info()))
        }
        C::SetSelection { target, selection } => {
            let doc = document(owner)?;
            doc.check(target)?;
            doc.editor()?
                .set_selection(target.revision, selection)
                .map(O::Edited)
        }
        C::ReplaceRange {
            target,
            selection,
            text,
        } => {
            let doc = document(owner)?;
            doc.check(target)?;
            Ok(O::Edited(doc.editor()?.replace_range(
                target.revision,
                &selection,
                &text,
            )?))
        }
        C::Replace { target, text } => {
            let doc = document(owner)?;
            doc.check(target)?;
            doc.editor()?
                .replace_selection(target.revision, &text)
                .map(O::Edited)
        }
        C::BeginComposition { target } => {
            let doc = document(owner)?;
            doc.check(target)?;
            doc.editor()?
                .begin_composition(target.revision)
                .map(O::Edited)
        }
        C::BeginOverwriteComposition { target } => {
            let doc = document(owner)?;
            doc.check(target)?;
            doc.editor()?
                .begin_overwrite_composition(target.revision)
                .map(O::Edited)
        }
        C::UpdateComposition {
            target,
            composition_id,
            text,
        } => {
            let doc = document(owner)?;
            doc.check(target)?;
            doc.editor()?
                .update_composition(target.revision, composition_id, &text)
                .map(O::Edited)
        }
        C::CommitComposition {
            target,
            composition_id,
        } => {
            let doc = document(owner)?;
            doc.check(target)?;
            doc.editor()?
                .commit_composition(target.revision, composition_id)
                .map(O::Edited)
        }
        C::CancelComposition {
            target,
            composition_id,
        } => {
            let doc = document(owner)?;
            doc.check(target)?;
            doc.editor()?
                .cancel_composition(target.revision, composition_id)
                .map(O::Edited)
        }
        C::Undo { target } => {
            let doc = document(owner)?;
            doc.check(target)?;
            doc.editor()?.undo(target.revision).map(O::Edited)
        }
        C::Redo { target } => {
            let doc = document(owner)?;
            doc.check(target)?;
            doc.editor()?.redo(target.revision).map(O::Edited)
        }
        C::ExportPdfBackground { .. } | C::PrepareSaveBackground { .. } => {
            Err(invalid("missing background export state"))
        }
        C::ExportRecoverySnapshot { target, format } => {
            let doc = document(owner)?;
            doc.check(target)?;
            if matches!(&doc.owner, DocumentOwner::Editor(editor) if editor.composition_id().is_some())
            {
                return Err(invalid(
                    "finish composition before creating a recovery snapshot",
                ));
            }
            doc.finish_layout();
            if phase.is_cancelled() || shared.lifecycle.load(Ordering::Acquire) != RUNNING {
                return Ok(O::Cancelled);
            }
            // Use the stored document state. Even a prepare followed by cancel
            // would replace a pending user-save checkpoint.
            let serialized = doc
                .session()
                .export_recovery_snapshot(target.revision, format)?;
            if serialized.bytes().len() > MAX_DOCUMENT_BYTES {
                return Err(NativeHostError::LimitExceeded(
                    "runtime recovery snapshot exceeds its reserved byte limit".into(),
                ));
            }
            let (bytes, content_loss) = serialized.into_parts();
            Ok(O::RecoverySnapshot {
                target,
                format,
                bytes: bytes.into_boxed_slice(),
                content_loss,
            })
        }
        C::PrepareSave { target, format } => {
            let doc = document(owner)?;
            doc.check(target)?;
            doc.finish_layout();
            let prepared = match &mut doc.owner {
                DocumentOwner::Viewer(session) => {
                    session.prepare_save_bounded(format, MAX_DOCUMENT_BYTES)
                }
                DocumentOwner::Editor(editor) => {
                    editor.prepare_save_bounded(format, MAX_DOCUMENT_BYTES)
                }
            }?;
            Ok(O::PreparedSave {
                document_id: doc.id,
                prepared: NativeRuntimePreparedSave::from_prepared(prepared),
            })
        }
        C::AcknowledgeSave { document_id, token } => {
            let doc = document(owner)?;
            doc.check_id(document_id)?;
            let status = match &mut doc.owner {
                DocumentOwner::Viewer(session) => session.acknowledge_save(token),
                DocumentOwner::Editor(editor) => editor.acknowledge_save(token),
            }?;
            Ok(O::SaveStatus {
                document_id,
                status,
            })
        }
        C::CancelSave { document_id, token } => {
            let doc = document(owner)?;
            doc.check_id(document_id)?;
            doc.cancel_save(token).map(|status| O::SaveStatus {
                document_id,
                status,
            })
        }
    }
}

/// Snapshot nodes contain variable text, keys and nested structural addresses;
/// counting only the outer node vector would leave queued completions uncharged.
fn accessibility_retained_bytes(snapshot: &NativeAccessibilitySnapshot) -> usize {
    let position_bytes = |position: &NativeTextPosition| {
        position
            .cell_path
            .capacity()
            .saturating_mul(std::mem::size_of::<
                crate::document_core::native_interaction::NativeCellPathEntry,
            >())
    };
    let mut bytes = std::mem::size_of::<NativeAccessibilitySnapshot>()
        .saturating_add(
            snapshot
                .nodes
                .capacity()
                .saturating_mul(std::mem::size_of::<
                    crate::native_host::accessibility::NativeAccessibilityNode,
                >()),
        )
        .saturating_add(
            snapshot
                .limitations
                .capacity()
                .saturating_mul(std::mem::size_of::<
                    crate::native_host::accessibility::NativeAccessibilityLimitation,
                >()),
        );
    for node in &snapshot.nodes {
        bytes = bytes
            .saturating_add(node.key.capacity())
            .saturating_add(node.text.capacity())
            .saturating_add(position_bytes(&node.start))
            .saturating_add(position_bytes(&node.end))
            .saturating_add(
                node.page_bounds
                    .capacity()
                    .saturating_mul(std::mem::size_of::<
                        crate::document_core::native_interaction::NativeInteractionBounds,
                    >()),
            )
            .saturating_add(node.page_fragment.as_ref().map_or(0, |fragment| {
                fragment
                    .inline_offsets
                    .capacity()
                    .saturating_mul(std::mem::size_of::<u32>())
            }));
    }
    if let Some(selection) = &snapshot.selection {
        bytes = bytes
            .saturating_add(position_bytes(&selection.anchor))
            .saturating_add(position_bytes(&selection.focus));
    }
    if let Some(geometry) = &snapshot.selection_geometry {
        bytes = bytes.saturating_add(
            geometry
                .rectangles
                .capacity()
                .saturating_mul(std::mem::size_of::<NativeSelectionRect>()),
        );
    }
    bytes
}

fn discard_prepared(
    owner: &mut Option<OwnedDocument>,
    result: &Result<NativeRuntimeOutput, NativeRuntimeFailure>,
) {
    if let Ok(NativeRuntimeOutput::PreparedSave {
        document_id,
        prepared,
    }) = result
    {
        if let Some(doc) = owner.as_mut().filter(|doc| doc.id == *document_id) {
            let _ = doc.cancel_save(prepared.token);
        }
    }
}

// The owner is also the idle scheduler. Check the FIFO before every batch;
// never reserve a request or publish a completion for background progress.
fn next_request(
    requests: &Receiver<WorkerEvent>,
    owner: &mut Option<OwnedDocument>,
    shared: &Shared,
    mut yield_to_viewport: bool,
) -> Option<WorkerEvent> {
    while shared.lifecycle.load(Ordering::Acquire) == RUNNING {
        let Some(doc) = owner.as_mut().filter(|doc| doc.session().layout_pending()) else {
            return requests.recv().ok();
        };
        // Let the host hand off its first visible request after opening or
        // querying dimensions. This wait ends immediately on input or close.
        if yield_to_viewport {
            yield_to_viewport = false;
            match requests.recv_timeout(Duration::from_millis(2)) {
                Ok(request) => return Some(request),
                Err(RecvTimeoutError::Disconnected) => return None,
                Err(RecvTimeoutError::Timeout) => (),
            }
        } else {
            match requests.try_recv() {
                Ok(request) => return Some(request),
                Err(TryRecvError::Disconnected) => return None,
                Err(TryRecvError::Empty) => (),
            }
        }
        let DocumentOwner::Viewer(session) = &mut doc.owner else {
            return requests.recv().ok();
        };
        session.step_layout();
        shared.set_current(Some(doc.stamp()));
    }
    None
}

// Return false only for an impossible full completion queue. Disconnect/close
// is normal; neither path blocks or leaks an undisclosed save checkpoint.
pub(super) fn worker_loop<'scope, 'env: 'scope>(
    requests: Receiver<WorkerEvent>,
    results: SyncSender<NativeRuntimeTimedCompletion>,
    shared: &'env Shared,
    scope: &'scope thread::Scope<'scope, 'env>,
) -> bool {
    let mut pending = None;
    let mut owner = None; // All !Send document/renderer state is born here.
    let mut yield_to_viewport = false;
    while let Some(event) = next_request(&requests, &mut owner, shared, yield_to_viewport) {
        if shared.lifecycle.load(Ordering::Acquire) != RUNNING {
            break;
        }
        let (request, finished) = match event {
            WorkerEvent::Command(request) => (*request, None),
            WorkerEvent::Finished(output) => {
                let Some(request) = pending.take() else {
                    return false;
                };
                (request, Some(output))
            }
        };
        let render = request.command.is_render();
        yield_to_viewport = matches!(
            &request.command,
            NativeRuntimeCommand::OpenViewport { .. }
                | NativeRuntimeCommand::PageSize { .. }
                | NativeRuntimeCommand::PageSizes { .. }
        );
        let grows_output_reservation = matches!(
            &request.command,
            NativeRuntimeCommand::ExportRenderSnapshot { .. }
                | NativeRuntimeCommand::DocumentHistory { .. }
                | NativeRuntimeCommand::AgentInspect { .. }
                | NativeRuntimeCommand::ParagraphStyles { .. }
                | NativeRuntimeCommand::TextShape { .. }
                | NativeRuntimeCommand::PageBorderFill { .. }
                | NativeRuntimeCommand::HeaderFooter { .. }
                | NativeRuntimeCommand::Watermark { .. }
                | NativeRuntimeCommand::TableCellAppearance { .. }
                | NativeRuntimeCommand::ShapeObject { .. }
                | NativeRuntimeCommand::PictureObject { .. }
                | NativeRuntimeCommand::PictureObjectAt { .. }
        );
        let mut open_timings = None;
        let mut result = if let Some(output) = finished {
            background::publish(&mut owner, &request, output).map_err(NativeRuntimeFailure::from)
        } else if !request.phase.try_claim() {
            Ok(NativeRuntimeOutput::Cancelled)
        } else if let Some(progress) = &request.progress {
            let started = background::start(scope, shared, &mut owner, &request, progress.clone());
            if let Err(error) = started {
                Err(error.into())
            } else {
                shared.set_current(owner.as_ref().map(OwnedDocument::stamp));
                pending = Some(request);
                continue;
            }
        } else if render && shared.superseded(request.id) {
            Ok(NativeRuntimeOutput::Skipped(
                NativeRuntimeSkipReason::SupersededRender,
            ))
        } else {
            let timed = matches!(
                request.command,
                NativeRuntimeCommand::Open { .. } | NativeRuntimeCommand::OpenViewport { .. }
            );
            let execute_request = || {
                execute(
                    &mut owner,
                    request.id,
                    request.command,
                    shared,
                    &request.phase,
                    &request.reservation,
                    request.pdf_progress.as_ref(),
                )
            };
            if timed {
                NativeOpenTimings::capture(execute_request).map(|(output, timings)| {
                    open_timings = Some(Box::new(timings));
                    output
                })
            } else {
                execute_request()
            }
            .map_err(NativeRuntimeFailure::from)
        };
        shared.set_current(owner.as_ref().map(OwnedDocument::stamp));
        let retained = match &result {
            Ok(NativeRuntimeOutput::ImeEditContext(context)) => context
                .context
                .text
                .capacity()
                .saturating_add(context.context.selected_text.capacity()),
            Ok(NativeRuntimeOutput::ShapeObject { shape, .. }) => shape.retained_bytes(),
            Ok(NativeRuntimeOutput::PictureObject {
                picture, equation, ..
            }) => picture
                .as_ref()
                .map_or(0, |picture| picture.retained_bytes())
                .saturating_add(
                    equation
                        .as_ref()
                        .map_or(0, |equation| equation.retained_bytes()),
                ),
            Ok(NativeRuntimeOutput::ClipboardFragment { bytes, payload, .. }) => bytes
                .len()
                .saturating_add(payload.plain_text.capacity())
                .saturating_add(payload.html.as_ref().map_or(0, String::capacity)),
            Ok(
                NativeRuntimeOutput::Frame { frame, .. }
                | NativeRuntimeOutput::CachedTiledPreview {
                    preview: Some((_, frame)),
                    ..
                },
            ) => frame.pixels.bytes.capacity(),
            Ok(NativeRuntimeOutput::PageSizes { sizes, .. }) => {
                std::mem::size_of_val(sizes.as_ref())
            }
            Ok(NativeRuntimeOutput::PictureOriginal { original, .. }) => original.bytes.len(),
            Ok(
                NativeRuntimeOutput::ExportedPdf { bytes, .. }
                | NativeRuntimeOutput::ExportedDocumentMarkup { bytes, .. }
                | NativeRuntimeOutput::RecoverySnapshot { bytes, .. },
            ) => bytes.len(),
            Ok(NativeRuntimeOutput::PreparedSave { prepared, .. }) => prepared.bytes.len(),
            Ok(NativeRuntimeOutput::DocumentSnapshot { snapshot, .. }) => snapshot.retained_bytes(),
            Ok(NativeRuntimeOutput::SelectionRects { rects, .. }) => rects
                .capacity()
                .checked_mul(std::mem::size_of::<NativeSelectionRect>())
                .unwrap_or(usize::MAX),
            Ok(NativeRuntimeOutput::Accessibility { snapshot, .. }) => {
                accessibility_retained_bytes(snapshot)
            }
            Ok(NativeRuntimeOutput::AgentInspection { report, .. }) => report.capacity(),
            Ok(NativeRuntimeOutput::DocumentHistory { history, .. }) => history.retained_bytes(),
            Ok(NativeRuntimeOutput::SearchText { result, .. }) => result.retained_bytes(),
            Ok(NativeRuntimeOutput::TextShape { values, .. }) => values.retained_bytes(),
            Ok(NativeRuntimeOutput::PageBorderFill { border_fill, .. }) => {
                border_fill.retained_bytes()
            }
            Ok(NativeRuntimeOutput::TableCellAppearance { appearance, .. }) => {
                appearance.retained_bytes()
            }
            Ok(NativeRuntimeOutput::TableCellSelection { selection, .. }) => {
                selection.as_ref().map_or(0, |s| {
                    s.bounds
                        .capacity()
                        .saturating_mul(std::mem::size_of::<
                            crate::document_core::native_interaction::NativeInteractionBounds,
                        >())
                        .saturating_add(
                            s.cell_indices
                                .capacity()
                                .saturating_mul(std::mem::size_of::<u32>()),
                        )
                        .saturating_add(
                            (s.anchor.cell_path.capacity() + s.focus.cell_path.capacity())
                                .saturating_mul(std::mem::size_of::<
                                    crate::document_core::native_interaction::NativeCellPathEntry,
                                >()),
                        )
                })
            }
            Ok(NativeRuntimeOutput::HeaderFooter { header_footer, .. }) => {
                header_footer.retained_bytes()
            }
            Ok(NativeRuntimeOutput::Watermark { watermark, .. }) => watermark.retained_bytes(),
            Ok(NativeRuntimeOutput::ParagraphStyles {
                paragraph_styles, ..
            }) => paragraph_styles.retained_bytes(),
            Ok(NativeRuntimeOutput::RenderSnapshot { snapshot, .. }) => {
                snapshot.usage().estimated_bytes
            }
            _ => 0,
        };
        let covered = if grows_output_reservation {
            request.reservation.grow_to(retained)
        } else {
            request.reservation.covers(retained)
        };
        if !covered {
            discard_prepared(&mut owner, &result);
            result = Err(NativeHostError::LimitExceeded(
                "runtime output exceeds its reserved byte limit".into(),
            )
            .into());
        } else if render
            && shared.superseded(request.id)
            && !matches!(&result, Ok(NativeRuntimeOutput::Cancelled))
        {
            result = Ok(NativeRuntimeOutput::Skipped(
                NativeRuntimeSkipReason::SupersededRender,
            ));
        }
        // Opens exclude cancellation at publication. Renders and recovery
        // exports can still discard their output at this final transition.
        if request.phase.complete() {
            result = Ok(NativeRuntimeOutput::Cancelled);
        }
        if shared.lifecycle.load(Ordering::Acquire) != RUNNING {
            discard_prepared(&mut owner, &result);
            break;
        }
        if !matches!(&result, Ok(NativeRuntimeOutput::Info(_))) {
            open_timings = None;
        }
        let completion = NativeRuntimeCompletion {
            request_id: request.id,
            result,
        };
        match results.try_send((completion, open_timings)) {
            Ok(()) => (),
            Err(TrySendError::Disconnected((completion, _))) => {
                discard_prepared(&mut owner, &completion.result);
                break;
            }
            Err(TrySendError::Full((completion, _))) => {
                discard_prepared(&mut owner, &completion.result);
                return false;
            }
        }
    }
    true
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn candidate_open_observes_cancellation_after_parsing() {
        let bytes = include_bytes!("../../../saved/blank2010.hwp");
        let checkpoints = std::cell::Cell::new(0);
        let candidate = NativeDocumentSession::open_bytes_while(bytes, None, &|| {
            let seen = checkpoints.get() + 1;
            checkpoints.set(seen);
            // Continue through parsing and stop inside Core initialization.
            seen < 5
        })
        .unwrap();
        assert!(candidate.is_none());
        assert_eq!(checkpoints.get(), 5);
        let complete = NativeDocumentSession::open_bytes(bytes, None).unwrap();
        assert_eq!(complete.document().page_count(), 1);
    }

    #[test]
    fn claimed_open_and_recovery_cancel_only_before_owner_publication() {
        let mut original = NativeDocumentSession::new_blank().unwrap();
        let bytes = original
            .prepare_save(NativeSaveFormat::Hwpx)
            .unwrap()
            .bytes()
            .to_vec();
        let mut owner = Some(OwnedDocument {
            id: NativeRequestId::from_raw(0),
            owner: DocumentOwner::Viewer(Box::new(original)),
            snapshot_origin: None,
        });
        let mut runtime = NativeRuntime::spawn(NativeRuntimeConfig::default()).unwrap();
        // Drive the real request while controlling exactly when the host
        // cancels. The background worker remains idle on its own receiver.
        let (sender, requests) = mpsc::sync_channel(1);
        let _idle_sender = runtime.sender.replace(Arc::new(sender));
        for recovery in [false, true] {
            for cancel_before_publish in [true, false] {
                let before = owner.as_ref().unwrap().info();
                let replace = Some(before.target());
                // A cancelled request must return before parsing even invalid input.
                let bytes = if cancel_before_publish {
                    vec![0]
                } else {
                    bytes.clone()
                };
                let command = if recovery {
                    NativeRuntimeCommand::OpenRecovery { replace, bytes }
                } else {
                    NativeRuntimeCommand::Open {
                        replace,
                        bytes,
                        password: None,
                        pdf_layout: None,
                    }
                };
                let id = runtime.try_submit(command).unwrap();
                let WorkerEvent::Command(request) = requests.recv().unwrap() else {
                    panic!("expected command")
                };
                assert!(request.phase.try_claim());
                if cancel_before_publish {
                    assert_eq!(runtime.cancel(id), NativeRuntimeCancelOutcome::Cancelled);
                }
                let output = execute(
                    &mut owner,
                    id,
                    request.command,
                    &runtime.shared,
                    &request.phase,
                    &request.reservation,
                    None,
                )
                .unwrap();
                let after = owner.as_ref().unwrap().info();
                if cancel_before_publish {
                    assert!(matches!(output, NativeRuntimeOutput::Cancelled));
                    assert_eq!(after, before);
                } else {
                    assert!(request.phase.is_publishing());
                    assert_eq!(runtime.cancel(id), NativeRuntimeCancelOutcome::TooLate);
                    assert!(matches!(output, NativeRuntimeOutput::Info(info) if info == after));
                    assert_eq!(after.document_id, id);
                    assert_eq!(after.dirty, recovery);
                }
                runtime.in_flight.remove(&id);
            }
        }
    }
}
