import 'package:flutter/material.dart';

import 'native_editing_actions.dart';
import 'native_ffi.dart';

String nativeEditingErrorText(Object error) =>
    error is NativeCallException ? error.message : '$error';

/// Asks for one row of a list. Returns its index, or null when cancelled.
Future<int?> chooseNativeEditingRow(
  BuildContext context, {
  required String title,
  required List<String> labels,
}) => showDialog<int>(
  context: context,
  builder: (context) => SimpleDialog(
    title: Text(title),
    children: [
      for (final (index, label) in labels.indexed)
        SimpleDialogOption(
          onPressed: () => Navigator.pop(context, index),
          child: Text(label),
        ),
    ],
  ),
);

/// The dialog of one editing entry. It stays open until the document has taken
/// the change, so a refused value can be corrected.
class NativeEditingDialog extends StatefulWidget {
  const NativeEditingDialog({
    super.key,
    required this.action,
    required this.choices,
    required this.scope,
    required this.onSend,
  });
  final NativeEditingAction action;
  final Map<String, Object?> choices, scope;

  /// Runs the filled template. Its error is shown in the dialog.
  final Future<void> Function(Object? filled) onSend;

  @override
  State<NativeEditingDialog> createState() => _NativeEditingDialogState();
}

class _NativeEditingDialogState extends State<NativeEditingDialog> {
  late final NativeEditingForm _form = NativeEditingForm(
    widget.action,
    choices: widget.choices,
    scope: widget.scope,
  );
  late final List<TextEditingController> _texts = [
    for (final text in _form.texts) TextEditingController(text: text),
  ];
  late final List<Object?> _rows = widget.action.repeated == null
      ? const []
      : List<Object?>.from(widget.scope['rows']! as List);
  late final List<TextEditingController> _rowTexts = [
    for (final row in _rows)
      TextEditingController(
        text: editingPath(row, widget.action.repeated!.value) as String? ?? '',
      ),
  ];
  Object? _error;
  bool _busy = false;

  Future<void> _apply(Object? template) async {
    try {
      for (final (index, text) in _texts.indexed) {
        _form.texts[index] = text.text;
      }
      final scope = _form.result();
      if (widget.action.repeated != null) {
        scope['filled'] = widget.action.filled(_rows, [
          for (final text in _rowTexts) text.text,
        ]);
      }
      final filled = fillEditingTemplate(template, scope);
      setState(() {
        _busy = true;
        _error = null;
      });
      await widget.onSend(filled);
      if (mounted) Navigator.pop(context, true);
    } catch (error) {
      if (mounted) {
        setState(() {
          _busy = false;
          _error = error;
        });
      }
    }
  }

  Widget _input(int index) {
    final field = _form.fields[index], text = _texts[index];
    switch (field.kind) {
      case NativeEditingInput.check:
        return CheckboxListTile(
          contentPadding: EdgeInsets.zero,
          controlAffinity: ListTileControlAffinity.leading,
          title: Text(field.label),
          // An empty text is a mixed selection.
          tristate: text.text.isEmpty,
          value: text.text.isEmpty ? null : text.text == 'true',
          onChanged: (value) => setState(() => text.text = '${value == true}'),
        );
      case NativeEditingInput.choice:
        return DropdownButtonFormField<String>(
          initialValue: text.text.isEmpty ? null : text.text,
          isExpanded: true,
          decoration: InputDecoration(labelText: field.label),
          items: [
            for (final (index, item) in field.items(widget.choices).indexed)
              DropdownMenuItem(value: '$index', child: Text(item.$2)),
          ],
          onChanged: (value) => text.text = value ?? '',
        );
      case NativeEditingInput.color:
        return ListenableBuilder(
          listenable: text,
          builder: (context, _) => TextField(
            controller: text,
            decoration: InputDecoration(
              labelText: field.label,
              hintText: '#RRGGBB',
              suffixIcon: _ColorButton(
                current: text.text,
                onChanged: (color) => text.text = color,
              ),
            ),
          ),
        );
      default:
        final tall =
            field.kind == NativeEditingInput.lines ||
            field.kind == NativeEditingInput.chart;
        return TextField(
          controller: text,
          autofocus: index == 0,
          minLines: tall ? 3 : 1,
          maxLines: tall ? 8 : 1,
          decoration: InputDecoration(labelText: field.label),
        );
    }
  }

  @override
  Widget build(BuildContext context) {
    final action = widget.action;
    final buttons = action.send != null
        ? [(label: '확인', send: action.send, destructive: false)]
        : action.buttons;
    return AlertDialog(
      title: Text(action.title),
      content: SizedBox(
        width: 420,
        child: SingleChildScrollView(
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.stretch,
            mainAxisSize: MainAxisSize.min,
            spacing: 8,
            children: [
              for (var index = 0; index < _form.fields.length; index++)
                _input(index),
              for (final (index, row) in _rows.indexed)
                TextField(
                  controller: _rowTexts[index],
                  autofocus: index == 0,
                  decoration: InputDecoration(
                    labelText: NativeEditingAction.rowLabel(row, [
                      action.repeated!.label,
                    ]),
                  ),
                ),
              if (_error != null)
                Semantics(
                  liveRegion: true,
                  child: Text(
                    nativeEditingErrorText(_error!),
                    style: TextStyle(
                      color: Theme.of(context).colorScheme.error,
                    ),
                  ),
                ),
            ],
          ),
        ),
      ),
      actions: [
        TextButton(
          onPressed: () => Navigator.pop(context, false),
          child: const Text('취소'),
        ),
        for (final (index, button) in buttons.indexed)
          index == 0
              ? FilledButton(
                  onPressed: _busy ? null : () => _apply(button.send),
                  child: Text(button.label),
                )
              : TextButton(
                  style: button.destructive
                      ? TextButton.styleFrom(
                          foregroundColor: Theme.of(context).colorScheme.error,
                        )
                      : null,
                  onPressed: _busy ? null : () => _apply(button.send),
                  child: Text(button.label),
                ),
      ],
    );
  }

  @override
  void dispose() {
    for (final text in [..._texts, ..._rowTexts]) {
      text.dispose();
    }
    super.dispose();
  }
}

/// Common colors beside the text of a color. Any other one can be typed.
class _ColorButton extends StatelessWidget {
  const _ColorButton({required this.current, required this.onChanged});
  final String current;
  final ValueChanged<String> onChanged;

  static const _colors = [
    '#000000', '#7F7F7F', '#FFFFFF', '#C00000', '#FF0000', '#FFC000', //
    '#FFFF00', '#92D050', '#00B050', '#00B0F0', '#0070C0', '#7030A0',
  ];

  static Color? _parse(String text) {
    final value = text.length == 7 && text.startsWith('#')
        ? int.tryParse(text.substring(1), radix: 16)
        : null;
    return value == null ? null : Color(0xff000000 | value);
  }

  static Widget _swatch(Color? color) => Container(
    width: 20,
    height: 20,
    decoration: BoxDecoration(color: color, border: Border.all()),
  );

  @override
  Widget build(BuildContext context) => PopupMenuButton<String>(
    tooltip: '색 고르기',
    icon: _swatch(_parse(current)),
    onSelected: onChanged,
    itemBuilder: (context) => [
      for (final color in _colors)
        PopupMenuItem(
          value: color,
          height: 32,
          child: Row(
            spacing: 8,
            children: [_swatch(_parse(color)), Text(color)],
          ),
        ),
    ],
  );
}
