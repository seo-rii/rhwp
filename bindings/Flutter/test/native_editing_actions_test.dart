import 'dart:convert';
import 'dart:io';

import 'package:flutter_test/flutter_test.dart';
import 'package:rhwp_native_reference/src/native_editing_actions.dart';

Map<String, Object?> _json(Object? value) =>
    Map<String, Object?>.from(value! as Map);

/// The apps evaluate the same cases, so a difference shows up as one failing case.
void main() {
  final cases = _json(
    jsonDecode(
      File('../../apps/Shared/editing-actions.cases.json').readAsStringSync(),
    ),
  );

  test('the bundled menu is the shared one', () {
    expect(
      File('assets/editing-actions.json').readAsBytesSync(),
      File('../../apps/Shared/editing-actions.json').readAsBytesSync(),
      reason: 'Copy apps/Shared/editing-actions.json to assets/.',
    );
  });

  test('every shared entry can be read', () async {
    TestWidgetsFlutterBinding.ensureInitialized();
    final catalog = await NativeEditingCatalog.load();
    expect(catalog.actions.length, greaterThan(80));
    for (final menu in catalog.menus.values) {
      expect(catalog.actions.keys, containsAll(menu.actions.nonNulls));
    }
    for (final entry in catalog.actions.entries) {
      final action = entry.value;
      expect(
        (action.send == null) != action.buttons.isEmpty,
        isTrue,
        reason: entry.key,
      );
      expect(action.needs, isNotEmpty);
      expect(action.capability, isNotEmpty);
      for (final field in [...action.fields, ...action.extra]) {
        if (field.kind == NativeEditingInput.choice) {
          expect(field.items(catalog.choices), isNotEmpty, reason: entry.key);
        }
      }
    }
  });

  test('templates follow the shared cases', () {
    for (final item in cases['evaluate']! as List) {
      final json = _json(item);
      Object? run() => fillEditingTemplate(json['template'], json['scope']);
      json['missing'] == true
          ? expect(
              run,
              throwsA(isA<NativeEditingValueMissing>()),
              reason: '$json',
            )
          : expect(run(), json['result'], reason: '$json');
    }
  });

  test('forms follow the shared cases', () {
    for (final item in cases['forms']! as List) {
      final json = _json(item);
      final form = NativeEditingForm(
        NativeEditingAction({'label': '', ..._json(json['action'])}),
        choices: _json(cases['choices']),
        scope: _json(json['scope']),
      );
      final keys = [for (final field in form.fields) field.key];
      expect(Map.fromIterables(keys, form.shown), json['shown']);
      for (final entry in _json(json['input']).entries) {
        form.texts[keys.indexOf(entry.key)] = entry.value! as String;
      }
      if (json['invalid'] != null) {
        expect(
          form.result,
          throwsA(
            isA<NativeEditingInvalidValue>().having(
              (error) => error.field.label,
              'label',
              json['invalid'],
            ),
          ),
        );
        continue;
      }
      final result = form.result();
      for (final key in ['values', 'changes', 'merged']) {
        expect(result[key], json[key], reason: '$key of $json');
      }
    }
  });
}
