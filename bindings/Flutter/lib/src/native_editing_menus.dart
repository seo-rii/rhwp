import 'package:flutter/foundation.dart';
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import 'native_editing.dart';
import 'native_editing_actions.dart';
import 'native_editing_dialog.dart';
import 'native_editor_controller.dart';

/// Menus, dialogs and shortcuts of the shared editing menu for one document view.
///
/// Give it to `NativePagedDocumentView.editing` and put [NativeEditingMenuBar]
/// where the app keeps its menus.
class NativeEditingHost extends ChangeNotifier {
  NativeEditingHost(this.catalog, {required this.visiblePage});

  final NativeEditingCatalog catalog;

  /// The page that entries about a page work on.
  final int Function() visiblePage;
  NativeEditorController? _editor;
  VoidCallback? _requestFocus;
  final _grouped = <NativeEditingObject>[];
  String? _notice;
  bool _asking = false;

  NativeEditorController? get editor => _editor;

  /// The last result or refusal, for the app to show.
  String? get notice => _notice;

  /// The view attaches its editor, and null when it goes away.
  void attach(NativeEditorController? editor, [VoidCallback? requestFocus]) {
    _editor?.removeListener(notifyListeners);
    _editor = editor;
    _requestFocus = requestFocus;
    _grouped.clear();
    editor?.addListener(notifyListeners);
    // A view attaches while it builds, when its listeners cannot rebuild yet.
    WidgetsBinding.instance
      ..addPostFrameCallback((_) => notifyListeners())
      ..ensureVisualUpdate();
  }

  void _show(String? notice) {
    _notice = notice;
    notifyListeners();
  }

  /// What the status line of an app says about where typing goes.
  String? get place {
    final editor = _editor;
    if (editor?.cells case final cells?) return '셀 ${cells.count}개를 골랐습니다.';
    final story = editor?.story;
    return story == null ? null : '${story.title} 편집 중 · Esc로 본문에 돌아갑니다.';
  }

  Future<void> start(BuildContext context, NativeEditingRequest request) async {
    final editor = _editor, action = catalog.actions[request.name]!;
    if (editor == null || _asking) return;
    _asking = true;
    final page = visiblePage();
    try {
      var question = await editor.start(action, request, page: page);
      final rows = question?.rows;
      if (rows != null) {
        if (!context.mounted) return;
        final row = await chooseNativeEditingRow(
          context,
          title: action.title,
          labels: [
            for (final row in rows)
              NativeEditingAction.rowLabel(row, action.pick!.label),
          ],
        );
        if (row == null) return;
        question = await editor.start(
          action,
          request.choosing(rows[row]),
          page: page,
        );
      }
      if (question != null) {
        if (!context.mounted) return;
        final opened = question;
        final applied = await showDialog<bool>(
          context: context,
          // A click beside the dialog would throw away what was typed.
          barrierDismissible: false,
          builder: (context) => NativeEditingDialog(
            action: action,
            choices: catalog.choices,
            scope: opened.scope,
            onSend: (filled) => editor.answer(opened, filled),
          ),
        );
        if (applied != true) return;
      }
      _show(action.done);
    } catch (error) {
      _show(nativeEditingErrorText(error));
    } finally {
      _asking = false;
      _requestFocus?.call();
    }
  }

  /// Runs an entry that has this shortcut. False leaves the key to others.
  bool handleKey(BuildContext context, KeyEvent event) {
    final editor = _editor;
    if (editor == null) return false;
    for (final entry in catalog.actions.entries) {
      // The view handles Tab and Shift+Enter with the other typing keys.
      if (entry.value.keys.any((keys) => nativeEditingShortcut(keys, event)) &&
          editor.offers(entry.value)) {
        start(context, NativeEditingRequest(entry.key));
        return true;
      }
    }
    return false;
  }

  /// The menu of the object under the pointer, or of the text around it.
  Future<void> openContextMenu(
    BuildContext context,
    Offset global, {
    required int page,
    required Offset point,
  }) async {
    final editor = _editor, above = Overlay.of(context);
    if (editor == null || _asking) return;
    try {
      final object = await editor.objectAt(page, point.dx, point.dy);
      if (object == null && !editor.hasTextSelection && editor.cells == null) {
        await editor.point(page, point.dx, point.dy);
      }
      if (!context.mounted || !above.mounted) return;
      final overlay = above.context.findRenderObject()! as RenderBox;
      final chosen = await showMenu<VoidCallback>(
        context: context,
        position: RelativeRect.fromRect(
          overlay.globalToLocal(global) & Size.zero,
          Offset.zero & overlay.size,
        ),
        items: _contextItems(context, editor, object),
      );
      if (chosen == null) {
        _requestFocus?.call();
      } else {
        chosen();
      }
    } catch (error) {
      _show(nativeEditingErrorText(error));
    }
  }

