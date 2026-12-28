import 'dart:convert';

import 'package:flutter/material.dart';
import 'package:rhwp_native_reference/rhwp_native.dart';

enum MobilePageContentArea {
  header('머리말', 'headerFooterEdit'),
  footer('꼬리말', 'headerFooterEdit'),
  watermark('텍스트 워터마크', 'watermarkEdit');

  const MobilePageContentArea(this.label, this.capability);

  final String label;
  final String capability;
  bool isSupported(Map<String, Object?> capabilities) =>
      capabilities[capability] == true;
}

typedef MobilePageContentParagraph = ({String text, bool editable});

class MobilePageContentEdit {
  MobilePageContentEdit._({
    required this.area,
    required this.page,
    required this.source,
    required this.section,
    required this.applyTo,
    required this.startPosition,
    required this.bounds,
    required this.paragraphs,
  });

  factory MobilePageContentEdit.fromReply(
    MobilePageContentArea area,
    int page,
    NativeDocumentInfo source,
    Map<String, Object?> reply,
  ) {
    final operation = _operation(area);
    final target = reply['target'];
    final data = reply[operation];
    if (reply['kind'] != operation ||
        target is! Map ||
        target['documentId'] != source.documentId ||
        target['revision'] != source.revision ||
        data is! Map ||
        data['section'] is! int ||
        (data['section'] as int) < 0) {
      throw const FormatException('편집할 쪽 영역을 읽을 수 없습니다.');
    }

    final position = data['startPosition'];
    final geometry = data['bounds'];
    Rect? bounds;
    if (geometry
        case {
          'x': final num x,
          'y': final num y,
          'width': final num width,
          'height': final num height,
        }
        when x.isFinite &&
            y.isFinite &&
            width.isFinite &&
            height.isFinite &&
            width >= 0 &&
            height >= 0) {
      bounds = Rect.fromLTWH(
        x.toDouble(),
        y.toDouble(),
        width.toDouble(),
        height.toDouble(),
      );
    } else if (geometry != null || area == MobilePageContentArea.watermark) {
      throw const FormatException('쪽 영역의 위치를 읽을 수 없습니다.');
    }

    final List<MobilePageContentParagraph> paragraphs;
    final int? applyTo;
    if (area == MobilePageContentArea.watermark) {
      final text = data['text'];
      if (text is! String) {
        throw const FormatException('워터마크 문구를 읽을 수 없습니다.');
      }
      applyTo = null;
      paragraphs = [(text: text, editable: true)];
    } else {
      final range = data['applyTo'];
      final raw = data['paragraphs'];
      if (range is! int || range < 0 || range > 2 || raw is! List) {
        throw const FormatException('머리말이나 꼬리말의 범위를 읽을 수 없습니다.');
      }
      applyTo = range;
      paragraphs = [
        for (final item in raw)
          if (item case {
            'text': final String text,
            'editable': final bool editable,
          })
            (text: text, editable: editable),
      ];
      if (paragraphs.isEmpty || paragraphs.length != raw.length) {
        throw const FormatException('머리말이나 꼬리말의 문단을 읽을 수 없습니다.');
      }
    }
    return MobilePageContentEdit._(
      area: area,
      page: page,
      source: source,
      section: data['section'] as int,
      applyTo: applyTo,
      startPosition: position is Map
          ? Map<String, Object?>.from(position)
          : null,
      bounds: bounds,
      paragraphs: List.unmodifiable(paragraphs),
    );
  }

  final MobilePageContentArea area;
  final int page;
  final NativeDocumentInfo source;
  final int section;
  final int? applyTo;
  final Map<String, Object?>? startPosition;
  final Rect? bounds;
  final List<MobilePageContentParagraph> paragraphs;
  final _drafts = <int, String>{};

  String get scope {
    final name = '${section + 1}구역';
    return switch (applyTo) {
      0 => '$name · 양쪽',
      1 => '$name · 짝수 쪽',
      2 => '$name · 홀수 쪽',
      _ => name,
    };
  }

  bool get hasEditableParagraphs =>
      (source.editing || startPosition != null) &&
      paragraphs.any((paragraph) => paragraph.editable);

  bool isEditable(int index) =>
      (source.editing || startPosition != null) && paragraphs[index].editable;

  String text(int index) => _drafts[index] ?? paragraphs[index].text;

  void update(int index, String value) {
    if (isEditable(index)) _drafts[index] = value;
  }

  bool matches(NativeDocumentInfo? other) =>
      other != null &&
      source.documentId == other.documentId &&
      source.revision == other.revision &&
      source.fontGeneration == other.fontGeneration;

  Map<String, Object?>? command() {
    final edits = <Map<String, Object?>>[];
    for (final (index, paragraph) in paragraphs.indexed) {
      if (!isEditable(index)) continue;
      final value = text(index).replaceAll('\r\n', '\n').replaceAll('\r', '\n');
      if (value == paragraph.text) continue;
      if (area == MobilePageContentArea.watermark) {
        if (value.isNotEmpty &&
            (value.trim().isEmpty ||
                value.runes.length > 64 ||
                value.runes.any(
                  (code) =>
                      code < 32 ||
                      (code >= 127 && code <= 159) ||
                      const {
                        0x2028,
                        0x2029,
                        0xfffc,
                        0xfffe,
                        0xffff,
                      }.contains(code),
                ))) {
          throw const FormatException('워터마크는 줄바꿈 없이 1~64자를 입력해 주세요.');
        }
        return {'command': 'setWatermark', 'section': section, 'text': value};
      }
      if (utf8.encode(value).length > 64 * 1024) {
        throw const FormatException('한 문단은 64 KiB까지 입력할 수 있습니다.');
      }
      if (value.runes.any(
        (code) =>
            (code < 32 && code != 9 && code != 10) ||
            (code >= 127 && code <= 159) ||
            code == 0xfffc,
      )) {
        throw const FormatException('지원하지 않는 제어 문자가 들어 있습니다.');
      }
      edits.add({'paragraph': index, 'text': value});
    }
    return edits.isEmpty
        ? null
        : {
            'command': 'setHeaderFooterText',
            'section': section,
            'isHeader': area == MobilePageContentArea.header,
            'applyTo': applyTo,
            'paragraphs': edits,
          };
  }

