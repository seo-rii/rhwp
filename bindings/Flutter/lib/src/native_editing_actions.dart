import 'dart:convert';

import 'package:flutter/services.dart';

/// The editing menu shared by the desktop apps: `apps/Shared/editing-actions.json`.
///
/// Each entry says what to read, which values to ask for and which command to
/// send. This file only fills in values; it draws nothing and sends nothing.
/// `editing-actions.cases.json` holds cases every app checks.
class NativeEditingCatalog {
  NativeEditingCatalog(Map<String, Object?> json)
    : choices = Map<String, Object?>.from(json['choices']! as Map),
      menus = {
        for (final menu in json['menus']! as List)
          (menu as Map)['id']! as String: (
            label: menu['label']! as String,
            actions: List<String?>.from(menu['actions']! as List),
          ),
      },
      actions = {
        for (final entry in (json['actions']! as Map).entries)
          entry.key as String: NativeEditingAction(
            Map<String, Object?>.from(entry.value as Map),
          ),
      };

  final Map<String, Object?> choices;

  /// Entry names in order; null separates groups.
  final Map<String, ({String label, List<String?> actions})> menus;
  final Map<String, NativeEditingAction> actions;

  static const asset =
      'packages/rhwp_native_reference/assets/editing-actions.json';
  static Future<NativeEditingCatalog>? _shared;

  static Future<NativeEditingCatalog> load() => _shared ??= rootBundle
      .loadString(asset, cache: false)
      .then(
        (text) => NativeEditingCatalog(
          Map<String, Object?>.from(jsonDecode(text) as Map),
        ),
      );
}

typedef NativeEditingButton = ({String label, Object? send, bool destructive});

class NativeEditingAction {
  NativeEditingAction(this._json)
    : fields = _fields(_json['fields']),
      extra = _fields(_json['extra']),
      buttons = [
        for (final button in (_json['buttons'] as List?) ?? const [])
          (
            label: (button as Map)['label']! as String,
            send: button['send'],
            destructive: button['destructive'] == true,
          ),
      ];

  static List<NativeEditingField> _fields(Object? json) => [
    for (final field in (json as List?) ?? const [])
      NativeEditingField(Map<String, Object?>.from(field as Map)),
  ];

  final Map<String, Object?> _json;
  final List<NativeEditingField> fields;

  /// Steers the command and is not part of the edited object.
  final List<NativeEditingField> extra;
  final List<NativeEditingButton> buttons;

  String get label => _json['label']! as String;
  String get title =>
      label.endsWith('…') ? label.substring(0, label.length - 1) : label;
  List<String> get keys => List<String>.from((_json['keys'] as List?) ?? []);
  String get needs => _json['needs']! as String;
  String get capability => _json['capability']! as String;

  /// The entry applies only where this scope path holds a value.
  String? get when => _json['when'] as String?;
  Object? get read => _json['read'];
  String? get at => _json['at'] as String?;

  /// Told to the user when the object at [at] does not exist.
  String? get missing => _json['missing'] as String?;
  Object? get send => _json['send'];
  String? get done => _json['done'] as String?;
  ({Object? read, String rows, List<String> label, String empty})? get pick {
    final pick = _json['pick'] as Map?;
    return pick == null
        ? null
        : (
            read: pick['read'],
            rows: pick['rows']! as String,
            label: List<String>.from(pick['label']! as List),
            empty: pick['empty']! as String,
          );
  }

  /// One text input for each row of a list, such as every form field.
  ({String rows, String id, String label, String value, String empty})?
  get repeated {
    final repeated = _json['repeat'] as Map?;
    return repeated == null
        ? null
        : (
            rows: repeated['rows']! as String,
            id: repeated['id']! as String,
            label: repeated['label']! as String,
            value: repeated['value']! as String,
            empty: repeated['empty']! as String,
          );
  }

  bool get asks => fields.isNotEmpty || extra.isNotEmpty || repeated != null;

  bool accepts(Object? scope) {
    final path = when;
    if (path == null) return true;
    final value = _walk(scope, path);
    return value != _missing && value != null && value != false;
  }

