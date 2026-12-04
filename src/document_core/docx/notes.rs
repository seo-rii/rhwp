use super::{check_cancelled, limit, unsupported};
use crate::model::control::{AutoNumberType, Control};
use crate::model::document::SectionDef;
use crate::model::footnote::{FootnoteNumbering, FootnotePlacement, NumberFormat};
use crate::model::paragraph::Paragraph;
use std::io;

#[derive(Clone, Copy)]
pub(super) enum Kind {
    Footnote,
    Endnote,
}

impl Kind {
    pub(super) fn part(self) -> &'static str {
        match self {
            Self::Footnote => "footnotes",
            Self::Endnote => "endnotes",
        }
    }

    pub(super) fn tag(self) -> &'static str {
        match self {
            Self::Footnote => "footnote",
            Self::Endnote => "endnote",
        }
    }

    pub(super) fn position(self) -> &'static str {
        match self {
            Self::Footnote => "pageBottom",
            Self::Endnote => "docEnd",
        }
    }

    pub(super) fn number_type(self) -> AutoNumberType {
        match self {
            Self::Footnote => AutoNumberType::Footnote,
            Self::Endnote => AutoNumberType::Endnote,
        }
    }
}

#[derive(Clone, Copy)]
pub(super) struct Mark {
    pub(super) kind: Kind,
    pub(super) prefix: char,
    pub(super) suffix: char,
    pub(super) superscript: bool,
    pub(super) explicit: bool,
}

pub(super) struct Note<'a> {
    pub(super) paragraphs: &'a [Paragraph],
    pub(super) mark: Mark,
}

#[derive(Default)]
pub(super) struct Notes<'a> {
    footnotes: Vec<Note<'a>>,
    endnotes: Vec<Note<'a>>,
}

impl<'a> Notes<'a> {
    pub(super) fn is_empty(&self) -> bool {
        self.footnotes.is_empty() && self.endnotes.is_empty()
    }

    pub(super) fn parts(&self) -> [(Kind, &[Note<'a>]); 2] {
        [
            (Kind::Footnote, &self.footnotes),
            (Kind::Endnote, &self.endnotes),
        ]
    }

    pub(super) fn add(
        &mut self,
        ctrl: &'a Control,
        section: &SectionDef,
        cancelled: &mut impl FnMut() -> bool,
    ) -> io::Result<(usize, Mark)> {
        let (kind, entries, shape, paragraphs, number, format, before, after, user_char) =
            match ctrl {
                Control::Footnote(n) => (
                    Kind::Footnote,
                    &mut self.footnotes,
                    &section.footnote_shape,
                    n.paragraphs.as_slice(),
                    n.number,
                    n.number_shape,
                    n.before_decoration_letter,
                    n.after_decoration_letter,
                    n.decoration_is_user_char,
                ),
                Control::Endnote(n) => (
                    Kind::Endnote,
                    &mut self.endnotes,
                    &section.endnote_shape,
                    n.paragraphs.as_slice(),
                    n.number,
                    n.number_shape,
                    n.before_decoration_letter,
                    n.after_decoration_letter,
                    n.decoration_is_user_char,
                ),
                _ => return Err(unsupported("각주 또는 미주 참조")),
            };
        let id = entries.len() + 1;
        if id > usize::from(u16::MAX) {
            return Err(limit());
        }
        if format != 0
            || user_char
            || shape.number_format != NumberFormat::Digit
            || shape.numbering != FootnoteNumbering::Continue
            || shape.start_number > 1
            || shape.placement != FootnotePlacement::EachColumn
            || shape.print_inline_after_text
            || (number != 0 && usize::from(number) != id)
        {
            return Err(unsupported("번호 또는 위치 설정이 있는 각주·미주"));
        }

        let explicit = match paragraphs.first().map(|p| p.controls.as_slice()) {
            Some([Control::AutoNumber(number)]) if number.number_type == kind.number_type() => {
                Some(number)
            }
            Some([]) | None => None,
            _ => return Err(unsupported("개체를 포함한 각주·미주")),
        };
        for (i, paragraph) in paragraphs.iter().enumerate() {
            check_cancelled(cancelled)?;
            if i > 0 && !paragraph.controls.is_empty() {
                return Err(unsupported("개체를 포함한 각주·미주"));
            }
        }
        let decoration = |value: u16| {
            char::from_u32(u32::from(value)).ok_or_else(|| unsupported("각주·미주의 장식 문자"))
        };
        let make_mark = |prefix, suffix, superscript| {
            if [prefix, suffix]
                .into_iter()
                .any(|ch: char| ch != '\0' && ch.is_control())
            {
                return Err(unsupported("각주·미주의 장식 문자"));
            }
            Ok(Mark {
                kind,
                prefix,
                suffix,
                superscript,
                explicit: explicit.is_some(),
            })
        };
        let fallback_mark = || {
            make_mark(
                decoration(before)?,
                if after == 0 { ')' } else { decoration(after)? },
                shape.number_code_superscript,
            )
        };
        let mark = if let Some(number) = explicit {
            if number.format != 0 {
                return Err(unsupported("번호 모양이 있는 각주·미주"));
            }
            make_mark(number.prefix_char, number.suffix_char, number.superscript)?
        } else {
            fallback_mark()?
        };
        // The body uses a leading number's decoration or the note's own definition.
        // The note story keeps its stored number's position, including after text.
        let body_mark = if explicit.is_some()
            && crate::renderer::note_marker::leading(paragraphs, kind.number_type()).is_none()
        {
            fallback_mark()?
        } else {
            mark
        };
        entries.push(Note { paragraphs, mark });
        Ok((id, body_mark))
    }
}
