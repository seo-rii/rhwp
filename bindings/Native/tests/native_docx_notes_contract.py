#!/usr/bin/env python3
"""Preserve editable Word notes in DOCX exports from live HWP and HWPX."""

import argparse
from io import BytesIO
from pathlib import Path
from xml.etree import ElementTree as ET
from zipfile import ZipFile

from native_equation_contract import NativeWorker, caret


W = '{http://schemas.openxmlformats.org/wordprocessingml/2006/main}'
OFFICE = 'http://schemas.openxmlformats.org/officeDocument/2006/relationships/'
BODY = '가격😀참고 문서'
NOTES = [
    ('footnote', 1, '첫 각주 <&> 😀'),
    ('endnote', 3, '첫 미주'),
    ('footnote', 4, '둘째 각주'),
    ('endnote', 6, '둘째 미주'),
]


def check_notes(data, label):
    with ZipFile(BytesIO(data)) as archive:
        assert archive.testzip() is None
        doc = ET.fromstring(archive.read('word/document.xml'))
        body = doc.find(W + 'body')
        body_text = []
        references = []
        for run in body.iter(W + 'r'):
            reference = next((n for n in run if n.tag in
                              (W + 'footnoteReference', W + 'endnoteReference')), None)
            if reference is None:
                body_text.extend(node.text or '' for node in run.iter(W + 't'))
            else:
                references.append((reference.tag.removeprefix(W).removesuffix('Reference'),
                                   reference.get(W + 'id'), len(''.join(body_text))))
                assert ''.join(node.text or '' for node in run.iter(W + 't')) == ')'
                assert run.find(f'{W}rPr/{W}vertAlign').get(W + 'val') == 'superscript'
        assert ''.join(body_text) == BODY
        assert references == [('footnote', '1', 1), ('endnote', '1', 3),
                              ('footnote', '2', 4), ('endnote', '2', 6)], references

        relations = {n.get('Type'): n.get('Target')
                     for n in ET.fromstring(archive.read('word/_rels/document.xml.rels'))}
        types = {n.get('PartName'): n.get('ContentType')
                 for n in ET.fromstring(archive.read('[Content_Types].xml'))}
        settings = ET.fromstring(archive.read('word/settings.xml'))
        assert relations[OFFICE + 'settings'] == 'settings.xml'
        for kind in ('footnote', 'endnote'):
            name = kind + 's'
            path = 'word/' + relations[OFFICE + name]
            assert types['/' + path].endswith(f'wordprocessingml.{name}+xml')
            props = settings.find(W + kind + 'Pr')
            assert props.find(W + 'numFmt').get(W + 'val') == 'decimal'
            assert [node.get(W + 'id') for node in props.findall(W + kind)] == ['-1', '0']
            part = ET.fromstring(archive.read(path))
            assert part.tag == W + name
            assert [node.get(W + 'id') for node in part] == ['-1', '0', '1', '2']
            for node, expected in zip(part[2:], [text for k, _, text in NOTES if k == kind]):
                runs = list(node.iter(W + 'r'))
                mark, = [run for run in runs if run.find(W + kind + 'Ref') is not None]
                assert ''.join(t.text or '' for t in mark.iter(W + 't')) == ')'
                at = runs.index(mark)
                before = ''.join(t.text or '' for run in runs[:at] for t in run.iter(W + 't'))
                after = ''.join(t.text or '' for run in runs[at + 1:] for t in run.iter(W + 't'))
                assert (before + after).strip() == expected, (before, after)
                if label == 'live':
                    assert (before if kind == 'footnote' else after).strip() == expected


def run(library, proof):
    with NativeWorker(library) as worker:
        def accepted(**request):
            result = worker.wait(worker.submit(request))
            assert result['ok'], result
            return result

        def revision(info):
            return {key: info[key] for key in ('documentId', 'revision')}

        def export(label):
            before = accepted(op='info')['info']
            result = accepted(op='exportDocumentMarkup', target=target,
                              format='docx', maxOutputBytes=1024 * 1024)
            data = worker.copy_buffer(result)
            check_notes(data, label)
            assert accepted(op='info')['info'] == before
            if proof is not None:
                proof.mkdir(parents=True, exist_ok=True)
                (proof / f'notes-{label}.docx').write_bytes(data)

        target = revision(accepted(op='new')['info'])
        accepted(op='beginEdit', target=target, selection=caret(0))
        target['revision'] = accepted(op='replace', target=target,
                                      text=BODY)['outcome']['revision']
        for kind, offset, text in NOTES:
            result = accepted(op='executeCommand', target=target,
                              command={'command': 'documentObjectAction', 'selection': caret(0, offset),
                                       'action': {'kind': kind if kind == 'footnote' else 'endnoteText',
                                                  'text': text}})
            target['revision'] = result['outcome']['revision']
        export('live')
        for file_format in ('hwp', 'hwpx'):
            prepared = accepted(op='prepareSave', target=target, format=file_format)
            source = worker.copy_buffer(prepared)
            accepted(op='acknowledgeSave', documentId=target['documentId'], token=prepared['token'])
            opened = worker.wait(worker.open_bytes(source, replace=target))
            assert opened['ok'], opened
            target = revision(opened['info'])
            export(file_format)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--library', required=True)
    parser.add_argument('--proof', type=Path)
    args = parser.parse_args()
    run(args.library, args.proof)
    print('Editable DOCX footnotes and endnotes preserved from live, HWP, and HWPX')
