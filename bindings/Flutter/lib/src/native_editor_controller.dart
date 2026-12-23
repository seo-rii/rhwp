import 'dart:async';
import 'dart:convert';

import 'package:flutter/foundation.dart';
import 'package:flutter/services.dart';

import 'native_document.dart';
import 'native_editing.dart';
import 'native_ffi.dart';
import 'native_ime.dart';

/// Serialized editor input over one NativeDocument. The native worker owns all
/// text, history, layout, hit testing and geometry; Flutter holds snapshots only.
class NativeEditorController extends ChangeNotifier {
  NativeEditorController(this.document)
    : documentId = document.info?.documentId,
      editorGeneration = document.beginEditor() {
    if (documentId == null) {
      throw StateError('Open a document before attaching an editor.');
    }
  }
  final NativeDocument document;
  final int? documentId;
  final int editorGeneration;
  int _optimisticBatches = 0;
  Future<void> _tail = Future<void>.value();
  ({Future<void> tail, Future<void> done})? _focusSettlement;
  int _pending = 0;
  int _inputEpoch = 0;
  bool _disposed = false;
  NativeImeSnapshot? _ime;
  TextEditingValue value = TextEditingValue.empty;
  Object? error;
  Map<String, Object?>? caret;
  List<Map<String, Object?>> rectangles = const [];
  Map<String, Object?>? semantics;
  double? preferredX;

  /// The header, footer or note that holds the caret.
  NativeEditingStory? story;

  /// A block of table cells. The text selection stays on one place in its first cell.
  NativeEditingCells? cells;

  /// What this app copied last. Flutter's clipboard carries plain text only.
  static ({String text, Uint8List fragment})? _copied;

  /// Stands for a copied picture, which has no text. An empty clipboard would look
  /// the same after another app copies a picture of its own.
  static const _objectText = '[개체]';

  static Future<void> _putOnClipboard(String plain, Uint8List fragment) async {
    final text = plain.isEmpty ? _objectText : plain;
    await Clipboard.setData(ClipboardData(text: text));
    _copied = (text: text, fragment: fragment);
  }

  bool supports(String capability) {
    final value = document.transport.capabilities[capability];
    return value == true || value is num && value > 0;
  }

  int get pending => _pending;
  bool get ready =>
      !_disposed && _ime != null && document.info?.documentId == documentId;

  void _guard() {
    if (_disposed || document.isDisposed) throw const NativeDisposedException();
    if (document.editorGeneration != editorGeneration ||
        document.info?.documentId != documentId) {
      throw const NativeCallException(
        'staleDocument',
        'Editor belongs to a replaced document.',
      );
    }
  }

  Future<void> _run(Future<void> Function() action) {
    _guard();
    if (_pending >= 32) {
      throw const NativeCallException(
        'inputLimit',
        'Editor input queue is full.',
      );
    }
    final epoch = _inputEpoch;
    final done = Completer<void>();
    _pending++;
    _tail = _tail.then((_) async {
      try {
        _guard();
        if (epoch != _inputEpoch) {
          throw const NativeCallException(
            'staleInput',
            'Input context was refreshed.',
          );
        }
        await action();
        _guard();
        error = null;
        done.complete();
      } catch (failure, stack) {
        _inputEpoch++;
        error = failure;
        caret = null;
        rectangles = const [];
        // Querying the authority after a failed/stale delta never retries the
        // mutation or replaces the user's bytes with an optimistic platform copy.
        if (!_disposed &&
            !document.isDisposed &&
            document.editorGeneration == editorGeneration &&
            epoch == _inputEpoch - 1) {
          try {
            await document.refreshInfo();
            _guard();
            await _readIme();
            value = _ime!.value;
          } catch (_) {
            _ime = null;
          }
        }
        done.completeError(failure, stack);
      } finally {
        _pending--;
        if (!_disposed) notifyListeners();
      }
    });
    return done.future;
  }

  /// Runs several requests as one input. A refused request changes nothing, so
  /// its error goes to the caller and later input stays valid.
  Future<T> run<T>(Future<T> Function() action) async {
    T? result;
    (Object, StackTrace)? failed;
    await _run(() async {
      await _settleComposition();
      try {
        result = await action();
      } catch (error, stack) {
        failed = (error, stack);
      }
      await _synchronize();
    });
    if (failed case (final error, final stack)) {
      Error.throwWithStackTrace(error, stack);
    }
    return result as T;
  }

  Future<void> initialize() => _run(() async {
    if (document.transport.capabilities['atomicImeEdits'] != true) {
      throw const NativeCallException(
        'unsupportedIme',
        'Native library has no atomic IME ABI.',
      );
    }
    await document.refreshInfo();
    await _settleComposition(cancel: true);
    if (!document.info!.editing) {
      const point = {
        'section': 0,
        'paragraph': 0,
        'scalarOffset': 0,
        'cellPath': <Object?>[],
      };
      await document.request('beginEdit', {
        'selection': {'anchor': point, 'focus': point},
      });
    }
    await _synchronize();
  });

