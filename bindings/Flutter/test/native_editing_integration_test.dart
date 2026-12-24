// The shared editing menu on a real Native worker.
// Opt in with flutter test --dart-define=RHWP_OWNER_LIBRARY=/absolute/owner.so
// --dart-define=RHWP_NATIVE_LIBRARY=/absolute/native.so followed by this file.
import 'dart:convert';

import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:rhwp_native_reference/rhwp_native_flutter.dart';

const _owner = String.fromEnvironment('RHWP_OWNER_LIBRARY');
const _native = String.fromEnvironment('RHWP_NATIVE_LIBRARY');
const _skip = _owner == '' || _native == ''
    ? 'Set RHWP_OWNER_LIBRARY and RHWP_NATIVE_LIBRARY.'
    : false;

/// Runs entries the way the menus do, with [texts] typed into the dialog.
class _Editor {
  _Editor(this.document, this.catalog)
    : controller = NativeEditorController(document);
  final NativeDocument document;
  final NativeEditingCatalog catalog;
  final NativeEditorController controller;

  Future<void> type(String text) => controller.setEditingValue(
    TextEditingValue(
      text: controller.value.text.replaceRange(
        controller.value.selection.start,
        controller.value.selection.end,
        text,
      ),
      selection: TextSelection.collapsed(
        offset: controller.value.selection.start + text.length,
      ),
    ),
  );

  NativeEditingAction action(String name) => catalog.actions[name]!;

  Future<NativeEditingForm?> run(
    String name, {
    Map<String, String> texts = const {},
    String? button,
    NativeEditingObject? object,
    List<NativeEditingObject> objects = const [],
    int row = 0,
  }) async {
    final action = this.action(name);
    expect(
      object == null
          ? controller.offers(action)
          : controller.offersOn(action, object, objects),
      isTrue,
      reason: name,
    );
    final request = NativeEditingRequest(
      name,
      object: object,
      objects: objects,
    );
    var question = await controller.start(action, request, page: 0);
    if (question?.rows case final rows?) {
      question = await controller.start(
        action,
        request.choosing(rows[row]),
        page: 0,
      );
    }
    if (question == null) return null;
    final form = NativeEditingForm(
      action,
      choices: catalog.choices,
      scope: question.scope,
    );
    for (final entry in texts.entries) {
      final index = form.fields.indexWhere((field) => field.key == entry.key);
      expect(index, isNonNegative, reason: '$name ${entry.key}');
      form.texts[index] = entry.value;
    }
    final template =
        action.send ??
        action.buttons.firstWhere((item) => item.label == button).send;
    await controller.answer(
      question,
      fillEditingTemplate(template, form.result()),
    );
    return form;
  }

  Future<Object?> ask(Map<String, Object?> query) async =>
      (await document.request('documentQuery', {'query': query}))['data'];

