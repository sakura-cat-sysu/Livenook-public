// The bridge owns network retries. Only repair a live decoder when input is available.
struct PlaybackRecovery {
    enum Action: Equatable {
        case none, slow, reopenLive
        case replaceSource(String)
        case exhausted, failed
    }

    private var pipe = ""
    private var started = 0.0
    private var lastProgress = 0.0
    private var lastInput: Double?
    private var sourceTime = 0
    private var received: Int32 = 0
    private var pictures: Int32 = 0
    private var time: Int64 = 0
    private var attempts = 0
    private var warnedSlow = false
    private var warnedExhausted = false

    mutating func begin(pipe: String, sourceTime: Int, now: Double) {
        // Keep the retry budget across replacement pipes.
        self = PlaybackRecovery(
            pipe: pipe, started: now, lastProgress: now, sourceTime: sourceTime, attempts: attempts)
    }

    mutating func inspect(
        _ stat: Playback.Stats, now: Double, sourceTime: Int, direct: Bool, awaitingFrame: Bool, eligible: Bool
    ) -> Action {
        if (stat.received != 0 && stat.received != received) || (!direct && sourceTime > self.sourceTime) {
            lastInput = now
        }
        // Some video outputs expose only the playback clock. Prefer rendered pictures when available.
        let advanced = stat.pictures != 0 ? stat.pictures != pictures : stat.time > time
        received = stat.received
        pictures = stat.pictures
        time = stat.time
        self.sourceTime = sourceTime
        let hasVideo = stat.width > 0 && stat.height > 0
        if !eligible || (stat.refilling && !stat.error) || (direct && stat.ended) || pipe.isEmpty {
            lastProgress = now
            return stat.error ? .failed : .none
        }
        if hasVideo && advanced && !stat.error {
            lastProgress = now
            if now - started >= 30 && stat.time >= 30_000 {
                attempts = 0
                warnedExhausted = false
            }
        }

        let hasInput = stat.buffered > 0 || lastInput.map { now - $0 <= 3 } == true
        let timeout = stat.ended ? 2.0 : (awaitingFrame ? 18.0 : 12.0)
        if hasInput && (stat.error || now - lastProgress >= timeout) {
            guard attempts < 2 else {
                if warnedExhausted { return .none }
                warnedExhausted = true
                return .exhausted
            }
            attempts += 1
            started = now
            lastProgress = now
            return direct || stat.error || attempts > 1 ? .replaceSource(pipe) : .reopenLive
        }
        if stat.error { return .failed }
        if awaitingFrame && !hasVideo && !warnedSlow && now - started >= 12 {
            warnedSlow = true
            return .slow
        }
        return .none
    }
}