  List<PopupMenuEntry<VoidCallback>> _contextItems(
    BuildContext context,
    NativeEditorController editor,
    NativeEditingObject? object,
  ) {
    PopupMenuEntry<VoidCallback> item(String label, VoidCallback run) =>
        PopupMenuItem(value: run, height: 36, child: Text(label));
    Future<void> act(Future<void> Function() action) async {
      try {
        await action();
      } catch (error) {
        _show(nativeEditingErrorText(error));
      } finally {
        _requestFocus?.call();
      }
    }

    List<PopupMenuEntry<VoidCallback>> entries(
      String menu,
      bool Function(NativeEditingAction) offered,
      NativeEditingRequest Function(String) request,
    ) => [
      for (final name in nativeEditingEntries(catalog, menu, offered))
        name == null
            ? const PopupMenuDivider()
            : item(
                catalog.actions[name]!.label,
                () => start(context, request(name)),
              ),
    ];
    if (object == null) {
      return [
        item('잘라내기', () => act(() => editor.copy(cut: true))),
        item('복사', () => act(editor.copy)),
        item('붙여넣기', () => act(editor.paste)),
        if (editor.isInCell) ...[
          const PopupMenuDivider(),
          if (editor.supports('maxClipboardFragmentBytes'))
            item('표 복사', () => act(() => editor.copyObject(_table(editor)))),
          ...entries('table', editor.offers, NativeEditingRequest.new),
        ],
      ];
    }
    final info = editor.document.info;
    _grouped.removeWhere((item) => !item.isCurrent(info));
    final index = _grouped.indexWhere(object.isSame);
    final objects = [..._grouped, if (index < 0) object];
    return [
      ...entries(
        'object',
        (action) => editor.offersOn(action, object, objects),
        (name) => NativeEditingRequest(name, object: object, objects: objects),
      ),
      const PopupMenuDivider(),
      if (object.isPicture && editor.supports('maxClipboardFragmentBytes'))
        item(
          '그림 복사',
          () => act(
            () => editor.copyObject({
              'kind': 'picture',
              'address': object.address,
            }),
          ),
        ),
      item(index < 0 ? '묶을 개체로 고르기' : '묶을 개체에서 빼기', () {
        if (index < 0) {
          _grouped.add(object);
        } else {
          _grouped.removeAt(index);
        }
        _show('묶을 개체를 ${_grouped.length}개 골랐습니다. 다른 개체를 오른쪽 클릭해 묶을 수 있습니다.');
      }),
    ];
  }

  static Map<String, Object?> _table(NativeEditorController editor) => {
    'kind': 'table',
    'position': editor.document.info!.selection!['focus'],
  };

  @override
  void dispose() {
    _editor?.removeListener(notifyListeners);
    _editor = null;
    super.dispose();
  }

  @override
  void notifyListeners() {
    // A frame callback can arrive after the app closed this host.
    if (hasListeners) super.notifyListeners();
  }
}

/// The offered entries of one menu, keeping their groups. Null separates groups.
List<String?> nativeEditingEntries(
  NativeEditingCatalog catalog,
  String menu,
  bool Function(NativeEditingAction) offered,
) {
  final names = <String?>[];
  var separate = false;
  for (final name in catalog.menus[menu]!.actions) {
    if (name == null) {
      separate = names.isNotEmpty;
    } else if (offered(catalog.actions[name]!)) {
      if (separate) names.add(null);
      separate = false;
      names.add(name);
    }
  }
  return names;
}

const _shortcutKeys = {
  'F7': LogicalKeyboardKey.f7,
  'C': LogicalKeyboardKey.keyC,
  'L': LogicalKeyboardKey.keyL,
  'T': LogicalKeyboardKey.keyT,
  'Enter': LogicalKeyboardKey.enter,
  'Space': LogicalKeyboardKey.space,
};

/// The shortcut of a "Mod+Shift+Enter" text, or null for a key that types.
///
/// Option alone types characters on a Mac, so Alt becomes Option+Command there.
SingleActivator? nativeEditingActivator(String keys, TargetPlatform platform) {
  final parts = keys.split('+');
  final key = _shortcutKeys[parts.last];
  final mac = platform == TargetPlatform.macOS;
  final mod = parts.contains('Mod'), alt = parts.contains('Alt');
  if (key == null ||
      key == LogicalKeyboardKey.enter && !mod ||
      // Command+Space belongs to the system on a Mac.
      mac && key == LogicalKeyboardKey.space) {
    return null;
  }
  return SingleActivator(
    key,
    control: mod && !mac,
    meta: mac && (mod || alt),
    alt: alt,
    shift: parts.contains('Shift'),
  );
}

bool nativeEditingShortcut(String keys, KeyEvent event) =>
    nativeEditingActivator(
      keys,
      defaultTargetPlatform,
    )?.accepts(event, HardwareKeyboard.instance) ==
    true;

/// A menu bar with the entries that need no object. Entries that cannot run
/// where the caret is are disabled.
class NativeEditingMenuBar extends StatelessWidget {
  const NativeEditingMenuBar({
    super.key,
    required this.host,
    this.leading = const [],
    this.enabled = true,
  });
  final NativeEditingHost host;

  /// The app's own menus, such as the one for files.
  final List<Widget> leading;
  final bool enabled;

  @override
  Widget build(BuildContext context) => ListenableBuilder(
    listenable: host,
    builder: (context, _) {
      final editor = enabled ? host.editor : null;
      return MenuBar(
        children: [
          ...leading,
          for (final menu in ['edit', 'insert', 'format', 'page', 'table'])
            SubmenuButton(
              menuChildren: [
                for (final name in nativeEditingEntries(
                  host.catalog,
                  menu,
                  (action) => editor?.supports(action.capability) == true,
                ))
                  name == null
                      ? const Divider(height: 8)
                      : _item(context, name, editor),
              ],
              child: Text(host.catalog.menus[menu]!.label),
            ),
        ],
      );
    },
  );

  Widget _item(
    BuildContext context,
    String name,
    NativeEditorController? editor,
  ) {
    final action = host.catalog.actions[name]!;
    return MenuItemButton(
      shortcut: action.keys
          .map((keys) => nativeEditingActivator(keys, defaultTargetPlatform))
          .nonNulls
          .firstOrNull,
      onPressed: editor?.offers(action) == true
          ? () => host.start(context, NativeEditingRequest(name))
          : null,
      child: Text(action.label),
    );
  }
}
