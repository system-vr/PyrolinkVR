// DecodeWorker implementation. See decode_worker.h.
#include "decode_worker.h"

#include "clock.h"
#include "log.h"
#include "presenter.h"

#include <sys/resource.h>
#include <unistd.h>
#include <algorithm>
#include <cerrno>
#include <cmath>
#include <cstring>

namespace pyrolinkvr {

DecodeWorker::~DecodeWorker() {
    Stop();
}

std::future<bool> DecodeWorker::StartAsync(Presenter& presenter, HostOps ops,
                                           int initial_target_slot, bool start_enabled) {
    Stop();
    presenter_ = &presenter;
    ops_ = std::move(ops);
    {
        std::lock_guard<std::mutex> lk(mu_);
        stop_ = false;
        decode_enabled_ = start_enabled;
        presenter_active_ = false;
        bg_resize_active_ = false;
        ready_notify_pending_ = false;
        decode_in_flight_ = false;
        queue_count_ = 0;
        target_queue_depth_ = 1;
        prime_hold_pending_ = false;
        starved_single_streak_ = 0;
        reprime_cooldown_frames_ = 0;
        for (int i = 0; i < kMaxQueueDepth; ++i) queue_[i] = {};
        active_slot_ = presenter.active_decode_slot();
        active_periph_slot_ = presenter.active_periph_slot();
        next_target_slot_ = initial_target_slot;
        next_wait_draw_seq_ = 0;
        resize_acked_ = false;
    }
    resize_requested_.store(false, std::memory_order_release);
    paused_.store(false, std::memory_order_release);
    failed_count_.store(0, std::memory_order_relaxed);
    mailbox_overwritten_.store(0, std::memory_order_relaxed);

    std::promise<bool> start_promise;
    std::future<bool> start_future = start_promise.get_future();
    thread_ = std::thread([this, promise = std::move(start_promise)]() mutable {
        RunWorker(std::move(promise));
    });
    return start_future;
}

bool DecodeWorker::FinishStart(std::future<bool>& start_future) {
    const bool started = start_future.valid() ? start_future.get() : false;
    if (!started) {
        if (thread_.joinable()) {
            thread_.join();
        }
        presenter_ = nullptr;
        ops_ = {};
        return false;
    }
    return true;
}

bool DecodeWorker::Start(Presenter& presenter, HostOps ops, int initial_target_slot, bool start_enabled) {
    std::future<bool> start_future = StartAsync(presenter, std::move(ops), initial_target_slot, start_enabled);
    return FinishStart(start_future);
}

void DecodeWorker::RequestStop() {
    Presenter* p = nullptr;
    {
        std::lock_guard<std::mutex> lk(mu_);
        stop_ = true;
        decode_enabled_ = false;
        presenter_active_ = false;
        bg_resize_active_ = false;
        ready_notify_pending_ = false;
        decode_in_flight_ = false;
        queue_count_ = 0;
        prime_hold_pending_ = false;
        starved_single_streak_ = 0;
        reprime_cooldown_frames_ = 0;
        for (int i = 0; i < kMaxQueueDepth; ++i) queue_[i] = {};
        resize_acked_ = false;
        p = presenter_;
    }
    resize_requested_.store(false, std::memory_order_release);
    paused_.store(false, std::memory_order_release);
    if (p) {
        p->AbortDrawWaits();
    }
    cv_.notify_all();
    consume_cv_.notify_all();
}

void DecodeWorker::Stop() {
    std::lock_guard<std::mutex> stop_lk(lifecycle_mu_);
    RequestStop();
    if (thread_.joinable()) {
        thread_.join();
    }
    {
        std::lock_guard<std::mutex> lk(mu_);
        presenter_ = nullptr;
        ops_ = {};
    }
}

void DecodeWorker::SetDecodeEnabled(bool enabled) {
    {
        std::lock_guard<std::mutex> lk(mu_);
        decode_enabled_ = enabled;
    }
    cv_.notify_all();
}

void DecodeWorker::SetTargetQueueDepth(int depth, bool prime_if_expanded) {
    const int clamped = (depth < 1) ? 1 : (depth > kMaxQueueDepth ? kMaxQueueDepth : depth);
    {
        std::lock_guard<std::mutex> lk(mu_);
        if (clamped > target_queue_depth_) {
            target_queue_depth_ = clamped;
            if (prime_if_expanded) {
                prime_hold_pending_ = true;
                starved_single_streak_ = 0;
            }
        } else if (clamped < target_queue_depth_) {
            target_queue_depth_ = clamped;
            prime_hold_pending_ = false;
            starved_single_streak_ = 0;
            reprime_cooldown_frames_ = 0;
            // Only drop an older queued frame when shrinking depth if the newest queued frame
            // is valid and complete (never discard a complete frame in favor of an incomplete one).
            if (queue_count_ > clamped && queue_[queue_count_ - 1].valid && !queue_[queue_count_ - 1].focus_only) {
                queue_[0] = queue_[queue_count_ - 1];
                for (int i = clamped; i < kMaxQueueDepth; ++i) queue_[i] = {};
                queue_count_ = clamped;
            }
        }
    }
    cv_.notify_all();
}

void DecodeWorker::NotifyReadyFrame() {
    {
        std::lock_guard<std::mutex> lk(mu_);
        ready_notify_pending_ = true;
    }
    cv_.notify_all();
}

bool DecodeWorker::HasDecodedFrame() const {
    std::lock_guard<std::mutex> lk(mu_);
    return queue_count_ > 0 && queue_[0].valid;
}

bool DecodeWorker::is_single_queue_buffered() const {
    std::lock_guard<std::mutex> lk(mu_);
    return target_queue_depth_ >= 2 && queue_count_ == 1;
}

bool DecodeWorker::IsSlotQueuedLocked(int slot) const {
    for (int i = 0; i < queue_count_; ++i) {
        if (queue_[i].plane_slot == slot) return true;
    }
    return false;
}

int DecodeWorker::PickFreeSlotLocked() const {
    for (int s = 0; s < Presenter::kPlaneSlots; ++s) {
        if (s != active_slot_ && s != active_periph_slot_ && !IsSlotQueuedLocked(s)) {
            return s;
        }
    }
    for (int s = 0; s < Presenter::kPlaneSlots; ++s) {
        if (s != active_slot_ && s != active_periph_slot_) {
            return s;
        }
    }
    return (active_slot_ + 1) % Presenter::kPlaneSlots;
}

bool DecodeWorker::TryConsume(DecodedFrame& out_frame, Presenter& presenter, double grace_wait_ms,
                              bool* out_in_flight, double* out_in_flight_age_ms,
                              bool allow_near_miss_wait, bool* out_waited,
                              double in_flight_ext_ms, double wait_period_ms,
                              bool* out_planned_hold) {
    bool waited = false;
    if (out_planned_hold) *out_planned_hold = false;
    std::unique_lock<std::mutex> lk(mu_);
    presenter_active_ = true;
    if (bg_resize_active_ && !stop_) {
        consume_cv_.wait(lk, [&] { return !bg_resize_active_ || stop_; });
    }
    if (queue_count_ == 0 && grace_wait_ms > 0.0 &&
        (decode_in_flight_ || allow_near_miss_wait) && !stop_) {
        waited = true;
        const auto deadline = std::chrono::steady_clock::now() +
            std::chrono::microseconds(static_cast<int64_t>(grace_wait_ms * 1000.0));
        bool saw_in_flight = decode_in_flight_;
        consume_cv_.wait_until(lk, deadline, [&] {
            if (decode_in_flight_) saw_in_flight = true;
            return stop_ || queue_count_ > 0 || (saw_in_flight && !decode_in_flight_);
        });
        // Extend dynamically (bounded by OpenXR compositor slack headroom) while a decode is
        // actively finishing CPU submission so near-wake arrivals don't trip full-period repeats.
        if (!stop_ && queue_count_ == 0 && decode_in_flight_ && in_flight_ext_ms > 0.1) {
            const auto ext_deadline = std::chrono::steady_clock::now() +
                std::chrono::microseconds(static_cast<int64_t>(in_flight_ext_ms * 1000.0));
            consume_cv_.wait_until(lk, ext_deadline, [&] {
                return stop_ || queue_count_ > 0 || !decode_in_flight_;
            });
        }
    }
    if (out_waited) *out_waited = waited;
    if (queue_count_ == 0 || !queue_[0].valid) {
        if (out_in_flight) *out_in_flight = decode_in_flight_;
        if (out_in_flight_age_ms) {
            *out_in_flight_age_ms = decode_in_flight_
                ? std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - decode_start_tp_).count()
                : 0.0;
        }
        return false;
    }

