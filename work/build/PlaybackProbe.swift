import Foundation

// Headless, software-decoded playback using the app's packaged libVLC and FIFO input.
@main
enum PlaybackProbe {
    static var milliseconds: Int { Int(DispatchTime.now().uptimeNanoseconds / 1_000_000) }

    static func main() throws {
        let args = CommandLine.arguments
        let fifo = args[1]
        setenv("VLC_PLUGIN_PATH", args[2], 1)
        let options = [
            "--ignore-config", "--no-osd", "--no-video-title-show", "--no-snapshot-preview",
            "--file-caching=550", "--no-metadata-network-access", "--no-plugins-cache",
            "--no-audio", "--vout=dummy", "--avcodec-hw=none", "--quiet",
        ]
        let strings = options.map { strdup($0) }
        defer { for pointer in strings { free(pointer) } }
        let pointers = strings.map { UnsafePointer<CChar>($0) }
        guard let engine = libvlc_new(Int32(options.count), pointers) else { fatalError("libVLC") }
        defer { libvlc_release(engine) }
        let fd = open(fifo, O_RDONLY)
        precondition(fd >= 0 && unlink(fifo) == 0)
        defer { close(fd) }
        let adaptive = args[3] == "adaptive"
        let input = adaptive ? AdaptiveMediaInput(fd) : nil
        guard let media = adaptive ? input?.makeMedia(engine) : libvlc_media_new_fd(engine, fd),
            let player = libvlc_media_player_new_from_media(media)
        else { fatalError("Cannot create media or player") }
        print("READY")
        fflush(stdout)
        let start = milliseconds
        precondition(libvlc_media_player_play(player) == 0)
        input?.start()
        var first = 0
        var last = 0
        var gap = 0
        var clock: Int64 = 0
        var frames: Int32 = 0
        var bytes: Int32 = 0
        var width: UInt32 = 0
        var height: UInt32 = 0
        var stats = libvlc_media_stats_t()
        while milliseconds - start < 10_000 {
            usleep(10_000)
            let now = milliseconds - start
            let state = libvlc_media_player_get_state(player)
            precondition(state != libvlc_Error)
            if state == libvlc_Ended || state == libvlc_Stopped { break }
            libvlc_video_get_size(player, 0, &width, &height)
            clock = max(clock, libvlc_media_player_get_time(player))
            if libvlc_media_get_stats(media, &stats) == 0 { continue }
            bytes = max(bytes, stats.i_read_bytes)
            if stats.i_displayed_pictures > frames {
                if first == 0 { first = now } else { gap = max(gap, now - last) }
                last = now
                frames = stats.i_displayed_pictures
            }
        }
        let stop = milliseconds
        input?.cancel()
        libvlc_media_player_stop(player)
        libvlc_media_player_release(player)
        libvlc_media_release(media)
        var usage = rusage()
        precondition(getrusage(RUSAGE_SELF, &usage) == 0)
        let result = [
            "first_ms": first, "gap_ms": gap, "frames": Int(frames), "clock_ms": Int(clock),
            "observed_bytes": Int(input?.stats.received ?? bytes), "peak_kib": Int(usage.ru_maxrss / 1024),
            "width": Int(width), "height": Int(height), "stop_ms": milliseconds - stop,
        ]
        print(String(decoding: try JSONEncoder().encode(result), as: UTF8.self))
    }
}