  /// Only the changed rows are sent.
  List<Object?> filled(List<Object?> rows, List<String> texts) {
    final repeated = this.repeated!;
    final changed = [
      for (final (index, row) in rows.indexed)
        if (_text(_walk(row, repeated.value)) != texts[index])
          {repeated.id: editingPath(row, repeated.id), 'value': texts[index]},
    ];
    if (changed.isEmpty) throw const NativeEditingValueMissing();
    return changed;
  }

  /// Text of a listed row, such as "작성자 · 메모".
  static String rowLabel(Object? row, List<String> paths) {
    final parts = [
      for (final path in paths)
        if (editingPath(row, path) case final value?)
          '$value'.trim().replaceAll('\n', ' '),
    ].where((part) => part.isNotEmpty);
    return parts.isEmpty ? '이름 없음' : parts.join(' · ');
  }
}

String _text(Object? value) => value is String ? value : '';

const _missing = Object();

Object? _walk(Object? value, String path) {
  for (final part in path.isEmpty ? const <String>[] : path.split('.')) {
    final index = int.tryParse(part);
    if (value is List && index != null && index >= 0 && index < value.length) {
      value = value[index];
    } else if (value is Map && value.containsKey(part)) {
      value = value[part];
    } else {
      return _missing;
    }
  }
  return value;
}

/// Follows a dotted path; a number indexes a list. Null when nothing is there.
Object? editingPath(Object? value, String path) {
  final found = _walk(value, path);
  return identical(found, _missing) ? null : found;
}

Object? _copy(Object? value) => switch (value) {
  Map() => <String, Object?>{
    for (final entry in value.entries) entry.key as String: _copy(entry.value),
  },
  List() => <Object?>[for (final item in value) _copy(item)],
  _ => value,
};

/// Writes a dotted path, creating lists for numbers. `*` writes all language slots.
void _store(Object root, String path, Object? value) {
  final cut = path.indexOf('.');
  final head = cut < 0 ? path : path.substring(0, cut);
  final rest = cut < 0 ? '' : path.substring(cut + 1);
  bool isIndex(String text) =>
      text.startsWith('*') || int.tryParse(text.split('.').first) != null;
  for (final part in head == '*' ? List.generate(7, (i) => '$i') : [head]) {
    final Object key;
    Object? current;
    if (root is List) {
      final index = int.parse(part);
      while (root.length <= index) {
        root.add(null);
      }
      key = index;
      current = root[index];
    } else {
      key = part;
      current = (root as Map)[part];
    }
    if (rest.isEmpty) {
      current = _copy(value);
    } else {
      current ??= isIndex(rest) ? <Object?>[] : <String, Object?>{};
      _store(current, rest, value);
    }
    if (root is List) {
      root[key as int] = current;
    } else {
      (root as Map)[key] = current;
    }
  }
}

/// A `$path` had nothing to send, for example because no value was changed.
class NativeEditingValueMissing implements Exception {
  const NativeEditingValueMissing();
  @override
  String toString() => '바꿀 내용이 없습니다.';
}

bool _isBlank(Object? value) =>
    value == null || value == '' || value is Map && value.isEmpty;

/// Fills `$path` strings. `$path?` drops the key when the value is missing or empty.
Object? fillEditingTemplate(Object? template, Object? scope) {
  final filled = _fill(template, scope);
  return identical(filled, _missing) ? null : filled;
}

Object? _fill(Object? template, Object? scope) {
  switch (template) {
    case final String text when text.startsWith(r'$'):
      if (text.endsWith('?')) {
        final value = _walk(scope, text.substring(1, text.length - 1));
        return _isBlank(value) ? _missing : value;
      }
      final value = _walk(scope, text.substring(1));
      if (identical(value, _missing) ||
          text.startsWith(r'$changes') &&
              (_isBlank(value) || value is List && value.isEmpty)) {
        throw const NativeEditingValueMissing();
      }
      return value;
    case Map():
      return <String, Object?>{
        for (final entry in template.entries)
          if (_fill(entry.value, scope) case final value
              when !identical(value, _missing))
            entry.key as String: value,
      };
    case List():
      return [for (final item in template) fillEditingTemplate(item, scope)];
    default:
      return template;
  }
}