    // In 2-slot buffered mode, hold once when first expanding (or only after sustained ~2s
    // single-slot depletion outside a ~6s cooldown) while the held frame is young so
    // steady-state wakes regain a 2-frame cushion without causing forced-repeat churn.
    if (reprime_cooldown_frames_ > 0) reprime_cooldown_frames_--;
    if (target_queue_depth_ >= 2 && queue_count_ == 1) {
        const double safe_period = wait_period_ms > 0.0 ? wait_period_ms : 12.5;
        const double age_ms = (queue_[0].decode_done_ms > 0.0)
            ? std::max(0.0, SteadyNowMs() - queue_[0].decode_done_ms)
            : 0.0;
        const int reprime_streak = std::clamp(int(std::llround(2000.0 / safe_period)), 120, 240);
        const int cooldown_frames = std::clamp(int(std::llround(6000.0 / safe_period)), 360, 720);
        const bool allow_streak_reprime =
            (starved_single_streak_ >= reprime_streak && reprime_cooldown_frames_ == 0);
        if ((prime_hold_pending_ || allow_streak_reprime) && age_ms < safe_period * 0.65) {
            prime_hold_pending_ = false;
            starved_single_streak_ = 0;
            reprime_cooldown_frames_ = cooldown_frames;
            if (out_planned_hold) *out_planned_hold = true;
            if (out_in_flight) *out_in_flight = false;
            if (out_in_flight_age_ms) *out_in_flight_age_ms = 0.0;
            cv_.notify_all();
            return false;
        }
        starved_single_streak_++;
    } else {
        starved_single_streak_ = 0;
        prime_hold_pending_ = false;
    }

