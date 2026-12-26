import Foundation

// Keep the thresholds in sync with Windows RebufferPolicy. Times are monotonic milliseconds.
struct RebufferPolicy {
    private var sampleStart: Int?
    private var sampleBytes = 0
    private var bytesPerMs = 0.0
    private var emptySince: Int?
    private var lastGap: Int?
    private var targetMs = 0
    private var deadline = 0

    mutating func record(_ count: Int, now: Int) {
        sampleBytes += count
        guard let start = sampleStart else {
            sampleStart = now
            return
        }
        let elapsed = now - start
        guard elapsed >= 2000 else { return }
        let rate = Double(sampleBytes) / Double(elapsed)
        bytesPerMs = bytesPerMs == 0 ? rate : 0.75 * bytesPerMs + 0.25 * rate
        sampleStart = now
        sampleBytes = 0
    }

    // nil waits for the next write. A positive delay can end early when enough bytes arrive.
    mutating func waitMilliseconds(now: Int, buffered: Int, capacity: Int) -> Int? {
        guard buffered > 0 else {
            if emptySince == nil { emptySince = now }
            return nil
        }
        if let emptySince, now - emptySince >= 850, bytesPerMs > 0 {
            let repeated = lastGap.map { now - $0 < 30_000 } ?? false
            targetMs = repeated ? min(2000, targetMs + 500) : 650
            lastGap = now
            deadline = now + targetMs
        }
        emptySince = nil
        if now >= deadline || Double(buffered) >= min(Double(capacity) * 0.75, Double(targetMs) * bytesPerMs) {
            deadline = 0
        }
        return max(0, deadline - now)
    }
}

// One FIFO producer and one libVLC reader. Playback owns the fd and keeps this object
// alive until the producer has exited and libVLC has released the player and media.
final class AdaptiveMediaInput {
    private let fd: Int32
    private let flags: Int32
    private let capacity: Int
    private let storage: UnsafeMutableRawPointer
    private let condition = NSCondition()
    private let producer = DispatchGroup()
    private var policy = RebufferPolicy()
    private var head = 0
    private var count = 0
    private var received: Int32 = 0
    private var refilling = false
    private var eof = false
    private var cancelled = false

    init?(_ fd: Int32, capacity: Int = 4 * 1024 * 1024) {
        let flags = fcntl(fd, F_GETFL)
        guard flags >= 0, fcntl(fd, F_SETFL, flags | O_NONBLOCK) == 0 else { return nil }
        self.fd = fd
        self.flags = flags
        self.capacity = capacity
        storage = .allocate(byteCount: capacity, alignment: 16)
    }

    deinit { storage.deallocate() }

    private var now: Int { Int(DispatchTime.now().uptimeNanoseconds / 1_000_000) }

    var stats: (received: Int32, buffered: Int32, refilling: Bool) {
        condition.lock()
        defer { condition.unlock() }
        return (received, Int32(count), refilling)
    }

    func makeMedia(_ engine: OpaquePointer) -> OpaquePointer? {
        libvlc_media_new_callbacks(
            engine, nil,
            { context, buffer, length in
                guard let context, let buffer else { return -1 }
                return Unmanaged<AdaptiveMediaInput>.fromOpaque(context).takeUnretainedValue().read(buffer, length)
            }, nil, nil, Unmanaged.passUnretained(self).toOpaque())
    }

    // Start only after play() succeeds so synchronous setup failures can still use the original fd.
    func start() {
        DispatchQueue.global(qos: .userInitiated).async(group: producer) { [self] in pump() }
    }

    func cancel() {
        condition.lock()
        cancelled = true
        condition.broadcast()
        condition.unlock()
        producer.wait()
        _ = fcntl(fd, F_SETFL, flags)
    }

    private func pump() {
        var event = pollfd(fd: fd, events: Int16(POLLIN), revents: 0)
        condition.lock()
        defer {
            condition.broadcast()
            condition.unlock()
        }
        while !cancelled {
            if count == capacity {
                condition.wait()
                continue
            }
            let tail = (head + count) % capacity
            let space = min(65_536, capacity - count, capacity - tail)
            let n = Darwin.read(fd, storage + tail, space)
            if n > 0 {
                count += n
                received &+= Int32(n)
                policy.record(n, now: now)
                condition.signal()
            } else if n == 0 {
                eof = true
                return
            } else if errno == EAGAIN {
                // An unlinked macOS FIFO can miss POLLHUP. Retry read() even on timeout.
                condition.unlock()
                let failed = poll(&event, 1, 40) < 0 && errno != EINTR
                condition.lock()
                if failed {
                    cancelled = true
                    return
                }
            } else if errno != EINTR {
                cancelled = true
                return
            }
        }
    }

    func read(_ destination: UnsafeMutableRawPointer, _ length: Int) -> Int {
        guard length > 0 else { return 0 }
        condition.lock()
        defer { condition.unlock() }
        while !cancelled {
            if !eof {
                guard let delay = policy.waitMilliseconds(now: now, buffered: count, capacity: capacity) else {
                    condition.wait()
                    continue
                }
                if delay > 0 {
                    refilling = true
                    _ = condition.wait(until: Date(timeIntervalSinceNow: Double(delay) / 1000))
                    refilling = false
                    continue
                }
            }
            guard count > 0 else { return 0 }
            let n = min(length, count, 65_536)
            let first = min(n, capacity - head)
            destination.copyMemory(from: storage + head, byteCount: first)
            if first < n { (destination + first).copyMemory(from: storage, byteCount: n - first) }
            head = (head + n) % capacity
            count -= n
            condition.signal()
            return n
        }
        return -1
    }
}
