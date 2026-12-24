import 'dart:async';

import 'package:flutter/foundation.dart';
import 'package:flutter/gestures.dart';
import 'package:flutter/material.dart';
import 'package:flutter/rendering.dart';
import 'package:flutter/services.dart';

import 'native_document.dart';
import 'native_document_view.dart';
import 'native_editing.dart';
import 'native_editing_menus.dart';
import 'native_editor_controller.dart';
import 'native_viewport.dart';

typedef NativeEditorViewportBuilder = Widget Function(
  BuildContext context,
  NativeDocument document,
  int page,
  NativePageViewport viewport,
  WidgetBuilder cpuFallback,
);

/// A single-page input/semantics reference surface, over CPU or a caller's
/// external-texture viewport. Real platform IME/AT qualification is separate.
class NativeEditorView extends StatefulWidget {
  const NativeEditorView({
    super.key,
    required this.document,
    this.page = 0,
    this.viewportBuilder,
    this.onControllerChanged,
    this.editing,
    this.pageViewports,
    this.backgroundBuilder,
    this.onCaretChanged,
  });
  final NativeDocument document;
  final int page;
  final NativeEditorViewportBuilder? viewportBuilder;

  /// Observe the view-owned editor to drain accepted input before host actions.
  /// The host must not dispose it. Null means it is being detached or replaced.
  final ValueChanged<NativeEditorController?>? onControllerChanged;

  /// Adds the shared editing menu: its shortcuts, a context menu and dialogs.
  final NativeEditingHost? editing;

  /// Placements supplied by one multi-page viewport owner. This widget owns
  /// input only; [backgroundBuilder] must supply that owner's rendered pages.
  final Map<int, NativePageViewport>? pageViewports;
  final WidgetBuilder? backgroundBuilder;
  final ValueChanged<Map<String, Object?>?>? onCaretChanged;
  @override
  State<NativeEditorView> createState() => _NativeEditorViewState();
}

