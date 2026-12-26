#!/usr/bin/env python3
"""Apply PhoneLink's live YUV saturation stage to scrcpy v5.2."""
from pathlib import Path
import sys

root = Path(sys.argv[1])
c_path = root / "app/src/screen.c"
h_path = root / "app/src/screen.h"
c = c_path.read_text(encoding="utf-8")
h = h_path.read_text(encoding="utf-8")

def once(source: str, old: str, new: str, label: str) -> str:
    count = source.count(old)
    if count != 1:
        raise SystemExit(f"Expected one anchor for {label}, found {count}")
    return source.replace(old, new, 1)

h = once(
    h,
    "    bool disconnected;\n    bool disconnect_started;\n",
    "    bool disconnected;\n    bool disconnect_started;\n\n"
    "    // PhoneLink live saturation (0..200, 100 = original).\n"
    "    char *saturation_file;\n"
    "    uint64_t saturation_last_check;\n"
    "    int saturation;\n"
    "    bool saturation_unsupported_logged;\n",
    "screen.h saturation state",
)

c = once(
    c,
    "#include <assert.h>\n#include <string.h>\n",
    "#include <assert.h>\n#include <libavutil/pixdesc.h>\n#include <stddef.h>\n#include <stdlib.h>\n#include <string.h>\n",
    "standard includes",
)

helper = r'''
// Read the current slider value at a low frequency. SDL_LoadFile handles
// UTF-8 paths on Windows, including user profiles with non-ASCII names.
static void
sc_screen_update_saturation(struct sc_screen *screen) {
    if (!screen->saturation_file) {
        return;
    }

    uint64_t now = SDL_GetTicks();
    if (now - screen->saturation_last_check < 200) {
        return;
    }
    screen->saturation_last_check = now;

    char *contents = SDL_LoadFile(screen->saturation_file, NULL);
    if (!contents) {
        return;
    }

    char *end;
    long value = strtol(contents, &end, 10);
    if (end != contents && value >= 0 && value <= 200) {
        screen->saturation = (int) value;
    }
    SDL_free(contents);
}

// Apply saturation in decoded YUV420 chroma before SDL uploads the frame.
// Luma is untouched, so brightness and contrast are not altered.
static bool
sc_screen_apply_saturation(struct sc_screen *screen, AVFrame *frame) {
    int saturation = screen->saturation;
    if (saturation == 100) {
        return true;
    }

    if (frame->format != AV_PIX_FMT_YUV420P
            && frame->format != AV_PIX_FMT_YUVJ420P) {
        if (!screen->saturation_unsupported_logged) {
            LOGW("PhoneLink saturation requires software YUV420 frames; "
                 "current format is %s",
                 av_get_pix_fmt_name(frame->format));
            screen->saturation_unsupported_logged = true;
        }
        return true;
    }

    int r = av_frame_make_writable(frame);
    if (r < 0) {
        LOGW("Could not make decoded frame writable for saturation: %d", r);
        return true;
    }

    unsigned chroma_width = (frame->width + 1) / 2;
    unsigned chroma_height = (frame->height + 1) / 2;
    for (unsigned plane = 1; plane <= 2; ++plane) {
        for (unsigned y = 0; y < chroma_height; ++y) {
            uint8_t *row = frame->data[plane] + (ptrdiff_t) y * frame->linesize[plane];
            for (unsigned x = 0; x < chroma_width; ++x) {
                int delta = (int) row[x] - 128;
                int scaled = delta * saturation;
                scaled += scaled >= 0 ? 50 : -50;
                int value = 128 + scaled / 100;
                row[x] = (uint8_t) (value < 0 ? 0 : value > 255 ? 255 : value);
            }
        }
    }
    return true;
}
'''

c = once(
    c,
    "static bool\nsc_screen_apply_frame(struct sc_screen *screen, bool can_resize) {",
    helper + "\nstatic bool\nsc_screen_apply_frame(struct sc_screen *screen, bool can_resize) {",
    "saturation helpers",
)

c = once(
    c,
    "    AVFrame *frame = screen->frame;\n    struct sc_size new_frame_size = {frame->width, frame->height};",
    "    AVFrame *frame = screen->frame;\n    sc_screen_update_saturation(screen);\n    if (!sc_screen_apply_saturation(screen, frame)) {\n        return true; // Keep the stream alive; the next frame may be supported.\n    }\n    struct sc_size new_frame_size = {frame->width, frame->height};",
    "frame saturation stage",
)

c = once(
    c,
    "    screen->disconnected = false;\n    screen->disconnect_started = false;\n",
    "    screen->disconnected = false;\n    screen->disconnect_started = false;\n    screen->saturation_file = NULL;\n    screen->saturation_last_check = 0;\n    screen->saturation = 100;\n    screen->saturation_unsupported_logged = false;\n    const char *saturation_file = SDL_getenv(\"PHONELINK_SATURATION_FILE\");\n"
    "    if (saturation_file && *saturation_file) {\n"
    "        screen->saturation_file = SDL_strdup(saturation_file);\n"
    "        if (!screen->saturation_file) {\n"
    "            LOG_OOM();\n"
    "        }\n"
    "    }\n",
    "screen init saturation",
)

c = once(
    c,
    "    sc_mutex_destroy(&screen->mutex);\n\n    SDL_Event event;",
    "    sc_mutex_destroy(&screen->mutex);\n    SDL_free(screen->saturation_file);\n\n    SDL_Event event;",
    "screen destroy saturation path",
)

c_path.write_text(c, encoding="utf-8")
h_path.write_text(h, encoding="utf-8")
print("PhoneLink saturation patch applied to scrcpy v5.2")
