import Foundation

/// JSON with numbers and truth values kept apart.
indirect enum EditingValue: Equatable {
    case null
    case bool(Bool)
    case integer(Int64)
    case number(Double)
    case text(String)
    case list([EditingValue])
    case object([String: EditingValue])

    init(_ reply: Any) throws {
        let wrapped = try JSONSerialization.data(withJSONObject: ["value": reply])
        self = try JSONDecoder().decode([String: EditingValue].self, from: wrapped)["value"] ?? .null
    }

    /// The value in the form that a request to the document engine takes.
    var request: Any {
        switch self {
        case .null: return NSNull()
        case let .bool(value): return value
        case let .integer(value): return value
        case let .number(value): return value
        case let .text(value): return value
        case let .list(values): return values.map(\.request)
        case let .object(values): return values.mapValues(\.request)
        }
    }

    var text: String? { if case let .text(value) = self { return value } else { return nil } }
    var list: [EditingValue]? { if case let .list(value) = self { return value } else { return nil } }
    var object: [String: EditingValue]? { if case let .object(value) = self { return value } else { return nil } }
    var number: Double? {
        switch self {
        case let .integer(value): return Double(value)
        case let .number(value): return value
        default: return nil
        }
    }

    fileprivate var isBlank: Bool {
        switch self {
        case .null: return true
        case let .text(value): return value.isEmpty
        case let .list(value): return value.isEmpty
        case let .object(value): return value.isEmpty
        default: return false
        }
    }

    /// Follows a dotted path. A number indexes a list and an empty path is the value itself.
    func at(_ path: String) -> EditingValue? {
        var value = self
        for part in path.split(separator: ".") {
            switch value {
            case let .object(values):
                guard let next = values[String(part)] else { return nil }
                value = next
            case let .list(values):
                guard let index = Int(part), values.indices.contains(index) else { return nil }
                value = values[index]
            default: return nil
            }
        }
        return value
    }

    /// Writes a dotted path, creating lists for numbers. `*` writes all language slots.
    mutating func store(_ value: EditingValue, at path: String) {
        store(value, path.split(separator: ".").map(String.init)[...])
    }

    private mutating func store(_ value: EditingValue, _ path: ArraySlice<String>) {
        guard let head = path.first else { self = value; return }
        let rest = path.dropFirst()
        if self == .null { self = head == "*" || Int(head) != nil ? .list([]) : .object([:]) }
        for part in head == "*" ? (0..<7).map(String.init) : [head] {
            switch self {
            case .object(var values):
                values[part, default: .null].store(value, rest)
                self = .object(values)
            case .list(var values):
                guard let index = Int(part), index >= 0 else { return }
                while values.count <= index { values.append(.null) }
                values[index].store(value, rest)
                self = .list(values)
            default: return
            }
        }
    }
}

extension EditingValue: Decodable {
    init(from decoder: Decoder) throws {
        let container = try decoder.singleValueContainer()
        if container.decodeNil() { self = .null }
        else if let value = try? container.decode(Bool.self) { self = .bool(value) }
        else if let value = try? container.decode(Int64.self) { self = .integer(value) }
        else if let value = try? container.decode(Double.self) { self = .number(value) }
        else if let value = try? container.decode(String.self) { self = .text(value) }
        else if let value = try? container.decode([EditingValue].self) { self = .list(value) }
        else { self = .object(try container.decode([String: EditingValue].self)) }
    }
}

/// The editing menu shared by the desktop apps: `apps/Shared/editing-actions.json`.
///
/// Each entry says what to read, which values to ask for and which command to send.
/// This file only fills in values; it draws nothing and sends nothing.
/// `editing-actions.cases.json` holds cases every app checks.
struct EditingCatalog: Decodable {
    struct Menu: Decodable {
        let id: String
        /// `nil` separates groups.
        let actions: [String?]
    }

    let choices: [String: EditingValue]
    let menus: [Menu]
    let actions: [String: EditingAction]

