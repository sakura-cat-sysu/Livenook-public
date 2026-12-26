import Foundation

enum MediaInputQA {
    static func run() {
        checkPolicy()
        precondition(AdaptiveMediaInput(-1) == nil)
        // A stuck reader, full producer or failed close must fail QA instead of hanging the app.
        let done = DispatchSemaphore(value: 0)
        DispatchQueue.global(qos: .userInitiated).async {
            checkFIFO()
            checkCancellation()
            done.signal()
        }
        precondition(done.wait(timeout: .now() + 5) == .success)
        print("Adaptive buffering, FIFO wraparound, EOF, startup fallback and cancellation passed")
        let plugins = Bundle.main.bundleURL.appendingPathComponent("Contents/Frameworks/plugins").path
        DispatchQueue.global(qos: .userInitiated).async {
            checkCallbackStop(plugins)
            done.signal()
        }
        precondition(done.wait(timeout: .now() + 30) == .success)
        print("libVLC callback read and stop with open writer passed")
    }

    // Mirror BoundedByteQueueTests.cs with a synthetic monotonic clock.
    private static func checkPolicy() {
        var policy = RebufferPolicy()
        func wait(_ now: Int, _ bytes: Int, capacity: Int = 4 * 1024 * 1024) -> Int? {
            policy.waitMilliseconds(now: now, buffered: bytes, capacity: capacity)
        }
        precondition(wait(0, 0) == nil)
        policy.record(500_000, now: 1500)
        precondition(wait(1500, 500_000) == 0)
        policy.record(500_000, now: 3500)
        precondition(wait(3600, 0) == nil && wait(3900, 512) == 0)
        precondition(wait(4000, 0) == nil && wait(5000, 512) == 650)
        precondition(wait(5100, 325_000) == 0)
        precondition(wait(6000, 0) == nil && wait(7000, 512) == 1150)
        precondition(wait(8150, 512) == 0)
        precondition(wait(9000, 0) == nil && wait(9850, 512) == 1650)
        precondition(wait(11_500, 512) == 0)
        precondition(wait(12_000, 0) == nil && wait(13_000, 512) == 2000)
        precondition(wait(15_000, 512) == 0)
        precondition(wait(16_000, 0) == nil && wait(17_000, 512) == 2000)
        precondition(wait(19_000, 512) == 0)
        precondition(wait(49_000, 0) == nil && wait(50_000, 512) == 650)
        precondition(wait(50_000, 3072, capacity: 4096) == 0)
    }

    private static func checkFIFO() {
        let path = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString).path
        precondition(mkfifo(path, 0o600) == 0)
        let fd = open(path, O_RDONLY | O_NONBLOCK | O_CLOEXEC)
        let writer = open(path, O_WRONLY | O_CLOEXEC)
        precondition(unlink(path) == 0 && fd >= 0 && writer >= 0)
        defer { close(fd) }
        precondition(fcntl(fd, F_SETFL, 0) == 0)
        let payload = (0..<12_001).map { UInt8(truncatingIfNeeded: $0 * 31 + 7) }
        precondition(write(writer, payload, 64) == 64)
        // A callback setup failure must leave the original stream and blocking mode intact.
        let unused = AdaptiveMediaInput(fd)!
        unused.cancel()
        precondition(fcntl(fd, F_GETFL) & O_NONBLOCK == 0 && fifoBufferedBytes(fd) == 64)

        let input = AdaptiveMediaInput(fd, capacity: 4096)!
        input.start()
        defer { input.cancel() }
        DispatchQueue.global().async {
            let file = FileHandle(fileDescriptor: writer)
            try! file.write(contentsOf: Data(payload.dropFirst(64)))
            try! file.close()
        }
        var output = [UInt8]()
        var buffer = [UInt8](repeating: 0, count: 997)
        while true {
            let n = input.read(&buffer, 997)
            if n == 0 { break }
            precondition(n > 0 && n <= 997 && input.stats.buffered <= 4096)
            output.append(contentsOf: buffer.prefix(n))
        }
        precondition(output == payload && input.stats.received == payload.count && input.stats.buffered == 0)
    }

    private static func checkCancellation() {
        let pipe = Pipe()
        let fd = pipe.fileHandleForReading.fileDescriptor
        let empty = AdaptiveMediaInput(fd)!
        empty.start()
        let done = DispatchSemaphore(value: 0)
        DispatchQueue.global().async {
            var byte: UInt8 = 0
            precondition(empty.read(&byte, 1) == -1)
            done.signal()
        }
        precondition(done.wait(timeout: .now() + .milliseconds(50)) == .timedOut)
        empty.cancel()
        empty.cancel()
        precondition(done.wait(timeout: .now() + 1) == .success)

        let full = AdaptiveMediaInput(fd, capacity: 4096)!
        full.start()
        try! pipe.fileHandleForWriting.write(contentsOf: Data(repeating: 1, count: 4097))
        while full.stats.buffered < 4096 { usleep(1000) }
        precondition(fifoBufferedBytes(fd) == 1)
        full.cancel()
        var byte: UInt8 = 0
        precondition(full.read(&byte, 1) == -1)
        try! pipe.fileHandleForReading.close()
        try! pipe.fileHandleForWriting.close()
    }

    private static func checkCallbackStop(_ plugins: String) {
        guard let engine = makeEngine(plugins) else { preconditionFailure("Cannot initialize libVLC") }
        defer { libvlc_release(engine) }
        let pipe = Pipe()
        let input = AdaptiveMediaInput(pipe.fileHandleForReading.fileDescriptor)!
        defer { withExtendedLifetime(input) {} }
        let media = input.makeMedia(engine)!
        let player = libvlc_media_player_new_from_media(media)!
        precondition(libvlc_media_player_play(player) == 0)
        input.start()
        // A partial header puts the real callback back to sleep without creating a video window.
        try! pipe.fileHandleForWriting.write(contentsOf: Data("FLV".utf8))
        while true {
            let stats = input.stats
            if stats.received == 3 && stats.buffered == 0 { break }
            usleep(1000)
        }
        input.cancel()
        libvlc_media_player_stop(player)
        libvlc_media_player_release(player)
        libvlc_media_release(media)
        try! pipe.fileHandleForWriting.close()
        try! pipe.fileHandleForReading.close()
    }
}
