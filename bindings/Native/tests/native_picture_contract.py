#!/usr/bin/env python3
"""Exercise native picture insertion, selection, resize, history, and file round trips."""

import argparse
from base64 import b64decode
from io import BytesIO
from xml.etree import ElementTree
from zipfile import ZipFile

from native_equation_contract import NativeWorker, PARAGRAPH_NS, caret, point
from native_host import NativeCallError


PNG = b64decode(
    "iVBORw0KGgoAAAANSUhEUgAAAAQAAAACCAIAAADwyuo0AAAAEklEQVR42mN86KbMAANMDEgA"
    "AB/8AU6Xru/FAAAAAElFTkSuQmCC"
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

        for image in (PNG, JPEG):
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
            hit = accepted(op="pictureObjectAt", target=target, page=0,
                           x=bounds["x"] + bounds["width"] / 2,
                           y=bounds["y"] + bounds["height"] / 2)
            assert hit["picture"] == picture, hit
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

            advance(accepted(op="undo", target=target)["outcome"])
            inspect(save(), ["앞", "", "뒤"], image, (300, 150))
            outcome = advance(accepted(op="undo", target=target)["outcome"])
            assert outcome["selection"] == insertion
            assert query() is None
            inspect(save(), ["앞뒤"])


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

    def inspect_cell_contents(hwpx, nested, prefix, tail, image=None):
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
            assert (size.get("width"), size.get("height")) == ("300", "150")
            assert package.read(asset) == image

    with NativeWorker(library) as worker:
        def call(op, **arguments):
            return worker.wait(worker.submit({"op": op, "target": target, **arguments}))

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

        capabilities = worker.host.call("capabilities")
        assert capabilities["createTableInCell"] and capabilities["insertPictureInCell"]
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

            advance(accepted("replace", text=prefix + tail))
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

            inspect_cell_contents(save(worker, target, "hwpx"), nested, prefix, tail, image)
            for file_format in ("hwp", "hwpx"):
                reopened = worker.host.open_bytes(save(worker, target, file_format))
                try:
                    prepared = worker.host.request(reopened, op="prepareSave", format="hwpx")
                    inspect_cell_contents(worker.host.copy_buffer(prepared), nested, prefix, tail, image)
                    worker.host.request(reopened, op="cancelSave", token=prepared["token"])
                finally:
                    worker.host.call("close", reopened)

            assert advance(accepted("undo")) == before
            inspect_cell_contents(save(worker, target, "hwpx"), nested, prefix, tail)
            assert advance(accepted("redo")) == after
            inspect_cell_contents(save(worker, target, "hwpx"), nested, prefix, tail, image)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--library", required=True)
    library = parser.parse_args().library
    run(library)
    cell_insertion(library)