enum NativeEditingInput { text, lines, number, check, choice, color, chart }

class NativeEditingField {
  NativeEditingField(this._json)
    : kind = NativeEditingInput.values.byName(_json['type']! as String);

  final Map<String, Object?> _json;
  final NativeEditingInput kind;
  String get key => _json['key']! as String;
  String get label => _json['label']! as String;
  num? get min => _json['min'] as num?;
  num? get max => _json['max'] as num?;

  /// Left out of the dialog when the object has no such value.
  bool get _optional => _json['optional'] == true;
  bool get _keepsEmptyText =>
      kind == NativeEditingInput.text || kind == NativeEditingInput.lines;

  /// Engine units in one unit of the input. Text stands for millimetres.
  double get _scale => switch (_json['unit']) {
    final num unit => unit.toDouble(),
    null => 1,
    _ => 7200 / 25.4,
  };

  /// The stored value and the text of each choice.
  List<(Object?, String)> items(Map<String, Object?> shared) {
    final own = _json['choices'];
    return [
      for (final item in (own is String ? shared[own] : own) as List? ?? [])
        ((item as List)[0], item[1]! as String),
    ];
  }

  /// The text an input starts with. Mixed and missing values start empty.
  String _show(Object? value, Map<String, Object?> choices, Object? scope) {
    if (kind == NativeEditingInput.choice) {
      final index = items(
        choices,
      ).indexWhere((item) => _same(fillEditingTemplate(item.$1, scope), value));
      return index < 0 ? '' : '$index';
    }
    if (value == null) return '';
    switch (kind) {
      case NativeEditingInput.check:
        return '${value == true}';
      case NativeEditingInput.number:
        final text = ((value as num) / _scale)
            .toStringAsFixed(2)
            .replaceFirst(RegExp(r'\.?0+$'), '');
        return text.isEmpty || text == '-0' ? '0' : text;
      case NativeEditingInput.chart:
        return _showChart(value);
      default:
        return _text(value);
    }
  }

  Object? _parse(
    String text,
    Map<String, Object?> choices,
    Object? scope,
    Object? original,
  ) {
    switch (kind) {
      case NativeEditingInput.choice:
        final listed = items(choices), index = int.tryParse(text) ?? -1;
        if (index < 0 || index >= listed.length) return _missing;
        return fillEditingTemplate(listed[index].$1, scope);
      case NativeEditingInput.check:
        return text == 'true';
      case NativeEditingInput.number:
        final number = RegExp(r'^-?[0-9]+(\.[0-9]+)?$').hasMatch(text)
            ? double.parse(text)
            : double.nan;
        if (!number.isFinite ||
            number < (min ?? number) ||
            number > (max ?? number)) {
          return _missing;
        }
        // Halves round away from zero, as they do in the other apps.
        return (number * _scale).round();
      case NativeEditingInput.color:
        return RegExp(r'^#[0-9A-Fa-f]{6}$').hasMatch(text) ? text : _missing;
      case NativeEditingInput.chart:
        return _parseChart(text, original);
      case NativeEditingInput.text || NativeEditingInput.lines:
        return text;
    }
  }

  static bool _same(Object? a, Object? b) =>
      a.runtimeType == b.runtimeType && jsonEncode(a) == jsonEncode(b);

  /// A chart is one table: series names in the first row, then a label and values per row.
  static String _showChart(Object value) {
    final series = (editingPath(value, 'series') as List?) ?? const [];
    final count = series
        .map((item) => ((editingPath(item, 'values') as List?) ?? []).length)
        .fold(0, (a, b) => a > b ? a : b);
    return [
      ['', for (final item in series) _text(editingPath(item, 'name'))],
      for (var row = 0; row < count; row++)
        [
          _text(editingPath(value, 'labels.$row') ?? '${row + 1}'),
          for (final item in series) _text(editingPath(item, 'values.$row')),
        ],
    ].map((row) => row.join('\t')).join('\n');
  }