class _NativeEditorViewState extends State<NativeEditorView>
    with TextInputClient, DeltaTextInputClient {
  final _focus = FocusNode();
  NativeEditorController? _editor;
  TextInputConnection? _connection;
  StreamSubscription<NativeDocumentInfo>? _changes;
  NativePageSize? _page;
  NativePageViewport? _geometry;
  Object? _error;
  int _binding = 0, _caretNotification = 0;
  int? _boundDocument;
  Size _size = Size.zero;
  Object? _dragTicket;
  bool _dragActive = false;
  Offset? _dragLatest;
  Offset? _pressed;
  Duration _pressedAt = Duration.zero;
  int _presses = 0;

  @override
  void initState() {
    super.initState();
    _focus.addListener(_focusChanged);
    _listen();
  }

  void _listen() {
    _changes = widget.document.changes.listen((info) {
      if (info.documentId != _boundDocument) unawaited(_bind());
    });
    unawaited(_bind());
  }

  Future<void> _bind() async {
    final binding = ++_binding;
    _boundDocument = widget.document.info?.documentId;
    _closeInput();
    _dragTicket = null;
    _dragLatest = null;
    _dragActive = false;
    final old = _editor;
    if (old != null) {
      widget.onControllerChanged?.call(null);
      widget.editing?.attach(null);
    }
    old?.removeListener(_changed);
    old?.dispose();
    _editor = null;
    _page = null;
    if (_boundDocument == null || !mounted || widget.document.isDisposed) {
      return;
    }
    final editor = NativeEditorController(widget.document);
    _editor = editor;
    editor.addListener(_changed);
    try {
      await editor.initialize();
      if (!mounted || binding != _binding) return;
      widget.onControllerChanged?.call(editor);
      widget.editing?.attach(editor, _focus.requestFocus);
      final page = await widget.document.pageSize(widget.page);
      if (!mounted || binding != _binding) return;
      setState(() {
        _page = page;
        _error = null;
      });
      _openInput();
    } catch (error) {
      if (mounted && binding == _binding) {
        setState(() {
          _error = error;
        });
      }
    }
  }

  void _changed() {
    if (!mounted) return;
    final editor = _editor;
    setState(() {
      _error = editor?.error;
    });
    if (editor?.ready == true) {
      _openInput();
      if (editor!.pending == 0) _connection?.setEditingState(editor.value);
    } else {
      _closeInput();
    }
    // Native selection geometry remains valid without a paragraph IME context.
    // Only the latest settled owner may deliver it after this frame's layout.
    final binding = _binding, notification = ++_caretNotification;
    final document = widget.document, info = document.info;
    if (editor == null || info == null) return;
    WidgetsBinding.instance.addPostFrameCallback((_) {
      final current = document.info;
      if (!mounted ||
          binding != _binding ||
          notification != _caretNotification ||
          !identical(document, widget.document) ||
          !identical(editor, _editor) ||
          document.isDisposed ||
          document.editorGeneration != editor.editorGeneration ||
          current == null ||
          current.documentId != editor.documentId ||
          current.documentId != info.documentId ||
          current.revision != info.revision ||
          current.fontGeneration != info.fontGeneration ||
          editor.pending != 0) {
        return;
      }
      widget.onCaretChanged?.call(editor.caret);
      _inputGeometry();
    });
  }

  void _perform(Future<void> Function() action) {
    try {
      unawaited(
        action().catchError((Object error, StackTrace stack) {
          if (mounted) {
            setState(() {
              _error = error;
            });
          }
        }),
      );
    } catch (error) {
      if (mounted) {
        setState(() {
          _error = error;
        });
      }
    }
  }

  void _openInput() {
    if (!_focus.hasFocus ||
        _editor?.ready != true ||
        _connection?.attached == true) {
      return;
    }
    _connection = TextInput.attach(
      this,
      const TextInputConfiguration(
        inputType: TextInputType.multiline,
        inputAction: TextInputAction.newline,
        enableDeltaModel: true,
        autocorrect: false,
        enableSuggestions: false,
      ),
    );
    _connection!.setEditingState(_editor!.value);
    _connection!.show();
    _inputGeometry();
  }

  void _closeInput() {
    _connection?.close();
    _connection = null;
  }

  void _focusChanged() {
    if (_focus.hasFocus) {
      _openInput();
    } else {
      _closeInput();
      final editor = _editor;
      if (editor != null) _perform(editor.focusLost);
    }
    if (mounted) setState(() {});
  }

  void _inputGeometry() {
    final connection = _connection;
    final caret = _editor?.caret;
    final geometry = caret == null
        ? _geometry
        : _geometryFor(caret['page'] as int);
    final box = context.findRenderObject();
    if (connection == null ||
        !connection.attached ||
        geometry == null ||
        box is! RenderBox ||
        !box.hasSize) {
      return;
    }
    connection.setEditableSizeAndTransform(box.size, box.getTransformTo(null));
    if (caret != null) {
      final rect = geometry.caret(caret);
      connection.setCaretRect(rect);
      if (_editor!.value.composing.isValid) connection.setComposingRect(rect);
    }
  }

  KeyEventResult _key(FocusNode node, KeyEvent event) {
    if (event is! KeyDownEvent && event is! KeyRepeatEvent) {
      return KeyEventResult.ignored;
    }
    final editor = _editor;
    if (editor == null) return KeyEventResult.ignored;
    final keyboard = HardwareKeyboard.instance;
    final shortcut =
        (keyboard.isControlPressed || keyboard.isMetaPressed) &&
        !keyboard.isAltPressed;
    if (shortcut) {
      final key = event.logicalKey;
      if (key == LogicalKeyboardKey.keyC) {
        _perform(editor.copy);
      } else if (key == LogicalKeyboardKey.keyX) {
        _perform(() => editor.copy(cut: true));
      } else if (key == LogicalKeyboardKey.keyV) {
        _perform(() => editor.paste(textOnly: keyboard.isShiftPressed));
      } else if (key == LogicalKeyboardKey.keyA) {
        _perform(() => editor.command('selectAll'));
      } else if (key == LogicalKeyboardKey.keyZ) {
        _perform(
          () => editor.command(keyboard.isShiftPressed ? 'redo' : 'undo'),
        );
      } else if (key == LogicalKeyboardKey.keyY) {
        _perform(() => editor.command('redo'));
      } else if (_wordCommand(key, editor) case final command?) {
        _perform(
          () => editor.command(command, extend: keyboard.isShiftPressed),
        );
      } else {
        return _shared(event);
      }
      return KeyEventResult.handled;
    }
    if (event.logicalKey == LogicalKeyboardKey.escape) {
      final leave = widget.editing?.catalog.actions['leaveStory'];
      if (editor.document.info?.compositionId == null &&
          leave != null &&
          editor.offers(leave)) {
        widget.editing!.start(
          context,
          const NativeEditingRequest('leaveStory'),
        );
      } else {
        _perform(() => editor.focusLost(cancel: true));
      }
      return KeyEventResult.handled;
    }
    // Let the platform IME own editing keys while composing; handling them here
    // as native document commands would apply the same input twice.
    if (editor.value.composing.isValid && !editor.value.composing.isCollapsed) {
      return KeyEventResult.ignored;
    }
    if (_shared(event) == KeyEventResult.handled) return KeyEventResult.handled;
    if (event.logicalKey == LogicalKeyboardKey.tab) {
      return _tab(editor, back: keyboard.isShiftPressed)
          ? KeyEventResult.handled
          : KeyEventResult.ignored;
    }
    if (event.logicalKey == LogicalKeyboardKey.enter &&
        keyboard.isShiftPressed &&
        editor.supports('insertTextControls')) {
      _perform(() => _control(editor, 'lineBreak'));
      return KeyEventResult.handled;
    }
    final command = {
      LogicalKeyboardKey.arrowLeft: 'moveLeft',
      LogicalKeyboardKey.arrowRight: 'moveRight',
      LogicalKeyboardKey.arrowUp: 'moveUp',
      LogicalKeyboardKey.arrowDown: 'moveDown',
      LogicalKeyboardKey.home: 'home',
      LogicalKeyboardKey.end: 'end',
      LogicalKeyboardKey.backspace: 'deleteBackward',
      LogicalKeyboardKey.delete: 'deleteForward',
      LogicalKeyboardKey.enter: 'splitParagraph',
    }[event.logicalKey];
    if (command == null) return KeyEventResult.ignored;
    _perform(() => editor.command(command, extend: keyboard.isShiftPressed));
    return KeyEventResult.handled;
  }

  KeyEventResult _shared(KeyEvent event) =>
      widget.editing?.handleKey(context, event) == true
      ? KeyEventResult.handled
      : KeyEventResult.ignored;

  /// Ctrl with a movement or deletion key. A Mac sends these as selectors.
  String? _wordCommand(LogicalKeyboardKey key, NativeEditorController editor) {
    final command = {
      LogicalKeyboardKey.arrowLeft: ('moveWordLeft', 'wordEditing'),
      LogicalKeyboardKey.arrowRight: ('moveWordRight', 'wordEditing'),
      LogicalKeyboardKey.backspace: ('deleteWordBackward', 'wordEditing'),
      LogicalKeyboardKey.delete: ('deleteWordForward', 'wordEditing'),
      LogicalKeyboardKey.home: ('moveDocumentStart', 'documentEdgeMovement'),
      LogicalKeyboardKey.end: ('moveDocumentEnd', 'documentEdgeMovement'),
    }[key];
    return command != null &&
            HardwareKeyboard.instance.isControlPressed &&
            editor.supports(command.$2)
        ? command.$1
        : null;
  }

  Future<void> _control(NativeEditorController editor, String control) =>
      editor.command('insertTextControl', arguments: {'control': control});

  /// Tab moves between cells or types a tab. False leaves it to move the focus.
  bool _tab(NativeEditorController editor, {required bool back}) {
    if (editor.isInCell) {
      // The last cell gets a new row below it.
      _perform(
        () => !back && editor.supports('tabKeyCommands')
            ? editor.command('advanceTableCell')
            : editor.command(
                'navigateTableCell',
                arguments: {'direction': back ? 'previous' : 'next'},
              ),
      );
    } else if (back && editor.supports('tabKeyCommands')) {
      _perform(() => editor.command('setHangingIndent'));
    } else if (!back && editor.supports('insertTextControls')) {
      _perform(() => _control(editor, 'tab'));
    } else {
      return false;
    }
    return true;
  }

  NativePageViewport? _geometryFor(int page) => widget.pageViewports == null
      ? (page == widget.page ? _geometry : null)
      : widget.pageViewports![page];

  int? _pageAt(Offset local) {
    final placements = widget.pageViewports;
    if (placements != null) {
      for (final entry in placements.entries) {
        if (entry.value.pageBounds.contains(local)) return entry.key;
      }
      return null;
    }
    return _geometry?.pageBounds.contains(local) == true ? widget.page : null;
  }

  void _point(Offset local, {bool extend = false}) {
    final page = _pageAt(local), editor = _editor;
    if (page == null || editor == null) return;
    final geometry = _geometryFor(page);
    if (geometry == null) return;
    final point = geometry.toNative(local), presses = extend ? 1 : _presses;
    _perform(() async {
      // Two clicks open a header, footer or note, or select a word.
      if (presses == 2 && await editor.enterStory(page, point.dx, point.dy)) {
        return;
      }
      await editor.point(
        page,
        point.dx,
        point.dy,
        extend: extend,
        unit: presses == 2 ? 'word' : (presses > 2 ? 'sentence' : null),
      );
    });
  }

  void _press(PointerDownEvent event) {
    final previous = _pressed;
    _presses =
        previous != null &&
            event.timeStamp - _pressedAt <= kDoubleTapTimeout &&
            (event.localPosition - previous).distance <= kTouchSlop
        ? _presses + 1
        : 1;
    _pressed = event.localPosition;
    _pressedAt = event.timeStamp;
    _dragActive = true;
    _focus.requestFocus();
    _point(
      event.localPosition,
      extend: _presses == 1 && HardwareKeyboard.instance.isShiftPressed,
    );
  }

  void _contextMenu(PointerDownEvent event) {
    final page = _pageAt(event.localPosition), editing = widget.editing;
    final geometry = page == null ? null : _geometryFor(page);
    if (editing == null || geometry == null) return;
    _focus.requestFocus();
    unawaited(
      editing.openContextMenu(
        context,
        event.position,
        page: page!,
        point: geometry.toNative(event.localPosition),
      ),
    );
  }

  /// Moving a little while pressing is still a click.
  bool _dragged(Offset local) =>
      _pressed == null || (local - _pressed!).distance > kPrecisePointerPanSlop;

  void _drag(Offset local) {
    _dragLatest = local;
    if (_dragTicket != null) return;
    final ticket = Object();
    _dragTicket = ticket;
    final binding = _binding;
    final editor = _editor;
    final page = _pageAt(local);
    final geometry = page == null ? null : _geometryFor(page);
    if (editor == null || geometry == null || page == null) {
      _dragTicket = null;
      return;
    }
    final point = geometry.toNative(local);
    _perform(() async {
      try {
        await editor.point(page, point.dx, point.dy, extend: true);
      } finally {
        if (identical(_dragTicket, ticket)) {
          _dragTicket = null;
          final latest = _dragLatest;
          _dragLatest = null;
          if (mounted &&
              binding == _binding &&
              latest != null &&
              latest != local) {
            _drag(latest);
          }
        }
      }
    });
  }

  @override
  Widget build(BuildContext context) => LayoutBuilder(
    builder: (context, constraints) {
      if ((widget.pageViewports == null) !=
          (widget.backgroundBuilder == null)) {
        throw ArgumentError(
          'A document viewport needs both placements and its background.',
        );
      }
      _size = Size(constraints.maxWidth, constraints.maxHeight);
      final page = _page;
      final geometry = widget.pageViewports != null
          ? widget.pageViewports![widget.page]
          : page == null || !_size.isFinite || _size.isEmpty
          ? null
          : NativePageViewport.fit(page, _size);
      _geometry = geometry;
      Widget cpuFallback(BuildContext context) =>
          NativeDocumentView(document: widget.document, page: widget.page);
      final editor = _editor;
      final semantics = editor?.semantics;
      final nodes = (semantics?['nodes'] as List?) ?? const [];
      final body = nodes
          .take(64)
          .map((node) => (node as Map)['text']! as String)
          .join('\n');
      return Focus(
        focusNode: _focus,
        onKeyEvent: _key,
        child: Semantics(
          container: true,
          label: semantics?['complete'] == true ? '문서 본문' : '문서 본문 일부',
          value: body,
          child: Semantics(
            container: true,
            textField: true,
            multiline: true,
            label: '현재 문단 입력',
            focused: _focus.hasFocus,
            readOnly: editor?.ready != true,
            value: editor?.value.text ?? '',
            onSetSelection: editor?.ready == true
                ? (selection) =>
                      _perform(() => editor!.setLocalSelection(selection))
                : null,
            onSetText: editor?.ready == true
                ? (text) => _perform(
                    () => editor!.setEditingValue(
                      TextEditingValue(
                        text: text,
                        selection: TextSelection.collapsed(offset: text.length),
                      ),
                    ),
                  )
                : null,
            child: _SelectionSemantics(
              selection: editor?.value.selection,
              child: Listener(
                onPointerDown: (event) {
                  final secondary =
                      event.buttons & kSecondaryButton != 0 ||
                      defaultTargetPlatform == TargetPlatform.macOS &&
                          HardwareKeyboard.instance.isControlPressed;
                  if (secondary) {
                    _contextMenu(event);
                  } else if (event.buttons & kPrimaryButton != 0) {
                    _press(event);
                  }
                },
                onPointerMove: (event) {
                  if (_dragActive &&
                      (event.buttons & kPrimaryButton) != 0 &&
                      _dragged(event.localPosition)) {
                    _pressed = null;
                    _drag(event.localPosition);
                  }
                },
                onPointerUp: (event) {
                  if (_dragActive) {
                    _dragActive = false;
                    if (!_dragged(event.localPosition)) return;
                    if (_dragTicket != null) {
                      _dragLatest = event.localPosition;
                    } else {
                      _point(event.localPosition, extend: true);
                    }
                  }
                },
                onPointerCancel: (_) {
                  _dragActive = false;
                  _dragLatest = null;
                },
                child: Stack(
                  fit: StackFit.expand,
                  children: [
                    if (widget.backgroundBuilder != null)
                      widget.backgroundBuilder!(context)
                    else if (geometry != null && widget.viewportBuilder != null)
                      widget.viewportBuilder!(
                        context,
                        widget.document,
                        widget.page,
                        geometry,
                        cpuFallback,
                      )
                    else
                      cpuFallback(context),
                    if ((_geometry != null || widget.pageViewports != null) &&
                        editor != null)
                      IgnorePointer(
                        child: CustomPaint(
                          painter: _Overlay(
                            editor,
                            widget.pageViewports ?? {widget.page: _geometry!},
                            _focus.hasFocus,
                          ),
                        ),
                      ),
                    if (_error != null)
                      Align(
                        alignment: Alignment.bottomCenter,
                        child: ColoredBox(
                          color: const Color(0xccffffff),
                          child: Text('입력 상태: $_error'),
                        ),
                      ),
                  ],
                ),
              ),
            ),
          ),
        ),
      );
    },
  );
  @override
  void didUpdateWidget(NativeEditorView oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (!identical(widget.editing, oldWidget.editing)) {
      oldWidget.editing?.attach(null);
      if (identical(widget.document, oldWidget.document) &&
          _editor?.ready == true) {
        widget.editing?.attach(_editor, _focus.requestFocus);
      }
    }
    if (widget.onControllerChanged != oldWidget.onControllerChanged) {
      oldWidget.onControllerChanged?.call(null);
      if (identical(widget.document, oldWidget.document) &&
          widget.page == oldWidget.page &&
          _editor?.ready == true) {
        widget.onControllerChanged?.call(_editor);
      }
    }
    if (!identical(widget.document, oldWidget.document)) {
      unawaited(_changes?.cancel());
      _listen();
    } else if (widget.page != oldWidget.page) {
      unawaited(_bind());
    } else if (widget.pageViewports != oldWidget.pageViewports) {
      WidgetsBinding.instance.addPostFrameCallback((_) {
        if (mounted) _inputGeometry();
      });
    }
  }

  @override
  TextEditingValue? get currentTextEditingValue => _editor?.value;
  @override
  AutofillScope? get currentAutofillScope => null;

  bool get _acceptsPlatformInput =>
      mounted && _focus.hasFocus && _connection?.attached == true;

  @override
  void updateEditingValueWithDeltas(List<TextEditingDelta> deltas) {
    if (!_acceptsPlatformInput) return;
    final editor = _editor;
    if (editor != null) _perform(() => editor.applyDeltas(deltas));
  }

  @override
  void updateEditingValue(TextEditingValue value) {
    if (!_acceptsPlatformInput) return;
    final editor = _editor;
    if (editor != null) _perform(() => editor.setEditingValue(value));
  }

  @override
  void performAction(TextInputAction action) {
    if (!_acceptsPlatformInput) return;
    if (action == TextInputAction.newline) {
      final editor = _editor;
      if (editor != null) _perform(() => editor.command('splitParagraph'));
    }
  }

  @override
  void performSelector(String selectorName) {
    if (!_acceptsPlatformInput) return;
    final editor = _editor;
    if (editor == null) return;
    final name = selectorName.replaceAll(':', '');
    final extend = name.endsWith('AndModifySelection');
    final base = name.replaceAll('AndModifySelection', '');
    if (base == 'insertTab' || base == 'insertBacktab') {
      _tab(editor, back: base == 'insertBacktab');
      return;
    }
    if (base == 'insertLineBreak' && editor.supports('insertTextControls')) {
      _perform(() => _control(editor, 'lineBreak'));
      return;
    }
    final words = editor.supports('wordEditing');
    final edges = editor.supports('documentEdgeMovement');
    final command = {
      'moveLeft': 'moveLeft',
      'moveRight': 'moveRight',
      'moveUp': 'moveUp',
      'moveDown': 'moveDown',
      'moveToBeginningOfLine': 'home',
      'moveToEndOfLine': 'end',
      'deleteBackward': 'deleteBackward',
      'deleteForward': 'deleteForward',
      'insertNewline': 'splitParagraph',
      'insertLineBreak': 'splitParagraph',
      if (words) ...{
        'moveWordLeft': 'moveWordLeft',
        'moveWordRight': 'moveWordRight',
        'deleteWordBackward': 'deleteWordBackward',
        'deleteWordForward': 'deleteWordForward',
      },
      if (edges) ...{
        'moveToBeginningOfDocument': 'moveDocumentStart',
        'moveToEndOfDocument': 'moveDocumentEnd',
      },
      'selectAll': 'selectAll',
      'undo': 'undo',
      'redo': 'redo',
    }[base];
    if (command != null) {
      _perform(() => editor.command(command, extend: extend));
    }
  }

  @override
  void performPrivateCommand(String action, Map<String, dynamic> data) {}
  @override
  void updateFloatingCursor(RawFloatingCursorPoint point) {}
  @override
  void showAutocorrectionPromptRect(int start, int end) {}
  @override
  void connectionClosed() {
    _connection = null;
    final editor = _editor;
    if (editor != null) _perform(editor.focusLost);
  }

  @override
  void dispose() {
    _binding++;
    widget.onControllerChanged?.call(null);
    widget.editing?.attach(null);
    _closeInput();
    unawaited(_changes?.cancel());
    final editor = _editor;
    editor?.removeListener(_changed);
    if (editor != null) {
      try {
        unawaited(
          editor
              .focusLost()
              .then<void>((_) {}, onError: (Object _, StackTrace _) {})
              .whenComplete(editor.dispose),
        );
      } catch (_) {
        editor.dispose();
      }
    }
    _focus.removeListener(_focusChanged);
    _focus.dispose();
    super.dispose();
  }
}