  Future<void> _readIme() async {
    final result = await document.request('imeEditContext');
    _guard();
    final snapshot = NativeImeSnapshot(
      Map<String, Object?>.from(result['context']! as Map),
    );
    if (snapshot.expected['revision'] != document.info!.revision ||
        snapshot.expected['fontGeneration'] != document.info!.fontGeneration) {
      throw const NativeCallException(
        'staleContext',
        'Native IME context changed before receipt.',
      );
    }
    _ime = snapshot;
    if (_pending <= 1 && _optimisticBatches == 0) value = snapshot.value;
  }

  Future<void> _synchronize() async {
    try {
      await _readIme();
    } on NativeCallException catch (failure) {
      if (failure.code != 'invalidArgument' &&
          failure.code != 'unsupported' &&
          failure.code != 'limitExceeded') {
        rethrow;
      }
      _ime =
          null; // Multi-paragraph/object selections remain native and copyable.
    }
    _guard();
    final info = document.info!;
    final selection = info.selection;
    caret = null;
    rectangles = const [];
    if (selection == null) {
      story = null;
      cells = null;
    } else {
      try {
        final focus = Map<String, Object?>.from(selection['focus']! as Map);
        final c = await _readCaret(focus);
        story = c['caret'] == null
            // A new header may not be drawn on any page yet.
            ? ((focus['cellPath'] as List?) ?? const []).isEmpty
                  ? null
                  : story
            : NativeEditingStory.of(c['caret']! as Map);
        final r = await document.request('selectionRects', {
          'selection': selection,
          if (story != null) 'page': story!.page,
        });
        if (document.info!.revision == info.revision &&
            document.info!.fontGeneration == info.fontGeneration) {
          caret = c['caret'] == null
              ? null
              : Map<String, Object?>.from(c['caret']! as Map);
          rectangles = List.unmodifiable(
            (r['rects']! as List)
                .take(64)
                .map((item) => Map<String, Object?>.from(item as Map)),
          );
        }
      } on NativeCallException {
        /* Native geometry may be unavailable for controls. */
      }
      // An edit ends the choice of cells, since rows or columns may have moved.
      if (cells?.revision != info.revision || hasTextSelection) cells = null;
      if (cells != null) rectangles = cells!.rectangles;
    }
    final a = await document.request('accessibility', {
      'request': {
        'geometry': false,
        'maxNodes': 64,
        'maxTextBytes': 32768,
        'maxDepth': 4,
        'maxGeometryQueries': 0,
        // Native ABI 1 requires a positive cap even with geometry disabled.
        'maxSelectionRects': 1,
      },
    });
    final snapshot = Map<String, Object?>.from(a['snapshot']! as Map);
    if (snapshot['revision'] == document.info!.revision &&
        snapshot['fontGeneration'] == document.info!.fontGeneration) {
      semantics = Map.unmodifiable(snapshot);
    }
  }

  bool get hasTextSelection {
    final selection = document.info?.selection;
    return selection != null &&
        jsonEncode(selection['anchor']) != jsonEncode(selection['focus']);
  }

  bool get isInCell {
    final focus = document.info?.selection?['focus'] as Map?;
    if (focus == null) return false;
    final story = this.story;
    return story == null
        ? ((focus['cellPath'] as List?) ?? const []).isNotEmpty
        : story.depth(focus) > 0;
  }

  /// A header is drawn on many pages. Keep the caret on the one being edited.
  Future<Map<String, Object?>> _readCaret(Map<String, Object?> focus) async {
    final story = this.story;
    if (story != null && story.depth(focus) >= 0) {
      final last = document.info!.pageCount - 1;
      try {
        return await document.request('caretRect', {
          'position': focus,
          'page': story.page.clamp(0, last < 0 ? 0 : last),
        });
      } on NativeCallException {
        /* The header left this page. */
      }
    }
    return document.request('caretRect', {'position': focus});
  }

  Future<void> applyDeltas(List<TextEditingDelta> deltas) {
    if (deltas.isEmpty) return Future<void>.value();
    if (deltas.length > 32) {
      throw const NativeCallException('inputLimit', 'Too many IME deltas.');
    }
    final changes = <(TextEditingValue, TextEditingValue)>[];
    var next = value;
    for (final delta in deltas) {
      if (delta.oldText != next.text) {
        throw const FormatException('Stale platform oldText.');
      }
      final after = delta.apply(next);
      checkNativeText(after.text);
      changes.add((next, after));
      next = after;
    }
    final future = _run(() async {
      for (final (before, after) in changes) {
        await _readIme();
        final snapshot = _ime!;
        final edit = nativeImeDelta(snapshot, before, after);
        await document.request('applyImeEdit', {
          'expected': snapshot.expected,
          'edit': edit,
        });
        await _readIme();
      }
      await _synchronize();
    });
    _optimisticBatches++;
    value = next;
    return future.whenComplete(() {
      _optimisticBatches--;
      if (!_disposed && _optimisticBatches == 0 && _ime != null) {
        value = _ime!.value;
        notifyListeners();
      }
    });
  }