  static Object? _parseChart(String text, Object? original) {
    final rows = [
      for (final line in text.replaceFirst(RegExp(r'\n+$'), '').split('\n'))
        line.split('\t'),
    ];
    final width = rows.first.length;
    if (width < 2 ||
        rows.length < 2 ||
        rows.any((row) => row.length != width)) {
      return _missing;
    }
    final labels = editingPath(original, 'labels') as List?;
    return {
      'series': [
        for (var column = 1; column < width; column++)
          {
            // A series without a name keeps none; the chart numbers it by itself.
            'name':
                editingPath(original, 'series.${column - 1}') != null &&
                    editingPath(original, 'series.${column - 1}.name') == null
                ? null
                : rows.first[column],
            'values': [for (final row in rows.skip(1)) row[column]],
          },
      ],
      if (labels != null && labels.isNotEmpty)
        'labels': [for (final row in rows.skip(1)) row.first],
    };
  }
}

/// The text of one input cannot be used.
class NativeEditingInvalidValue implements Exception {
  const NativeEditingInvalidValue(this.field);
  final NativeEditingField field;
  @override
  String toString() => field.min == null || field.max == null
      ? '‘${field.label}’의 값을 확인해 주세요.'
      : '‘${field.label}’에는 ${field.min}~${field.max} 사이의 수를 넣어 주세요.';
}

/// One dialog. [texts] starts as shown to the user and is what the user may change.
class NativeEditingForm {
  factory NativeEditingForm(
    NativeEditingAction action, {
    required Map<String, Object?> choices,
    required Map<String, Object?> scope,
  }) {
    final base =
        (action.at == null
            ? action._json['base']
            : editingPath(scope, action.at!)) ??
        const <String, Object?>{};
    final own = [
      for (final field in action.fields)
        if (!field._optional || !identical(_walk(base, field.key), _missing))
          field,
    ];
    final fields = [...own, ...action.extra];
    final initial = [
      for (final field in fields)
        switch (field._json['at'] as String? ?? field.key) {
              final at when at.startsWith(r'$') => editingPath(
                scope,
                at.substring(1),
              ),
              final at => editingPath(base, at),
            } ??
            fillEditingTemplate(field._json['value'], scope),
    ];
    return NativeEditingForm._(
      choices,
      scope,
      base,
      own.length,
      List.unmodifiable(fields),
      initial,
      [
        for (final (index, field) in fields.indexed)
          field._show(initial[index], choices, scope),
      ],
    );
  }
  NativeEditingForm._(
    this._choices,
    this._scope,
    this._base,
    this._extraFrom,
    this.fields,
    this._initial,
    this.shown,
  ) : texts = [...shown];

  final Map<String, Object?> _choices, _scope;
  final Object _base;
  final int _extraFrom;
  final List<Object?> _initial;
  final List<NativeEditingField> fields;
  final List<String> shown;
  final List<String> texts;

  /// The scope with `values`, `changes` and `merged`.
  /// Text left as shown keeps the exact value it came from.
  Map<String, Object?> result() {
    final values = <String, Object?>{}, changes = <String, Object?>{};
    final merged = _copy(_base)!;
    for (final (index, field) in fields.indexed) {
      final text = texts[index], changed = text != shown[index];
      Object? value = _initial[index];
      if (changed && (text.isNotEmpty || field._keepsEmptyText)) {
        value = field._parse(text, _choices, _scope, value);
        if (identical(value, _missing)) throw NativeEditingInvalidValue(field);
      } else if (changed) {
        continue; // An input emptied by the user asks for nothing.
      } else if (value == null) {
        if (field._keepsEmptyText) _store(values, field.key, '');
        continue;
      }
      _store(values, field.key, value);
      if (index >= _extraFrom) continue;
      _store(merged, field.key, value);
      if (!changed) continue;
      _store(changes, field.key, value);
      for (final entry in (field._json['with'] as Map? ?? const {}).entries) {
        _store(changes, entry.key as String, entry.value);
      }
    }
    return {..._scope, 'values': values, 'changes': changes, 'merged': merged};
  }
}