    out_frame = queue_[0];
    for (int i = 1; i < queue_count_; ++i) queue_[i - 1] = queue_[i];
    queue_[queue_count_ - 1] = {};
    queue_count_--;
    active_slot_ = out_frame.plane_slot;
    if (!out_frame.focus_only) {
        active_periph_slot_ = out_frame.plane_slot;
    }
    next_target_slot_ = PickFreeSlotLocked();
    next_wait_draw_seq_ = presenter.LastDrawSeqForSlot(next_target_slot_);
    cv_.notify_all();
    return true;
}

void DecodeWorker::ServicePendingResize(Presenter& presenter, const std::atomic<bool>& stop_requested) {
    if (!resize_requested_.load(std::memory_order_acquire)) {
        return;
    }
    // Quiesce all in-flight render draws on the render thread before allowing the worker
    // to destroy and recreate plane images and descriptor sets.
    presenter.WaitForPending();
    std::unique_lock<std::mutex> lk(mu_);
    if (!resize_requested_.load(std::memory_order_acquire) || stop_ || stop_requested.load()) {
        return;
    }
    resize_acked_ = true;
    cv_.notify_all();
    cv_.wait(lk, [&] {
        return !resize_requested_.load(std::memory_order_acquire) || stop_ || stop_requested.load();
    });
}

uint64_t DecodeWorker::ConsumeFailedCount() {
    return failed_count_.exchange(0, std::memory_order_relaxed);
}

bool DecodeWorker::RequestResizeAndWait() {
    std::unique_lock<std::mutex> lk(mu_);
    resize_acked_ = false;
    resize_requested_.store(true, std::memory_order_release);
    cv_.notify_all();
    cv_.wait(lk, [&] { return resize_acked_ || stop_; });
    if (stop_) {
        resize_requested_.store(false, std::memory_order_release);
        resize_acked_ = false;
        cv_.notify_all();
        return false;
    }
    return true;
}

