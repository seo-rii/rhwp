#!/usr/bin/env python3
"""Test pending caret format through body typing and Korean composition in table cells."""

import argparse

from native_equation_contract import NativeWorker, caret


def uniform(value):
    return {"kind": "uniform", "value": value}


def selection_at(position, start, end=None):
    return {"anchor": {**position, "scalarOffset": start},
            "focus": {**position, "scalarOffset": start if end is None else end}}


def run(library):
    with NativeWorker(library) as worker:
        target = None
        font_generation = 0

        def call(op, **arguments):
            request = {"op": op, **arguments}
            if op not in {"new", "info", "cancelSave", "acknowledgeSave"}:
                request["target"] = target
            return worker.wait(worker.submit(request))

        def accepted(op, **arguments):
            reply = call(op, **arguments)
            assert reply["ok"], reply
            return reply

        def new_document():
            nonlocal target, font_generation
            info = accepted("new", replace=target)["info"]
            target = {name: info[name] for name in ("documentId", "revision")}
            font_generation = info["fontGeneration"]
            accepted("beginEdit", selection=caret(0))

        def edit(op, **arguments):
            outcome = accepted(op, **arguments)["outcome"]
            target["revision"] = outcome["revision"]
            return outcome

        def command(command, **args):
            return edit("executeCommand", command={"command": command, **args})

        def set_format(**props):
            original = accepted("info")["info"]
            updated = command("formatCharacters", **props)
            assert not updated["documentChanged"] and not updated["historyChanged"], updated
            assert accepted("info")["info"] == original

        def format_at(selection):
            edit("setSelection", selection=selection)
            return accepted("selectionFormatting", selection=selection,
                            fontGeneration=font_generation)["formatting"]

        def expect_context(text):
            assert accepted("imeContext")["context"]["text"] == text

        def save_and_verify(file_format, selection, expected):
            prepared = accepted("prepareSave", format=file_format)
            data = worker.copy_buffer(prepared)
            accepted("cancelSave", documentId=target["documentId"], token=prepared["token"])
            handle = worker.host.open_bytes(data)
            try:
                info = worker.host.request(handle, op="info")
                worker.host.request(handle, op="beginEdit", expectedRevision=info["revision"],
                                    selection=selection)
                checked = worker.host.request(handle, op="selectionFormatting", selection=selection,
                                              expectedRevision=info["revision"],
                                              fontGeneration=info["fontGeneration"])["formatting"]
                assert checked == expected, checked
            finally:
                worker.host.call("close", handle)

        capabilities = worker.host.call("capabilities")
        assert capabilities["characterTypingFormatting"]
        new_document()
        blank = accepted("prepareSave", format="hwpx")
        worker.copy_buffer(blank)
        accepted("acknowledgeSave", documentId=target["documentId"], token=blank["token"])
        assert not accepted("info")["info"]["isDirty"]
        set_format(bold=True)
        assert not accepted("info")["info"]["isDirty"]
        assert format_at(caret(0))["bold"] == uniform(True)
        assert not accepted("info")["info"]["canUndo"]

        new_document()
        edit("replace", text="앞😀뒤")
        base = format_at(caret(0, 2))
        set_format(fontName="Arial", fontSize=1650, textColor="#b00046", bold=True)
        set_format(italic=True, underline=True, shadeColor="#FFF2A8")
        applied = {**base, "fontNames": [uniform("Arial")] * 7,
                   "fontSize": uniform(1650), "textColor": uniform("#b00046"),
                   "shadeColor": uniform("#fff2a8"), "bold": uniform(True),
                   "italic": uniform(True), "underline": uniform(True)}
        assert format_at(caret(0, 2)) == applied
        assert edit("replace", text="한")["selection"] == caret(0, 3)
        assert format_at(caret(0, 3)) == applied
        composed = edit("beginComposition")["compositionId"]
        edit("updateComposition", compositionId=composed, text="ㄱ")
        edit("updateComposition", compositionId=composed, text="글")
        assert edit("commitComposition", compositionId=composed)["historyChanged"]
        expect_context("앞😀한글뒤")
        entered = selection_at(caret(0)["focus"], 2, 4)
        for file_format in ("hwp", "hwpx"):
            save_and_verify(file_format, entered, applied)
        assert edit("undo")["selection"] == caret(0, 3)
        expect_context("앞😀한뒤")
        assert edit("redo")["selection"] == caret(0, 4)
        assert format_at(entered) == applied
        # A caret inherits the preceding character. The following "뒤" keeps
        # its own style even after undo/redo of the Korean composition.
        assert format_at(caret(0, 4)) == applied
        set_format(textColor="#abcd12")
        assert format_at(caret(0, 4)) == {**applied, "textColor": uniform("#abcd12")}
        assert command("moveLeft")["selection"] == caret(0, 3)
        assert command("moveRight")["selection"] == caret(0, 4)
        assert format_at(caret(0, 4)) == applied
        assert format_at(selection_at(caret(0)["focus"], 4, 5)) == base
        assert format_at(caret(0, 5)) == base

        new_document()
        assert capabilities["characterFontLanguageSlots"]
        edit("replace", text="A한")
        assert format_at(caret(0, 1))["paragraphStyleName"]
        set_format(fontName="Arial")
        slots = [None] * 7
        slots[1] = "Times New Roman"
        set_format(fontSlotNames=slots)
        expected_fonts = [uniform("Arial")] * 7
        assert capabilities["characterMetricsFormatting"]
        original_metrics = format_at(caret(0, 1))["metrics"]
        changes = [{} for _ in range(7)]
        changes[1] = {"spacing": -12, "ratio": 83, "relativeSize": 110, "offset": 5}
        set_format(metricSlots=changes)
        expected_metrics = original_metrics.copy()
        expected_metrics[1] = {prop: uniform(value) for prop, value in changes[1].items()}
        assert format_at(caret(0, 1))["metrics"] == expected_metrics
        expected_fonts[1] = uniform("Times New Roman")
        assert format_at(caret(0, 1))["fontNames"] == expected_fonts
        edit("replace", text="x")
        typed = selection_at(caret(0)["focus"], 1, 2)
        assert format_at(typed)["fontNames"] == expected_fonts
        assert format_at(typed)["metrics"] == expected_metrics
        slots = [None] * 7
        slots[0] = "Tahoma"
        assert command("formatCharacters", fontSlotNames=slots)["historyChanged"]
        expected_fonts[0] = uniform("Tahoma")
        updated = format_at(typed)
        assert updated["fontNames"] == expected_fonts
        save_and_verify("hwpx", typed, updated)
        edit("undo")
        assert format_at(typed)["fontNames"][0] == uniform("Arial")

        new_document()
        cell = command("createTable", rows=1, columns=2)["selection"]["focus"]
        if capabilities.get("createTableInCell"):
            cell = command("createTable", rows=1, columns=1)["selection"]["focus"]
        edit("replace", text="맨왼오")
        starting_caret = selection_at(cell, 2)
        base = format_at(starting_caret)
        set_format(textColor="#531bd9", fontSize=1400, strikethrough=True)
        applied = {**base, "textColor": uniform("#531bd9"), "fontSize": uniform(1400),
                   "strikethrough": uniform(True)}

        def replacement(start, end, text):
            return {"range": {"start": start, "end": end}, "text": text}

        def ime(kind, **arguments):
            expected = accepted("imeEditContext")["context"]
            return edit("applyImeEdit", expected=expected, edit={"kind": kind, **arguments})

        composing = ime("commit", replacement=replacement(2, 2, ""),
                        preedit={"replacement": replacement(2, 2, "ㅎ")})
        assert not composing["historyChanged"]
        assert ime("continue", replacement=replacement(2, 3, "하"))["compositionId"] == composing["compositionId"]
        expect_context("맨왼하오")
        composed = ime("commit", replacement=replacement(2, 3, "한"),
                       preedit={"replacement": replacement(3, 3, "ㄱ")})
        assert composed["historyChanged"] and composed["compositionId"] != composing["compositionId"]
        expect_context("맨왼한ㄱ오")
        assert edit("cancelComposition", compositionId=composed["compositionId"])["selection"] == selection_at(cell, 3)
        expect_context("맨왼한오")
        assert format_at(selection_at(cell, 3)) == applied
        assert ime("commitBatch", replacements=[replacement(0, 1, "가장"),
                                                replacement(3, 3, "글")])["historyChanged"]
        expect_context("가장왼한글오")
        assert format_at(selection_at(cell, 0, 3)) == base
        entered = selection_at(cell, 3, 5)
        assert format_at(entered) == applied
        assert format_at(selection_at(cell, 5, 6)) == base
        for file_format in ("hwp", "hwpx"):
            save_and_verify(file_format, entered, applied)
        edit("undo")
        expect_context("맨왼한오")
        edit("undo")
        expect_context("맨왼오")
        assert format_at(starting_caret) == base

        assert capabilities["multiParagraphCharacterFormatting"]
        for in_cell in (False, True):
            new_document()
            first = caret(0)["focus"]
            if in_cell:
                first = command("createTable", rows=1, columns=2)["selection"]["focus"]
                first = command("createTable", rows=1, columns=1)["selection"]["focus"]
            edit("replace", text="가😀끝")
            middle = command("splitParagraph")["selection"]["focus"]
            last = command("splitParagraph")["selection"]["focus"]
            edit("replace", text="나다끝")
            selected_tail = selection_at(last, 0, 2)
            edit("setSelection", selection=selected_tail)
            command("setParagraphAlignment", alignment="right")
            command("formatCharacters", italic=True)
            span = {"anchor": {**last, "scalarOffset": 2}, "focus": {**first, "scalarOffset": 1}}
            before_range = format_at(span)
            assert before_range["italic"] == {"kind": "mixed"} and before_range["mixedAlignment"], before_range
            original_color = before_range["textColor"]
            expected = uniform("#2040f2")
            revision = target["revision"]
            changed = command("formatCharacters", textColor="#2040F2")
            assert changed["selection"] == span and changed["revision"] == revision + 1 and changed["historyChanged"], changed
            actual = format_at(span)
            assert actual == {**before_range, "textColor": expected}, actual
            assert not command("formatCharacters", textColor="#2040f2")["historyChanged"]
            for file_format in ("hwp", "hwpx"):
                save_and_verify(file_format, span, actual)
            assert format_at(selection_at(first, 0, 1))["textColor"] == original_color
            assert format_at(selection_at(last, 2, 3))["textColor"] == original_color
            assert format_at(selection_at(middle, 0))["textColor"] == expected
            assert format_at(selection_at(last, 0, 2))["italic"] == uniform(True)
            assert edit("undo")["selection"] == span and format_at(span) == before_range
            assert edit("redo")["selection"] == span and format_at(span) == actual
            # The half-open end at the next paragraph's start excludes that paragraph.
            through_empty = {"anchor": first, "focus": last}
            edit("setSelection", selection=through_empty)
            command("formatCharacters", textColor="#785612")
            assert format_at(selection_at(first, 0, 3))["textColor"] == uniform("#785612")
            assert format_at(selection_at(last, 0, 2))["textColor"] == expected
            only_separator = {"anchor": {**first, "scalarOffset": 3}, "focus": middle}
            edit("setSelection", selection=only_separator)
            assert not command("formatCharacters", italic=True)["historyChanged"]
            edit("setSelection", selection=span)
            rejected = call("executeCommand", command={"command": "setParagraphAlignment", "alignment": "left"})
            assert not rejected["ok"] and rejected["code"] == "unsupported", rejected
            if in_cell:
                other_cell = {**first, "cellPath": [{**first["cellPath"][0], "cell": 1, "paragraph": 0}]}
                invalid = call("setSelection", selection={"anchor": first, "focus": other_cell})
                assert not invalid["ok"], invalid


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--library", required=True)
    run(parser.parse_args().library)
