import Foundation
import XCTest
@testable import RhwpAppKit

final class DocumentViewportTests: XCTestCase {
    private func document(_ count: Int, revision: UInt64 = 1) throws -> ViewerDocument {
        try ViewerDocument(info: ["documentId": UInt64(4), "fontGeneration": UInt64(1),
                                  "revision": revision, "pageCount": count, "isDirty": false])
    }

    func testLivePageAndHitDuringScrollAndStripRebalancing() throws {
        let doc = try document(24)
        let pages = (4...10).map { ViewerPage(document: doc, index: $0, width: 650, height: 810) }
        let size = CGSize(width: 800, height: 640)
        let strip = DocumentPageStrip(pages: pages, viewport: size, zoom: 1.5, padding: 20)
        let old = try XCTUnwrap(strip.pageFrames[6])
        let clip = CGRect(x: 68, y: old.midY, width: size.width, height: size.height)
        let active = strip.visiblePage(in: clip, current: 5)
        XCTAssertEqual(active, 6)
        let hit = try XCTUnwrap(strip.hit(at: CGPoint(x: old.midX, y: old.midY),
                                          pages: Dictionary(uniqueKeysWithValues: pages.map { ($0.index, $0) })))
        XCTAssertEqual(hit.page.index, 6)
        XCTAssertEqual(hit.location, CGPoint(x: 325, y: 405))
        let next = DocumentPageStrip(pages: Array(pages.dropFirst()), viewport: size, zoom: 1.5, padding: 20)
        let origin = try XCTUnwrap(next.originKeepingPage(6, from: old, viewport: clip))
        XCTAssertEqual(origin.y - (try XCTUnwrap(next.pageFrames[6])).minY, clip.minY - old.minY)
    }

    func testRetinaTilesRetainScaleAndIdentityDuringSmallScrollAndFocusResize() throws {
        let page = ViewerPage(document: try document(4), index: 1, width: 1600, height: 2100)
        let wide = CGRect(x: 30, y: 0, width: 1400, height: 780)
        let tiles = PageTileRequest.visible(on: page, in: wide, zoom: 1.5, backingScale: 2)
        XCTAssertGreaterThan(tiles.count, 4)
        XCTAssertTrue(tiles.allSatisfy { $0.raster.scale == 3 && $0.raster.rect.width * 3 <= 1024.001 })
        let ids = Set(tiles.map(\.id))
        let scrolled = wide.offsetBy(dx: 0, dy: 8)
        XCTAssertEqual(ids, Set(PageTileRequest.visible(on: page, in: scrolled, zoom: 1.5, backingScale: 2).map(\.id)))
        let inset = wide.insetBy(dx: 0, dy: 120)
        XCTAssertTrue(Set(PageTileRequest.visible(on: page, in: inset, zoom: 1.5, backingScale: 2).map(\.id)).isSubset(of: ids))
        let edited = ViewerPage(document: try document(4, revision: 2), index: 1, width: 1600, height: 2100)
        XCTAssertTrue(Set(PageTileRequest.visible(on: edited, in: wide, zoom: 1.5, backingScale: 2).map(\.id)).isDisjoint(with: ids))
    }