void DecodeWorker::RunWorker(std::promise<bool> start_promise) {
    if (setpriority(PRIO_PROCESS, 0, -4) != 0) {
        CLOG("decode_worker: setpriority(-4) failed: %s (%d)", std::strerror(errno), errno);
    }
#ifdef __ANDROID__
    if (ops_.register_thread) {
        ops_.register_thread((uint32_t)gettid());
    }
#endif

    bool started_ok = true;
    if (ops_.on_start) {
        started_ok = ops_.on_start();
        ops_.on_start = {};
    }
    start_promise.set_value(started_ok);

    uint32_t pre_focus_frame = UINT32_MAX;
    uint32_t pre_periph0_frame = UINT32_MAX;
    int pre_focus_slot = -1;
    uint64_t pre_focus_wait_draw_seq = 0;
    bool pre_focus_has_rects = false;
    float pre_focus_rects[2][4]{};
    double pre_focus_push_ms = 0.0;
    double pre_focus_prep_ms = 0.0;
    double pre_focus_rec_ms = 0.0;

    while (started_ok) {
        int target_slot = 0;
        int cur_target_depth = 1;
        uint64_t wait_draw_seq = 0;
        bool replacing_mailbox = false;
        bool wait_for_ready = true;
        bool check_pre_focus = false;
        {
            std::unique_lock<std::mutex> lk(mu_);
            cv_.wait(lk, [&] {
                return stop_ || (decode_enabled_ && (queue_count_ < target_queue_depth_ || ready_notify_pending_));
            });
            if (stop_) break;
            cur_target_depth = target_queue_depth_;
            wait_for_ready = (queue_count_ == 0);
            check_pre_focus = (queue_count_ < cur_target_depth);
            ready_notify_pending_ = false;
            target_slot = PickFreeSlotLocked();
            wait_draw_seq = presenter_ ? presenter_->LastDrawSeqForSlot(target_slot) : next_wait_draw_seq_;
        }

        if (paused_.load(std::memory_order_acquire)) {
            // Drain incoming encoded frames without running 4-view GPU compute decode
            // while the OS menu is open; the render thread continues re-presenting the
            // last decoded slot for smooth head tracking behind the system overlay.
            pre_focus_frame = UINT32_MAX;
            pre_periph0_frame = UINT32_MAX;
            pre_focus_slot = -1;
            pre_focus_wait_draw_seq = 0;
            uint32_t drop_frame = UINT32_MAX;
            ReadyMeta drop_meta{};
            bool drop_skipped = false;
            if (ops_.pick_ready_frame(50.0, UINT32_MAX, drop_frame, drop_meta, drop_skipped) &&
                ops_.is_inter_frame && ops_.is_inter_frame() && ops_.on_decode_failed) {
                // Dropping inter-frame P-frames while paused invalidates reference state;
                // flush & request an IDR so resuming from pause starts cleanly.
                ops_.on_decode_failed(drop_frame);
            }
            continue;
        }

        // Service any pending live codec switch (or geometry change) promptly even if
        // incoming frames pause briefly while the PC streamer reconfigures its encoder.
        auto service_idle_resize_or_codec_switch = [&]() -> bool {
            uint16_t pw = 0, ph = 0, fw = 0, fh = 0;
            bool focus_444 = false, focus_cdf97 = false, ycocg = false, focus_ycocg = false;
            if (!ops_.needs_foveated_resize ||
                !ops_.needs_foveated_resize(pw, ph, fw, fh, focus_444, focus_cdf97, ycocg, focus_ycocg)) {
                return true;
            }
            bool need_render_sync = false;
            {
                std::lock_guard<std::mutex> lk(mu_);
                need_render_sync = presenter_active_;
                if (!need_render_sync) {
                    bg_resize_active_ = true;
                }
            }
            if (need_render_sync) {
                if (!RequestResizeAndWait()) return false;
            }
            const bool ok = ops_.resize_foveated_views &&
                            ops_.resize_foveated_views(pw, ph, fw, fh, focus_444, focus_cdf97, ycocg, focus_ycocg);
            if (need_render_sync) {
                {
                    std::lock_guard<std::mutex> lk(mu_);
                    resize_requested_.store(false, std::memory_order_release);
                    resize_acked_ = false;
                }
                cv_.notify_all();
            } else {
                {
                    std::lock_guard<std::mutex> lk(mu_);
                    bg_resize_active_ = false;
                }
                consume_cv_.notify_all();
            }
            if (ok) {
                std::lock_guard<std::mutex> lk(mu_);
                next_wait_draw_seq_ = 0;
                queue_count_ = 0;
                prime_hold_pending_ = false;
                starved_single_streak_ = 0;
            }
            pre_focus_frame = UINT32_MAX;
            pre_periph0_frame = UINT32_MAX;
            pre_focus_slot = -1;
            pre_focus_wait_draw_seq = 0;
            return true;
        };
        if (!service_idle_resize_or_codec_switch()) break;

        uint32_t frame_index = UINT32_MAX;
        ReadyMeta meta{};
        bool had_skipped = false;
        bool got_full = ops_.pick_ready_frame(0.0, pre_focus_frame, frame_index, meta, had_skipped);
        bool is_focus_predecode = false;
        bool is_periph0_predecode = false;
        if (!got_full && ops_.push_pending_hybrid_periph) {
            uint32_t hybrid_p0_frame = UINT32_MAX;
            if (ops_.push_pending_hybrid_periph(hybrid_p0_frame)) {
                continue;
            }
        }
        if (!got_full && check_pre_focus && ops_.pick_pending_focus) {
            uint32_t focus_frame = UINT32_MAX;
            double focus_ready_ms = 0.0;
            if (ops_.pick_pending_focus(focus_frame, focus_ready_ms) && focus_frame != pre_focus_frame) {
                is_focus_predecode = true;
                frame_index = focus_frame;
                meta.ready_ms = focus_ready_ms;
            }
        }
        if (!got_full && !is_focus_predecode && pre_focus_frame != UINT32_MAX &&
            pre_periph0_frame != pre_focus_frame && ops_.pick_pending_periph0 &&
            ops_.pick_pending_periph0(pre_focus_frame)) {
            is_periph0_predecode = true;
            frame_index = pre_focus_frame;
        }
        if (!got_full && !is_focus_predecode && !is_periph0_predecode) {
            if (!wait_for_ready) continue;
            got_full = ops_.pick_ready_frame(50.0, pre_focus_frame, frame_index, meta, had_skipped);
            if (!got_full) {
                if (ops_.push_pending_hybrid_periph) {
                    uint32_t hybrid_p0_frame = UINT32_MAX;
                    if (ops_.push_pending_hybrid_periph(hybrid_p0_frame)) {
                        continue;
                    }
                }
                if (ops_.pick_pending_focus) {
                    uint32_t focus_frame = UINT32_MAX;
                    double focus_ready_ms = 0.0;
                    if (ops_.pick_pending_focus(focus_frame, focus_ready_ms) && focus_frame != pre_focus_frame) {
                        is_focus_predecode = true;
                        frame_index = focus_frame;
                        meta.ready_ms = focus_ready_ms;
                    }
                }
                if (!is_focus_predecode && pre_focus_frame != UINT32_MAX &&
                    pre_periph0_frame != pre_focus_frame && ops_.pick_pending_periph0 &&
                    ops_.pick_pending_periph0(pre_focus_frame)) {
                    is_periph0_predecode = true;
                    frame_index = pre_focus_frame;
                }
                if (!is_focus_predecode && !is_periph0_predecode) {
                    if (!service_idle_resize_or_codec_switch()) break;
                    continue;
                }
            }
        }

        const bool is_inter = ops_.is_inter_frame && ops_.is_inter_frame();
        if (got_full && cur_target_depth <= 1 && AllowNewestWinsFrameSkip(is_inter)) {
            // Newest-wins re-pick in low-latency single-slot mode (intra-frame only; inter-frame
            // P-frames must be decoded in order to preserve MediaCodec's reference picture buffer).
            uint32_t newer_index = UINT32_MAX;
            ReadyMeta newer_meta{};
            bool newer_skipped = false;
            while (ops_.pick_ready_frame(0.0, pre_focus_frame, newer_index, newer_meta, newer_skipped)) {
                frame_index = newer_index;
                meta = newer_meta;
                had_skipped = true;
            }
        }

        // Overlapped Stage 1: decode focus views [2..4) while peripheral views [0..2) are still arriving.
        if (is_focus_predecode) {
            {
                std::lock_guard<std::mutex> lk(mu_);
                if (stop_) break;
                target_slot = PickFreeSlotLocked();
                wait_draw_seq = presenter_ ? presenter_->LastDrawSeqForSlot(target_slot) : 0;
            }
            const double f_prep_start = SteadyNowMs();
            VkCommandBuffer cmd = VK_NULL_HANDLE;
            if (!presenter_->BeginDecodeRecording(target_slot, cmd, wait_draw_seq, /*timed=*/true, frame_index, /*is_final_submit=*/false)) {
                continue;
            }
            const double f_prep_ms = SteadyNowMs() - f_prep_start;
            double f_push_ms = 0.0, f_rec_ms = 0.0;
            bool f_has_rects = false;
            float f_rects[2][4]{};
            if (!ops_.push_and_record_decode(frame_index, cmd, target_slot, /*start_view=*/2, /*view_count=*/2,
                                             f_push_ms, f_rec_ms, f_has_rects, f_rects) ||
                !presenter_->SubmitDecodeRecording()) {
                presenter_->CancelDecodeRecording();
                pre_focus_frame = UINT32_MAX;
                pre_periph0_frame = UINT32_MAX;
                pre_focus_slot = -1;
                pre_focus_wait_draw_seq = 0;
                continue;
            }
            pre_focus_frame = frame_index;
            pre_periph0_frame = UINT32_MAX;
            pre_focus_slot = target_slot;
            pre_focus_wait_draw_seq = wait_draw_seq;
            pre_focus_has_rects = f_has_rects;
            if (f_has_rects) {
                for (int e = 0; e < 2; ++e)
                    for (int c = 0; c < 4; ++c) pre_focus_rects[e][c] = f_rects[e][c];
            }
            pre_focus_push_ms = f_push_ms;
            pre_focus_prep_ms = f_prep_ms;
            pre_focus_rec_ms = f_rec_ms;
            continue;
        }

        // Overlapped Stage 1b: decode periph L (view 0) at its arrival frontier while periph R (view 1) is in flight.
        if (is_periph0_predecode) {
            if (pre_focus_slot < 0) continue;
            const double p0_prep_start = SteadyNowMs();
            VkCommandBuffer cmd = VK_NULL_HANDLE;
            // Carry Stage 1's GPU timeline wait into Stage 1b so Periph L writes cannot race a prior draw of this slot.
            if (!presenter_->BeginDecodeRecording(pre_focus_slot, cmd, pre_focus_wait_draw_seq, /*timed=*/true, frame_index, /*is_final_submit=*/false)) {
                continue;
            }
            const double p0_prep_ms = SteadyNowMs() - p0_prep_start;
            double p0_push_ms = 0.0, p0_rec_ms = 0.0;
            bool p0_has_rects = false;
            float p0_rects[2][4]{};
            if (!ops_.push_and_record_decode(frame_index, cmd, pre_focus_slot, /*start_view=*/0, /*view_count=*/1,
                                             p0_push_ms, p0_rec_ms, p0_has_rects, p0_rects) ||
                !presenter_->SubmitDecodeRecording()) {
                presenter_->CancelDecodeRecording();
                continue;
            }
            pre_periph0_frame = frame_index;
            pre_focus_push_ms += p0_push_ms;
            pre_focus_prep_ms += p0_prep_ms;
            pre_focus_rec_ms += p0_rec_ms;
            continue;
        }

        if (meta.skip_all) {
            if (last_decoded_slot_ < 0) {
                continue;
            }
            const double dec_q_ms = (meta.ready_ms > 0.0) ? std::max(0.0, SteadyNowMs() - meta.ready_ms) : 0.0;
            uint64_t pose_id = 0;
            if (ops_.record_frame_arrival) {
                ops_.record_frame_arrival(frame_index, pose_id);
            }
            last_decoded_frame_ = frame_index;
            DecodedFrame published{};
            published.valid = true;
            published.focus_only = false;
            published.skip_all = true;
            published.frame_index = frame_index;
            published.plane_slot = last_decoded_slot_;
            published.ready_ms = meta.ready_ms;
            published.rx_span_ms = meta.rx_span_ms;
            published.rx_focus_ms = meta.rx_focus_ms;
            published.pkt_gap_max_ms = meta.pkt_gap_max_ms;
            published.fec_repairs = meta.fec_repairs;
            published.frame_kb = meta.frame_kb;
            published.dec_q_ms = dec_q_ms;
            published.had_skipped = had_skipped;
            published.decode_done_ms = SteadyNowMs();
            published.pose_id = pose_id;
            {
                std::lock_guard<std::mutex> lk(mu_);
                if (stop_) { consume_cv_.notify_all(); break; }
                if (queue_count_ >= target_queue_depth_) {
                    mailbox_overwritten_.fetch_add(1, std::memory_order_relaxed);
                    published.had_skipped = true;
                    for (int i = 1; i < queue_count_; ++i) queue_[i - 1] = queue_[i];
                    if (queue_count_ > 0) queue_count_--;
                }
                if (queue_count_ < kMaxQueueDepth) {
                    queue_[queue_count_++] = published;
                }
                consume_cv_.notify_all();
            }
            continue;
        }

        const bool use_pre_focus = (pre_focus_frame == frame_index && pre_focus_slot >= 0);
        const double dec_q_ms = (meta.ready_ms > 0.0) ? std::max(0.0, SteadyNowMs() - meta.ready_ms) : 0.0;
        std::chrono::steady_clock::time_point dec_wall_start;
        {
            std::lock_guard<std::mutex> lk(mu_);
            if (stop_) break;
            dec_wall_start = std::chrono::steady_clock::now();
            decode_start_tp_ = dec_wall_start;
            decode_in_flight_ = true;
            if (use_pre_focus && pre_focus_slot != active_slot_ && !IsSlotQueuedLocked(pre_focus_slot)) {
                target_slot = pre_focus_slot;
                // Preserve GPU timeline wait for Periph plane writes in Stage 2 (zero-cost if prior draw already signaled).
                wait_draw_seq = pre_focus_wait_draw_seq;
            } else {
                // Re-evaluate slot after pick_ready_frame wait in case TryConsume ran concurrently.
                target_slot = PickFreeSlotLocked();
                wait_draw_seq = presenter_ ? presenter_->LastDrawSeqForSlot(target_slot) : 0;
            }
        }
        bool overlapped_periph_only = use_pre_focus && (target_slot == pre_focus_slot);

        auto clear_in_flight = [&]() {
            std::lock_guard<std::mutex> lk(mu_);
            decode_in_flight_ = false;
            consume_cv_.notify_all();
        };

        struct ResizeBarrierGuard {
            std::mutex*              mu        = nullptr;
            std::condition_variable* cv        = nullptr;
            std::atomic<bool>*       requested = nullptr;
            bool*                    acked     = nullptr;
            bool                     active    = false;

            void Arm(std::mutex& m, std::condition_variable& c, std::atomic<bool>& req, bool& ack) {
                mu        = &m;
                cv        = &c;
                requested = &req;
                acked     = &ack;
                active    = true;
            }

            void Release() {
                if (!active) return;
                {
                    std::lock_guard<std::mutex> lk(*mu);
                    requested->store(false, std::memory_order_release);
                    *acked = false;
                }
                cv->notify_all();
                active = false;
            }

            ~ResizeBarrierGuard() { Release(); }
        } resize_guard;

        uint16_t pw = 0, ph = 0, fw = 0, fh = 0;
        bool focus_444 = false;
        bool focus_cdf97 = false;
        bool ycocg = false;
        bool focus_ycocg = false;
        if (ops_.needs_foveated_resize && ops_.needs_foveated_resize(pw, ph, fw, fh, focus_444, focus_cdf97, ycocg, focus_ycocg)) {
            bool need_render_sync = false;
            {
                std::lock_guard<std::mutex> lk(mu_);
                need_render_sync = presenter_active_;
                if (!need_render_sync) {
                    bg_resize_active_ = true;
                }
            }
            if (need_render_sync) {
                if (!RequestResizeAndWait()) { clear_in_flight(); break; }
                resize_guard.Arm(mu_, cv_, resize_requested_, resize_acked_);
            }
            const uint64_t codec_gen_before = ops_.codec_generation ? ops_.codec_generation() : 0u;
            const bool ok = ops_.resize_foveated_views && ops_.resize_foveated_views(pw, ph, fw, fh, focus_444, focus_cdf97, ycocg, focus_ycocg);
            const uint64_t codec_gen_after = ops_.codec_generation ? ops_.codec_generation() : 0u;
            if (!need_render_sync) {
                {
                    std::lock_guard<std::mutex> lk(mu_);
                    bg_resize_active_ = false;
                }
                consume_cv_.notify_all();
            }
            if (ok) {
                std::lock_guard<std::mutex> lk(mu_);
                next_wait_draw_seq_ = 0;
                wait_draw_seq = 0;
                queue_count_ = 0;
                prime_hold_pending_ = false;
                starved_single_streak_ = 0;
            }
            pre_focus_frame = UINT32_MAX;
            pre_periph0_frame = UINT32_MAX;
            pre_focus_slot = -1;
            pre_focus_wait_draw_seq = 0;
            overlapped_periph_only = false;
            // Release the render-thread resize barrier as soon as Vulkan planes/descriptors are
            // recreated so the render thread is never held across MediaCodec/decode calls.
            resize_guard.Release();
            if (!ok) {
                clear_in_flight();
                failed_count_.fetch_add(1, std::memory_order_relaxed);
                if (ops_.on_decode_failed) ops_.on_decode_failed(frame_index);
                continue;
            }
            if (codec_gen_after != codec_gen_before) {
                // Live codec backend switched: discard this stale pre-switch frame instead
                // of feeding old bitstream/meta.single_warped into the newly created decoder.
                clear_in_flight();
                continue;
            }
        }

        const double prep_start = SteadyNowMs();
        double prep_ms = 0.0;
        double push_ms = 0.0;
        double rec_ms = 0.0;
        bool has_focus = false;
        float focus_rects[2][4]{};
        // Fresh-focus-over-stale-periphery fast path: if Stage 1 already decoded Focus L+R into
        // pre_focus_slot, publish it immediately with 0 ms extra GPU decode.
        const bool skip_gpu_decode = (meta.focus_only && overlapped_periph_only);
        if (!skip_gpu_decode) {
            VkCommandBuffer cmd = VK_NULL_HANDLE;
            if (!presenter_->BeginDecodeRecording(target_slot, cmd, wait_draw_seq, /*timed=*/true, frame_index, /*is_final_submit=*/true)) {
                {
                    std::lock_guard<std::mutex> lk(mu_);
                    if (stop_) { decode_in_flight_ = false; consume_cv_.notify_all(); break; }
                }
                clear_in_flight();
                CLOG("decode_worker: BeginDecodeRecording failed (frame=%u slot=%d seq=%llu last_dec_frame=%u last_dec_slot=%d)",
                     frame_index, target_slot, (unsigned long long)wait_draw_seq,
                     last_decoded_frame_, last_decoded_slot_);
                failed_count_.fetch_add(1, std::memory_order_relaxed);
                if (ops_.on_decode_failed) ops_.on_decode_failed(frame_index);
                continue;
            }
            prep_ms = SteadyNowMs() - prep_start;

            const bool overlapped_periph1_only = overlapped_periph_only && (pre_periph0_frame == frame_index);
            const int rec_start_view = meta.single_warped ? 0 : (meta.focus_only ? 2 : (overlapped_periph1_only ? 1 : 0));
            const int rec_view_count = meta.single_warped ? 1 : (meta.focus_only ? 2 : (overlapped_periph1_only ? 1 : (overlapped_periph_only ? 2 : -1)));
            if (!ops_.push_and_record_decode(frame_index, cmd, target_slot, rec_start_view, rec_view_count,
                                             push_ms, rec_ms, has_focus, focus_rects) ||
                !presenter_->SubmitDecodeRecording()) {
                CLOG("decode_worker: decode/submit failed (frame=%u slot=%d)", frame_index, target_slot);
                presenter_->CancelDecodeRecording();
                clear_in_flight();
                pre_focus_frame = UINT32_MAX;
                pre_focus_slot = -1;
                pre_focus_wait_draw_seq = 0;
                failed_count_.fetch_add(1, std::memory_order_relaxed);
                if (ops_.on_decode_failed) ops_.on_decode_failed(frame_index);
                continue;
            }
        }
        if (overlapped_periph_only) {
            if (pre_focus_has_rects) {
                has_focus = true;
                for (int e = 0; e < 2; ++e)
                    for (int c = 0; c < 4; ++c) focus_rects[e][c] = pre_focus_rects[e][c];
            }
            push_ms += pre_focus_push_ms;
            rec_ms += pre_focus_rec_ms;
        }
        pre_focus_frame = UINT32_MAX;
        pre_focus_slot = -1;
        pre_focus_wait_draw_seq = 0;
        last_decoded_frame_ = frame_index;
        last_decoded_slot_ = target_slot;

        uint64_t pose_id = 0;
        if (ops_.record_frame_arrival) {
            ops_.record_frame_arrival(frame_index, pose_id);
        }

        DecodedFrame published{};
        published.valid = true;
        published.focus_only = meta.focus_only;
        published.single_warped = meta.single_warped;
        published.frame_index = frame_index;
        published.plane_slot = target_slot;
        published.ready_ms = meta.ready_ms;
        published.rx_span_ms = meta.rx_span_ms;
        published.rx_focus_ms = meta.rx_focus_ms;
        published.pkt_gap_max_ms = meta.pkt_gap_max_ms;
        published.fec_repairs = meta.fec_repairs;
        published.frame_kb = meta.frame_kb;
        published.dec_q_ms = dec_q_ms;
        published.predecoded_focus = overlapped_periph_only;
        published.had_skipped = had_skipped || replacing_mailbox;
        published.push_ms = push_ms;
        published.prep_ms = overlapped_periph_only ? (prep_ms + pre_focus_prep_ms) : prep_ms;
        published.rec_ms = rec_ms;
        published.decode_wall_ms = std::chrono::duration<double, std::milli>(
            std::chrono::steady_clock::now() - dec_wall_start).count();
        published.decode_done_ms = SteadyNowMs();
        published.pose_id = pose_id;
        published.has_focus_rects = has_focus;
        if (has_focus) {
            for (int e = 0; e < 2; ++e) {
                for (int c = 0; c < 4; ++c) published.focus_rects[e][c] = focus_rects[e][c];
            }
        }

        {
            std::lock_guard<std::mutex> lk(mu_);
            decode_in_flight_ = false;
            if (stop_) { consume_cv_.notify_all(); break; }
            if (queue_count_ >= target_queue_depth_) {
                replacing_mailbox = true;
                mailbox_overwritten_.fetch_add(1, std::memory_order_relaxed);
                published.had_skipped = true;
                for (int i = 1; i < queue_count_; ++i) queue_[i - 1] = queue_[i];
                if (queue_count_ > 0) queue_count_--;
            }
            if (queue_count_ < kMaxQueueDepth) {
                queue_[queue_count_++] = published;
            }
            consume_cv_.notify_all();
        }
        resize_guard.Release();
    }

    // Always tear down worker-owned resources (decoders_ + codec_device_) on this exact
    // same thread before exiting, even if on_start() partially initialized and returned false.
    if (ops_.on_stop) {
        ops_.on_stop();
    }
}

} // namespace pyrolinkvr
