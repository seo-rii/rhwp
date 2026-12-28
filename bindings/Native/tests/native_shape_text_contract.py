#!/usr/bin/env python3
"""Native shape placement, protected/nested addresses, text and Korean composition."""

import argparse
from io import BytesIO
from xml.dom import minidom
from zipfile import ZipFile

from native_equation_contract import NativeWorker, caret


def nested_shape(document, protected=False):
    """Place the existing shape in the nested table, keeping both cells' control 0."""
    out = BytesIO()
    with ZipFile(BytesIO(document)) as src, ZipFile(out, "w") as dst:
        for info in src.infolist():
            data = src.read(info)
            if info.filename == "Contents/section0.xml":
                xml = minidom.parseString(data)
                shape, = xml.getElementsByTagName("hp:rect")
                tables = xml.getElementsByTagName("hp:tbl")
                assert len(tables) == 2
                cell = tables[-1].getElementsByTagName("hp:tc")[0]
                if protected:
                    cell.setAttribute("protect", "1")
                cell.getElementsByTagName("hp:run")[0].insertBefore(shape, cell.getElementsByTagName("hp:run")[0].firstChild)
                data = xml.toxml(encoding="utf-8")
            dst.writestr(info, data)
    return out.getvalue()


def run(library):
    with NativeWorker(library) as worker:
        def send(op, **args):
            return worker.wait(worker.submit({"op": op, **args}))

        def accepted(op, **args):
            response = send(op, **args)
            assert response["ok"], response
            return response

        def edit(op, **args):
            outcome = accepted(op, target=target, **args)["outcome"]
            target["revision"] = outcome["revision"]
            return outcome

        def command(name, **fields):
            return edit("executeCommand", command={"command": name, **fields})

        def shape(address):
            return accepted("shapeObject", target=target, address=address)["shape"]

        def save(fmt):
            e = accepted("prepareSave", target=target, format=fmt)
            data = worker.copy_buffer(e)
            accepted("cancelSave", documentId=target["documentId"], token=e["token"])
            return data

        def text_at(position):
            edit("setSelection", selection={"anchor":position, "focus":position})
            return accepted("imeContext", target=target)["context"]["text"]

        def change_shape(address, **props):
            return command("updateShapeObject", shape=address, properties=props)

        caps = worker.host.call("capabilities")
        assert caps["shapeObjectProperties"] and caps["shapeTextEditing"] and caps["exportPictureOriginal"]
        opened = accepted("new")["info"]
        target = {k:opened[k] for k in ("documentId","revision")}
        accepted("beginEdit", target=target, selection=caret(0))
        edit("replace", text="앞뒤")
        edit("setSelection", selection=caret(0,1))
        command("insertShape", shape="rectangle", width=9200,height=5600)
        address = {"section":0,"paragraph":1,"control":0}
        initial = shape(address)
        assert initial["canEditText"] and initial["editable"] and initial["textStart"] is None
        props = {"treatAsChar":False,"horzRelTo":"Para","vertRelTo":"Para",
                 "horzAlign":"Left","vertAlign":"Top","textWrap":"Square","allowOverlap":True,
                 "horzOffset":-180,"vertOffset":220,"outerMarginLeft":110,"outerMarginRight":240,
                 "borderColor":0x3377BB,"borderWidth":42,"lineType":3,"lineAlpha":190,
                 "fillType":"solid","fillBgColor":0xEEDDAA,"fillPatType":2,"fillPatColor":0x2211CC,
                 "fillAlpha":138}
        old = dict(target)
        assert change_shape(address, **props)["documentChanged"]
        applied = shape(address)
        assert {k:applied["properties"][k] for k in props} == props
        assert not change_shape(address, **props)["documentChanged"]
        assert send("shapeObject",target=old,address=address)["code"] == "staleRevision"
        edit("undo")
        assert shape(address)["properties"] == initial["properties"]
        edit("redo")

        outcome = command("editShapeText",shape=address)
        position = outcome["selection"]["focus"]
        assert outcome["documentChanged"] and position["cellPath"][-1] == {"control":0,"cell":0,"paragraph":0}
        assert shape(address)["textStart"] == position
        assert not command("editShapeText",shape=address)["documentChanged"]
        edit("replace",text="첫 문단")
        selection = {"anchor":position, "focus":{**position,"scalarOffset":1}}
        edit("setSelection",selection=selection)
        command("formatCharacters",bold=True,textColor="#d50077")
        final = {**position,"scalarOffset":4}
        edit("setSelection",selection={"anchor":final,"focus":final})
        second = command("splitParagraph")["selection"]["focus"]
        assert second["cellPath"][-1]["paragraph"] == 1
        comp = edit("beginComposition")["compositionId"]
        edit("updateComposition", compositionId=comp, text="ㅎ")
        edit("updateComposition", compositionId=comp, text="한")
        edit("commitComposition", compositionId=comp)
        assert text_at(second) == "한" and text_at(position) == "첫 문단"
        change_shape(address,tbMarginLeft=116,tbMarginRight=774,tbVerticalAlign="Bottom")
        assert shape(address)["properties"]["tbVerticalAlign"] == "Bottom"
        edit("setSelection",selection=selection)
        fmt = accepted("selectionFormatting",target=target,fontGeneration=opened["fontGeneration"],selection=selection)
        assert fmt["formatting"]["bold"] == {"kind":"uniform","value":True}
        for kind in ("hwp","hwpx"):
            handle = worker.host.open_bytes(save(kind))
            try:
                revision = worker.host.request(handle,op="info")["revision"]
                result = worker.host.request(handle,op="shapeObject",expectedRevision=revision,address=address)["shape"]
                for key in ("fillBgColor","horzOffset","outerMarginLeft","borderColor","lineType","tbVerticalAlign"):
                    assert result["properties"][key] == applied["properties"].get(key,"Bottom"), (kind,key,result)
                worker.host.request(handle,op="beginEdit",expectedRevision=revision,selection={"anchor":second,"focus":second})
                assert worker.host.request(handle,op="imeContext",expectedRevision=revision)["context"]["text"] == "한"
                worker.host.request(handle,op="setSelection",expectedRevision=revision,selection=selection)
                verify = worker.host.request(handle,op="selectionFormatting",expectedRevision=revision,fontGeneration=0,selection=selection)
                assert verify["formatting"]["textColor"] == {"kind":"uniform","value":"#d50077"}
            finally:
                worker.host.call("close",handle)

        edit("setSelection",selection=caret(2))
        outer = command("createTable",rows=1,columns=1)["selection"]["focus"]
        inner = command("createTable",rows=1,columns=1)["selection"]["focus"]
        document = save("hwpx")
        nested_address = {"section":inner["section"],"paragraph":inner["paragraph"],"control":0,"cellPath":inner["cellPath"]}
        for protect in (False,True):
            opened = worker.wait(worker.open_bytes(nested_shape(document,protect),replace=target))["info"]
            target = {k:opened[k] for k in ("documentId","revision")}
            accepted("beginEdit",target=target,selection=caret(0))
            value = shape(nested_address)
            assert value["editable"] != protect
            request = {"command":"updateShapeObject","shape":nested_address,"properties":{"outerMarginLeft":331}}
            if protect:
                assert send("executeCommand",target=target,command=request)["code"] == "unsupported"
                assert send("executeCommand",target=target,command={"command":"editShapeText","shape":nested_address})["code"] == "unsupported"
            else:
                assert edit("executeCommand",command=request)["documentChanged"]
                inside = command("editShapeText",shape=nested_address)["selection"]["focus"]
                assert inside["cellPath"][:-1] == inner["cellPath"]
                assert text_at(inside) == "첫 문단"
                assert len(inside["cellPath"]) > len(outer["cellPath"])
                assert send("shapeObject",target=target,address=address)["code"] == "invalidArgument"
                change_shape(nested_address,outerMarginLeft=110)
                assert shape(nested_address)["properties"]["outerMarginLeft"] == 110
    print("PASS shape placement, text runs, IME, nested shapes, history and HWP/HWPX round trips")


if __name__ == "__main__":
    parser=argparse.ArgumentParser()
    parser.add_argument("--library",required=True)
    run(parser.parse_args().library)
