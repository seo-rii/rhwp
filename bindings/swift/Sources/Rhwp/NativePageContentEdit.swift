import Foundation

enum NativePageContentKind: CaseIterable {
    case header, footer, watermark

    var title: String {
        switch self {
        case .header: return "머리말"
        case .footer: return "꼬리말"
        case .watermark: return "워터마크"
        }
    }
}

struct NativePageContentEdit {
    struct Paragraph {
        let text: String
        let editable: Bool
    }

    let kind: NativePageContentKind
    let page: Int
    let state: NativeDocumentState
    let section: Int
    let applyTo: Int?
    let startPosition: [String: Any]?
    let bounds: CGRect?
    let paragraphs: [Paragraph]

    init(kind: NativePageContentKind, page: Int, state: NativeDocumentState, payload: [String: Any]) throws {
        self.kind = kind
        self.page = page
        self.state = state
        section = try nativeInt(payload, "section")
        startPosition = payload["startPosition"] as? [String: Any]
        if let geometry = payload["bounds"] as? [String: Any],
           let x = geometry["x"] as? Double, let y = geometry["y"] as? Double,
           let width = geometry["width"] as? Double, let height = geometry["height"] as? Double,
           [x, y, width, height].allSatisfy(\.isFinite), width >= 0, height >= 0 {
            bounds = CGRect(x: x, y: y, width: width, height: height)
        } else if kind != .watermark, payload["bounds"] == nil || payload["bounds"] is NSNull {
            // Older headerFooterEdit workers expose paragraphs but no hit-test geometry.
            bounds = nil
        } else {
            throw RhwpNativeHostError.invalidResponse
        }
        switch kind {
        case .watermark:
            guard let value = payload["text"] as? String else { throw RhwpNativeHostError.invalidResponse }
            applyTo = nil
            paragraphs = [Paragraph(text: value, editable: true)]
        case .header, .footer:
            let range = try nativeInt(payload, "applyTo")
            guard (0...2).contains(range), let values = payload["paragraphs"] as? [[String: Any]], !values.isEmpty else {
                throw RhwpNativeHostError.invalidResponse
            }
            applyTo = range
            paragraphs = try values.map { value in
                guard let text = value["text"] as? String, let editable = value["editable"] as? Bool else {
                    throw RhwpNativeHostError.invalidResponse
                }
                return Paragraph(text: text, editable: editable)
            }
        }
    }

    var scope: String {
        let sectionLabel = "\(section + 1)구역"
        switch applyTo {
        case 0: return sectionLabel + " · 양쪽"
        case 1: return sectionLabel + " · 짝수 쪽"
        case 2: return sectionLabel + " · 홀수 쪽"
        default: return sectionLabel
        }
    }

    func command(drafts: [Int: String]) throws -> [String: Any]? {
        let changes: [[String: Any]] = try drafts.keys.sorted().compactMap { index in
            guard paragraphs.indices.contains(index), let draft = drafts[index] else {
                throw RhwpNativeHostError.invalidResponse
            }
            let normalized = draft.replacingOccurrences(of: "\r\n", with: "\n").replacingOccurrences(of: "\r", with: "\n")
            guard normalized != paragraphs[index].text else { return nil }
            guard paragraphs[index].editable else {
                throw RhwpNativeHostError.failed(code: "invalidArgument", message: "읽기 전용 문단입니다.")
            }
            return ["paragraph": index, "text": normalized]
        }
        guard let first = changes.first else { return nil }
        if kind == .watermark {
            guard let text = first["text"] as? String else { throw RhwpNativeHostError.invalidResponse }
            return ["command": "setWatermark", "section": section, "text": text]
        }
        guard let applyTo else { throw RhwpNativeHostError.invalidResponse }
        return ["command": "setHeaderFooterText", "section": section, "isHeader": kind == .header,
                "applyTo": applyTo, "paragraphs": changes]
    }
}
