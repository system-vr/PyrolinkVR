// Minimal PipeWire video producer simulating a compositor ScreenCast stream
// for testing PyrolinkVR PortalScreenCapture against real pipewire + D-Bus.

#include <pipewire/pipewire.h>
#include <spa/param/video/format-utils.h>
#include <spa/param/props.h>
#include <spa/debug/types.h>

#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <unistd.h>

struct state {
    struct pw_main_loop *loop;
    struct pw_stream *stream;
    struct spa_source *timer;
    struct spa_video_info_raw format;
    uint32_t width;
    uint32_t height;
    uint32_t frame;
    int node_id_printed;
};

static void on_state_changed(void *userdata, enum pw_stream_state old,
                             enum pw_stream_state state, const char *error) {
    struct state *s = (struct state *)userdata;
    fprintf(stderr, "pw_producer: stream state %s -> %s%s%s (id=%u)\n",
            pw_stream_state_as_string(old),
            pw_stream_state_as_string(state),
            error ? " err=" : "", error ? error : "",
            pw_stream_get_node_id(s->stream));
    fflush(stderr);
    if (!s->node_id_printed && state >= PW_STREAM_STATE_PAUSED) {
        uint32_t nid = pw_stream_get_node_id(s->stream);
        if (nid != SPA_ID_INVALID) {
            s->node_id_printed = 1;
            if (getenv("PW_NODE_FILE")) {
                FILE *f = fopen(getenv("PW_NODE_FILE"), "w");
                if (f) { fprintf(f, "%u\n", nid); fclose(f); }
            }
            printf("NODE_ID=%u\n", nid);
            fflush(stdout);
        }
    }
}

static void on_param_changed(void *userdata, uint32_t id, const struct spa_pod *param) {
    struct state *s = (struct state *)userdata;
    uint32_t media_type = 0, media_subtype = 0;
    if (!param || id != SPA_PARAM_Format) return;
    if (spa_format_parse(param, &media_type, &media_subtype) < 0) return;
    if (media_type != SPA_MEDIA_TYPE_video || media_subtype != SPA_MEDIA_SUBTYPE_raw) return;
    if (spa_format_video_raw_parse(param, &s->format) < 0) return;

    fprintf(stderr, "pw_producer: negotiated %ux%u fmt=%d\n",
            s->format.size.width, s->format.size.height, s->format.format);
    fflush(stderr);

    uint8_t buffer[512];
    struct spa_pod_builder b = SPA_POD_BUILDER_INIT(buffer, sizeof(buffer));
    const uint32_t stride = s->width * 4;
    const struct spa_pod *params[1];
    params[0] = (const struct spa_pod *)spa_pod_builder_add_object(
        &b,
        SPA_TYPE_OBJECT_ParamBuffers, SPA_PARAM_Buffers,
        SPA_PARAM_BUFFERS_buffers, SPA_POD_CHOICE_RANGE_Int(4, 2, 8),
        SPA_PARAM_BUFFERS_blocks, SPA_POD_Int(1),
        SPA_PARAM_BUFFERS_size, SPA_POD_Int((int32_t)(stride * s->height)),
        SPA_PARAM_BUFFERS_stride, SPA_POD_Int((int32_t)stride),
        SPA_PARAM_BUFFERS_dataType, SPA_POD_CHOICE_FLAGS_Int((1 << SPA_DATA_MemFd)));
    pw_stream_update_params(s->stream, params, 1);
}

static void on_process(void *userdata) {
    struct state *s = (struct state *)userdata;
    struct pw_buffer *b = pw_stream_dequeue_buffer(s->stream);
    if (!b) return;
    struct spa_buffer *buf = b->buffer;
    if (buf && buf->n_datas > 0) {
        uint8_t *dst = (uint8_t *)buf->datas[0].data;
        if (dst && buf->datas[0].chunk) {
            const uint32_t stride = s->width * 4;
            const uint32_t n = (stride * s->height) / 4;
            uint32_t *px = (uint32_t *)dst;
            // BGRx pixel: B=33, G=144, R=222, X=255 -> 0xFFDE9021 LE
            for (uint32_t i = 0; i < n; ++i) px[i] = 0xFFDE9021u;
            buf->datas[0].chunk->offset = 0;
            buf->datas[0].chunk->stride = (int32_t)stride;
            buf->datas[0].chunk->size = stride * s->height;
        }
    }
    s->frame++;
    pw_stream_queue_buffer(s->stream, b);
}

static void on_timeout(void *userdata, uint64_t expirations) {
    (void)expirations;
    struct state *s = (struct state *)userdata;
    if (pw_stream_get_state(s->stream, NULL) == PW_STREAM_STATE_STREAMING) {
        pw_stream_trigger_process(s->stream);
    }
}

static const struct pw_stream_events stream_events = {
    PW_VERSION_STREAM_EVENTS,
    .state_changed = on_state_changed,
    .param_changed = on_param_changed,
    .process = on_process,
};

int main(void) {
    pw_init(NULL, NULL);
    struct state s;
    memset(&s, 0, sizeof(s));
    s.width = 640;
    s.height = 480;
    s.loop = pw_main_loop_new(NULL);

    struct pw_properties *props = pw_properties_new(
        PW_KEY_MEDIA_CLASS, "Video/Source",
        PW_KEY_NODE_NAME, "pyrolinkvr-test-screen",
        NULL);
    s.stream = pw_stream_new_simple(
        pw_main_loop_get_loop(s.loop),
        "pyrolinkvr-test-screen",
        props,
        &stream_events,
        &s);

    uint8_t buffer[1024];
    struct spa_pod_builder b = SPA_POD_BUILDER_INIT(buffer, sizeof(buffer));
    struct spa_rectangle size = SPA_RECTANGLE(s.width, s.height);
    struct spa_fraction fps = SPA_FRACTION(30, 1);
    const struct spa_pod *params[1];
    params[0] = (const struct spa_pod *)spa_pod_builder_add_object(
        &b,
        SPA_TYPE_OBJECT_Format, SPA_PARAM_EnumFormat,
        SPA_FORMAT_mediaType, SPA_POD_Id(SPA_MEDIA_TYPE_video),
        SPA_FORMAT_mediaSubtype, SPA_POD_Id(SPA_MEDIA_SUBTYPE_raw),
        SPA_FORMAT_VIDEO_format, SPA_POD_CHOICE_ENUM_Id(3, SPA_VIDEO_FORMAT_BGRx, SPA_VIDEO_FORMAT_BGRx, SPA_VIDEO_FORMAT_BGRA),
        SPA_FORMAT_VIDEO_size, SPA_POD_Rectangle(&size),
        SPA_FORMAT_VIDEO_framerate, SPA_POD_Fraction(&fps));

    pw_stream_connect(
        s.stream,
        PW_DIRECTION_OUTPUT,
        PW_ID_ANY,
        (enum pw_stream_flags)(PW_STREAM_FLAG_DRIVER | PW_STREAM_FLAG_MAP_BUFFERS),
        params, 1);

    struct timespec value = { .tv_sec = 0, .tv_nsec = 33 * 1000 * 1000 };
    struct timespec interval = { .tv_sec = 0, .tv_nsec = 33 * 1000 * 1000 };
    s.timer = pw_loop_add_timer(pw_main_loop_get_loop(s.loop), on_timeout, &s);
    pw_loop_update_timer(pw_main_loop_get_loop(s.loop), s.timer, &value, &interval, false);

    pw_main_loop_run(s.loop);
    pw_stream_destroy(s.stream);
    pw_main_loop_destroy(s.loop);
    pw_deinit();
    return 0;
}