    func testEditedLineMatchesFullNativeFrameAfterKoreanInput() throws {
        let viewer = NativeViewer()
        defer { try? viewer.shutdown() }
        let doc = try viewer.newDocument()
        let originalPage = try viewer.page(0, document: doc)
        let viewport = CGRect(x: 0, y: 0, width: min(900, originalPage.width), height: min(420, originalPage.height))
        let first = try viewer.render(try XCTUnwrap(RasterRequest(page: originalPage, visible: viewport,
                                                                 zoom: 1, backingScale: 2)))
        let start = TextPosition(section: 0, paragraph: 0, scalarOffset: 0, cellPath: [])
        _ = try viewer.select(TextSelection(anchor: start, focus: start))
        let state = try viewer.replaceText("한글 입력")
        let page = try viewer.page(0, document: state.document)
        let caret = try XCTUnwrap(state.caret)
        let line = try XCTUnwrap(PageTileRequest.editedLine(on: page, caret: caret, in: viewport,
                                                           zoom: 1, backingScale: 2))
        let partial = try viewer.render(line.raster)
        let full = try viewer.render(try XCTUnwrap(RasterRequest(page: page, visible: viewport, zoom: 1, backingScale: 2)))
        XCTAssertTrue(line.id.isEditedLine)
        XCTAssertEqual(line.raster.scale, 2)
        XCTAssertLessThan(partial.height, full.height / 2)
        XCTAssertEqual(first.width, full.width)
        XCTAssertEqual(first.height, full.height)
        var changed = 0
        for row in 0..<partial.height {
            let offset = (partial.originY - full.originY + row) * full.stride + (partial.originX - full.originX) * 4
            let bytes = offset..<(offset + partial.width * 4)
            let bandOffset = row * partial.stride
            XCTAssertEqual(partial.bytes[bandOffset..<(bandOffset + partial.width * 4)], full.bytes[bytes])
            changed += zip(first.bytes[bytes], full.bytes[bytes]).filter { $0 != $1 }.count
        }
        XCTAssertGreaterThan(changed, 0)
        XCTAssertNil(PageTileRequest.editedLine(on: page, caret: caret,
                                               in: viewport.offsetBy(dx: 0, dy: viewport.height), zoom: 1, backingScale: 2))
    }

    func testToolbarFollowsAccumulatedDirectionAndCanAlwaysBeRevealed() {
        var toolbar = ScrollToolbar()
        toolbar.userScrolled(by: 30)
        toolbar.userScrolled(by: -2)
        toolbar.userScrolled(by: 30)
        XCTAssertFalse(toolbar.hidden)
        toolbar.userScrolled(by: 14)
        XCTAssertTrue(toolbar.hidden)
        toolbar.userScrolled(by: 100)
        toolbar.userScrolled(by: -19)
        XCTAssertTrue(toolbar.hidden)
        toolbar.userScrolled(by: -1)
        XCTAssertFalse(toolbar.hidden)
        toolbar.userScrolled(by: 44)
        toolbar.show()
        XCTAssertFalse(toolbar.hidden)
        toolbar.userScrolled(by: 5)
        XCTAssertFalse(toolbar.hidden)
    }

    func testAccessibilityConvertsExactUTF16SelectionInNestedParagraph() throws {
        let cell = TextPosition.CellPath(control: 2, cell: 3, paragraph: 0)
        let start = TextPosition(section: 0, paragraph: 1, scalarOffset: 8, cellPath: [cell])
        let node = AccessibleParagraph(key: "cell", role: "tableCellParagraph", text: "한😀글",
                                       start: start, textComplete: true, pageBounds: nil, cellLayout: nil)
        let emoji = NSRange(location: 1, length: 2)
        let selected = try XCTUnwrap(node.nativeSelection(emoji))
        XCTAssertEqual(selected.anchor.scalarOffset, 9)
        XCTAssertEqual(selected.focus.scalarOffset, 10)
        XCTAssertEqual(node.selectedRange(TextSelection(anchor: selected.focus, focus: selected.anchor)), emoji)
        XCTAssertNil(node.nativeSelection(NSRange(location: 2, length: 0)))
        XCTAssertNil(node.nativeSelection(NSRange(location: NSNotFound, length: 0)))
        XCTAssertNil(node.nativeSelection(NSRange(location: 1, length: Int.max)))
    }

    func testAccessibilityClipsASelectionToThePageFragment() {
        let start = TextPosition(section: 0, paragraph: 0, scalarOffset: 10, cellPath: [])
        let node = AccessibleParagraph(key: "body", role: "bodyParagraph", text: "둘😀쪽",
                                       start: start, textComplete: true, pageBounds: nil, cellLayout: nil)
        func range(_ anchor: UInt32, _ focus: UInt32) -> NSRange? {
            var a = start, f = start
            a.scalarOffset = anchor
            f.scalarOffset = focus
            return node.selectedRange(TextSelection(anchor: a, focus: f))
        }
        XCTAssertEqual(range(4, 12), NSRange(location: 0, length: 3))
        XCTAssertEqual(range(20, 11), NSRange(location: 1, length: 3))
        XCTAssertEqual(range(13, 13), NSRange(location: 4, length: 0))
        XCTAssertNil(range(4, 10))
        XCTAssertNil(range(4, 4))
        XCTAssertNil(range(14, 14))
    }