  Future<void> setEditingValue(TextEditingValue next) {
    checkNativeText(next.text);
    final difference = nativeTextDifference(value.text, next.text);
    return applyDeltas([
      TextEditingDeltaReplacement(
        oldText: value.text,
        replacementText: difference.text,
        replacedRange: difference.range,
        selection: next.selection,
        composing: next.composing,
      ),
    ]);
  }

  /// One editing command. [extend] keeps the anchor of a caret movement.
  Future<void> command(
    String command, {
    bool extend = false,
    Map<String, Object?> arguments = const {},
  }) => _run(() async {
    if ((command == 'undo' || command == 'redo') &&
        document.info?.compositionId != null) {
      await _settleComposition(cancel: true);
      await _synchronize();
      return;
    }
    await _settleComposition();
    if (command == 'undo' || command == 'redo') {
      await document.request(command);
    } else {
      final args = <String, Object?>{'command': command, ...arguments};
      if ([
        'moveLeft',
        'moveRight',
        'moveUp',
        'moveDown',
        'moveWordLeft',
        'moveWordRight',
        'moveDocumentStart',
        'moveDocumentEnd',
        'home',
        'end',
      ].contains(command)) {
        args['extendSelection'] = extend;
      }
      if (command == 'moveUp' || command == 'moveDown') {
        args['preferredX'] = preferredX;
      }
      final result = await document.request('executeCommand', {
        'command': args,
      });
      preferredX = (result['preferredX'] as num?)?.toDouble();
    }
    await _synchronize();
  });

  Future<void> _settleComposition({bool cancel = false}) async {
    final id = document.info?.compositionId;
    if (id != null) {
      await document.request(
        cancel ? 'cancelComposition' : 'commitComposition',
        {'compositionId': id},
      );
    }
  }

  /// Settle accepted input before taking a save checkpoint.
  /// Ordinary focus loss commits the native preedit; Escape explicitly cancels.
  Future<void> focusLost({bool cancel = false}) {
    // Applying focus changes synchronously can queue the blur before the host
    // awaits its save barrier. Share that commit only at the same queue tail.
    final previous = _focusSettlement;
    if (!cancel && previous != null && identical(previous.tail, _tail)) {
      _guard();
      return previous.done;
    }
    final result = _run(() async {
      await _settleComposition(cancel: cancel);
      await _synchronize();
    });
    if (cancel) return result;
    final tail = _tail;
    final done = result.whenComplete(() {
      if (identical(_focusSettlement?.tail, tail)) _focusSettlement = null;
    });
    _focusSettlement = (tail: tail, done: done);
    return done;
  }

  /// Puts the caret at a point. [extend] selects from the anchor, or a block of
  /// cells when the point is in another cell of its table. [unit] selects the
  /// `word` or `sentence` there.
  Future<void> point(
    int page,
    double x,
    double y, {
    bool extend = false,
    String? unit,
  }) => _run(() async {
    await _settleComposition();
    final story = this.story;
    final dragged = extend
        ? (document.info!.selection?['anchor'] as Map?)
        : null;
    final hit = await document.request('hitTest', {
      'page': page,
      'x': x,
      'y': y,
      if (story != null) 'headerFooter': story.isHeaderFooter,
      // A drag that began in a header or note stays inside it.
      if (dragged != null && story?.depth(dragged) == 0) 'within': dragged,
    });
    final position = hit['hit']! as Map;
    final focus = Map<String, Object?>.from(position['position']! as Map);
    preferredX = null;
    if (dragged != null &&
        supports('tableCellSelection') &&
        NativeEditingCells.areInOneTable(dragged, focus)) {
      await _selectCells(page, dragged, focus);
    } else {
      cells = null;
      await document.request('setSelection', {
        'selection': {'anchor': dragged ?? focus, 'focus': focus},
      });
      if (unit != null) {
        await document.request('executeCommand', {
          'command': {
            'command': 'selectTextUnit',
            'unit': unit,
            'position': focus,
          },
        });
      }
    }
    await _synchronize();
  });

