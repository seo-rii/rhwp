import 'dart:io';

import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:rhwp_mobile/main.dart';
import 'package:rhwp_mobile/mobile_documents.dart';
import 'package:rhwp_mobile/mobile_header_footer.dart';
import 'package:rhwp_native_reference/rhwp_native_flutter.dart';

const _owner = String.fromEnvironment('RHWP_OWNER_LIBRARY');
const _native = String.fromEnvironment('RHWP_NATIVE_LIBRARY');

class _Documents extends MobileDocuments {
  const _Documents(this.directory);

  final Directory directory;

  @override
  Future<Directory> dataDirectory() async => directory;

  @override
  Future<({String path, String name})?> takePending() async => null;

  @override
  void watchOpenRequests(void Function()? onAvailable) {}
}

Future<void> _waitFor(WidgetTester tester, bool Function() ready) async {
  for (var attempt = 0; attempt < 300 && !ready(); attempt++) {
    await tester.pump(const Duration(milliseconds: 16));
    await tester.runAsync(
      () => Future<void>.delayed(const Duration(milliseconds: 8)),
    );
  }
  expect(
    ready(),
    isTrue,
    reason: tester
        .widgetList<Text>(find.byType(Text))
        .map((text) => text.data)
        .join('\n'),
  );
}

Future<T> _documentResult<T>(WidgetTester tester, Future<T> operation) async {
  var done = false;
  final result = operation.whenComplete(() => done = true);
  await _waitFor(tester, () => done);
  return result;
}

Finder _enabledMenu(String label) => find
    .byWidgetPredicate(
      (widget) =>
          widget is PopupMenuButton &&
          widget.enabled &&
          widget.tooltip == label,
    )
    .hitTestable();

const _source = NativeDocumentInfo(2, 3, 4, 1, details: {'editing': true});

MobilePageContentEdit _header({Map<String, num>? bounds}) =>
    MobilePageContentEdit.fromReply(MobilePageContentArea.header, 0, _source, {
      'kind': 'headerFooter',
      'target': _source.target,
      'headerFooter': {
        'section': 1,
        'applyTo': 2,
        'bounds': ?bounds,
        'paragraphs': [
          {'text': '필드', 'editable': false},
          {'text': '기존 글', 'editable': true},
        ],
      },
    });

