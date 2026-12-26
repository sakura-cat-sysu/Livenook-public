import Cocoa

final class ScreenView: NSView {
    var doubleClick: (() -> Void)?
    override func mouseDown(with event: NSEvent) { if event.clickCount == 2 { doubleClick?() } }
    override func hitTest(_ p: NSPoint) -> NSView? { frame.contains(p) && !isHidden ? self : nil }
    override func draw(_ dirtyRect: NSRect) {
        NSColor.black.setFill()
        dirtyRect.fill()
    }
    override var isOpaque: Bool { true }
    @objc func addVoutSubview(_ sub: NSView) {
        sub.frame = bounds
        sub.autoresizingMask = [.width, .height]
        addSubview(sub)
    }
    @objc func removeVoutSubview(_ sub: NSView) { sub.removeFromSuperview() }
}

final class Playback {
    let view = ScreenView()
    private let queue = DispatchQueue(label: "Livenook.decoder", qos: .userInitiated)
    private var engine: OpaquePointer?
    private var player: OpaquePointer?
    private var media: OpaquePointer?
    private var input: AdaptiveMediaInput?
    private var fd: Int32 = -1
    private var gain: Int32 = 65
    private var silent = false
    struct Stats {
        let width: UInt32, height: UInt32, error: Bool, time: Int64
        let ended: Bool
        let received: Int32, buffered: Int32, pictures: Int32
        var refilling = false
    }
    func start(_ descriptor: Int32, live: Bool, completion: @escaping (Bool) -> Void) {
        let handle = Unmanaged.passUnretained(view).toOpaque()
        let path = Bundle.main.bundleURL.appendingPathComponent("Contents/Frameworks/plugins").path
        queue.async { [self] in
            reset()
            fd = descriptor
            if engine == nil { engine = makeEngine(path) }
            let success = openMedia(live: live, plugins: path, handle: handle)
            if !success { reset() }
            DispatchQueue.main.async { completion(success) }
        }
    }
    private func openMedia(live: Bool, plugins: String, handle: UnsafeMutableRawPointer) -> Bool {
        guard let engine else { return false }
        if live, ProcessInfo.processInfo.environment["LIVENOOK_ADAPTIVE_FIFO"] == "1",
            FileManager.default.fileExists(atPath: plugins + "/libimem_plugin.dylib"),
            let buffered = AdaptiveMediaInput(fd)
        {
            input = buffered
            if play(buffered.makeMedia(engine), handle: handle) {
                buffered.start()
                return true
            }
            releasePlayer()
        }
        return play(libvlc_media_new_fd(engine, fd), handle: handle)
    }
    private func play(_ item: OpaquePointer?, handle: UnsafeMutableRawPointer) -> Bool {
        guard let item else { return false }
        media = item
        guard let p = libvlc_media_player_new_from_media(item) else { return false }
        player = p
        libvlc_media_player_set_nsobject(p, handle)
        libvlc_audio_set_volume(p, silent ? 0 : gain)
        libvlc_audio_set_mute(p, silent ? 1 : 0)
        return libvlc_media_player_play(p) == 0
    }
    private func releasePlayer() {
        // stop() joins libVLC's input thread, which may be waiting in our read callback.
        input?.cancel()
        if let p = player {
            libvlc_media_player_stop(p)
            libvlc_media_player_set_nsobject(p, nil)
            libvlc_media_player_release(p)
            player = nil
        }
        if let media {
            libvlc_media_release(media)
            self.media = nil
        }
        input = nil
    }
    private func reset() {
        releasePlayer()
        if fd >= 0 {
            Darwin.close(fd)
            fd = -1
        }
    }
    func stop() { queue.async { [self] in reset() } }
    func pause(_ paused: Bool) {
        queue.async { [self] in
            if let p = player { libvlc_media_player_set_pause(p, paused ? 1 : 0) }
        }
    }
    func sound(_ level: Int, _ muted: Bool) {
        queue.async { [self] in
            gain = Int32(level)
            silent = muted
            if let p = player {
                libvlc_audio_set_volume(p, silent ? 0 : gain)
                libvlc_audio_set_mute(p, silent ? 1 : 0)
            }
        }
    }
    func stats(_ completion: @escaping (Stats?) -> Void) {
        queue.async { [self] in
            guard let p = player, let media else {
                DispatchQueue.main.async { completion(nil) }
                return
            }
            var w: UInt32 = 0
            var h: UInt32 = 0
            libvlc_video_get_size(p, 0, &w, &h)
            var counters = libvlc_media_stats_t()
            libvlc_media_get_stats(media, &counters)
            let state = libvlc_media_player_get_state(p)
            let upstream = input?.stats
            let s = Stats(
                width: w, height: h, error: state == libvlc_Error, time: libvlc_media_player_get_time(p),
                ended: state == libvlc_Ended, received: upstream?.received ?? counters.i_read_bytes,
                buffered: upstream?.buffered ?? fifoBufferedBytes(fd), pictures: counters.i_displayed_pictures,
                refilling: upstream?.refilling ?? false)
            DispatchQueue.main.async { completion(s) }
        }
    }
}