    func testAccessibilityReadsRegionsBetweenParagraphs() throws {
        let position = #"{"section":0,"paragraph":0,"scalarOffset":0,"cellPath":[]}"#
        func node(_ key: String, _ text: String) -> String {
            #"{"key":"\#(key)","role":"bodyParagraph","text":"\#(text)","start":\#(position),"textComplete":true}"#
        }
        let bounds = #"[{"x":1,"y":2,"width":3,"height":4}]"#
        let json = #"{"revision":1,"fontGeneration":1,"scope":"bodyAndTableCellText","page":0,"complete":true,"#
            + #""truncated":false,"nodes":[\#(node("a", "앞")),\#(node("b", "뒤"))],"regions":["#
            + #"{"kind":"header","nodeIndex":0,"items":[{"kind":"paragraph","text":"머리글","pageBounds":\#(bounds)}],"pageBounds":[]},"#
            + #"{"kind":"picture","nodeIndex":1,"label":"매출","items":[],"pageBounds":\#(bounds)},"#
            + #"{"kind":"footer","nodeIndex":2,"items":[{"kind":"paragraph","text":"- 1 -","pageBounds":\#(bounds)}],"pageBounds":[]}]}"#
        let snapshot = try JSONDecoder().decode(PageAccessibilitySnapshot.self, from: Data(json.utf8))
        let read = snapshot.content.map { content -> String in
            switch content {
            case let .paragraph(paragraph): return paragraph.text
            case let .region(entry): return "\(entry.name)\(entry.isImage ? "*" : ""):\(entry.text ?? "")"
            case let .form(form): return form.name
            }
        }
        XCTAssertEqual(read, ["머리말:머리글", "앞", "그림*:매출", "뒤", "꼬리말:- 1 -"])
    }