  static String _operation(MobilePageContentArea area) =>
      area == MobilePageContentArea.watermark ? 'watermark' : 'headerFooter';

  static Future<MobilePageContentEdit> read(
    NativeDocument document,
    NativeDocumentInfo checkpoint,
    int page,
    MobilePageContentArea area,
  ) async {
    final reply = await document.request(_operation(area), {
      'page': page,
      if (area != MobilePageContentArea.watermark)
        'isHeader': area == MobilePageContentArea.header,
    }, checkpoint);
    return MobilePageContentEdit.fromReply(area, page, checkpoint, reply);
  }

  Future<void> apply(NativeDocument document) async {
    var current = document.info;
    if (!matches(current) || current!.compositionId != null) {
      throw const FormatException('문서가 바뀌었습니다. 쪽 영역 편집을 다시 열어 주세요.');
    }
    final changes = command();
    if (changes == null) return;
    if (!current.editing) {
      final start = startPosition;
      if (start == null) {
        throw const FormatException('현재 쪽에서 편집을 시작할 본문 위치를 찾지 못했습니다.');
      }
      await document.request('beginEdit', {
        'selection': {'anchor': start, 'focus': start},
      }, current);
      current = document.info;
      if (!matches(current)) {
        throw const FormatException('문서가 바뀌었습니다. 쪽 영역 편집을 다시 열어 주세요.');
      }
    }
    await document.request('executeCommand', {'command': changes}, current);
  }
}

class MobilePageContentField extends StatefulWidget {
  const MobilePageContentField({
    super.key,
    required this.edit,
    this.busy = false,
  });

  final MobilePageContentEdit edit;
  final bool busy;

  @override
  State<MobilePageContentField> createState() => _MobilePageContentFieldState();
}

class _MobilePageContentFieldState extends State<MobilePageContentField> {
  late int _selected;
  late final TextEditingController _input;
  final _focus = FocusNode();

  @override
  void initState() {
    super.initState();
    final edit = widget.edit;
    _selected = edit.paragraphs.indexWhere((paragraph) => paragraph.editable);
    if (_selected < 0) _selected = 0;
    _input = TextEditingController(text: edit.text(_selected));
  }

  void _choose(int index) {
    final edit = widget.edit;
    _focus.unfocus();
    FocusManager.instance.applyFocusChangesIfNeeded();
    setState(() {
      _selected = index;
      final text = edit.text(index);
      _input.value = TextEditingValue(
        text: text,
        selection: TextSelection.collapsed(offset: text.length),
      );
    });
    if (edit.isEditable(index)) _focus.requestFocus();
  }

  @override
  Widget build(BuildContext context) {
    final edit = widget.edit;
    final watermark = edit.area == MobilePageContentArea.watermark;
    final editable = edit.isEditable(_selected);
    final color = Theme.of(context).colorScheme;
    return Material(
      elevation: 3,
      color: color.surface,
      shape: RoundedRectangleBorder(
        side: BorderSide(color: color.primary),
        borderRadius: BorderRadius.circular(8),
      ),
      clipBehavior: Clip.antiAlias,
      child: SingleChildScrollView(
        padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 4),
        child: Column(
          mainAxisSize: MainAxisSize.min,
          crossAxisAlignment: CrossAxisAlignment.stretch,
          children: [
            if (edit.paragraphs.length > 1)
              DropdownButton<int>(
                value: _selected,
                isExpanded: true,
                onChanged: widget.busy
                    ? null
                    : (index) {
                        if (index != null) _choose(index);
                      },
                items: [
                  for (final (index, _) in edit.paragraphs.indexed)
                    DropdownMenuItem(
                      value: index,
                      child: Text(
                        '문단 ${index + 1}${edit.isEditable(index) ? '' : ' (읽기 전용)'}',
                      ),
                    ),
                ],
              ),
            TextField(
              key: ValueKey('mobilePageContent.input-$_selected'),
              focusNode: _focus,
              controller: _input,
              enabled: !widget.busy,
              readOnly: !editable,
              autofocus: editable,
              maxLines: watermark ? 1 : 3,
              minLines: 1,
              keyboardType: watermark
                  ? TextInputType.text
                  : TextInputType.multiline,
              textAlign: watermark ? TextAlign.center : TextAlign.start,
              decoration: InputDecoration(
                labelText: edit.area.label,
                hintText: watermark ? '비우면 워터마크 삭제' : null,
                helperText: editable ? null : '읽기 전용',
                border: InputBorder.none,
              ),
              onChanged: (value) => edit.update(_selected, value),
            ),
          ],
        ),
      ),
    );
  }

  @override
  void dispose() {
    _focus.dispose();
    _input.dispose();
    super.dispose();
  }
}
