import 'dart:convert';

import 'native_document.dart';
import 'native_editing_actions.dart';
import 'native_editor_controller.dart';
import 'native_ffi.dart';

/// Text outside the body that holds the caret: a header, footer or note.
class NativeEditingStory {
  const NativeEditingStory({
    required this.kind,
    required this.page,
    required this.pathLength,
  });

  static NativeEditingStory? of(Map caret) {
    final story = caret['story'];
    return story is! Map
        ? null
        : NativeEditingStory(
            kind: story['kind']! as String,
            page: caret['page']! as int,
            pathLength: story['pathLength']! as int,
          );
  }

  final String kind;
  final int page;

  /// A longer cell path is inside a table or text box of this story.
  final int pathLength;
  bool get isHeaderFooter => kind == 'header' || kind == 'footer';
  String get title =>
      const {'header': '머리말', 'footer': '꼬리말', 'footnote': '각주'}[kind] ?? '미주';

  /// Tables between the text of this story and the position. Negative outside of it.
  int depth(Map position) =>
      ((position['cellPath'] as List?) ?? const []).length - pathLength;
}

/// A block of table cells, drawn on one page.
class NativeEditingCells {
  const NativeEditingCells({
    required this.revision,
    required this.endpoints,
    required this.count,
    required this.rectangles,
  });
  final int revision;

  /// `anchor` and `focus`, for commands that work on cells.
  final Map<String, Object?> endpoints;
  final int count;
  final List<Map<String, Object?>> rectangles;

  /// The positions are in different cells of one table.
  static bool areInOneTable(Map first, Map second) {
    final one = (first['cellPath'] as List?) ?? const [];
    final other = (second['cellPath'] as List?) ?? const [];
    if (one.isEmpty ||
        one.length != other.length ||
        first['section'] != second['section'] ||
        first['paragraph'] != second['paragraph']) {
      return false;
    }
    final last = one.length - 1;
    final cell = one[last] as Map, otherCell = other[last] as Map;
    return jsonEncode(one.sublist(0, last)) ==
            jsonEncode(other.sublist(0, last)) &&
        cell['control'] == otherCell['control'] &&
        cell['cell'] != otherCell['cell'];
  }
}

/// A picture, shape, equation or chart that was pointed at.
class NativeEditingObject {
  NativeEditingObject({
    required this.address,
    required this.hit,
    required this.status,
    required this.opened,
  });
  final Map<String, Object?> address;
  final Map<String, Object?> hit;
  final Object? status;

  /// The document it was found in. An edit can move its address.
  final NativeDocumentInfo opened;

  bool isCurrent(NativeDocumentInfo? info) =>
      opened.documentId == info?.documentId &&
      opened.revision == info?.revision;

  /// Only pictures can be copied on their own.
  bool get isPicture => editingPath(hit, 'properties.originalWidth') != null;

  bool isSame(NativeEditingObject other) =>
      jsonEncode(address) == jsonEncode(other.address);
}

class NativeEditingRequest {
  const NativeEditingRequest(
    this.name, {
    this.object,
    this.objects = const [],
    this.row,
  });
  final String name;
  final NativeEditingObject? object;
  final List<NativeEditingObject> objects;

  /// The chosen row of an entry that starts with a list.
  final Object? row;

  NativeEditingRequest choosing(Object? row) =>
      NativeEditingRequest(name, object: object, objects: objects, row: row);
}

/// What an entry needs from the user before it can run.
class NativeEditingQuestion {
  NativeEditingQuestion._(this.request, this.scope, this.rows, this._opened);
  final NativeEditingRequest request;
  final Map<String, Object?> scope;

  /// Rows to choose from. The entry is opened again with the chosen one.
  final List<Object?>? rows;
  final NativeDocumentInfo _opened;
}

Never _refuse(String message) =>
    throw NativeCallException('invalidArgument', message);

/// Runs the entries of the shared editing menu on one editor.
extension NativeEditing on NativeEditorController {
  /// Whether the entry can run where the caret is. Entries for objects need one
  /// that was pointed at.
  bool offers(NativeEditingAction action) {
    if (document.info?.details['pageCountComplete'] == false ||
        !supports(action.capability)) {
      return false;
    }
    final hasCaret = document.info?.selection != null;
    return switch (action.needs) {
      'page' => true,
      'caret' => hasCaret,
      'selection' => hasTextSelection,
      'cell' => isInCell,
      'body' => hasCaret && !isInCell && story == null,
      'story' => story != null,
      _ => false,
    };
  }

  bool offersOn(
    NativeEditingAction action,
    NativeEditingObject object,
    List<NativeEditingObject> objects,
  ) =>
      supports(action.capability) &&
      (action.needs == 'object' ||
          action.needs == 'objects' && objects.length > 1) &&
      action.accepts({'hit': object.hit, 'state': object.status});