    func testAccessibilityOffersOnlyChangesAFormControlAccepts() throws {
        func form(_ state: String, addressed: Bool = true) throws -> AccessibleForm {
            let anchor = #""anchor":{"position":{"section":0,"paragraph":3,"scalarOffset":1,"cellPath":[]},"control":2,"inline":true},"#
            let json = #"{"kind":"form","nodeIndex":0,"label":"동의","items":[],"pageBounds":[],\#(addressed ? anchor : "")"#
                + #""form":{\#(state),"password":false,"multiLine":false}}"#
            let region = try JSONDecoder().decode(AccessibleRegion.self, from: Data(json.utf8))
            guard case let .form(form)? = region.content.first else { throw ViewerError.invalidReply }
            return form
        }
        let usable = #""enabled":true,"readOnly":false"#
        let check = try form(#""type":"checkBox","value":1,\#(usable)"#)
        XCTAssertEqual(check.name, "동의")
        XCTAssertEqual(check.address?.control, 2)
        XCTAssertEqual(check.press, .value(0))
        XCTAssertNil(check.entry("글"))
        XCTAssertNil(try form(#""type":"checkBox","value":1,\#(usable)"#, addressed: false).press)
        XCTAssertNil(try form(#""type":"checkBox","value":1,"enabled":false,"readOnly":false"#).press)
        XCTAssertEqual(try form(#""type":"radioButton","value":1,\#(usable)"#).press, .value(1))
        XCTAssertNil(try form(#""type":"pushButton","text":"확인",\#(usable)"#).press)
        let combo = try form(#""type":"comboBox","text":"나","items":["가","나"],\#(usable)"#)
        XCTAssertEqual(combo.step(-1), .text("가"))
        XCTAssertNil(combo.step(1))
        XCTAssertNil(combo.entry("다"))
        XCTAssertEqual(try form(#""type":"edit","text":"",\#(usable)"#).entry("이름"), .text("이름"))
        XCTAssertNil(try form(#""type":"edit","text":"","enabled":true,"readOnly":true"#).entry("이름"))
    }

    func testAccessibilityReadsAParagraphAcrossPagesInSeveralRequests() throws {
        let viewer = NativeViewer()
        defer { try? viewer.shutdown() }
        _ = try viewer.newDocument()
        let start = TextPosition(section: 0, paragraph: 0, scalarOffset: 0, cellPath: [])
        _ = try viewer.select(TextSelection(anchor: start, focus: start))
        let source = (0..<600).map { "가" + String(format: "%04d", $0) + "나다라 " }.joined()
        let edited = try viewer.replaceText(source)
        XCTAssertEqual(edited.document.pageCount, 3)
        var joined = ""
        for index in 0..<edited.document.pageCount {
            let page = try viewer.page(index, document: edited.document)
            let snapshot = try viewer.accessibilitySnapshot(for: page)
            XCTAssertFalse(snapshot.truncated)
            let part = snapshot.nodes.map(\.text).joined()
            XCTAssertLessThan(part.count, source.count)
            joined += part
        }
        XCTAssertEqual(joined, source)
    }

    func testAccessibilityContinuesPastTheNodeLimit() throws {
        let viewer = NativeViewer()
        defer { try? viewer.shutdown() }
        let form = URL(fileURLWithPath: #filePath)
            .appendingPathComponent("../../../../../samples/issue5599_oracle/3191107_leave_request_form.hwpx").standardized
        let document = try viewer.open(form)
        let page = try viewer.page(0, document: document)
        let whole = try viewer.accessibilitySnapshot(for: page)
        XCTAssertGreaterThan(whole.nodes.count, 20)
        let parts = try viewer.accessibilitySnapshot(for: page, nodeLimit: whole.nodes.count / 5)
        XCTAssertEqual(parts.nodes.map(\.key), whole.nodes.map(\.key))
        XCTAssertEqual(parts.truncated, whole.truncated)
        XCTAssertEqual(whole.nodes.filter { $0.text.filter { !$0.isWhitespace } == "생년월일" }.count, 2)
    }

    func testKoreanWordAndSentenceSelectionCopyNativeText() throws {
        let viewer = NativeViewer()
        defer { try? viewer.shutdown() }
        _ = try viewer.newDocument()
        let start = TextPosition(section: 0, paragraph: 0, scalarOffset: 0, cellPath: [])
        _ = try viewer.select(TextSelection(anchor: start, focus: start))
        let inserted = try viewer.replaceText("첫 문장입니다. 둘째 문장입니다.")
        var point = start
        point.scalarOffset = 3
        for (unit, text) in [(TextSelectionUnit.word, "문장입니다"), (.sentence, "첫 문장입니다.")] {
            let state = try viewer.selectTextUnit(unit, at: point)
            XCTAssertEqual(state.document.revision, inserted.document.revision)
            let selected = try XCTUnwrap(state.selection)
            XCTAssertEqual(selected.extendingUnit(to: point), selected)
            if selected.anchor == start {
                XCTAssertEqual(selected.extendingUnit(to: start), selected)
            } else {
                XCTAssertEqual(selected.extendingUnit(to: start), TextSelection(anchor: selected.focus, focus: start))
            }
            let reply = try viewer.editorRequest("copySelection")
            let payload = try XCTUnwrap(reply["payload"] as? [String: Any])
            XCTAssertEqual(payload["plainText"] as? String, text)
        }
    }

    func testNeighboringPagesMatchNativeAtPhysicalResolution() throws {
        guard let path = ProcessInfo.processInfo.environment["RHWP_QUICKLOOK_HWP"] else {
            throw XCTSkip("Set RHWP_QUICKLOOK_HWP to a multipage HWP fixture")
        }
        let viewer = NativeViewer()
        defer { try? viewer.shutdown() }
        let doc = try viewer.open(URL(fileURLWithPath: path))
        XCTAssertGreaterThan(doc.pageCount, 1)
        for index in 0...1 {
            let page = try viewer.page(index, document: doc)
            let visible = CGRect(x: 112, y: 114, width: 210, height: 110)
            let request = try XCTUnwrap(RasterRequest(page: page, visible: visible, zoom: 1, backingScale: 2))
            let direct = try viewer.render(request)
            let tiles = PageTileRequest.visible(on: page, in: visible, zoom: 1, backingScale: 2)
            XCTAssertEqual(tiles.count, 1)
            let tiled = try viewer.render(try XCTUnwrap(tiles.first).raster)
            for row in 0..<direct.height {
                let start = (direct.originY - tiled.originY + row) * tiled.stride + (direct.originX - tiled.originX) * 4
                let ref = row * direct.stride
                XCTAssertEqual(tiled.bytes[start..<(start + direct.width * 4)], direct.bytes[ref..<(ref + direct.width * 4)])
            }
        }
    }
}