  Map<String, Object?> get focus =>
      Map<String, Object?>.from(document.info!.selection!['focus']! as Map);
}

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();

  Future<_Editor> open() async {
    final document = await NativeDocument.connect(
      await NativeOwnerTransport.connect(
        dispatcherLibrary: _owner,
        nativeLibrary: _native,
      ),
    );
    addTearDown(document.dispose);
    await document.newDocument();
    final editor = _Editor(document, await NativeEditingCatalog.load());
    addTearDown(editor.controller.dispose);
    await editor.controller.initialize();
    return editor;
  }

  setUp(() {
    String? text;
    TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger
        .setMockMethodCallHandler(SystemChannels.platform, (call) async {
          if (call.method == 'Clipboard.setData') {
            text = (call.arguments as Map)['text'] as String?;
          }
          return call.method == 'Clipboard.getData' ? {'text': text} : null;
        });
  });

  test('a header and a note are edited in place', skip: _skip, () async {
    final editor = await open(), controller = editor.controller;
    await editor.type('본문');
    await editor.run('header');
    expect(controller.story?.title, '머리말');
    await editor.type('위쪽 글');
    expect(controller.value.text, '위쪽 글');
    // Text actions of the body are not offered here.
    expect(controller.offers(editor.action('pageBreak')), isFalse);
    final caret = controller.caret!;
    await editor.run('leaveStory');
    expect(controller.story, isNull);
    expect(controller.value.text, '본문');

    // Two clicks on the header go back into it, and two on the body do not.
    double at(String key) => (caret[key]! as num).toDouble();
    expect(await controller.enterStory(0, at('x'), at('y') + 2), isTrue);
    expect(controller.story?.isHeaderFooter, isTrue);
    await editor.run('leaveStory');
    final body = controller.caret!;
    expect(
      await controller.enterStory(
        0,
        (body['x']! as num) + 200,
        (body['y']! as num) + 4,
      ),
      isFalse,
    );

    await editor.run('footnote');
    expect(controller.story?.title, '각주');
    await editor.type('주석 글');
    expect(controller.value.text, contains('주석 글'));
  });

  test('cells are dragged, merged and copied', skip: _skip, () async {
    final editor = await open(), controller = editor.controller;
    await editor.run('table', texts: {'rows': '2', 'columns': '3'});
    if (!controller.isInCell) await controller.command('moveRight');
    expect(controller.isInCell, isTrue);
    await editor.type('가');
    final first = controller.caret!;
    await controller.command(
      'navigateTableCell',
      arguments: {'direction': 'next'},
    );
    final second = controller.caret!;
    double at(Map<String, Object?> caret, String key) =>
        (caret[key]! as num).toDouble();
    await controller.point(0, at(first, 'x'), at(first, 'y') + 2);
    await controller.point(
      0,
      at(second, 'x') + 2,
      at(second, 'y') + 2,
      extend: true,
    );
    expect(controller.cells?.count, 2);
    expect(controller.rectangles, isNotEmpty);
    await editor.run('mergeCells');
    expect(controller.cells, isNull, reason: 'The table changed.');

    await controller.copyObject({'kind': 'table', 'position': editor.focus});
    await controller.command('moveDocumentEnd');
    await controller.paste();
    final page = utf8.decode(await controller.exportMarkup('html'));
    expect('<table'.allMatches(page).length, 2);
    final word = await controller.exportMarkup('docx');
    expect(utf8.decode(word.sublist(0, 2)), 'PK');
  });

  test('settings are read, changed and refused', skip: _skip, () async {
    final editor = await open(), controller = editor.controller;
    await editor.run('pageSetup', texts: {'marginLeft': '25'});
    final form = await editor.run('pageSetup', texts: {'marginRight': '20'});
    expect(
      form!.shown[form.fields.indexWhere((field) => field.key == 'marginLeft')],
      '25',
    );

    // A dialog opened before another edit does not overwrite it.
    final action = editor.action('pageSetup');
    final stale = await controller.start(
      action,
      const NativeEditingRequest('pageSetup'),
      page: 0,
    );
    await editor.type('글');
    await expectLater(
      controller.answer(stale!, {'command': 'splitParagraph'}),
      throwsA(
        isA<NativeCallException>().having(
          (error) => error.message,
          'message',
          contains('다시 열어 주세요'),
        ),
      ),
    );
    // A refused entry leaves the editor usable.
    await editor.type('쓰기');
    expect(controller.value.text, '글쓰기');
  });

  test('shapes are grouped and pictures inserted', skip: _skip, () async {
    final editor = await open(), controller = editor.controller;
    await editor.type('앞');
    await editor.run('shape');
    await controller.command('moveDocumentEnd');
    await editor.run('shape');
    final objects = <NativeEditingObject>[];
    // Both shapes are at the top of the page, and each lookup is a round trip.
    for (var y = 60.0; y < 500 && objects.length < 2; y += 40) {
      for (var x = 60.0; x < 700 && objects.length < 2; x += 40) {
        final object = await controller.objectAt(0, x, y);
        if (object != null && !objects.any(object.isSame)) objects.add(object);
      }
    }
    expect(objects, hasLength(2));
    await editor.run('group', object: objects.first, objects: objects);
    expect(objects.first.isCurrent(editor.document.info), isFalse);

    await controller.command('moveDocumentStart');
    await controller.insertPicture(
      base64Decode(
        'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGP4z8DwHwAFAAH/iZk9HQAAAABJRU5ErkJggg==',
      ),
    );
    await controller.pasteHtml('<table><tr><td>칸</td></tr></table>');
    final page = utf8.decode(await controller.exportMarkup('html'));
    expect(page, contains('<img'));
    expect(page, contains('칸'));
  });

  test('up and down keep the column', skip: _skip, () async {
    final editor = await open(), controller = editor.controller;
    await editor.type('긴 문단의 글');
    await controller.command('splitParagraph');
    await editor.type('짧');
    await controller.command('splitParagraph');
    await editor.type('다시 긴 문단');
    await controller.command('moveUp');
    await controller.command('moveUp');
    expect(editor.focus['paragraph'], 0);
    expect(editor.focus['scalarOffset'], greaterThan(3));
  });
}
