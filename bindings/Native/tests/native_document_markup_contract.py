#!/usr/bin/env python3
"""Export the live document without mutating its file or edit status."""
import argparse
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'examples'))
from native_host import NativeCallError
from native_worker import NativeWorker


def run(library, proof):
    with NativeWorker(library, {'maxPendingBytes': 1024 * 1024}) as worker:
        def call(op, **fields):
            return worker.wait(worker.submit({'op': op, **fields}))

        def accepted(op, **fields):
            result = call(op, **fields)
            assert result['ok'], result
            return result

        limit = worker.host.call('capabilities')['maxDocumentMarkupBytes']
        assert limit == 32 * 1024 * 1024
        opened = accepted('new')['info']
        target = {key: opened[key] for key in ('documentId', 'revision')}
        original_target = target.copy()
        position = {'section': 0, 'paragraph': 0, 'scalarOffset': 0, 'cellPath': []}
        selection = {'anchor': position, 'focus': position}
        accepted('beginEdit', target=target, selection=selection)

        def adopt(reply):
            target['revision'] = reply['outcome']['revision']

        adopt(accepted('replace', target=target, text='한글 <word> & 😀'))
        adopt(accepted('executeCommand', target=target, command={
            'command': 'createTable', 'rows': 1, 'columns': 2,
        }))
        adopt(accepted('replace', target=target, text='표 셀 내용'))
        live = accepted('info')['info']
        assert live['isDirty'] and live['canUndo']
        export = {'target': target, 'format': 'wordHtml', 'maxOutputBytes': 1024 * 1024}

        for invalid in (dict(export, format='docx'), dict(export, maxOutputBytes=limit + 1)):
            try:
                worker.submit({'op': 'exportDocumentMarkup', **invalid})
            except NativeCallError as error:
                assert error.code == 'invalidArgument', error
            else:
                raise AssertionError(f'unexpected accepted command: {invalid}')
        for rejected, code in ((dict(export, target=original_target), 'staleRevision'),
                               (dict(export, maxOutputBytes=1), 'limitExceeded')):
            reply = call('exportDocumentMarkup', **rejected)
            assert reply['code'] == code and 'buffer' not in reply, reply

        request = worker.submit({'op': 'exportDocumentMarkup', **export})
        try:
            worker.submit({'op': 'exportDocumentMarkup', **export})
        except NativeCallError as error:
            assert error.code == 'byteCapacity', error
        else:
            raise AssertionError('the unread export did not retain its output reservation')
        reply = worker.wait(request)
        assert reply['kind'] == 'documentMarkup' and reply['target'] == target, reply
        assert reply['format'] == 'wordHtml', reply
        word = worker.copy_buffer(reply)
        assert len(word) == reply['byteLength']
        assert word.startswith(b'\xef\xbb\xbf<html') and b'urn:schemas-microsoft-com:office:word' in word
        html = worker.copy_buffer(accepted('exportDocumentMarkup', **dict(export, format='html')))
        assert html.startswith(b'<!doctype html>')
        for payload in (word, html):
            text = payload.decode('utf-8-sig')
            assert '한글 &lt;word&gt; &amp; 😀' in text, text
            assert text.count('<td ') == 2 and '표 셀 내용' in text, text
            assert payload.rstrip().endswith(b'</body></html>')
        assert accepted('info')['info'] == live
        if proof:
            proof.mkdir(parents=True, exist_ok=True)
            (proof / 'word-export.doc').write_bytes(word)
            (proof / 'html-export.html').write_bytes(html)


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--library', required=True)
    parser.add_argument('--proof', type=Path)
    args = parser.parse_args()
    run(args.library, args.proof)
    print('Native whole-document markup contract passed')