    static let shared: EditingCatalog = {
        do { return try JSONDecoder().decode(EditingCatalog.self, from: Data(PackageResources.editing_actions_json)) }
        catch { fatalError("editing-actions.json is part of this build: \(error)") }
    }()
}

struct EditingAction: Decodable {
    enum Needs: String, Decodable { case caret, selection, cell, body, story, page, object, objects }

    struct Pick: Decodable {
        let read: EditingValue
        let rows: String
        let label: [String]
        let empty: String
    }

    struct Repeat: Decodable {
        let rows: String
        let id: String
        let label: String
        let value: String
        let empty: String

        /// Only the changed rows are sent.
        func filled(_ rows: [EditingValue], _ texts: [String]) throws -> EditingValue {
            let changed = zip(rows, texts).filter { row, text in (row.at(value)?.text ?? "") != text }
            guard !changed.isEmpty else { throw EditingValueMissing() }
            return .list(changed.map { row, text in .object([id: row.at(id) ?? .null, "value": .text(text)]) })
        }
    }

    struct Button: Decodable {
        let label: String
        let send: EditingValue
        let destructive: Bool?
    }

    private enum Key: String, CodingKey {
        case label, keys, needs, capability, when, pick, read, missing, send, buttons, done
        case repeated = "repeat"
    }

    let label: String
    let keys: [String]
    let needs: Needs
    let capability: String
    /// The entry applies only where this scope path holds a value.
    let when: String?
    let pick: Pick?
    let read: EditingValue?
    /// Told to the user when the object at `at` does not exist.
    let missing: String?
    let inputs: EditingInputs
    let repeated: Repeat?
    let send: EditingValue?
    let buttons: [Button]
    let done: String?

    var title: String { label.hasSuffix("…") ? String(label.dropLast()) : label }

    init(from decoder: Decoder) throws {
        let values = try decoder.container(keyedBy: Key.self)
        label = try values.decode(String.self, forKey: .label)
        keys = try values.decodeIfPresent([String].self, forKey: .keys) ?? []
        needs = try values.decode(Needs.self, forKey: .needs)
        capability = try values.decode(String.self, forKey: .capability)
        when = try values.decodeIfPresent(String.self, forKey: .when)
        pick = try values.decodeIfPresent(Pick.self, forKey: .pick)
        read = try values.decodeIfPresent(EditingValue.self, forKey: .read)
        missing = try values.decodeIfPresent(String.self, forKey: .missing)
        inputs = try EditingInputs(from: decoder)
        repeated = try values.decodeIfPresent(Repeat.self, forKey: .repeated)
        send = try values.decodeIfPresent(EditingValue.self, forKey: .send)
        buttons = try values.decodeIfPresent([Button].self, forKey: .buttons) ?? []
        done = try values.decodeIfPresent(String.self, forKey: .done)
    }

    /// Text of a listed row, such as "작성자 · 메모".
    static func rowLabel(_ row: EditingValue, _ paths: [String]) -> String {
        let parts = paths.compactMap { path -> String? in
            guard let value = row.at(path), value != .null else { return nil }
            let text = value.text ?? "\(value.request)"
            return text.trimmingCharacters(in: .whitespacesAndNewlines).replacingOccurrences(of: "\n", with: " ")
        }.filter { !$0.isEmpty }
        return parts.isEmpty ? "이름 없음" : parts.joined(separator: " · ")
    }
}

struct EditingInputs: Decodable {
    let at: String?
    fileprivate let base: EditingValue?
    fileprivate let fields: [EditingField]?
    /// Steers the command and is not part of the edited object.
    fileprivate let extra: [EditingField]?

    var isEmpty: Bool { (fields ?? []).isEmpty && (extra ?? []).isEmpty }
}

struct EditingField: Decodable {
    enum Kind: String, Decodable { case text, lines, number, check, choice, color, chart }

    private enum CodingKeys: String, CodingKey {
        case key, label, kind = "type", unit, min, max, value, at, with, choices, optional
    }

    let key: String
    let label: String
    let kind: Kind
    private let unit: EditingValue?
    let min: Double?
    let max: Double?
    fileprivate let value: EditingValue?
    fileprivate let at: String?
    fileprivate let with: [String: EditingValue]?
    private let choices: EditingValue?
    /// Left out of the dialog when the object has no such value.
    fileprivate let optional: Bool?

