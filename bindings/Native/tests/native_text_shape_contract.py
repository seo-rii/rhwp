#!/usr/bin/env python3
"""Exercise paragraph/character dialogs at a caret, mixed text, and physical table-cell ranges."""

import argparse

from native_cell_appearance_contract import block, cell
from native_equation_contract import NativeWorker, caret, point


def run(library):
    with NativeWorker(library) as worker:
        def reply(op, **kw):
            return worker.wait(worker.submit({"op": op, **kw}))

        def ok(op, **kw):
            result = reply(op, **kw)
            assert result["ok"], result
            return result

        def edit(op, **kw):
            result = ok(op, target=target, **kw)["outcome"]
            target["revision"] = result["revision"]
            return result

        def command(name, **kw):
            return edit("executeCommand", command={"command": name, **kw})

        def get(selection, cells=False):
            result = ok("textShape", target=target, selection=selection, cellBlock=cells)
            assert result["kind"] == "textShape" and result["target"] == target
            return result["values"]

        def apply(selection, cells=False, **kw):
            return command("formatTextShape", selection=selection, cellBlock=cells, **kw)

        caps = worker.host.call("capabilities")
        assert caps["textShapeFormatting"] and caps["characterReliefFormatting"]
        info = ok("new")["info"]
        target = {k: info[k] for k in ("documentId", "revision")}
        cursor = caret(0)
        ok("beginEdit", target=target, selection=cursor)
        base = get(cursor)
        assert isinstance(base["paragraph"]["marginLeft"], int)
        original_list = (base["paragraph"]["headType"], base["paragraph"]["numberingId"])
        for heading in ("Bullet", "Number"):
            assert apply(cursor, paragraph={"headType": heading, "paraLevel": 0})["historyChanged"]
            selected = get(cursor)["paragraph"]
            assert selected["headType"] == heading and selected["numberingId"] > 0, selected
            assert not apply(cursor, paragraph={"headType": heading, "paraLevel": 0})["documentChanged"]
            for fmt in ("hwp", "hwpx"):
                saved = ok("prepareSave", target=target, format=fmt)
                handle = worker.host.open_bytes(worker.copy_buffer(saved))
                ok("cancelSave", documentId=target["documentId"], token=saved["token"])
                try:
                    revision = worker.host.request(handle, op="info")["revision"]
                    worker.host.request(handle, op="beginEdit", expectedRevision=revision, selection=cursor)
                    para = worker.host.request(handle, op="textShape", expectedRevision=revision, selection=cursor)["values"]["paragraph"]
                    assert (para["headType"], para["numberingId"]) == (heading, selected["numberingId"]), (fmt, para)
                finally:
                    worker.host.call("close", handle)
            assert apply(cursor, paragraph={"headType": "None"})["documentChanged"]
            edit("undo")
            assert get(cursor)["paragraph"]["numberingId"] == selected["numberingId"]
            edit("undo")
            restored = get(cursor)["paragraph"]
            assert (restored["headType"], restored["numberingId"]) == original_list
        style = {"underlineType": "Top", "underlineShape": 7, "underlineColor": "#2277bb",
                 "superscript": True, "kerning": True, "emboss": True, "engrave": False}
        metric_slots = [{"ratio": 121, "spacing": -3}, {"ratio": 97}, {}, {}, {}, {}, {}]
        pending = apply(cursor, character={**style, "metricSlots": metric_slots,
                        "fontSlotNames": ["바탕", None, None, None, None, None, None]})
        assert not pending["documentChanged"] and not pending["historyChanged"]
        assert all(get(cursor)["character"][key] == value for key, value in style.items())
        assert get(cursor)["character"]["ratios"][:2] == [121, 97]
        assert get(cursor)["character"]["fontFamilies"][0] == "바탕"
        # The Windows TextBox uses the UTF-16 delta API, including commit + next preedit.
        def replace_at(start, end, text):
            return {"range": {"start": start, "end": end}, "text": text}

        def ime(kind, **changes):
            expected = ok("imeEditContext", target=target)["context"]
            return edit("applyImeEdit", expected=expected, edit={"kind": kind, **changes})

        composition = ime("commit", replacement=replace_at(0, 0, ""), preedit={"replacement": replace_at(0, 0, "ㅎ")})
        assert not composition["historyChanged"]
        ime("continue", replacement=replace_at(0, 1, "하"))
        composition = ime("commit", replacement=replace_at(0, 1, "한"), preedit={"replacement": replace_at(1, 1, "ㄱ")})
        edit("cancelComposition", compositionId=composition["compositionId"])
        first = block(point(0, 0), point(0, 1))
        edit("setSelection", selection=first)
        no_fill = {"fillType": "none", "fillColor": "#112233", "patternType": 1}
        before_fill = get(first)
        assert not apply(first, paragraph=no_fill, character=no_fill)["documentChanged"]
        assert get(first) == before_fill
        for key in ("paragraph", "character"):
            assert apply(first, **{key: {"fillColor": "#112233"}})["historyChanged"]
            assert get(first)[key]["fillType"] == "solid"
            assert apply(first, **{key: no_fill})["historyChanged"]
            assert get(first)[key]["fillType"] == "none"
            edit("undo")
            assert get(first)[key]["fillType"] == "solid"
            edit("undo")
            assert get(first) == before_fill
        committed = get(first)["character"]
        assert {k: committed[k] for k in style} == style, committed
        assert committed["ratios"][:2] == [121, 97] and committed["spacings"][0] == -3
        assert apply(first, character={"engrave": True})["historyChanged"]
        assert get(first)["character"]["engrave"] and not get(first)["character"]["emboss"]
        edit("undo")
        assert get(first)["character"]["emboss"] and not get(first)["character"]["engrave"]
        assert reply("executeCommand", target=target, command={"command": "formatTextShape", "selection": first,
                     "character": {"emboss": True, "engrave": True}})["code"] == "invalidArgument"
        assert not apply(first, character={"metricSlots": metric_slots})["documentChanged"]
        flow = {"alignment": "right", "marginLeft": 2000, "marginRight": 1000, "indent": -600,
                "spacingBefore": 150, "spacingAfter": 250, "lineSpacingType": "Fixed", "lineSpacing": 1400,
                "keepWithNext": True, "widowOrphan": True, "koreanBreakUnit": 1, "tabAutoLeft": True,
                "tabStops": [{"position": 3000, "type": 1, "fill": 2}]}
        changed = apply(first, paragraph=flow)
        assert changed["documentChanged"] and changed["historyChanged"]
        assert not apply(first, paragraph=flow)["documentChanged"]
        for key, value in flow.items():
            assert get(first)["paragraph"][key] == value, (key, get(first)["paragraph"])
        for file_format in ("hwp", "hwpx"):
            saved = ok("prepareSave", target=target, format=file_format)
            handle = worker.host.open_bytes(worker.copy_buffer(saved))
            ok("cancelSave", documentId=target["documentId"], token=saved["token"])
            try:
                reopened = worker.host.request(handle, op="info")["revision"]
                began = worker.host.request(handle, op="beginEdit", expectedRevision=reopened, selection=first)
                assert began["ok"], began
                data = worker.host.request(handle, op="textShape", expectedRevision=reopened, selection=first)["values"]
                assert data["character"]["ratios"][:2] == [121, 97]
                assert data["character"]["fontFamilies"][0] == "바탕"
                for expected, kind in [(flow, "paragraph"), (style, "character")]:
                    for key, expected_value in expected.items():
                        assert data[kind][key] == expected_value, (file_format, key, data[kind][key], expected_value)
            finally:
                worker.host.call("close", handle)

        cursor = caret(0, 1)
        edit("setSelection", selection=cursor)
        apply(cursor, character={"strikeShape": 4, "strikethrough": True, "strikeColor": "#531bd9"})
        ime("commitBatch", replacements=[replace_at(1, 1, "글")])
        latest = block(point(0, 1), point(0, 2))
        edit("setSelection", selection=latest)
        committed = get(latest)["character"]
        assert committed["strikeShape"] == 4 and committed["strikeColor"] == "#531bd9"
        edit("undo")
        assert ok("imeContext", target=target)["context"]["text"] == "한"
        edit("setSelection", selection=cursor)
        command("splitParagraph")
        second = edit("replace", text="둘")["selection"]
        apply(second, paragraph={"indent": 850, "tabAutoRight": True})
        both = block(point(1, 1), point(0, 0))
        edit("setSelection", selection=both)
        assert get(both)["paragraph"]["indent"] is None
        apply(both, paragraph={"spacingAfter": 600})
        assert get(both)["paragraph"]["indent"] is None
        assert get(both)["paragraph"]["spacingAfter"] == 600
        edit("undo")
        assert get(both)["paragraph"]["spacingAfter"] == 250
        edit("redo")
        assert get(both)["paragraph"]["spacingAfter"] == 600
        assert reply("executeCommand", target=target, command={"command": "formatTextShape",
                     "selection": both, "paragraph": {"tabStops": [{"position": -5, "type": 0, "fill": 0}]}})["code"] == "invalidArgument"
        assert reply("textShape", target=target, selection=first)["code"] == "invalidArgument"

        edit("setSelection", selection=second)
        root = command("createTable", rows=1, columns=2)["selection"]["focus"]
        a, b = cell(root, 0), cell(root, 1)
        cells = block(a, b)
        apply(block(a), True, paragraph={"indent": -300, "borderLeft": {"type": 2, "width": 4}})
        apply(block(b), True, paragraph={"indent": 150, "borderLeft": {"type": 1, "width": 7}})
        before = get(cells, True)
        assert before["paragraph"]["indent"] is None
        assert before["paragraph"]["borderLeft"]["width"] is None
        apply(cells, True, paragraph={"borderLeft": {"color": "#ab3412"}, "tabStops": []},
              character={"shadowType": 1, "shadowOffsetX": 7,
                         "metricSlots": [{}, {"offset": 8}, {}, {}, {}, {}, {}]})
        for pos, width in ((a, 4), (b, 7)):
            v = get(block(pos), True)
            assert v["paragraph"]["borderLeft"]["width"] == width
            assert v["paragraph"]["borderLeft"]["color"] == "#ab3412"
            assert v["character"]["shadowType"] == 1 and v["character"]["shadowOffsetX"] == 7
            assert v["character"]["charOffsets"][1] == 8
        edit("undo")
        assert get(cells, True) == before
        command("formatTableCells", selection=block(b), properties={"cellProtect": True})
        protected = reply("executeCommand", target=target, command={"command": "formatTextShape",
                          "selection": cells, "cellBlock": True, "paragraph": {"indent": 200}})
        assert protected["code"] == "unsupported", protected
        assert get(block(a), True)["paragraph"]["indent"] == -300

    print("PASS native text shape caret/IME, mixed paragraphs and cells, undo and HWP/HWPX")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--library", required=True)
    run(parser.parse_args().library)
