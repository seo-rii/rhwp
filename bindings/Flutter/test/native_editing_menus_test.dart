import 'package:flutter/gestures.dart';
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:rhwp_native_reference/rhwp_native_flutter.dart';

import 'native_document_view_test.dart' show pumpUntil;
import 'native_editor_view_test.dart' show ViewTransport;

/// Answers what the editing menu reads and records what it sends.
class EditingTransport extends ViewTransport {
  EditingTransport() {
    capabilities.addAll({
      'createTable': true,
      'pageSetup': true,
      'storyTextEditing': true,
      'objectArrange': true,
      'wordEditing': true,
      'insertTextControls': true,
      'tabKeyCommands': true,
      'referenceEditing': true,
    });
  }
  Map<String, Object?>? shape;
  bool refuse = false;

  static const _reads = {'documentQuery', 'pictureObjectAt', 'headerFooter'};

  List<Map> get edits => [
    for (final request in requests)
      if (request['op'] == 'executeCommand') request['command']! as Map,
  ];

  @override
  Future<Map<String, Object?>> hostRequest(
    Map<String, Object?> request, {
    Uint8List? data,
  }) async {
    final command = request['command'];
    final op = command is Map ? command['op'] : null;
    final refused = refuse && op == 'executeCommand';
    if (!_reads.contains(op) && !refused) {
      return super.hostRequest(request, data: data);
    }
    requests.add(Map<String, Object?>.from(command as Map));
    final id = ++serial;
    completions.add({
      'ok': !refused,
      'requestId': id,
      if (refused) ...{'code': 'invalidArgument', 'error': '표를 넣을 수 없습니다.'},
      if (op == 'pictureObjectAt' && shape != null) 'shape': shape,
      if (op == 'documentQuery') 'data': {'canOrder': true},
      if (op == 'headerFooter') 'headerFooter': {'bounds': null},
    });
    return {'ok': true, 'requestId': id};
  }
}

