import Foundation

/// Every native worker handle and buffer is thread-affine. The owner sleeps on
/// the native completion channel while AppKit continues serving its run loop.
final class NativeWorkerOwner: @unchecked Sendable {
    private let condition = NSCondition()
    private var jobs: [() -> Void] = []
    private var stopping = false
    private var busy = false
    private var worker: UInt64?

    init() {
        let thread = Thread { self.run() }
        thread.name = "RHWP document worker owner"
        thread.start()
    }

    private func run() {
        while true {
            condition.lock()
            while jobs.isEmpty && !stopping { condition.wait() }
            guard !jobs.isEmpty else { condition.unlock(); return }
            let job = jobs.removeFirst()
            busy = true
            condition.unlock()
            job()
            condition.lock(); busy = false; condition.unlock()
        }
    }

    private func schedule<T>(final: Bool = false, _ operation: @escaping () throws -> T) async throws -> T {
        try await withCheckedThrowingContinuation { continuation in
            condition.lock()
            defer { condition.unlock() }
            guard !stopping else {
                continuation.resume(throwing: RhwpNativeHostError.failed(code: "documentClosed", message: "문서가 닫혔습니다."))
                return
            }
            stopping = final
            jobs.append { continuation.resume(with: Result { try operation() }) }
            condition.signal()
        }
    }

    func request(_ fields: [String: Any], data: Data = Data()) async throws -> [String: Any] {
        try await schedule { [self] in try performRequest(fields, data: data) }
    }

    // workerCancel must run on this handle's owner thread. Keep polling after
    // cancellation: if publication already won, the new target must be adopted.
    func open(_ fields: [String: Any], data: Data) async throws -> [String: Any] {
        let signal = Progress.discreteProgress(totalUnitCount: 1)
        return try await withTaskCancellationHandler {
            try await schedule { [self] in
                guard !signal.isCancelled else { throw CancellationError() }
                return try performRequest(fields, data: data, cancellation: signal)
            }
        } onCancel: { signal.cancel() }
    }

    // Never wait behind a parser, render or edit on the AppKit event thread.
    // Geometry queries are read-only, so a timed-out reply can be discarded.
    func geometry(_ command: [String: Any]) -> [String: Any]? {
        let reply = NSCondition()
        var result: [String: Any]?
        var finished = false
        reply.lock()
        defer { reply.unlock() }
        condition.lock()
        guard !busy, jobs.isEmpty, !stopping else { condition.unlock(); return nil }
        jobs.append { [self] in
            let value = try? performRequest(["op": "workerSubmit", "command": command], data: Data())
            reply.lock(); result = value; finished = true; reply.signal(); reply.unlock()
        }
        condition.signal(); condition.unlock()
        let deadline = Date(timeIntervalSinceNow: 0.008)
        while !finished && reply.wait(until: deadline) {}
        return finished ? result : nil
    }

    private func performRequest(_ fields: [String: Any], data: Data, cancellation: Progress? = nil) throws -> [String: Any] {
        if worker == nil {
            worker = try nativeNumber(Rhwp.hostRequest(request: ["op": "workerCreate"]), "worker")
        }
        guard let worker else { throw RhwpNativeHostError.invalidResponse }
        let request = try Rhwp.hostRequest(request: fields.merging(["worker": worker]) { _, supplied in supplied }, data: data)
        let id = try nativeNumber(request, "requestId")
        var cancelSent = false
        while true {
            if !cancelSent && cancellation?.isCancelled == true {
                cancelSent = true
                _ = try? Rhwp.hostRequest(request: ["op": "workerCancel", "worker": worker, "requestId": id])
            }
            let reply = try Rhwp.hostRequest(request: ["op": "workerPoll", "worker": worker, "waitMs": 50])
            guard var result = reply["completion"] as? [String: Any] else { continue }
            let buffer = result.removeValue(forKey: "buffer") as? NSNumber
            defer { if let buffer { try? Rhwp.sessionBufferRelease(buffer: buffer.uint64Value) } }
            guard try nativeNumber(result, "requestId") == id else { throw RhwpNativeHostError.invalidResponse }
            if result["kind"] as? String == "cancelled" { throw CancellationError() }
            guard result["ok"] as? Bool == true else {
                throw RhwpNativeHostError.failed(code: result["code"] as? String ?? "nativeError",
                    message: result["error"] as? String ?? "문서 작업을 완료하지 못했습니다.")
            }
            if let buffer {
                result["data"] = try Rhwp.sessionBufferCopy(buffer: buffer.uint64Value, byteLength: nativeInt(result, "byteLength"))
            }
            return result
        }
    }

    func close() async throws {
        try await schedule(final: true) { [self] in
            guard let worker else { return }
            var status = try Rhwp.hostRequest(request: ["op": "workerClose", "worker": worker])
            while status["isFinished"] as? Bool == false {
                Thread.sleep(forTimeInterval: 0.005)
                status = try Rhwp.hostRequest(request: ["op": "workerStatus", "worker": worker])
            }
            guard status["isFinished"] as? Bool == true else { throw RhwpNativeHostError.invalidResponse }
            _ = try Rhwp.hostRequest(request: ["op": "workerRelease", "worker": worker])
            self.worker = nil
        }
    }
}
