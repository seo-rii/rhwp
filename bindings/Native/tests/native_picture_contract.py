#!/usr/bin/env python3
"""Exercise native picture and table objects, history, and file round trips."""

import argparse
from base64 import b64decode
from copy import deepcopy
from io import BytesIO
from xml.dom import minidom
from xml.etree import ElementTree
from zipfile import ZipFile

from native_equation_contract import NativeWorker, PARAGRAPH_NS, caret, point
from native_host import NativeCallError


PNG = b64decode(
    "iVBORw0KGgoAAAANSUhEUgAAAAQAAAACCAIAAADwyuo0AAAAEklEQVR42mN86KbMAANMDEgA"
    "AB/8AU6Xru/FAAAAAElFTkSuQmCC"
)
# Four quadrants (red, green, blue, yellow) expose the rendered orientation.
QUADRANTS = b64decode(
    "iVBORw0KGgoAAAANSUhEUgAAAAQAAAACCAIAAADwyuo0AAAAGElEQVR4nAXBAQEAAACCIPo/"
    "2mCBBSPUcEAYBQDU4h5BAAAAAElFTkSuQmCC"
)
JPEG = b64decode(
    "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8U"
    "HRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/2wBDAQkJCQwLDBgN"
    "DRgyIRwhMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIy"
    "MjIyMjL/wAARCAACAAQDASIAAhEBAxEB/8QAFQABAQAAAAAAAAAAAAAAAAAAAAX/xAAU"
    "EAEAAAAAAAAAAAAAAAAAAAAA/8QAFQEBAQAAAAAAAAAAAAAAAAAABgf/xAAUEQEAAAAA"
    "AAAAAAAAAAAAAAAA/9oADAMBAAIRAxEAPwCeAMKO/9k="
)


def inspect(data, paragraphs, image=None, size=None):
    with ZipFile(BytesIO(data)) as package:
        section = ElementTree.fromstring(package.read("Contents/section0.xml"))
        assets = [
            name for name in package.namelist() if name.lower().startswith("bindata/")
        ]
        nodes = section.findall(".//hp:pic", PARAGRAPH_NS)
        texts = [
            "".join(run.text or "" for run in p.findall(".//hp:t", PARAGRAPH_NS))
            for p in section.findall("hp:p", PARAGRAPH_NS)
        ]
        assert texts == paragraphs, texts
        if image is None:
            assert not nodes and not assets, (nodes, assets)
            return
        assert len(nodes) == len(assets) == 1, (nodes, assets)
        assert package.read(assets[0]) == image
        assert nodes[0] in section.findall("hp:p", PARAGRAPH_NS)[1].iter()
        position = nodes[0].find("hp:pos", PARAGRAPH_NS)
        assert position.attrib["treatAsChar"] == "1", position.attrib
        dimensions = nodes[0].find("hp:sz", PARAGRAPH_NS)
        assert tuple(int(dimensions.attrib[key]) for key in ("width", "height")) == size


