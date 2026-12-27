import Foundation
import Rhwp
#if canImport(AppKit)
import AppKit
#endif

@main struct RhwpDesktop {
    @MainActor static func main() async {
        if CommandLine.arguments.dropFirst().first == "--acceptance" {
            do {
                guard CommandLine.arguments.count == 3 else { throw AcceptanceFailure("공개 중첩 표 문서 경로가 필요합니다.") }
                try await exerciseHost(fixture: URL(fileURLWithPath: CommandLine.arguments[2]))
                print("RHWP document host acceptance passed")
            } catch {
                FileHandle.standardError.write(Data("\(error.localizedDescription)\n".utf8)); exit(1)
            }
            return
        }
        #if canImport(AppKit)
        RhwpAppKitApplication.run()
        #else
        FileHandle.standardError.write(Data("문서 창을 열려면 macOS가 필요합니다.\n".utf8)); exit(2)
        #endif
    }
}