    /// The stored value and the text of each choice.
    func items(_ shared: [String: EditingValue]) -> [(value: EditingValue, label: String)] {
        let listed = choices?.text.flatMap { shared[$0] } ?? choices
        return listed?.list?.compactMap { item in
            guard let pair = item.list, pair.count == 2, let label = pair[1].text else { return nil }
            return (pair[0], label)
        } ?? []
    }

    /// Engine units in one unit of the input. Text stands for millimetres.
    private var scale: Double { unit?.number ?? (unit == nil ? 1 : 7200 / 25.4) }
    fileprivate var keepsEmptyText: Bool { kind == .text || kind == .lines }

    /// The text an input starts with. Mixed and missing values start empty.
    fileprivate func show(_ value: EditingValue, _ choices: [String: EditingValue], _ scope: EditingValue) -> String {
        if kind == .choice {
            return items(choices).firstIndex { (try? $0.value.filled(from: scope)) == value }.map(String.init) ?? ""
        }
        if value == .null { return "" }
        switch kind {
        case .check: return String(value == .bool(true))
        case .number:
            var text = String(format: "%.2f", (value.number ?? 0) / scale)
            while text.hasSuffix("0") { text.removeLast() }
            if text.hasSuffix(".") { text.removeLast() }
            return text.isEmpty || text == "-0" ? "0" : text
        case .chart: return Self.showChart(value)
        default: return value.text ?? ""
        }
    }

    fileprivate func parse(_ text: String, _ choices: [String: EditingValue], _ scope: EditingValue,
                           _ original: EditingValue) -> EditingValue? {
        switch kind {
        case .choice:
            let items = items(choices)
            guard let index = Int(text), items.indices.contains(index) else { return nil }
            return try? items[index].value.filled(from: scope)
        case .check: return .bool(text == "true")
        case .number:
            guard text.range(of: "^-?[0-9]+(\\.[0-9]+)?$", options: .regularExpression) != nil,
                  let number = Double(text), min.map({ number >= $0 }) ?? true, max.map({ number <= $0 }) ?? true
            else { return nil }
            // Halves round away from zero, as they do in the other apps.
            return Int64(exactly: (number * scale).rounded()).map(EditingValue.integer)
        case .color:
            return text.range(of: "^#[0-9A-Fa-f]{6}$", options: .regularExpression) == nil ? nil : .text(text)
        case .chart: return Self.parseChart(text, original)
        case .text, .lines: return .text(text)
        }
    }

    /// A chart is one table: series names in the first row, then a label and values per row.
    private static func showChart(_ data: EditingValue) -> String {
        let series = data.at("series")?.list ?? []
        let count = series.map { $0.at("values")?.list?.count ?? 0 }.max() ?? 0
        let header = [""] + series.map { $0.at("name")?.text ?? "" }
        let rows = (0..<count).map { row in
            [data.at("labels.\(row)")?.text ?? String(row + 1)] + series.map { $0.at("values.\(row)")?.text ?? "" }
        }
        return ([header] + rows).map { $0.joined(separator: "\t") }.joined(separator: "\n")
    }

    private static func parseChart(_ text: String, _ original: EditingValue) -> EditingValue? {
        var lines = text.components(separatedBy: "\n")
        while lines.count > 1 && lines.last == "" { lines.removeLast() }
        let rows = lines.map { $0.components(separatedBy: "\t") }
        let width = rows[0].count, body = rows.dropFirst()
        guard width >= 2, !body.isEmpty, body.allSatisfy({ $0.count == width }) else { return nil }
        var data: [String: EditingValue] = ["series": .list((1..<width).map { column in
            // A series without a name keeps none; the chart numbers it by itself.
            let unnamed = original.at("series.\(column - 1)").map { ($0.at("name") ?? .null) == .null } ?? false
            return .object(["name": unnamed ? .null : .text(rows[0][column]),
                            "values": .list(body.map { .text($0[column]) })])
        })]
        if original.at("labels")?.list?.isEmpty == false { data["labels"] = .list(body.map { .text($0[0]) }) }
        return .object(data)
    }
}