class _Overlay extends CustomPainter {
  _Overlay(this.editor, this.geometries, this.focused);
  final NativeEditorController editor;
  final Map<int, NativePageViewport> geometries;
  final bool focused;
  @override
  void paint(Canvas canvas, Size size) {
    canvas.clipRect(Offset.zero & size);
    for (final selection in editor.rectangles) {
      final geometry = geometries[selection['page']];
      if (geometry != null) {
        canvas.drawRect(
          geometry.rectangle(selection['bounds']! as Map),
          Paint()..color = const Color(0x4d3278e6),
        );
      }
    }
    final caret = editor.caret;
    final caretGeometry = caret == null ? null : geometries[caret['page']];
    if (focused && caret != null && caretGeometry != null) {
      canvas.drawRect(
        caretGeometry.caret(caret),
        Paint()..color = const Color(0xff202020),
      );
    }
  }

  @override
  bool shouldRepaint(_Overlay oldDelegate) => true; // Snapshot fields change on one controller.
}

class _SelectionSemantics extends SingleChildRenderObjectWidget {
  const _SelectionSemantics({required this.selection, required super.child});
  final TextSelection? selection;
  @override
  RenderObject createRenderObject(BuildContext context) =>
      _SelectionSemanticsBox(selection);
  @override
  void updateRenderObject(
    BuildContext context,
    covariant _SelectionSemanticsBox renderObject,
  ) {
    renderObject.selection = selection;
  }
}

class _SelectionSemanticsBox extends RenderProxyBox {
  _SelectionSemanticsBox(this._selection);
  TextSelection? _selection;
  set selection(TextSelection? selection) {
    if (_selection == selection) return;
    _selection = selection;
    markNeedsSemanticsUpdate();
  }

  @override
  void describeSemanticsConfiguration(SemanticsConfiguration config) {
    super.describeSemanticsConfiguration(config);
    final selection = _selection;
    if (selection != null && selection.isValid) {
      config.textSelection = selection;
    }
  }
}