  /// Puts the caret in a header or footer, or in the text of a note number, that
  /// was clicked twice. Returns false when the click was on ordinary text.
  Future<bool> enterStory(int page, double x, double y) => run(() async {
    if (story != null || !supports('storyTextEditing')) return false;
    final reply = await document.request('hitTest', {
      'page': page,
      'x': x,
      'y': y,
      'headerFooter': true,
    });
    final hit = reply['hit'] as Map?;
    final position = hit?['position'], caret = hit?['caret'] as Map?;
    if (position == null || caret == null) return false;
    if (NativeEditingStory.of(caret)?.isHeaderFooter == true) {
      await _place(position);
      return true;
    }
    for (final isHeader in [true, false]) {
      final area = await document.request('headerFooter', {
        'page': page,
        'isHeader': isHeader,
      });
      final bounds = editingPath(area, 'headerFooter.bounds') as Map?;
      if (bounds == null) continue;
      double value(String key) => (bounds[key]! as num).toDouble();
      if (x < value('x') ||
          x > value('x') + value('width') ||
          y < value('y') ||
          y > value('y') + value('height')) {
        continue;
      }
      await _editStory({
        'kind': 'openHeaderFooter',
        'page': page,
        'isHeader': isHeader,
      });
      return true;
    }
    // The number is as wide as about half of its line height.
    if (caret['page'] != page ||
        ((caret['x']! as num) - x).abs() > (caret['height']! as num) * .6) {
      return false;
    }
    final note = await document.request('documentQuery', {
      'query': {'kind': 'noteAt', 'position': position},
    });
    if (editingPath(note, 'data.note') == null) return false;
    await _place(position);
    await _editStory({'kind': 'openNote'});
    return true;
  });

  Future<void> _place(Object position) => document.request('setSelection', {
    'selection': {'anchor': position, 'focus': position},
  });

  Future<void> _editStory(Map<String, Object?> action) =>
      document.request('executeCommand', {
        'command': {'command': 'editStory', 'action': action},
      });

  /// The object at a point, for entries of the "object" menu.
  Future<NativeEditingObject?> objectAt(int page, double x, double y) =>
      run(() async {
        if (!supports('objectArrange')) return null;
        final reply = await document.request('pictureObjectAt', {
          'page': page,
          'x': x,
          'y': y,
          'includeShapes': true,
          'includeEquations': true,
        });
        final hit =
            (reply['picture'] ?? reply['shape'] ?? reply['equation']) as Map?;
        if (hit?['address'] == null) return null;
        final address = Map<String, Object?>.from(hit!['address']! as Map);
        final status = await document.request('documentQuery', {
          'query': {'kind': 'objectState', 'object': address},
        });
        return NativeEditingObject(
          address: address,
          hit: Map<String, Object?>.from(hit),
          status: status['data'],
          opened: document.info!,
        );
      });

  /// Opens an entry: reads what it shows, or runs it when nothing has to be
  /// asked. Returns null when the entry has run.
  Future<NativeEditingQuestion?> start(
    NativeEditingAction action,
    NativeEditingRequest request, {
    required int page,
  }) => run(() async {
    final info = document.info!;
    if ([?request.object, ...request.objects].any((o) => !o.isCurrent(info))) {
      _refuse('문서가 바뀌었습니다. 개체를 다시 골라 주세요.');
    }
    if (info.selection == null) _refuse('편집할 자리를 먼저 클릭해 주세요.');
    final scope = _scope(request, page);
    final pick = action.pick;
    if (pick != null && request.row == null) {
      final reply = await _ask(pick.read, scope);
      final rows = editingPath(reply, pick.rows) as List?;
      if (rows == null || rows.isEmpty) _refuse(pick.empty);
      return NativeEditingQuestion._(request, scope, rows, info);
    }
    if (action.read != null) {
      scope['read'] = await _ask(action.read, scope);
      final missing = action.missing;
      if (missing != null && editingPath(scope, action.at!) == null) {
        _refuse(missing);
      }
    }
    final repeated = action.repeated;
    if (repeated != null) {
      final rows = editingPath(scope['read'], repeated.rows) as List?;
      if (rows == null || rows.isEmpty) _refuse(repeated.empty);
      scope['rows'] = rows;
    }
    if (action.send != null && !action.asks) {
      await _send(fillEditingTemplate(action.send, scope));
      return null;
    }
    return NativeEditingQuestion._(request, scope, null, info);
  });

  /// Runs a filled-in entry on the document that its dialog was opened for.
  Future<void> answer(NativeEditingQuestion question, Object? filled) =>
      run(() async {
        final info = document.info!, opened = question._opened;
        if (info.documentId != opened.documentId ||
            info.revision != opened.revision) {
          _refuse('창을 연 뒤 문서가 바뀌었습니다. 다시 열어 주세요.');
        }
        await _send(filled);
      });

  Map<String, Object?> _scope(NativeEditingRequest request, int page) {
    final selection = document.info!.selection!, object = request.object;
    final focus = selection['focus']! as Map;
    return {
      'page': page,
      'section': focus['section'],
      'selection': selection,
      'position': focus,
      'cells': cells?.endpoints ?? selection,
      'cellBlock': cells != null,
      // A new header may not be drawn on any page yet, so the caret can have no page.
      if (caret?['page'] != null) 'caretPage': caret!['page'],
      if (object != null) ...{
        'object': object.address,
        'hit': object.hit,
        'state': object.status,
      },
      if (request.objects.isNotEmpty)
        'objects': [for (final object in request.objects) object.address],
      if (request.row != null) 'row': request.row,
    };
  }

  Future<Map<String, Object?>> _ask(Object? template, Object? scope) {
    final request = fillEditingTemplate(template, scope)! as Map;
    return document.request(
      request['op']! as String,
      Map<String, Object?>.from(request)..remove('op'),
    );
  }

  /// A template without `op` is an editing command.
  Future<void> _send(Object? filled) async {
    final request = Map<String, Object?>.from(filled! as Map);
    if (request['command'] is String) {
      final result = await document.request('executeCommand', {
        'command': request,
      });
      preferredX = (result['preferredX'] as num?)?.toDouble();
      return;
    }
    final operation = request.remove('op')! as String;
    if (operation == 'setSelection') cells = null;
    await document.request(operation, request);
  }
}
