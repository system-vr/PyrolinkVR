// Dedicated worker thread that consumes assembled frames, records GPU decode commands,
// and publishes decoded slots to the OpenXR render thread via a single-entry mailbox.
#pragma once

#include <vulkan/vulkan.h>

#include <atomic>
#include <condition_variable>
#include <cstdint>
#include <functional>
#include <future>
#include <mutex>
#include <thread>

namespace pyrolinkvr {

class Presenter;

class DecodeWorker {
public:
    struct ReadyMeta {
        double ready_ms = 0.0;
        double rx_span_ms = 0.0;
        double rx_focus_ms = 0.0;
        double pkt_gap_max_ms = 0.0;
        uint32_t fec_repairs = 0;
        uint32_t frame_kb = 0;
        bool focus_only = false;
        bool skip_all = false;
        bool single_warped = false;
    };

    struct DecodedFrame {
        bool valid = false;
        bool focus_only = false;
        bool skip_all = false;
        bool single_warped = false;
        uint32_t frame_index = UINT32_MAX;
        int plane_slot = 0;
        double ready_ms = 0.0;
        double rx_span_ms = 0.0;
        double rx_focus_ms = 0.0;
        double pkt_gap_max_ms = 0.0;
        uint32_t fec_repairs = 0;
        uint32_t frame_kb = 0;
        double dec_q_ms = 0.0;
        bool had_skipped = false;
        double push_ms = 0.0;
        double prep_ms = 0.0;
        double rec_ms = 0.0;
        double decode_wall_ms = 0.0;
        double decode_done_ms = 0.0;
        uint64_t pose_id = 0;
        bool predecoded_focus = false;
        bool has_focus_rects = false;
        float focus_rects[2][4]{};
    };

    struct HostOps {
        std::function<void(uint32_t tid)> register_thread;
        std::function<bool()> on_start;
        std::function<void()> on_stop;
        std::function<bool(double wait_ms, uint32_t skip_focus_frame_index,
                           uint32_t& out_frame_index, ReadyMeta& out_meta,
                           bool& out_had_skipped)> pick_ready_frame;
        std::function<bool(uint32_t& out_frame_index, double& out_focus_ready_ms)> pick_pending_focus;
        std::function<bool(uint32_t expected_frame_index)> pick_pending_periph0;
        std::function<bool(uint32_t& out_frame_index)> push_pending_hybrid_periph;
        std::function<bool(uint16_t& out_pw, uint16_t& out_ph,
                           uint16_t& out_fw, uint16_t& out_fh,
                           bool& out_focus_444, bool& out_focus_cdf97,
                           bool& out_ycocg, bool& out_focus_ycocg)> needs_foveated_resize;
        std::function<bool(uint16_t pw, uint16_t ph, uint16_t fw, uint16_t fh,
                           bool focus_444, bool focus_cdf97,
                           bool ycocg, bool focus_ycocg)> resize_foveated_views;
        std::function<bool(uint32_t frame_index, VkCommandBuffer cmd, int plane_slot,
                           int start_view, int view_count,
                           double& out_push_ms, double& out_rec_ms,
                           bool& out_has_focus, float out_focus[2][4])> push_and_record_decode;
        std::function<void(uint32_t frame_index, uint64_t& out_pose_id)> record_frame_arrival;
        std::function<void(uint32_t frame_index)> on_decode_failed;
        std::function<bool()> is_inter_frame;
        std::function<uint64_t()> codec_generation;
    };

    DecodeWorker() = default;
    ~DecodeWorker();

    DecodeWorker(const DecodeWorker&) = delete;
    DecodeWorker& operator=(const DecodeWorker&) = delete;

    // Launches the decode thread targeting initial_target_slot. When start_enabled is false,
    // the worker remains idle until SetDecodeEnabled(true) is called so connection-transition
    // readiness checks are not starved. If ops.on_start is provided, Start waits for it to
    // finish on the worker thread and returns its result (joining on failure).
    bool Start(Presenter& presenter, HostOps ops, int initial_target_slot, bool start_enabled);

    // Non-blocking variant of Start(): launches the worker thread immediately and returns a
    // future for ops.on_start so the OpenXR render thread can continue pumping vortex frames
    // while Presenter::Init + InitCodec + WarmupDecoders execute in the background.
    // Call FinishStart() once the future is ready to clean up on failure.
    std::future<bool> StartAsync(Presenter& presenter, HostOps ops, int initial_target_slot, bool start_enabled);
    bool FinishStart(std::future<bool>& start_future);