void main() {
  test('legacy menu accepts absent bounds without an in-page hit area', () {
    final edit = _header();
    expect(edit.bounds, isNull);
    expect(edit.scope, '2구역 · 홀수 쪽');
    expect(edit.matches(const NativeDocumentInfo(2, 3, 4, 1)), isTrue);
    expect(edit.matches(const NativeDocumentInfo(2, 3, 5, 1)), isFalse);
    expect(edit.matches(const NativeDocumentInfo(2, 4, 4, 1)), isFalse);
    expect(edit.matches(const NativeDocumentInfo(3, 3, 4, 1)), isFalse);
  });

  testWidgets('inline editor preserves protected paragraphs', (tester) async {
    final edit = _header(
      bounds: {'x': 10, 'y': 12, 'width': 300, 'height': 45},
    );
    await tester.pumpWidget(
      MaterialApp(
        home: Scaffold(body: MobilePageContentField(edit: edit)),
      ),
    );
    expect(tester.widget<TextField>(find.byType(TextField)).readOnly, isFalse);
    await tester.enterText(find.byType(TextField), '새 글\n다음 줄');
    edit.update(0, '보호된 문단에 쓸 수 없음');
    expect(edit.command(), {
      'command': 'setHeaderFooterText',
      'section': 1,
      'isHeader': true,
      'applyTo': 2,
      'paragraphs': [
        {'paragraph': 1, 'text': '새 글\n다음 줄'},
      ],
    });
  });

  test('text watermark uses a single line and clears only when emptied', () {
    final edit = MobilePageContentEdit.fromReply(
      MobilePageContentArea.watermark,
      0,
      _source,
      {
        'kind': 'watermark',
        'target': _source.target,
        'watermark': {
          'section': 1,
          'text': '검토용',
          'bounds': {'x': 10, 'y': 340, 'width': 400, 'height': 50},
        },
      },
    );
    expect(edit.command(), isNull);
    expect(edit.bounds, const Rect.fromLTWH(10, 340, 400, 50));
    edit.update(0, '줄\n바꿈');
    expect(edit.command, throwsFormatException);
    edit.update(0, '가' * 65);
    expect(edit.command, throwsFormatException);
    edit.update(0, '');
    expect(edit.command(), {
      'command': 'setWatermark',
      'section': 1,
      'text': '',
    });
  });

  testWidgets(
    'mobile page modes apply, cancel, undo, and reopen HWP and HWPX',
    (tester) async {
      tester.view.physicalSize = const Size(430, 880);
      tester.view.devicePixelRatio = 1;
      addTearDown(tester.view.resetPhysicalSize);
      addTearDown(tester.view.resetDevicePixelRatio);
      final directory = (await tester.runAsync(
        () => Directory.systemTemp.createTemp('rhwp-mobile-page-content-'),
      ))!;
      Future<NativeWorkerTransport> connect() => NativeOwnerTransport.connect(
        dispatcherLibrary: _owner,
        nativeLibrary: _native,
      );
      NativeDocument? opened;
      try {
        await tester.pumpWidget(
          MobileApp(connect: connect, documents: _Documents(directory)),
        );
        final files = _enabledMenu('파일');
        await _waitFor(tester, () => files.evaluate().isNotEmpty);
        await tester.tap(files);
        await tester.pumpAndSettle();
        await tester.tap(find.text('새 문서'));
        final view = find.byType(NativePagedDocumentView);
        final ready = find.byKey(const ValueKey('nativeViewportReady'));
        await _waitFor(tester, () => ready.evaluate().isNotEmpty);
        final document = tester.widget<NativePagedDocumentView>(view).document;
        opened = document;
        expect(document.transport.capabilities['headerFooterEdit'], isTrue);
        expect(document.transport.capabilities['watermarkEdit'], isTrue);

        const fieldKey = ValueKey('mobilePageContent.input-0');
        final field = find.byKey(fieldKey);
        Future<void> openMode(
          MobilePageContentArea area,
          NativePageOverlayPlacement placement,
        ) async {
          final menu = _enabledMenu('편집');
          await _waitFor(tester, () => menu.evaluate().isNotEmpty);
          await tester.tap(menu);
          await tester.pump();
          await tester.pump(const Duration(milliseconds: 350));
          final entry = find.text(area.label);
          await tester.ensureVisible(entry);
          await tester.tap(entry);
          await _waitFor(tester, () => field.evaluate().isNotEmpty);
          final overlay = tester
              .widget<NativePagedDocumentView>(view)
              .pageOverlay;
          expect(overlay?.page, 0);
          expect(overlay?.bounds, isNotNull);
          expect(overlay?.placement, placement);
          expect(find.byType(AlertDialog), findsNothing);
        }

        for (final (area, placement, text) in [
          (
            MobilePageContentArea.header,
            NativePageOverlayPlacement.top,
            '한글 머리말\n다음 줄',
          ),
          (
            MobilePageContentArea.footer,
            NativePageOverlayPlacement.bottom,
            '한글 꼬리말',
          ),
          (
            MobilePageContentArea.watermark,
            NativePageOverlayPlacement.center,
            '검토용',
          ),
        ]) {
          await openMode(area, placement);
          await tester.enterText(field, text);
          final revision = document.info!.revision;
          await tester.tap(find.text('적용'));
          await _waitFor(
            tester,
            () =>
                document.info!.revision > revision && field.evaluate().isEmpty,
          );
        }
        await openMode(
          MobilePageContentArea.watermark,
          NativePageOverlayPlacement.center,
        );
        await tester.enterText(field, '적용하지 않음');
        await tester.tap(find.text('취소'));
        await tester.pump();
        expect(field, findsNothing);

        Future<List<String>> paragraphs(bool isHeader) async {
          final reply = await _documentResult(
            tester,
            document.request('headerFooter', {'page': 0, 'isHeader': isHeader}),
          );
          return [
            for (final paragraph
                in (reply['headerFooter'] as Map)['paragraphs'] as List)
              paragraph['text'] as String,
          ];
        }

        Future<String> watermark() async =>
            ((await _documentResult(
                      tester,
                      document.request('watermark', {'page': 0}),
                    ))['watermark']
                    as Map)['text']
                as String;

        expect(await watermark(), '검토용');
        await _documentResult(tester, document.request('undo'));
        expect(await watermark(), '');
        await _documentResult(tester, document.request('redo'));
        for (final format in ['hwp', 'hwpx']) {
          final prepared = await _documentResult(
            tester,
            document.prepareSave(format),
          );
          await _documentResult(tester, document.cancelSave(prepared));
          await _documentResult(tester, document.openBytes(prepared.bytes));
          expect(await paragraphs(true), ['한글 머리말', '다음 줄'], reason: format);
          expect(await paragraphs(false), ['한글 꼬리말'], reason: format);
          expect(await watermark(), '검토용', reason: format);
        }
      } finally {
        await tester.pumpWidget(const SizedBox.shrink());
        if (opened != null) await _documentResult(tester, opened.dispose());
        await tester.runAsync(() => directory.delete(recursive: true));
      }
    },
    variant: TargetPlatformVariant({
      TargetPlatform.android,
      TargetPlatform.iOS,
    }),
    skip: _owner.isEmpty || _native.isEmpty,
  );
}
