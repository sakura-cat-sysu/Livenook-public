import Foundation

enum PythonBridge {
    static let executable = resources.appendingPathComponent("python/bin/python3.14").absoluteURL
    static let unavailable = "应用内置运行环境不完整，请重新解压 Livenook。"
    private static let certificates = resources.appendingPathComponent("vendor/certifi/cacert.pem")

    static func available(_ script: String) -> Bool {
        fm.isExecutableFile(atPath: executable.path)
            && fm.isReadableFile(atPath: resources.appendingPathComponent(script).path)
            && fm.isReadableFile(atPath: resources.appendingPathComponent("python/lib/python3.14/os.py").path)
            && fm.isReadableFile(atPath: certificates.path)
    }

    static func process(_ script: String, arguments: [String] = [], input: Pipe, output: Pipe) -> Process {
        let process = Process()
        process.executableURL = executable
        process.arguments = ["-I", "-B", "-S", "-u", resources.appendingPathComponent(script).path] + arguments
        // macOS launchers can redirect sys.prefix even before Python processes its isolation flags.
        var environment = ProcessInfo.processInfo.environment.filter { key, _ in
            !key.hasPrefix("PYTHON") && !key.hasPrefix("DYLD_") && key != "__PYVENV_LAUNCHER__"
        }
        environment["SSL_CERT_FILE"] = certificates.path
        environment["PATH"] = "/usr/bin:/bin:/usr/sbin:/sbin"
        process.environment = environment
        process.currentDirectoryURL = resources
        process.standardInput = input
        process.standardOutput = output
        process.standardError = FileHandle.nullDevice
        return process
    }

    // Both subprocesses emit one JSON value per line. Pipe reads can split UTF-8 sequences.
    static func readLines<Value: Decodable>(_ type: Value.Type, from pipe: Pipe, handle: (Value) -> Void) {
        let reader = pipe.fileHandleForReading
        let decoder = JSONDecoder()
        var buffer = Data()
        while true {
            let chunk = reader.availableData
            guard !chunk.isEmpty else { return }
            buffer.append(chunk)
            while let end = buffer.firstIndex(of: 10) {
                let line = buffer[..<end]
                buffer.removeSubrange(...end)
                if let value = try? decoder.decode(type, from: line) { handle(value) }
            }
        }
    }
}