    // Non-blocking stop signal: sets stop_ and wakes all waits without joining the worker thread.
    // Safe to call from an external thread (e.g. ClientEngine::Stop) while the owner thread tears down.
    void RequestStop();

    // Signals stop, unblocks any pending mailbox/resize/draw waits, and joins the worker thread.
    void Stop();

    // Enables or pauses decode activity (render thread wakes the worker once ready to stream).
    void SetDecodeEnabled(bool enabled);

    // Temporarily pause GPU compute decoding (e.g. while the OS system menu is open
    // in XR_SESSION_STATE_VISIBLE) without tearing down Vulkan planes or decoders.
    void SetPaused(bool paused) {
        const bool prev = paused_.exchange(paused, std::memory_order_acq_rel);
        if (prev && !paused) {
            cv_.notify_all();
        }
    }
    bool IsPaused() const {
        return paused_.load(std::memory_order_acquire);
    }

    // Sets bounded decoded FIFO depth (1 = single-slot min latency, 2 = 1-frame jitter buffer).
    void SetTargetQueueDepth(int depth, bool prime_if_expanded = true);

    // Wakes the decode worker immediately when a newer assembled frame enters ready_queue_,
    // allowing a latest-wins overwrite even if the mailbox already holds an older frame.
    void NotifyReadyFrame();

    bool HasDecodedFrame() const;
    bool is_single_queue_buffered() const;

    // Consumes the next decoded frame, optionally waiting up to grace_wait_ms + in_flight_ext_ms
    // if a decode submission is actively finishing (or when allow_near_miss_wait is true on active streams).
    bool TryConsume(DecodedFrame& out_frame, Presenter& presenter, double grace_wait_ms = 0.0,
                    bool* out_in_flight = nullptr, double* out_in_flight_age_ms = nullptr,
                    bool allow_near_miss_wait = false, bool* out_waited = nullptr,
                    double in_flight_ext_ms = 1.5, double wait_period_ms = 12.5,
                    bool* out_planned_hold = nullptr);

    // Services a pending foveated streaming resize barrier on the render thread when no OpenXR frame is open.
    void ServicePendingResize(Presenter& presenter, const std::atomic<bool>& stop_requested);

    bool has_resize_pending() const { return resize_requested_.load(std::memory_order_acquire); }
    uint64_t ConsumeFailedCount();
    uint64_t mailbox_overwritten() const { return mailbox_overwritten_.load(std::memory_order_relaxed); }

private:
    static constexpr int kMaxQueueDepth = 2;

    void RunWorker(std::promise<bool> start_promise);
    bool RequestResizeAndWait();
    bool IsSlotQueuedLocked(int slot) const;
    int PickFreeSlotLocked() const;

    Presenter* presenter_ = nullptr;
    HostOps ops_{};
    std::thread thread_;

    mutable std::mutex mu_;
    std::condition_variable cv_;
    std::condition_variable consume_cv_;
    bool stop_ = false;
    bool decode_enabled_ = false;
    bool presenter_active_ = false;
    bool bg_resize_active_ = false;
    bool ready_notify_pending_ = false;
    bool decode_in_flight_ = false;
    std::chrono::steady_clock::time_point decode_start_tp_{};

    DecodedFrame queue_[kMaxQueueDepth]{};
    int queue_count_ = 0;
    int target_queue_depth_ = 1;
    bool prime_hold_pending_ = false;
    int starved_single_streak_ = 0;
    int reprime_cooldown_frames_ = 0;
    int active_slot_ = 0;
    int active_periph_slot_ = 0;
    int next_target_slot_ = 1;
    uint64_t next_wait_draw_seq_ = 0;

    std::atomic<bool> resize_requested_{false};
    std::atomic<bool> paused_{false};
    bool resize_acked_ = false;
    std::atomic<uint64_t> failed_count_{0};
    std::atomic<uint64_t> mailbox_overwritten_{0};
    uint32_t last_decoded_frame_ = UINT32_MAX;
    int last_decoded_slot_ = -1;
    std::mutex lifecycle_mu_;
};

} // namespace pyrolinkvr