/// A `$path` had nothing to send, for example because no value was changed.
struct EditingValueMissing: LocalizedError, Equatable {
    var errorDescription: String? { "바꿀 내용이 없습니다." }
}

extension EditingValue {
    /// Fills `$path` strings. `$path?` drops the key when the value is missing or empty.
    func filled(from scope: EditingValue) throws -> EditingValue { try fill(scope) ?? .null }

    private func fill(_ scope: EditingValue) throws -> EditingValue? {
        switch self {
        case let .text(text) where text.hasPrefix("$"):
            let path = String(text.dropFirst())
            if path.hasSuffix("?") {
                guard let value = scope.at(String(path.dropLast())) else { return nil }
                return value.isBlank && value.list == nil ? nil : value
            }
            guard let value = scope.at(path), !(path.hasPrefix("changes") && value.isBlank) else {
                throw EditingValueMissing()
            }
            return value
        case let .object(values): return .object(try values.compactMapValues { try $0.fill(scope) })
        case let .list(values): return .list(try values.map { try $0.fill(scope) ?? .null })
        default: return self
        }
    }
}

/// One dialog. `texts` starts as shown to the user and is what the user may change.
struct EditingFormValues {
    let fields: [EditingField]
    let shown: [String]
    var texts: [String]
    private let choices: [String: EditingValue]
    private let scope: EditingValue
    private let base: EditingValue
    private let initial: [EditingValue]
    private let extraFrom: Int

    init(_ inputs: EditingInputs, choices: [String: EditingValue], scope: EditingValue) {
        let found = inputs.at.map { scope.at($0) ?? .null } ?? inputs.base ?? .null
        let base = found == .null ? .object([:]) : found
        let own = (inputs.fields ?? []).filter { $0.optional != true || base.at($0.key) != nil }
        let fields = own + (inputs.extra ?? [])
        let initial = fields.map { field -> EditingValue in
            let at = field.at ?? field.key
            let read = at.hasPrefix("$") ? scope.at(String(at.dropFirst())) : base.at(at)
            if let read, read != .null { return read }
            return (try? field.value?.filled(from: scope)) ?? .null
        }
        self.fields = fields
        self.choices = choices
        self.scope = scope
        self.base = base
        self.initial = initial
        extraFrom = own.count
        shown = zip(fields, initial).map { $0.show($1, choices, scope) }
        texts = shown
    }

    struct Invalid: LocalizedError {
        let field: EditingField
        var errorDescription: String? {
            guard let min = field.min, let max = field.max else { return "‘\(field.label)’의 값을 확인해 주세요." }
            return String(format: "‘%@’에는 %g~%g 사이의 수를 넣어 주세요.", field.label, min, max)
        }
    }

    /// The scope with `values`, `changes` and `merged`.
    /// Text left as shown keeps the exact value it came from.
    func result() throws -> EditingValue {
        var values = EditingValue.object([:]), changes = values, merged = base
        for (index, field) in fields.enumerated() {
            let text = texts[index], changed = text != shown[index]
            let value: EditingValue
            if changed && (!text.isEmpty || field.keepsEmptyText) {
                guard let parsed = field.parse(text, choices, scope, initial[index]) else { throw Invalid(field: field) }
                value = parsed
            } else if changed {
                continue // An input emptied by the user asks for nothing.
            } else if initial[index] != .null {
                value = initial[index]
            } else {
                if field.keepsEmptyText { values.store(.text(""), at: field.key) }
                continue
            }
            values.store(value, at: field.key)
            guard index < extraFrom else { continue }
            merged.store(value, at: field.key)
            if changed {
                changes.store(value, at: field.key)
                for (key, extra) in field.with ?? [:] { changes.store(extra, at: key) }
            }
        }
        var result = scope.object ?? [:]
        result["values"] = values
        result["changes"] = changes
        result["merged"] = merged
        return .object(result)
    }
}