def run(library):
    with NativeWorker(library) as worker:
        def call(**request):
            return worker.wait(worker.submit(request))

        def accepted(**request):
            result = call(**request)
            assert result["ok"], result
            return result

        def insert(image, stamp=None):
            queued = worker.host.host_request(
                op="workerInsertPicture", worker=worker.worker, target=stamp or target, data=image
            )
            return worker.wait(queued["requestId"])

        def save(format="hwpx"):
            prepared = accepted(op="prepareSave", target=target, format=format)
            data = worker.copy_buffer(prepared)
            accepted(op="cancelSave", documentId=target["documentId"], token=prepared["token"])
            return data

        def advance(outcome):
            target["revision"] = outcome["revision"]
            return outcome

        def query():
            result = accepted(op="pictureObject", target=target, page=0, address=address)
            assert result["kind"] == "pictureObject" and result["target"] == target
            assert result["page"] == 0 and "fontGeneration" in result
            return result["picture"]

        capabilities = worker.host.call("capabilities")
        assert capabilities["insertPicture"] and capabilities["pictureObjectProperties"]
        assert capabilities["maxPictureBytes"] == 16 * 1024 * 1024
        assert capabilities["maxPictureObjectSize"] == 200_000
        assert capabilities["pictureObjectDescription"]
        opened = accepted(op="new", replace=None)["info"]
        target = {"documentId": opened["documentId"], "revision": opened["revision"]}
        assert accepted(op="pictureObjectAt", target=target, page=0, x=0, y=0)["picture"] is None
        accepted(op="beginEdit", target=target, selection=caret(0))
        advance(accepted(op="replace", target=target, text="앞뒤")["outcome"])
        address = {"section": 0, "paragraph": 1, "control": 0}
        accepted(op="setSelection", target=target, selection={"anchor": point(0), "focus": point(0, 1)})
        assert insert(PNG)["code"] == "invalidArgument"

        insertion = caret(0, 1)
        accepted(op="setSelection", target=target, selection=insertion)
        for image in (b"not an image", PNG[:36]):
            assert insert(image)["code"] == "invalidArgument"
        try:
            insert(b"x" * (capabilities["maxPictureBytes"] + 1))
        except NativeCallError as error:
            assert error.code == "limitExceeded"
        else:
            raise AssertionError("host accepted oversized picture data")
        assert accepted(op="info")["info"]["revision"] == target["revision"]
        assert query() is None

        for image in (QUADRANTS, JPEG):
            stale = dict(target)
            inserted = insert(image)
            assert inserted["ok"] and inserted["kind"] == "edited", inserted
            outcome = advance(inserted["outcome"])
            assert outcome["documentChanged"] and outcome["historyChanged"]
            assert outcome["selection"] == caret(2)
            assert insert(image, stale)["code"] == "staleRevision"
            picture = query()
            assert picture["address"] == address and picture["canResize"], picture
            assert picture["properties"]["treatAsChar"]
            assert (picture["properties"]["width"], picture["properties"]["height"]) == (300, 150)
            bounds = picture["bounds"]
            location = {"page": 0, "x": bounds["x"] + bounds["width"] / 2,
                        "y": bounds["y"] + bounds["height"] / 2}
            hit = accepted(op="pictureObjectAt", target=target, **location)
            assert hit["picture"] == picture, hit
            drawing_hit = accepted(op="pictureObjectAt", target=target, includeShapes=True,
                                   includeEquations=True, **location)
            assert drawing_hit["picture"] == picture, drawing_hit
            assert drawing_hit["shape"] is None and "equation" not in drawing_hit, drawing_hit
            assert accepted(op="pictureObjectAt", target=target, page=0, x=0, y=0)["picture"] is None

            def resize(**size):
                return call(op="executeCommand", target=target,
                            command={"command": "resizePictureObject", "picture": address, **size})

            assert resize(width=0)["code"] == "invalidArgument"
            unchanged = resize(width=300)
            assert unchanged["ok"] and not unchanged["outcome"]["documentChanged"]
            assert unchanged["outcome"]["revision"] == target["revision"]
            resized = resize(width=7_500, height=3_750)
            assert resized["ok"] and resized["kind"] == "command", resized
            assert advance(resized["outcome"])["historyChanged"]
            resized_picture = query()
            assert (resized_picture["properties"]["width"], resized_picture["properties"]["height"]) == (7_500, 3_750)
            assert resized_picture["bounds"]["width"] > bounds["width"]
            assert resized_picture["bounds"]["height"] > bounds["height"]
            inspect(save(), ["앞", "", "뒤"], image, (7_500, 3_750))
            reopened = worker.host.open_bytes(save("hwp"))
            try:
                prepared = worker.host.request(reopened, op="prepareSave", format="hwpx")
                inspect(worker.host.copy_buffer(prepared), ["앞", "", "뒤"], image, (7_500, 3_750))
                worker.host.request(reopened, op="cancelSave", token=prepared["token"])
            finally:
                worker.host.call("close", reopened)

            if "transform" in resized_picture["properties"]:
                original = resized_picture["properties"]["transform"]
                transformed = {**original, "rotationAngle": 90, "horzFlip": True, "vertFlip": True,
                               "cropLeft": 10, "cropTop": 8, "cropRight": 11, "cropBottom": 9}
                command = {"command": "updatePictureObject", "picture": address, "transform": transformed}
                if image == QUADRANTS and capabilities["renderTiledRegion"]:
                    def corners():
                        frame = accepted(op="renderTiledRegion", target=target, page=0,
                                         fontGeneration=opened["fontGeneration"], scale=1,
                                         region={"x": 0, "y": 0, "width": 512, "height": 512})
                        pixels = worker.copy_buffer(frame)
                        area = query()["bounds"]
                        samples = []
                        for v in (.25, .75):
                            for u in (.15, .85):
                                x = int(area["x"] + u * area["width"])
                                y = int(area["y"] + v * area["height"])
                                offset = y * frame["stride"] + x * 4
                                samples.append(tuple(value > 127 for value in pixels[offset:offset + 3]))
                        return tuple(samples)

                    red, green, blue, yellow = (1, 0, 0), (0, 1, 0), (0, 0, 1), (1, 1, 0)
                    assert corners() == (red, green, blue, yellow)
                    for edit, expected in (
                            ({"rotationAngle": 90}, (blue, red, yellow, green)),
                            ({"horzFlip": True}, (green, red, yellow, blue)),
                            ({"vertFlip": True}, (blue, yellow, red, green)),
                            ({"cropLeft": resized_picture["properties"]["cropExtentWidth"] // 2},
                             (green, green, yellow, yellow))):
                        advance(accepted(op="executeCommand", target=target, command={
                            **command, "transform": {**original, **edit}})["outcome"])
                        actual = corners()
                        assert actual == expected, (edit, actual, expected)
                        advance(accepted(op="undo", target=target)["outcome"])

                for invalid in ({"rotationAngle": 370}, {"cropTop": -1},
                                {"cropLeft": resized_picture["properties"]["cropExtentWidth"]}):
                    refused = call(op="executeCommand", target=target,
                                   command={**command, "transform": {**transformed, **invalid}})
                    assert refused["code"] == "invalidArgument" and query() == resized_picture, refused
                stale = dict(target)
                changed = advance(accepted(op="executeCommand", target=target, command=command)["outcome"])
                assert changed["historyChanged"] and query()["properties"]["transform"] == transformed
                assert call(op="executeCommand", target=stale, command=command)["code"] == "staleRevision"
                assert not accepted(op="executeCommand", target=target, command=command)["outcome"]["documentChanged"]
                for fmt in ("hwp", "hwpx"):
                    with NativeWorker(library) as reader:
                        opened_copy = reader.wait(reader.open_bytes(save(fmt)))
                        assert opened_copy["ok"], opened_copy
                        target_copy = {key: opened_copy["info"][key] for key in ("documentId", "revision")}
                        copy = reader.wait(reader.submit({"op": "pictureObject", "target": target_copy,
                                                          "page": 0, "address": address}))
                        assert copy["ok"] and copy["picture"]["properties"]["transform"] == transformed, (fmt, copy)
                        extracted = reader.wait(reader.submit({"op": "exportPictureOriginal", "target": target_copy,
                                                               "address": address}))
                        assert extracted["ok"] and reader.copy_buffer(extracted) == image
                advance(accepted(op="undo", target=target)["outcome"])
                assert query() == resized_picture
                advance(accepted(op="redo", target=target)["outcome"])
                assert query()["properties"]["transform"] == transformed
                advance(accepted(op="undo", target=target)["outcome"])

            if capabilities.get("picturePlacement"):
                settings = {**resized_picture["properties"]["placement"], "allowOverlap": True}
                command = {"command": "updatePictureObject", "picture": address, "placement": settings,
                           "captionText": "그림 설명", "description": "가로로 놓인 작은 점"}
                invalid = {**command, "description": "그림입니다."}
                assert not call(op="executeCommand", target=target, command=invalid)["ok"]
                assert query() == resized_picture
                advance(accepted(op="executeCommand", target=target, command=command)["outcome"])
                assert query()["properties"]["caption"] == {"exists": True, "text": "그림 설명"}
                assert query()["properties"]["description"] == "가로로 놓인 작은 점"
                caption_document = save()
                with ZipFile(BytesIO(caption_document)) as package:
                    section = ElementTree.fromstring(package.read("Contents/section0.xml"))
                    caption = section.find(".//hp:caption", PARAGRAPH_NS)
                    assert caption is not None and "그림 설명" in "".join(caption.itertext())
                if image == QUADRANTS:
                    multi_paragraph_caption(library, caption_document, address)
                advance(accepted(op="undo", target=target)["outcome"])
                assert query() == resized_picture

            if capabilities.get("deleteTableAndPictureObjects"):
                delete = {"command": "deletePictureObject", "picture": address}
                old_target = dict(target)
                deleted = advance(accepted(op="executeCommand", target=target, command=delete)["outcome"])
                assert deleted["documentChanged"] and deleted["historyChanged"]
                assert deleted["selection"] == caret(1)
                assert query() is None
                assert call(op="executeCommand", target=old_target, command=delete)["code"] == "staleRevision"
                assert call(op="executeCommand", target=target, command=delete)["code"] == "invalidArgument"
                with ZipFile(BytesIO(save())) as package:
                    section = ElementTree.fromstring(package.read("Contents/section0.xml"))
                    assert not section.findall(".//hp:pic", PARAGRAPH_NS)
                    assert [node.text for node in section.findall(".//hp:t", PARAGRAPH_NS)
                            if node.text] == ["앞", "뒤"]
                assert advance(accepted(op="undo", target=target)["outcome"])["selection"] == caret(2)
                assert query() == resized_picture
                assert advance(accepted(op="redo", target=target)["outcome"])["selection"] == caret(1)
                assert query() is None
                advance(accepted(op="undo", target=target)["outcome"])

            advance(accepted(op="undo", target=target)["outcome"])
            inspect(save(), ["앞", "", "뒤"], image, (300, 150))

            assert query()["canDescribe"] and "description" not in query()["properties"]
            assert not resize(description="그림입니다.")["ok"] and "description" not in query()["properties"]
            too_long = "가" * (capabilities["maxPictureDescriptionUtf16"] + 1)
            assert not resize(description=too_long)["ok"]
            described = resize(width=600, height=300, description="작은 점")
            assert described["ok"] and described["kind"] == "command", described
            advance(described["outcome"])
            assert query()["properties"]["description"] == "작은 점" and query()["properties"]["width"] == 600
            assert not resize(description="작은 점")["outcome"]["documentChanged"]
            assert "작은 점".encode() in ZipFile(BytesIO(save())).read("Contents/section0.xml")
            advance(accepted(op="undo", target=target)["outcome"])
            assert "description" not in query()["properties"] and query()["properties"]["width"] == 300
            outcome = advance(accepted(op="undo", target=target)["outcome"])
            assert outcome["selection"] == insertion
            assert query() is None
            inspect(save(), ["앞뒤"])


def multi_paragraph_caption(library, source, address):
    part = "Contents/section0.xml"
    hp = f"{{{PARAGRAPH_NS['hp']}}}"

    def inserted(locked=False):
        result = BytesIO()
        with ZipFile(BytesIO(source)) as original, ZipFile(result, "w") as edited:
            root = ElementTree.fromstring(original.read(part))
            picture = root.find(".//hp:pic", PARAGRAPH_NS)
            caption = picture.find("hp:caption/hp:subList", PARAGRAPH_NS)
            if locked:
                picture.set("lock", "1")
            para = ElementTree.SubElement(caption, hp + "p", {"id": "313", "paraPrIDRef": "0", "styleIDRef": "0"})
            run = ElementTree.SubElement(para, hp + "run", {"charPrIDRef": "0"})
            begin = ElementTree.SubElement(run, hp + "ctrl")
            ElementTree.SubElement(begin, hp + "fieldBegin",
                                   {"id": "313", "fieldid": "313", "type": "CLICK_HERE"})
            ElementTree.SubElement(run, hp + "t").text = "필드"
            end = ElementTree.SubElement(run, hp + "ctrl")
            ElementTree.SubElement(end, hp + "fieldEnd", {"beginIDRef": "313", "fieldid": "313"})
            para = ElementTree.SubElement(caption, hp + "p", {"id": "314", "paraPrIDRef": "0", "styleIDRef": "0"})
            run = ElementTree.SubElement(para, hp + "run", {"charPrIDRef": "0"})
            nested_picture = deepcopy(picture)
            nested_picture.remove(nested_picture.find("hp:caption", PARAGRAPH_NS))
            nested_picture.set("id", "314")
            nested_picture.set("instid", "314")
            run.append(nested_picture)
            ElementTree.SubElement(run, hp + "t").text = "인라인 그림"
            para = ElementTree.SubElement(caption, hp + "p", {"id": "315", "paraPrIDRef": "0", "styleIDRef": "0"})
            run = ElementTree.SubElement(para, hp + "run", {"charPrIDRef": "0"})
            ElementTree.SubElement(run, hp + "t").text = "추가 설명"
            for info in original.infolist():
                data = ElementTree.tostring(root, encoding="utf-8") if info.filename == part else original.read(info)
                edited.writestr(info, data)
        return result.getvalue()

    with NativeWorker(library) as worker:
        def call(op, **args):
            request = {"op": op, **args}
            if op != "cancelSave":
                request["target"] = target
            return worker.wait(worker.submit(request))

        def accept(op, **args):
            reply = call(op, **args)
            assert reply["ok"], reply
            return reply

        def reopen(data):
            reply = worker.wait(worker.open_bytes(data, replace=target))
            assert reply["ok"], reply
            return {key: reply["info"][key] for key in ("documentId", "revision")}

        def inspect_caption():
            saved = accept("prepareSave", format="hwpx")
            data = worker.copy_buffer(saved)
            accept("cancelSave", token=saved["token"], documentId=target["documentId"])
            with ZipFile(BytesIO(data)) as package:
                root = ElementTree.fromstring(package.read(part))
            paragraphs = root.findall(".//hp:pic/hp:caption/hp:subList/hp:p", PARAGRAPH_NS)
            assert len(paragraphs) == 4
            number_seen = False
            numbered_suffix = []
            for run in paragraphs[0].findall("hp:run", PARAGRAPH_NS):
                for child in run:
                    if child.tag == hp + "ctrl" and child.find("hp:autoNum", PARAGRAPH_NS) is not None:
                        number_seen = True
                    elif number_seen and child.tag == hp + "t":
                        numbered_suffix.append("".join(child.itertext()))
            assert "".join(numbered_suffix).strip() in {"그림 설명", "개정"}, numbered_suffix
            assert paragraphs[1].find(".//hp:fieldBegin", PARAGRAPH_NS) is not None
            assert paragraphs[1].find(".//hp:fieldEnd", PARAGRAPH_NS) is not None
            assert paragraphs[2].find(".//hp:pic", PARAGRAPH_NS) is not None
            return ["".join(t.text or "" for t in p.findall(".//hp:t", PARAGRAPH_NS)) for p in paragraphs]

        target = None
        target = reopen(inserted())
        accept("beginEdit", selection=caret(0))
        original = accept("pictureObject", page=0, address=address)["picture"]["properties"]
        assert original["caption"] is None
        assert original["captionParagraphs"] == [
            {"text": "그림 설명", "editable": True}, {"text": "필드", "editable": False},
            {"text": "인라인 그림", "editable": False}, {"text": "추가 설명", "editable": True},
        ], original
        before = inspect_caption()
        command = {"command": "updatePictureObject", "picture": address}
        for index in ("1", "2", "4", "00", "-1"):
            rejected = call("executeCommand", command={
                **command, "captionParagraphEdits": {"0": "변경 실패", index: "금지"},
            })
            assert not rejected["ok"], rejected
        assert inspect_caption() == before
        old_target = target.copy()
        edit = {**command, "captionParagraphEdits": {"0": "개정", "3": "두 번째 문단"}}
        outcome = accept("executeCommand", command=edit)["outcome"]
        assert outcome["documentChanged"] and outcome["historyChanged"]
        target["revision"] = outcome["revision"]
        stale = worker.wait(worker.submit({"op": "executeCommand", "target": old_target, "command": edit}))
        assert stale["code"] == "staleRevision", stale
        assert not accept("executeCommand", command=edit)["outcome"]["documentChanged"]
        after = inspect_caption()
        assert after == [before[0].removesuffix("그림 설명") + "개정", *before[1:3], "두 번째 문단"], after
        target["revision"] = accept("undo")["outcome"]["revision"]
        assert inspect_caption() == before
        target["revision"] = accept("redo")["outcome"]["revision"]
        assert inspect_caption() == after

        for file_format in ("hwp", "hwpx"):
            prepared = accept("prepareSave", format=file_format)
            data = worker.copy_buffer(prepared)
            accept("cancelSave", token=prepared["token"], documentId=target["documentId"])
            target = reopen(data)
            assert inspect_caption() == after, file_format
        target = reopen(inserted(locked=True))
        accept("beginEdit", selection=caret(0))
        rejected = call("executeCommand", command=edit)
        assert rejected["code"] == "unsupported", rejected
        assert inspect_caption() == before


def cell_insertion(library):
    def save(worker, target, file_format):
        reply = worker.wait(worker.submit({"op": "prepareSave", "target": target, "format": file_format}))
        assert reply["ok"], reply
        data = worker.copy_buffer(reply)
        canceled = worker.wait(worker.submit({
            "op": "cancelSave", "documentId": target["documentId"], "token": reply["token"],
        }))
        assert canceled["ok"], canceled
        return data

    def cell_paragraphs(table):
        return table.findall("hp:tr/hp:tc/hp:subList/hp:p", PARAGRAPH_NS)

    def direct_texts(paragraphs):
        return [
            "".join(node.text or "" for node in paragraph.findall("hp:run/hp:t", PARAGRAPH_NS))
            for paragraph in paragraphs
        ]

    def inspect_cell_contents(hwpx, nested, prefix, tail, image=None, dimensions=(300, 150)):
        with ZipFile(BytesIO(hwpx)) as package:
            section = ElementTree.fromstring(package.read("Contents/section0.xml"))
            outer, = section.findall("hp:p/hp:run/hp:tbl", PARAGRAPH_NS)
            parent = cell_paragraphs(outer)
            if nested:
                assert direct_texts(parent) == ["앞😀", "", "뒤", "이웃"], direct_texts(parent)
                inner, = parent[1].findall("hp:run/hp:tbl", PARAGRAPH_NS)
                assert (inner.get("rowCnt"), inner.get("colCnt")) == ("1", "1")
                paragraphs = cell_paragraphs(inner)
            else:
                paragraphs = parent[:-1]
                assert direct_texts(parent[-1:]) == ["이웃"]
            images = section.findall(".//hp:pic", PARAGRAPH_NS)
            resources = [name for name in package.namelist() if name.lower().startswith("bindata/")]
            if image is None:
                assert direct_texts(paragraphs) == [prefix + tail], direct_texts(paragraphs)
                assert not images and not resources, (images, resources)
                return
            assert direct_texts(paragraphs) == ([prefix] if prefix else []) + ["", tail]
            picture, = images
            asset, = resources
            assert picture in paragraphs[-2].findall("hp:run/hp:pic", PARAGRAPH_NS)
            assert picture.find("hp:pos", PARAGRAPH_NS).get("treatAsChar") == "1"
            size = picture.find("hp:sz", PARAGRAPH_NS)
            assert tuple(int(size.get(axis)) for axis in ("width", "height")) == dimensions
            assert package.read(asset) == image

    def protect(hwpx, element="tc", index=0):
        result = BytesIO()
        with ZipFile(BytesIO(hwpx)) as source, ZipFile(result, "w") as document:
            for entry in source.infolist():
                contents = source.read(entry)
                if entry.filename == "Contents/section0.xml":
                    section = minidom.parseString(contents)
                    node = section.getElementsByTagNameNS("*", element)[index]
                    node.setAttribute("lock" if element == "tbl" else "protect", "1")
                    contents = section.toxml(encoding="utf-8")
                document.writestr(entry, contents)
        return result.getvalue()

    with NativeWorker(library) as worker:
        def call(op, **arguments):
            request = {"op": op, **arguments}
            if op != "info":
                request.setdefault("target", target)
            return worker.wait(worker.submit(request))

        def accepted(op, **arguments):
            reply = call(op, **arguments)
            assert reply["ok"], reply
            return reply

        def advance(reply):
            outcome = reply["outcome"]
            assert outcome["revision"] == target["revision"] + 1, reply
            assert outcome["historyChanged"] and outcome["documentChanged"], reply
            target["revision"] = outcome["revision"]
            return outcome["selection"]

        def select(anchor, focus=None):
            selection = {"anchor": anchor, "focus": focus or anchor}
            accepted("setSelection", selection=selection)
            return selection

        def create(rows, columns):
            return call("executeCommand", command={"command": "createTable", "rows": rows, "columns": columns})

        def insert(data, stamp=None):
            reply = worker.host.host_request(
                op="workerInsertPicture", worker=worker.worker, target=stamp or target, data=data,
            )
            return worker.wait(reply["requestId"])

        def insert_at_cell(position, data, stamp=None):
            reply = worker.host.host_request(op="workerInsertPictureAt", worker=worker.worker,
                target=stamp or target, options={"placement": {"kind": "cell", "position": position},
                    "widthMm": 400}, data=data)
            return worker.wait(reply["requestId"])

        def inspect_inline_cell(raw, nested, prefix, tail, image):
            with ZipFile(BytesIO(raw)) as package:
                section = ElementTree.fromstring(package.read("Contents/section0.xml"))
                outer, = section.findall("hp:p/hp:run/hp:tbl", PARAGRAPH_NS)
                outer_paras = cell_paragraphs(outer)
                assert direct_texts(outer_paras[-1:]) == ["이웃"]
                if nested:
                    assert direct_texts(outer_paras) == ["앞😀", "", "뒤", "이웃"]
                    table, = outer_paras[1].findall("hp:run/hp:tbl", PARAGRAPH_NS)
                else:
                    table = outer
                cell = table.find("hp:tr/hp:tc", PARAGRAPH_NS)
                paragraph, = cell.findall("hp:subList/hp:p", PARAGRAPH_NS)
                picture, = section.findall(".//hp:pic", PARAGRAPH_NS)
                assert picture in paragraph.findall("hp:run/hp:pic", PARAGRAPH_NS)
                flow = "".join("<picture>" if n is picture else n.text or "" for run in paragraph.findall("hp:run", PARAGRAPH_NS)
                    for n in run if n is picture or n.tag.endswith("}t"))
                assert flow == prefix + "<picture>" + tail, flow
                assert picture.find("hp:pos", PARAGRAPH_NS).get("treatAsChar") == "1"
                width = int(picture.find("hp:sz", PARAGRAPH_NS).get("width"))
                height = int(picture.find("hp:sz", PARAGRAPH_NS).get("height"))
                cell_width = int(cell.find("hp:cellSz", PARAGRAPH_NS).get("width"))
                assert 0 < width <= cell_width and abs(width - 2 * height) <= 1, (width, height, cell_width)
                assets = [name for name in package.namelist() if name.lower().startswith("bindata/")]
                assert len(assets) == 1 and package.read(assets[0]) == image

        def check_addressed_cell(inner, neighbor, nested, prefix, tail, image):
            original = select(neighbor, {**neighbor, "scalarOffset": 1})
            expected = dict(target)
            position = {**inner, "scalarOffset": len(prefix)}
            for invalid in ({**position, "scalarOffset": 9999}, {**position, "cellPath": []}):
                assert not insert_at_cell(invalid, image)["ok"]
                assert accepted("info")["info"]["revision"] == expected["revision"]
            if "\u0301" in prefix:
                rejected = insert_at_cell({**inner, "scalarOffset": prefix.index("\u0301")}, image)
                assert rejected["code"] == "invalidArgument", rejected
            assert advance(insert_at_cell(position, image)) == original
            assert insert_at_cell(position, image, expected)["code"] == "staleRevision"
            inspect_inline_cell(save(worker, target, "hwpx"), nested, prefix, tail, image)
            if nested:
                for file_format in ("hwp", "hwpx"):
                    session = worker.host.open_bytes(save(worker, target, file_format))
                    try:
                        output = worker.host.request(session, op="prepareSave", format="hwpx")
                        inspect_inline_cell(worker.host.copy_buffer(output), nested, prefix, tail, image)
                        worker.host.request(session, op="cancelSave", token=output["token"])
                    finally:
                        worker.host.call("close", session)
            assert advance(accepted("undo")) == original
            inspect_cell_contents(save(worker, target, "hwpx"), nested, prefix, tail)
            select(inner)

        capabilities = worker.host.call("capabilities")
        assert capabilities["createTableInCell"] and capabilities["insertPictureInCell"]
        assert capabilities["cellPictureObjectProperties"] and capabilities["insertPictureAtCell"]
        target = None
        for nested, prefix, tail, image in (
            (False, "", "첫 문단", PNG),
            (True, "안i\u0301😀", "쪽", JPEG),
        ):
            opened = worker.wait(worker.submit({"op": "new", "replace": target}))
            assert opened["ok"], opened
            target = {key: opened["info"][key] for key in ("documentId", "revision")}
            accepted("beginEdit", selection=caret(0))
            left = advance(create(1, 2))["focus"]
            right = {**left, "cellPath": [{**left["cellPath"][0], "cell": 1}]}
            select(right)
            advance(accepted("replace", text="이웃"))
            select(left)

            if nested:
                advance(accepted("replace", text="앞😀뒤"))
                outer_caret = {**left, "scalarOffset": 2}
                outer_selection = select(outer_caret)
                inner = advance(create(1, 1))["focus"]
                assert inner == {**left, "cellPath": [
                    {**left["cellPath"][0], "paragraph": 1},
                    {"control": 0, "cell": 0, "paragraph": 0},
                ]}, inner
                assert advance(accepted("undo")) == outer_selection
                assert accepted("imeContext")["context"]["text"] == "앞😀뒤"
                assert advance(accepted("redo")) == {"anchor": inner, "focus": inner}
            else:
                inner = left

            check_addressed_cell(inner, right, nested, "", "", image)
            advance(accepted("replace", text=prefix + tail))
            check_addressed_cell(inner, right, nested, prefix, tail, image)
            select(inner, {**inner, "scalarOffset": 1})
            assert create(1, 1)["code"] == "invalidArgument"
            assert insert(image)["code"] == "invalidArgument"
            if nested:
                select({**inner, "scalarOffset": 2})  # between i and its combining accent
                assert create(1, 1)["code"] == "invalidArgument"
                assert insert(image)["code"] == "invalidArgument"

            before = select({**inner, "scalarOffset": len(prefix)})
            previous = dict(target)
            after = advance(insert(image))
            next_point = {**inner, "cellPath": inner["cellPath"][:-1] + [
                {**inner["cellPath"][-1], "paragraph": 1 + bool(prefix)},
            ]}
            assert after == {"anchor": next_point, "focus": next_point}, after
            assert insert(image, previous)["code"] == "staleRevision"
            assert accepted("imeContext")["context"]["text"] == tail
            cell_caret = accepted("caretRect", position=next_point)["caret"]
            cell_bounds = cell_caret["cellBounds"]
            assert cell_bounds is not None
            if capabilities["renderTiledRegion"]:
                frame = accepted("renderRegion", page=cell_caret["page"], fontGeneration=0,
                                 region=cell_bounds, scale=2)
                pixels = worker.copy_buffer(frame)
                assert any(
                    r >= 205 and 55 <= g <= 90 and 20 <= b <= 50 and a == 255
                    for r, g, b, a in zip(pixels[0::4], pixels[1::4], pixels[2::4], pixels[3::4])
                ), "the inserted picture should be visible inside its table cell"

            address = {"section": inner["section"], "paragraph": inner["paragraph"],
                       "control": 0, "cellPath": inner["cellPath"][:-1] + [
                           {**inner["cellPath"][-1], "paragraph": int(bool(prefix))},
                       ]}
            page = cell_caret["page"]

            def query(stamp=None, requested=address):
                return accepted("pictureObject", target=stamp or target, page=page,
                                address=requested)["picture"]

            def resize(stamp=None, requested=address, **size):
                return call("executeCommand", target=stamp or target,
                            command={"command": "resizePictureObject", "picture": requested, **size})

            original = query()
            assert original["address"] == address and original["canResize"], original
            assert (original["properties"]["width"], original["properties"]["height"]) == (300, 150)
            # A read-only export returns the exact embedded PNG/JPEG in body or nested cells.
            image_type, extension = ("image/png", "png") if image == PNG else ("image/jpeg", "jpg")
            before_export = accepted("info")["info"]
            original_file = accepted("exportPictureOriginal", address=address)
            assert original_file["kind"] == "pictureOriginal" and original_file["target"] == target
            assert (original_file["mimeType"], original_file["extension"]) == (image_type, extension)
            assert worker.copy_buffer(original_file) == image
            assert call("exportPictureOriginal", address=address, maxOutputBytes=1)["code"] == "limitExceeded"
            assert call("exportPictureOriginal", target=previous, address=address)["code"] == "staleRevision"
            assert accepted("info")["info"] == before_export
            original_placement = original["properties"]["placement"]
            assert original_placement is not None
            update = {"command": "updatePictureObject", "picture": address,
                      "placement": {**original_placement, "allowOverlap": not original_placement["allowOverlap"]},
                      "captionText": "중첩 그림 설명"}
            advance(accepted("executeCommand", command=update))
            updated = query()
            assert updated["properties"]["placement"] == update["placement"]
            assert updated["properties"]["caption"] == {"exists": True, "text": "중첩 그림 설명"}
            advance(accepted("undo"))
            assert query() == original
            bounds = original["bounds"]
            hit = accepted("pictureObjectAt", page=page, x=bounds["x"] + bounds["width"] / 2,
                           y=bounds["y"] + bounds["height"] / 2)["picture"]
            assert hit == original, hit
            assert query(requested={**address, "cellPath": []}) is None
            outside = {**address, "cellPath": address["cellPath"][:-1] + [
                {**address["cellPath"][-1], "paragraph": 999},
            ]}
            assert query(requested=outside) is None
            assert resize(requested=outside, width=600)["code"] == "invalidArgument"
            assert resize(width=0)["code"] == "invalidArgument"
            assert not resize(width=300)["outcome"]["documentChanged"]
            previous = dict(target)
            resized = advance(resize(width=900, height=450))
            assert resized == after
            assert resize(stamp=previous, width=1_000)["code"] == "staleRevision"
            result = query()
            assert result["bounds"]["width"] > bounds["width"], result
            assert (result["properties"]["width"], result["properties"]["height"]) == (900, 450)

            saved = save(worker, target, "hwpx")
            inspect_cell_contents(saved, nested, prefix, tail, image, (900, 450))
            for file_format in ("hwp", "hwpx"):
                reopened = worker.host.open_bytes(save(worker, target, file_format))
                try:
                    detail = worker.host.request(reopened, op="info")
                    original_file = worker.host.request(reopened, op="exportPictureOriginal",
                                                        expectedRevision=detail["revision"], address=address)
                    assert worker.host.copy_buffer(original_file) == image
                    prepared = worker.host.request(reopened, op="prepareSave", format="hwpx")
                    inspect_cell_contents(worker.host.copy_buffer(prepared), nested, prefix, tail,
                                          image, (900, 450))
                    worker.host.request(reopened, op="cancelSave", token=prepared["token"])
                finally:
                    worker.host.call("close", reopened)

            assert advance(accepted("undo")) == after
            assert query()["properties"]["width"] == 300
            assert advance(accepted("undo")) == before
            inspect_cell_contents(save(worker, target, "hwpx"), nested, prefix, tail)
            assert advance(accepted("redo")) == after
            inspect_cell_contents(save(worker, target, "hwpx"), nested, prefix, tail, image)
            assert advance(accepted("redo")) == after
            assert query()["properties"]["width"] == 900
            if capabilities.get("deleteTableAndPictureObjects"):
                delete = {"command": "deletePictureObject", "picture": address}
                assert call("executeCommand", command={**delete, "picture": outside})["code"] == "invalidArgument"
                after_delete = advance(accepted("executeCommand", command=delete))
                expected = {**inner, "cellPath": address["cellPath"]}
                assert after_delete == {"anchor": expected, "focus": expected}
                assert query() is None
                assert advance(accepted("undo")) == after
                assert query()["properties"]["width"] == 900

                table_position = inner if nested else left
                table_delete = {"command": "deleteTableObject", "position": table_position}
                assert call("executeCommand",
                            command={**table_delete, "position": point(0)})["code"] == "invalidArgument"
                advance(accepted("executeCommand", command=table_delete))
                with ZipFile(BytesIO(save(worker, target, "hwpx"))) as package:
                    section = ElementTree.fromstring(package.read("Contents/section0.xml"))
                    assert len(section.findall(".//hp:tbl", PARAGRAPH_NS)) == int(nested)
                    assert not section.findall(".//hp:pic", PARAGRAPH_NS)
                    if nested:
                        assert "이웃" in [node.text for node in section.findall(".//hp:t", PARAGRAPH_NS)]
                assert advance(accepted("undo")) == after
                assert query()["properties"]["width"] == 900
                advance(accepted("redo"))
                advance(accepted("undo"))

            if nested and capabilities.get("nestedTableObjectDeletion"):
                # XML document order: outer left cell, inner cell, outer right cell.
                for element, index, can_remove_inner in (("tc", 1, False), ("tbl", 1, False), ("tc", 2, True)):
                    opened = worker.wait(worker.open_bytes(protect(saved, element, index), replace=target))
                    assert opened["ok"], opened
                    target = {key: opened["info"][key] for key in ("documentId", "revision")}
                    inspect = {"kind": "tableObjectDeletion", "position": right}
                    denied = call("agentInspect", query=inspect)
                    assert denied["code"] == "unsupported", denied
                    inner_check = call("agentInspect", query={**inspect, "position": inner})
                    if can_remove_inner:
                        assert inner_check["data"] == {"canDelete": True}, inner_check
                    else:
                        assert inner_check["code"] == "unsupported", inner_check
                    clean = accepted("info")["info"]
                    assert clean["revision"] == target["revision"] and not clean["canUndo"] and not clean["isDirty"]
                    accepted("beginEdit", selection=caret(0))
                    denied = call("executeCommand", command={"command": "deleteTableObject", "position": right})
                    assert denied["code"] == "unsupported", denied
                    assert accepted("info")["info"]["revision"] == clean["revision"]
                    assert not accepted("info")["info"]["canUndo"]
                    inspect_cell_contents(save(worker, target, "hwpx"), nested, prefix, tail, image, (900, 450))
                    if can_remove_inner:
                        advance(accepted("executeCommand", command={"command": "deleteTableObject", "position": inner}))
                        assert advance(accepted("undo")) == caret(0)
                        inspect_cell_contents(save(worker, target, "hwpx"), nested, prefix, tail, image, (900, 450))

            if nested:
                opened = worker.wait(worker.open_bytes(protect(saved), replace=target))
                assert opened["ok"], opened
                target = {key: opened["info"][key] for key in ("documentId", "revision")}
                accepted("beginEdit", selection=after)
                rejected = insert_at_cell(after["focus"], PNG)
                assert rejected["code"] == "unsupported" and "protected" in rejected["error"], rejected
                assert accepted("info")["info"]["revision"] == target["revision"]
                protected = query()
                assert protected["properties"]["locked"] and not protected["canResize"], protected
                if "transform" in protected["properties"]:
                    transform = {**protected["properties"]["transform"], "horzFlip": True}
                    rejected = call("executeCommand", command={"command": "updatePictureObject",
                                                               "picture": address, "transform": transform})
                    assert rejected["code"] == "unsupported" and query() == protected, rejected
                assert call("executeCommand", command=update)["code"] == "unsupported"
                assert worker.copy_buffer(accepted("exportPictureOriginal", address=address)) == image
                assert resize(width=1_200)["code"] == "unsupported"
                if capabilities.get("deleteTableAndPictureObjects"):
                    assert call("executeCommand", command={
                        "command": "deletePictureObject", "picture": address,
                    })["code"] == "unsupported"
                    assert call("executeCommand", command={
                        "command": "deleteTableObject", "position": inner,
                    })["code"] == "unsupported"
                assert accepted("info")["info"]["revision"] == target["revision"]


def addressed_insertion(library, ending_fixture=None):
    from pathlib import Path

    with NativeWorker(library) as worker:
        def call(**request):
            return worker.wait(worker.submit(request))

        def accepted(**request):
            result = call(**request)
            assert result['ok'], result
            return result

        def insert(placement, width=None, data=PNG, expected=None):
            options = {'placement': placement}
            if width is not None:
                options['widthMm'] = width
            issued = worker.host.host_request(op='workerInsertPictureAt', worker=worker.worker,
                target=expected or target, options=options, data=data)
            return worker.wait(issued['requestId'])

        def saved(file_format='hwpx'):
            prepared = accepted(op='prepareSave', target=target, format=file_format)
            raw = worker.copy_buffer(prepared)
            accepted(op='cancelSave', documentId=target['documentId'], token=prepared['token'])
            return raw

        def xml(raw):
            with ZipFile(BytesIO(raw)) as package:
                return ElementTree.fromstring(package.read('Contents/section0.xml'))

        def flow(paragraph):
            result = []
            for node in paragraph.iter():
                if node.tag.rsplit('}', 1)[-1] == 't':
                    result.extend(node.text or '')
                elif node.tag.rsplit('}', 1)[-1] == 'pic':
                    result.append('<picture>')
            return result

        assert worker.host.call('capabilities')['insertPictureAt']
        info = accepted(op='new', replace=None)['info']
        target = {key:info[key] for key in ('documentId','revision')}
        start = dict(section=0,paragraph=0,scalarOffset=0,cellPath=[])
        accepted(op='beginEdit', target=target, selection=dict(anchor=start,focus=start))
        target['revision'] = accepted(op='pasteText', target=target, text='서문\n앞😀기준뒤')['outcome']['revision']
        prior = dict(anchor=start,focus={**start,'scalarOffset':1})
        accepted(op='setSelection', target=target, selection=prior)
        original = saved()
        after = dict(kind='after',section=0,paragraph=1,scalarOffset=4)
        for options, width, data in [(after,4.9,PNG),(after,400.1,PNG),({**after,'paragraph':999},25.4,PNG),(after,25.4,b'not an image')]:
            rejected = insert(options,width,data)
            assert not rejected['ok'], rejected
            assert accepted(op='info')['info']['revision'] == target['revision']
            assert saved() == original
        stale = dict(target)
        result = insert(after,25.4)
        assert result['ok'], result
        target['revision'] = result['outcome']['revision']
        assert not insert(after,25.4,expected=stale)['ok']
        document = saved()
        paragraphs=xml(document).findall('hp:p',PARAGRAPH_NS)
        assert len(paragraphs)==2 and flow(paragraphs[1]) == [*'앞😀기준','<picture>','뒤'], [flow(p) for p in paragraphs]
        pic=paragraphs[1].find('.//hp:pic',PARAGRAPH_NS)
        size=pic.find('hp:sz',PARAGRAPH_NS)
        assert (size.get('width'),size.get('height')) == ('7200','3600'),size.attrib
        assert pic.find('hp:pos',PARAGRAPH_NS).get('treatAsChar') == '1'
        with ZipFile(BytesIO(document)) as package:
            assert any(package.read(entry)==PNG for entry in package.namelist() if entry.startswith('BinData/'))
        undone=accepted(op='undo', target=target)['outcome']
        assert undone['selection'] == prior, undone
        target['revision']=undone['revision']
        assert [flow(p) for p in xml(saved()).findall('hp:p',PARAGRAPH_NS)] == [list('서문'),list('앞😀기준뒤')]

        fixture=Path(ending_fixture) if ending_fixture else Path(__file__).resolve().parents[3] / 'samples/issue5599_oracle/3191107_leave_request_form.hwpx'
        reopened = worker.wait(worker.open_bytes(fixture.read_bytes(),replace=target))
        assert reopened['ok'],reopened
        target = {key:reopened['info'][key] for key in ('documentId','revision')}
        tables=xml(saved()).findall('.//hp:tbl',PARAGRAPH_NS)
        assert tables
        first=accepted(op='agentInspect',target=target,query={'kind':'info'})['data']['firstBody']
        accepted(op='beginEdit',target=target,selection=dict(anchor=first,focus=first))
        result=insert({'kind':'end'})
        assert result['ok'],result
        target['revision']=result['outcome']['revision']
        root=xml(saved())
        after_tables=root.findall('.//hp:tbl',PARAGRAPH_NS)
        assert len(after_tables)==len(tables) and all(ElementTree.tostring(a)==ElementTree.tostring(b) for a,b in zip(tables,after_tables))
        paragraph=root.findall('hp:p',PARAGRAPH_NS)[-1]
        pic=paragraph.find('hp:run/hp:pic',PARAGRAPH_NS)
        assert pic is not None and flow(paragraph)==['<picture>']
        size=pic.find('hp:sz',PARAGRAPH_NS)
        assert (size.get('width'),size.get('height'))==('300','150'),size.attrib
        target['revision']=accepted(op='undo',target=target)['outcome']['revision']
        assert not xml(saved()).findall('.//hp:pic',PARAGRAPH_NS)

        # WinUI starts the edit session only after a picture is selected in a fresh document.
        info = accepted(op="new", replace=target)["info"]
        target = {key: info[key] for key in ("documentId", "revision")}
        accepted(op="beginEdit", target=target, selection=caret(0))
        inserted = insert({"kind": "after", "section": 0, "paragraph": 0, "scalarOffset": 0})
        assert inserted["ok"], inserted
        target["revision"] = inserted["outcome"]["revision"]
        assert [flow(p) for p in xml(saved()).findall("hp:p", PARAGRAPH_NS)] == [["<picture>"]]
        inputs = {fmt: saved(fmt) for fmt in ("hwp", "hwpx")}
        for fmt, source in inputs.items():
            opened = worker.wait(worker.open_bytes(source, replace=target))
            assert opened["ok"] and not opened["info"]["editing"], opened
            target = {key: opened["info"][key] for key in ("documentId", "revision")}
            # The section and column definitions precede the picture in this paragraph.
            address = {"section": 0, "paragraph": 0, "control": 2}
            picture = accepted(op="pictureObject", target=target, address=address, page=0)["picture"]
            bounds = picture["bounds"]
            hit = accepted(op="pictureObjectAt", target=target, page=0,
                           x=bounds["x"] + bounds["width"] / 2, y=bounds["y"] + bounds["height"] / 2)
            assert hit["picture"]["address"] == address
            start = accepted(op="pageSetup", target=target, page=0)["pageSetup"]["startPosition"]
            accepted(op="beginEdit", target=target, selection={"anchor": start, "focus": start})
            command = {"command": "deletePictureObject", "picture": address}
            previous = dict(target)
            deleted = accepted(op="executeCommand", target=target, command=command)["outcome"]
            assert deleted["documentChanged"] and deleted["historyChanged"]
            target["revision"] = deleted["revision"]
            assert call(op="executeCommand", target=previous, command=command)["code"] == "staleRevision"
            empty = saved(fmt)
            target["revision"] = accepted(op="undo", target=target)["outcome"]["revision"]
            assert not accepted(op="info")["info"]["canUndo"]
            assert worker.copy_buffer(accepted(op="exportPictureOriginal", target=target, address=address)) == PNG
            reopened = worker.wait(worker.open_bytes(empty, replace=target))
            assert reopened["ok"], reopened
            target = {key: reopened["info"][key] for key in ("documentId", "revision")}
            assert [flow(p) for p in xml(saved()).findall("hp:p", PARAGRAPH_NS)] == [[]]

if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--library", required=True)
    library = parser.parse_args().library
    run(library)
    cell_insertion(library)
    addressed_insertion(library)