void main() {
  late EditingTransport transport;
  late NativeDocument document;
  late NativeEditingHost host;

  /// The test page is 4 by 4 at the top of the view.
  Offset onPage(WidgetTester tester) =>
      tester.getRect(find.byType(NativeEditorView)).topCenter +
      const Offset(0, 2);

  Future<void> open(WidgetTester tester) async {
    transport = EditingTransport();
    document = await NativeDocument.connect(transport);
    final opened = document.newDocument();
    await pumpUntil(tester, () => document.info != null);
    await opened;
    final catalog = await tester.runAsync(NativeEditingCatalog.load);
    host = NativeEditingHost(catalog!, visiblePage: () => 0);
    await tester.pumpWidget(
      MaterialApp(
        home: Scaffold(
          body: Column(
            children: [
              NativeEditingMenuBar(host: host),
              Expanded(
                child: NativeEditorView(document: document, editing: host),
              ),
            ],
          ),
        ),
      ),
    );
    await pumpUntil(tester, () => host.editor?.ready == true);
    await tester.tapAt(onPage(tester));
    await pumpUntil(tester, () => tester.testTextInput.hasAnyClients);
    await pumpUntil(tester, () => host.editor!.pending == 0);
    await tester.pump();
  }

  Future<void> close(WidgetTester tester) async {
    await tester.pumpWidget(const SizedBox.shrink());
    await tester.pump(const Duration(milliseconds: 400));
    host.dispose();
    await tester.runAsync(document.dispose);
    expect(tester.takeException(), isNull);
  }

  testWidgets('a menu entry asks for values and sends them', (tester) async {
    await open(tester);
    await tester.tap(find.text('입력'));
    await tester.pumpAndSettle();
    await tester.ensureVisible(find.text('표 만들기…'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('표 만들기…'));
    await pumpUntil(tester, () => find.text('확인').evaluate().isNotEmpty);
    await tester.pumpAndSettle();

    // A value out of range keeps the dialog open and sends nothing.
    await tester.enterText(find.widgetWithText(TextField, '줄 수'), '0');
    await tester.tap(find.text('확인'));
    await tester.pump();
    expect(find.text('‘줄 수’에는 1~200 사이의 수를 넣어 주세요.'), findsOneWidget);
    expect(transport.edits, isEmpty);

    // So does an edit that the document refuses.
    await tester.enterText(find.widgetWithText(TextField, '줄 수'), '3');
    transport.refuse = true;
    await tester.tap(find.text('확인'));
    await pumpUntil(
      tester,
      () => find.text('표를 넣을 수 없습니다.').evaluate().isNotEmpty,
    );
    transport.refuse = false;
    await tester.tap(find.text('확인'));
    await pumpUntil(tester, () => find.text('확인').evaluate().isEmpty);
    expect(transport.edits.last, {
      'command': 'createTable',
      'rows': 3,
      'columns': 2,
    });
    await close(tester);
  });

  testWidgets('entries that cannot run at the caret are disabled', (
    tester,
  ) async {
    await open(tester);
    await tester.tap(find.text('쪽'));
    await tester.pumpAndSettle();
    MenuItemButton entry(String label) =>
        tester.widget(find.widgetWithText(MenuItemButton, label));
    expect(entry('머리말 편집').enabled, isTrue);
    expect(entry('본문으로 돌아가기').enabled, isFalse);
    // The library of this test cannot draw a page border.
    expect(find.text('쪽 테두리/배경…'), findsNothing);
    await tester.tap(find.text('쪽'));
    await tester.pumpAndSettle();
    await close(tester);
  });

  testWidgets('keys move by word, type a tab and run entries', (tester) async {
    await open(tester);
    Future<void> press(
      LogicalKeyboardKey key, {
      LogicalKeyboardKey? modifier,
      required Object? sends,
    }) async {
      transport.requests.clear();
      if (modifier != null) await tester.sendKeyDownEvent(modifier);
      await tester.sendKeyEvent(key);
      if (modifier != null) await tester.sendKeyUpEvent(modifier);
      await pumpUntil(tester, () => transport.edits.isNotEmpty);
      await pumpUntil(tester, () => host.editor!.pending == 0);
      expect(transport.edits.single, sends);
    }

    const control = LogicalKeyboardKey.controlLeft;
    await press(
      LogicalKeyboardKey.arrowRight,
      modifier: control,
      sends: {'command': 'moveWordRight', 'extendSelection': false},
    );
    await press(
      LogicalKeyboardKey.backspace,
      modifier: control,
      sends: {'command': 'deleteWordBackward'},
    );
    await press(
      LogicalKeyboardKey.tab,
      sends: {'command': 'insertTextControl', 'control': 'tab'},
    );
    await press(
      LogicalKeyboardKey.enter,
      modifier: LogicalKeyboardKey.shiftLeft,
      sends: {'command': 'insertTextControl', 'control': 'lineBreak'},
    );
    transport.capabilities['pageLayoutCommands'] = true;
    await press(
      LogicalKeyboardKey.enter,
      modifier: control,
      sends: host.catalog.actions['pageBreak']!.send,
    );
    await close(tester);
  });

  testWidgets('a second click opens a note before it selects a word', (
    tester,
  ) async {
    await open(tester);
    await tester.pump(const Duration(seconds: 1));
    transport.requests.clear();
    final place = onPage(tester);
    final mouse = TestPointer(9, PointerDeviceKind.mouse);
    for (final time in const [
      Duration(seconds: 1),
      Duration(milliseconds: 1200),
    ]) {
      await tester.sendEventToBinding(mouse.down(place, timeStamp: time));
      await tester.sendEventToBinding(mouse.up(timeStamp: time));
    }
    await pumpUntil(tester, () => transport.edits.isNotEmpty);
    expect(
      transport.requests
          .where((request) => request['op'] == 'hitTest')
          .map((request) => request['headerFooter']),
      [null, true, null],
    );
    expect(transport.edits.single, containsPair('unit', 'word'));
    await close(tester);
  });

  testWidgets('an object has its own menu', (tester) async {
    await open(tester);
    transport.shape = {
      'address': {'section': 0, 'paragraph': 0, 'control': 1},
    };
    Future<void> openMenu() async {
      await tester.tapAt(
        onPage(tester),
        buttons: kSecondaryMouseButton,
        kind: PointerDeviceKind.mouse,
      );
      await pumpUntil(
        tester,
        () => find.byType(PopupMenuDivider).evaluate().isNotEmpty,
      );
      await tester.pumpAndSettle();
    }

    await openMenu();
    expect(find.text('맨 앞으로'), findsOneWidget);
    expect(find.text('붙여넣기'), findsNothing);
    await tester.tap(find.text('묶을 개체로 고르기'));
    await tester.pumpAndSettle();
    expect(host.notice, contains('1개'));

    transport.requests.clear();
    await openMenu();
    expect(find.text('묶을 개체에서 빼기'), findsOneWidget);
    // One object alone cannot be grouped.
    expect(find.text('고른 개체 묶기'), findsNothing);
    await tester.tap(find.text('맨 앞으로'));
    await pumpUntil(tester, () => transport.edits.isNotEmpty);
    expect(transport.edits.single['command'], 'arrangeObjects');
    await pumpUntil(tester, () => host.editor!.pending == 0);
    await close(tester);
  });
}