  Future<void> _selectCells(int page, Map anchor, Map focus) async {
    final info = document.info!;
    final reply = await document.request('tableCellSelection', {
      'page': page,
      'fontGeneration': info.fontGeneration,
      'anchor': anchor,
      'focus': focus,
    });
    final block = reply['selection']! as Map;
    final count = block['selectedCellCount']! as int;
    if (count < 2) return;
    // The text selection stays in the first cell, where typing goes.
    await document.request('setSelection', {
      'selection': {'anchor': anchor, 'focus': anchor},
    });
    cells = NativeEditingCells(
      revision: document.info!.revision,
      endpoints: {'anchor': block['anchor'], 'focus': block['focus']},
      count: count,
      rectangles: List.unmodifiable([
        for (final bounds in block['bounds']! as List)
          {'page': page, 'bounds': Map<String, Object?>.from(bounds as Map)},
      ]),
    );
  }

  Future<void> setLocalSelection(TextSelection selection) {
    final snapshot = _ime;
    if (snapshot == null) {
      throw const NativeCallException(
        'unsupportedSelection',
        'No bounded paragraph context.',
      );
    }
    checkNativeTextBoundary(snapshot.value.text, selection.baseOffset);
    checkNativeTextBoundary(snapshot.value.text, selection.extentOffset);
    final context = snapshot.expected['context']! as Map;
    Map<String, Object?> position(int offset) => {
      ...Map<String, Object?>.from(context['position']! as Map),
      'scalarOffset':
          (context['absoluteStartScalar']! as int) +
          snapshot.value.text.substring(0, offset).runes.length,
    };
    final native = {
      'anchor': position(selection.baseOffset),
      'focus': position(selection.extentOffset),
    };
    return _run(() async {
      await _settleComposition();
      if (_ime == null ||
          jsonEncode(_ime!.expected) != jsonEncode(snapshot.expected)) {
        throw const FormatException('Stale semantic selection.');
      }
      await document.request('setSelection', {'selection': native});
      await _synchronize();
    });
  }

  /// Copies the selection. Another document of this app gets it with its look
  /// and objects; other apps get plain text.
  Future<void> copy({bool cut = false}) => _run(() async {
    await _settleComposition();
    final selection = document.info?.selection;
    if (selection != null && supports('maxClipboardFragmentBytes')) {
      final source = {'kind': 'text', 'selection': selection};
      final result = await document.request('copyFragment', {'source': source});
      final text = (result['payload']! as Map)['plainText']! as String;
      await _putOnClipboard(text, result['data']! as Uint8List);
      if (cut) await document.request('removeFragment', {'source': source});
      await _synchronize();
      return;
    }
    final result = await document.request('copySelection');
    final payload = result['payload']! as Map;
    await Clipboard.setData(
      ClipboardData(text: payload['plainText']! as String),
    );
    if (cut) {
      await document.request('cutSelection');
    }
    await _synchronize();
  });

  /// Copies one picture or table with its look, for other documents of this app.
  Future<void> copyObject(Map<String, Object?> source) => run(() async {
    final result = await document.request('copyFragment', {'source': source});
    final text = ((result['payload'] as Map?)?['plainText'] as String?) ?? '';
    await _putOnClipboard(text, result['data']! as Uint8List);
  });

  Future<void> paste({bool textOnly = false}) => _run(() async {
    final data = await Clipboard.getData(Clipboard.kTextPlain);
    final text = data?.text ?? '', copied = _copied;
    await _settleComposition();
    // Text from another app replaces what this one copied before.
    final ours = copied != null && copied.text == text;
    if (ours && !textOnly) {
      await document.insertBytes('workerPasteFragment', copied.fragment);
    } else if (text.isNotEmpty && !(ours && text == _objectText)) {
      await document.request('pasteText', {'text': text});
    } else {
      return;
    }
    await _synchronize();
  });

  /// Pastes HTML that the host read from its clipboard, with tables and `data:` pictures.
  Future<void> pasteHtml(String html) => run(() async {
    supports('htmlObjectPaste')
        ? await document.insertBytes('workerPasteHtml', utf8.encode(html))
        : await document.request('pasteHtml', {'html': html});
  });

  /// Puts a PNG or JPEG picture at the caret.
  Future<void> insertPicture(Uint8List picture) =>
      run(() => document.insertBytes('workerInsertPicture', picture));

  /// The document in a format other programs read: `html`, `wordHtml` or `docx`.
  Future<Uint8List> exportMarkup(String format) => run(() async {
    final limit = document.transport.capabilities['maxDocumentMarkupBytes'];
    final result = await document.request('exportDocumentMarkup', {
      'format': format,
      'maxOutputBytes': limit is int && limit < maxReferenceBytes
          ? limit
          : maxReferenceBytes,
    });
    return result['data']! as Uint8List;
  });

  @override
  void dispose() {
    document.endEditor(editorGeneration);
    _disposed = true;
    _inputEpoch++;
    _ime = null;
    caret = null;
    rectangles = const [];
    super.dispose();
  }
}
