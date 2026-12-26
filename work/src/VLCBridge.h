#include <stdlib.h>
#include <sys/ioctl.h>
#include <vlc/vlc.h>

// Inspect the FIFO without reading bytes that belong to libVLC.
static inline int fifoBufferedBytes(int fd) {
    int bytes = 0;
    return ioctl(fd, FIONREAD, &bytes) == 0 ? bytes : 0;
}

static inline libvlc_instance_t *makeEngine(const char *plugins) {
    setenv("VLC_PLUGIN_PATH", plugins, 1);
    const char *args[] = {
        "--ignore-config", "--no-video-title-show", "--no-osd", "--no-snapshot-preview",
        "--file-caching=550", "--no-metadata-network-access", "--no-plugins-cache",
        "--vout=macosx", "--quiet"
    };
    return libvlc_new(sizeof(args) / sizeof(args[0]), args);
}
