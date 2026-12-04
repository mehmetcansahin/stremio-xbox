#pragma once
#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cstdint>
#include <limits>
#include <mutex>
#include <libtorrent/consumer_recovery_observation.hpp>

namespace nt
{
// Diagnostic state only. Fixed storage, no payload/endpoint strings, no I/O or
// callbacks under this mutex. The 10-second history is best effort: its global
// capacity and overwritten-event counters are reported, never hidden.
class ReadTrace
{
  public:
    using Clock = std::chrono::steady_clock;
    enum class Stage : unsigned
    {
        gate_acquired, prepare_begin, prepare_end, piece_wait, deadline_admitted,
        request_queue_observed, request_send_buffered, request_cancel_buffered,
        payload_received, disk_write_queued, disk_write_started, disk_write_finished,
        disk_write_callback, hash_queued, hash_started, hash_finished, hash_callback,
        piece_hash_passed, piece_hash_failed, verified, media_read_begin, media_read_end,
        read_return, invalidated, count
    };
    static char const* name(Stage stage)
    {
        static constexpr char const* names[] = {
            "gate_acquired", "prepare_begin", "prepare_end", "piece_wait", "deadline_admitted",
            "request_queue_observed", "request_send_buffered", "request_cancel_buffered",
            "payload_received", "disk_write_queued", "disk_write_started", "disk_write_finished",
            "disk_write_callback", "hash_queued", "hash_started", "hash_finished", "hash_callback",
            "piece_hash_passed", "piece_hash_failed", "verified", "media_read_begin", "media_read_end",
            "read_return", "invalidated"};
        return names[static_cast<unsigned>(stage)];
    }
    static constexpr std::size_t max_reads = 8, history_capacity = 512, request_history_capacity = 4096,
                                 send_capacity = 1024, tail_capacity = 128, summary_capacity = 8,
                                 protected_buckets = 256, protected_ways = 8,
                                 protected_capacity = protected_buckets * protected_ways,
                                 stage_count = static_cast<unsigned>(Stage::count);
    static_assert(max_reads <= 8, "Protected association owners use an eight-bit mask");
#ifdef NT_EXTENDED_CONSUMER_TRACE
    // Host queue experiments need intermediate passes, not just the final tail.
    static constexpr std::size_t scheduler_capacity = 64;
#else
    static constexpr std::size_t scheduler_capacity = 2;
#endif
    static constexpr std::int64_t history_microseconds = 10000000, slow_microseconds = 250000;
    struct Event
    {
        Stage stage{};
        std::int64_t at = 0;
        std::uint64_t sequence = 0, trace_epoch = 0, generation = 0, peer = 0;
        int piece = -1, block = -1, bytes = 0;
        std::uint64_t last_send_sequence = 0, send_observations = 0;
        std::int64_t last_send_age = -1;
        bool last_send_canceled = false;
        std::uint64_t first_send_sequence = 0, cancel_observations = 0, payload_observations = 0;
        std::int64_t first_send_age = -1;
        bool association_protected = false, association_imported = false, send_history_incomplete = false;
    };
    struct Aggregate
    {
        std::uint64_t count = 0;
        std::int64_t first = 0, last = 0, bytes = 0;
    };
    struct Summary
    {
        std::uint64_t id = 0, trace_epoch = 0, generation = 0, polls = 0;
        int file = -1, first_piece = -1, last_piece = -1, result = -3;
        std::int64_t offset = 0, started = 0, ended = 0, history_earliest = -1;
        bool invalidated = false;
        bool ended_by_caller = false;
        std::uint64_t generation_changes = 0, range_changes = 0;
        std::uint64_t history_overwritten_at_begin = 0, tail_overwritten = 0;
        std::uint64_t payload_send_matches = 0, ambiguous_send_matches = 0;
        std::int64_t minimum_last_send_age = -1, maximum_last_send_age = -1;
        std::uint64_t gate_acquisitions = 0, gate_abandoned_slices = 0;
        std::int64_t total_gate_wait = 0, maximum_gate_wait = 0;
        std::uint64_t protected_imports = 0, protected_history_imports = 0, protected_shared_imports = 0,
                      protected_overflow = 0, protected_payload_matches = 0;
        std::uint64_t request_history_overwritten_at_protection = 0, send_overwritten_at_protection = 0;
        bool protected_import_attempted = false;
        std::array<Aggregate, stage_count> stages{};
        std::array<Event, tail_capacity> tail{};
        std::size_t tail_size = 0, tail_next = 0;
        struct SchedulerSnapshot
        {
            libtorrent::consumer_recovery_observation value;
            std::uint64_t generation = 0;
            std::int64_t callback_at = 0;
        };
        std::array<SchedulerSnapshot, scheduler_capacity> scheduler{};
        std::size_t scheduler_size = 0, scheduler_next = 0;
        std::uint64_t scheduler_overwritten = 0;
    };
    struct Counters
    {
        std::uint64_t history_overwritten = 0, reads_dropped = 0, summaries_dropped = 0,
                      late_callbacks_dropped = 0, request_history_overwritten = 0,
                      send_pairing_overwritten = 0, payload_without_send = 0, protected_overflow = 0,
                      scheduler_late = 0;
#ifdef NT_EXTENDED_CONSUMER_TRACE
        // Sent-request contexts kept qualified vs. downgraded because the lease
        // changed between the network-thread sample and the request append.
        std::uint64_t peer_contexts_valid = 0, peer_contexts_stale = 0;
#endif
    };
#ifdef NT_EXTENDED_CONSUMER_TRACE
    // stremio.same-peer-near.v1: one fixed same-peer snapshot per sent_request,
    // taken on the network thread in the plugin callback that follows the
    // send-buffer append. The selected block is then already popped from the
    // unsent (request) queue and pushed onto the sent (download) queue. Identity
    // is the active decoder recovery lease (scheduler_lease) as-is; without one
    // a send has no context (state none). Observations use -1 for unknown and
    // are never fabricated as false/zero. A stale context keeps its identity
    // but no observation: the lease changed before the request was appended.
    struct PeerContext
    {
        enum class State : std::uint8_t { none, valid, stale };
        State state = State::none;
        bool queue_scanned = false;
        std::uint64_t read_id = 0, lease = 0, trace_epoch = 0, generation = 0;
        int near_piece = -1;
        // Tri-state: -1 unknown, 0 false, 1 true.
        std::int8_t peer_has_near = -1, peer_choking_us = -1, near_allowed_fast = -1, request_allowed_fast = -1,
                    interesting = -1, time_critical_can_request = -1, near_locked = -1;
        std::int32_t time_critical_rejection_mask = -1, sent_queue = -1, unsent_queue = -1,
                     private_desired_queue = -1, public_desired_queue = -1, max_out_request_queue = -1;
        std::int64_t queue_milliseconds = -1;
        std::int32_t near_blocks = -1, near_finished = -1, near_writing = -1, near_requested = -1, near_free = -1;
        // Queue scan only: first_near_unsent_position is also -1 when none is sendable.
        std::int32_t near_unsent = -1, first_near_unsent_position = -1, near_unsent_expired = -1,
                     near_unsent_downloaded = -1, near_sent_active = -1, near_sent_expired = -1,
                     near_sent_downloaded = -1;
        void clear_observations() noexcept
        {
            PeerContext cleared;
            cleared.state = state;
            cleared.read_id = read_id;
            cleared.lease = lease;
            cleared.trace_epoch = trace_epoch;
            cleared.generation = generation;
            cleared.near_piece = near_piece;
            *this = cleared;
        }
    };
#endif
    explicit ReadTrace(Clock::time_point origin = Clock::now()) : origin_(origin) {}
    std::int64_t now(Clock::time_point at = Clock::now()) const
    { return std::chrono::duration_cast<std::chrono::microseconds>(at - origin_).count(); }
    std::uint64_t stamp() const { return epoch_.load(std::memory_order_relaxed); }
    std::uint64_t next_peer() { return next_peer_.fetch_add(1, std::memory_order_relaxed); }
    // The adapter orders this diagnostic lease alongside its existing recovery
    // enable/revoke. It never calls libtorrent while holding the trace mutex.
    void scheduler_lease(std::uint64_t id, int piece, bool enabled)
    {
        std::lock_guard<std::mutex> lock(mutex_);
        ++scheduler_serial_;
        scheduler_key_ = {};
        scheduler_piece_ = -1;
        auto* entry = enabled ? find(id) : nullptr;
        if (!entry || !entry->ranged || !entry->protect || entry->data.invalidated ||
            entry->data.trace_epoch != stamp() || piece < entry->data.first_piece || piece > entry->data.last_piece) return;
        scheduler_key_ = {id, stamp(), scheduler_serial_};
        scheduler_generation_ = entry->data.generation;
        scheduler_piece_ = piece;
    }
    libtorrent::consumer_recovery_observation_key scheduler_begin(std::uint64_t generation, int piece)
    {
        std::lock_guard<std::mutex> lock(mutex_);
        if (generation != scheduler_generation_ || piece != scheduler_piece_ || scheduler_key_.epoch != stamp()) return {};
        return scheduler_key_;
    }
    void scheduler_record(libtorrent::consumer_recovery_observation const& value, std::uint64_t generation,
                          Clock::time_point at = Clock::now())
    {
        std::lock_guard<std::mutex> lock(mutex_);
        auto* entry = find(value.key.read_id);
        if (!entry || !entry->ranged || !entry->protect || entry->data.invalidated ||
            value.key.read_id != scheduler_key_.read_id || value.key.epoch != stamp() ||
            value.key.lease != scheduler_key_.lease || generation != scheduler_generation_ ||
            value.piece != scheduler_piece_)
        { increment(counters_.scheduler_late); return; }
        auto& summary = entry->data;
        summary.scheduler[summary.scheduler_next] = {value, generation, now(at)};
        summary.scheduler_next = (summary.scheduler_next + 1) % summary.scheduler.size();
        if (summary.scheduler_size < summary.scheduler.size()) ++summary.scheduler_size;
        else increment(summary.scheduler_overwritten);
    }
#ifdef NT_EXTENDED_CONSUMER_TRACE
    // Identity of the current scheduler lease for a peer of this torrent
    // generation, or state none. Observations are sampled by the caller after
    // the mutex is released and requalified by record_sent_request.
    PeerContext peer_context_begin(std::uint64_t generation)
    {
        PeerContext context;
        std::lock_guard<std::mutex> lock(mutex_);
        if (!peer_lease_active(generation)) return context;
        context.state = PeerContext::State::valid;
        context.read_id = scheduler_key_.read_id;
        context.lease = scheduler_key_.lease;
        context.trace_epoch = scheduler_key_.epoch;
        context.generation = generation;
        context.near_piece = scheduler_piece_;
        return context;
    }
    // The actual sent request is always recorded (same ordinal/association
    // path as record()); only its ancillary context is downgraded to stale when
    // the lease, epoch, generation or read changed after peer_context_begin.
    void record_sent_request(std::uint64_t generation, int piece, int block, int bytes, std::uint64_t peer,
                             PeerContext context, Clock::time_point at = Clock::now())
    {
        std::lock_guard<std::mutex> lock(mutex_);
        if (context.state != PeerContext::State::none)
        {
            bool const current = context.state == PeerContext::State::valid && context.generation == generation &&
                peer_lease_active(generation) && scheduler_key_.read_id == context.read_id &&
                scheduler_key_.lease == context.lease && scheduler_key_.epoch == context.trace_epoch &&
                scheduler_piece_ == context.near_piece;
            if (current) increment(counters_.peer_contexts_valid);
            else
            {
                context.state = PeerContext::State::stale;
                context.clear_observations();
                increment(counters_.peer_contexts_stale);
            }
        }
        record_locked(Stage::request_send_buffered, generation, piece, block, bytes, peer, 0, at);
        request_context_[(request_history_next_ + request_history_capacity - 1) % request_history_capacity] = context;
    }
    // Live picker counts for the near piece; an inconsistent sample stays unknown.
    static void observe_near_piece(PeerContext& context, int blocks, int finished, int writing, int requested,
                                   bool locked) noexcept
    {
        if (context.state != PeerContext::State::valid || blocks <= 0 || finished < 0 || writing < 0 ||
            requested < 0 || finished + writing + requested > blocks) return;
        context.near_blocks = blocks;
        context.near_finished = finished;
        context.near_writing = writing;
        context.near_requested = requested;
        context.near_free = blocks - finished - writing - requested;
        context.near_locked = locked;
    }
    // Read-only scan of the peer's queues for the lease's near piece, only for
    // a different-piece send with a live picker (otherwise unknown, not zero).
    // Mirrors send_block_requests_impl's skips: timed_out/not_wanted entries are
    // expired and picker-downloaded blocks (duplicate-arrival race) are never
    // counted as sendable. Positions are raw unsent-queue indexes (0 = next to
    // send): queue order evidence only, never admission order or admission time.
    template <typename Queue, typename Downloaded>
    static void observe_near_queues(PeerContext& context, int request_piece, Queue const& sent, Queue const& unsent,
                                    bool picker_live, Downloaded const& downloaded)
    {
        if (context.state != PeerContext::State::valid || !picker_live || context.near_piece < 0 ||
            request_piece == context.near_piece) return;
        auto const scan = [&](Queue const& queue, std::int32_t& sendable, std::int32_t& expired,
                              std::int32_t& done, std::int32_t* first) {
            sendable = expired = done = 0;
            std::int32_t position = 0;
            for (auto const& entry : queue)
            {
                if (static_cast<int>(entry.block.piece_index) == context.near_piece)
                {
                    if (entry.timed_out || entry.not_wanted) ++expired;
                    else if (downloaded(entry)) ++done;
                    else
                    {
                        if (first && *first < 0) *first = position;
                        ++sendable;
                    }
                }
                ++position;
            }
        };
        context.first_near_unsent_position = -1;
        scan(unsent, context.near_unsent, context.near_unsent_expired, context.near_unsent_downloaded,
             &context.first_near_unsent_position);
        scan(sent, context.near_sent_active, context.near_sent_expired, context.near_sent_downloaded, nullptr);
        context.queue_scanned = true;
    }
#endif
    void begin(std::uint64_t id, int file, std::int64_t offset, Clock::time_point at = Clock::now())
    {
        if (id == 0) return; // legacy ABI has no stable, explicit logical identity
        std::lock_guard<std::mutex> lock(mutex_);
        if (find(id)) return; // retries or a tombstoned old ID cannot restart its clock
        for (auto& entry : reads_) if (!entry.used)
        {
            entry = Entry{};
            entry.used = true;
            entry.data.id = id;
            entry.data.file = file;
            entry.data.offset = offset;
            entry.data.started = now(at);
            entry.data.trace_epoch = stamp();
            entry.data.history_overwritten_at_begin = counters_.history_overwritten;
            return;
        }
        increment(counters_.reads_dropped);
    }
    void poll(std::uint64_t id)
    {
        std::lock_guard<std::mutex> lock(mutex_);
        if (auto* entry = find(id)) increment(entry->data.polls);
    }
    void gate_wait(std::uint64_t id, Clock::time_point started, bool acquired,
                   Clock::time_point ended = Clock::now())
    {
        std::lock_guard<std::mutex> lock(mutex_);
        if (auto* entry = find(id))
        {
            auto& value = entry->data;
            auto elapsed = std::chrono::duration_cast<std::chrono::microseconds>(ended - started).count();
            if (elapsed < 0) elapsed = 0;
            if (value.total_gate_wait <= (std::numeric_limits<std::int64_t>::max)() - elapsed)
                value.total_gate_wait += elapsed;
            if (elapsed > value.maximum_gate_wait) value.maximum_gate_wait = elapsed;
            if (acquired) increment(value.gate_acquisitions); else increment(value.gate_abandoned_slices);
        }
    }
    // Import pre-consumer history once per generation/range, before recording
    // new events. Generation changes cannot attribute old storage callbacks to
    // a newly attached handle, even when the logical read survives rotation.
    void range(std::uint64_t id, std::uint64_t generation, int first, int last, bool import_history = true,
               Clock::time_point at = Clock::now())
    {
        std::lock_guard<std::mutex> lock(mutex_);
        auto* entry = find(id);
        if (!entry || entry->data.invalidated || entry->data.trace_epoch != stamp()) return;
        auto& value = entry->data;
        if (entry->ranged && value.generation == generation && value.first_piece == first && value.last_piece == last &&
            entry->protect == import_history)
            return;
        release_protection(*entry);
        if (scheduler_key_.read_id == id) { scheduler_key_ = {}; ++scheduler_serial_; }
        if (entry->ranged && value.generation != generation) increment(value.generation_changes);
        if (entry->ranged && (value.first_piece != first || value.last_piece != last)) increment(value.range_changes);
        value.generation = generation;
        value.first_piece = first;
        value.last_piece = last;
        entry->ranged = true;
        entry->protect = import_history; // cached/ready reads do not reserve association slots
        auto const cutoff = now(at) - history_microseconds;
        if (entry->protect) seed_protection(*entry, cutoff);
        // Merge the independently bounded request and disk histories by their
        // observation sequence, so a busy disk cannot evict every old send.
        std::size_t disk = 0, request = 0;
        while (import_history && (disk < history_size_ || request < request_history_size_))
        {
            auto const* a = disk < history_size_ ? &history_[(history_next_ + history_capacity - history_size_ + disk) % history_capacity] : nullptr;
            auto const* b = request < request_history_size_ ? &request_history_[(request_history_next_ + request_history_capacity - request_history_size_ + request) % request_history_capacity] : nullptr;
            bool const use_request = b && (!a || b->sequence < a->sequence);
            auto const& event = use_request ? *b : *a;
            if (use_request) ++request; else ++disk;
            if (event.sequence <= entry->last_sequence || event.at < cutoff || !matches(*entry, event)) continue;
            add(value, event);
            if (value.history_earliest < 0) value.history_earliest = event.at;
        }
        entry->last_sequence = sequence_;
    }
    void record(Stage stage, std::uint64_t generation, int piece, int block = -1, int bytes = 0,
                std::uint64_t peer = 0, std::uint64_t ticket = 0, Clock::time_point at = Clock::now())
    {
        std::lock_guard<std::mutex> lock(mutex_);
        record_locked(stage, generation, piece, block, bytes, peer, ticket, at);
    }
    void read_stage(std::uint64_t id, Stage stage, int bytes = 0, Clock::time_point at = Clock::now())
    {
        std::lock_guard<std::mutex> lock(mutex_);
        if (auto* entry = find(id))
            if (!entry->data.invalidated)
                add(entry->data, Event{stage, now(at), ++sequence_, entry->data.trace_epoch,
                    entry->data.generation, 0, -1, -1, bytes});
    }
    void invalidate(int file = -1, Clock::time_point at = Clock::now())
    {
        std::lock_guard<std::mutex> lock(mutex_);
        // A diagnostic epoch is global. Conservatively end collection even for
        // another file; never associate an already queued disk callback with a
        // post-seek read. Existing IDs remain tombstoned until real end().
        epoch_.fetch_add(1, std::memory_order_relaxed);
        scheduler_key_ = {}; ++scheduler_serial_;
        for (auto& entry : reads_) if (entry.used && !entry.data.invalidated)
        {
            add(entry.data, Event{Stage::invalidated, now(at), ++sequence_, entry.data.trace_epoch,
                entry.data.generation, 0, -1, file, 0});
            entry.data.invalidated = true;
            release_protection(entry);
        }
    }
    void finish(std::uint64_t id, int result, Clock::time_point at = Clock::now(), bool ended_by_caller = false)
    {
        std::lock_guard<std::mutex> lock(mutex_);
        auto* entry = find(id);
        if (!entry) return;
        if (scheduler_key_.read_id == id) { scheduler_key_ = {}; ++scheduler_serial_; }
        finish_locked(*entry, result, now(at), ended_by_caller);
    }
    void finish_all(Clock::time_point at = Clock::now())
    {
        std::lock_guard<std::mutex> lock(mutex_);
        scheduler_key_ = {}; ++scheduler_serial_;
        for (auto& entry : reads_) if (entry.used) finish_locked(entry, -4, now(at), true);
    }
    bool pop(Summary& summary)
    {
        std::lock_guard<std::mutex> lock(mutex_);
        if (!summary_size_) return false;
        summary = summaries_[summary_next_];
        summary_next_ = (summary_next_ + 1) % summary_capacity;
        --summary_size_;
        return true;
    }
    Counters counters() const { std::lock_guard<std::mutex> lock(mutex_); return counters_; }
    // Non-destructive bounded cursor over the request history. Ordinals count
    // every request-history record ever appended (retained + overwritten), so
    // they stay dense although global sequences interleave other events: a
    // sequence jump is never loss, only cursor < oldest retained ordinal is.
    // Protected imports and summaries keep reading the same unmodified ring.
    struct RequestRead
    {
        std::uint64_t cursor_before = 0, cursor_after_skip = 0, cursor_after = 0, lost = 0,
                      total = 0, overwritten = 0;
        std::size_t count = 0;
    };
    RequestRead read_requests(std::uint64_t cursor, Event* out, std::size_t capacity) const
    {
        return read_request_slots(cursor, capacity, [&](std::size_t n, std::size_t slot) {
            out[n] = request_history_[slot];
        });
    }
#ifdef NT_EXTENDED_CONSUMER_TRACE
    // Same cursor plus each record's paired context: state none for every
    // non-send stage and every send without a lease; a reused slot never keeps
    // the context of the record it overwrote.
    RequestRead read_requests(std::uint64_t cursor, Event* out, PeerContext* contexts, std::size_t capacity) const
    {
        return read_request_slots(cursor, capacity, [&](std::size_t n, std::size_t slot) {
            out[n] = request_history_[slot];
            contexts[n] = request_context_[slot];
        });
    }
#endif
  private:
    template <typename Copy>
    RequestRead read_request_slots(std::uint64_t cursor, std::size_t capacity, Copy const& copy) const
    {
        RequestRead result;
        result.cursor_before = cursor;
        std::lock_guard<std::mutex> lock(mutex_);
        auto const size = static_cast<std::uint64_t>(request_history_size_);
        auto const maximum = (std::numeric_limits<std::uint64_t>::max)();
        result.overwritten = counters_.request_history_overwritten;
        // The overwrite counter saturates; keep ordinal arithmetic in range.
        result.total = result.overwritten > maximum - size ? maximum : result.overwritten + size;
        auto const oldest = result.total - size;
        if (cursor > result.total) cursor = result.total; // foreign cursor: no records are invented
        if (cursor < oldest) { result.lost = oldest - cursor; cursor = oldest; }
        result.cursor_after_skip = cursor;
        result.count = static_cast<std::size_t>((std::min)(result.total - cursor, std::uint64_t(capacity)));
        // Ordinal o sits (total - o) slots behind the next write; that distance never exceeds size.
        for (std::size_t n = 0; n < result.count; ++n)
            copy(n, (request_history_next_ + request_history_capacity -
                static_cast<std::size_t>(result.total - cursor - n)) % request_history_capacity);
        result.cursor_after = cursor + result.count;
        return result;
    }
#ifdef NT_EXTENDED_CONSUMER_TRACE
    // Caller holds mutex_. The lease only exists for a live, ranged, protected,
    // current-epoch read; it is cleared by revoke, range change, finish and seek.
    bool peer_lease_active(std::uint64_t generation)
    {
        if (!scheduler_key_.read_id || scheduler_key_.epoch != stamp() || scheduler_generation_ != generation ||
            scheduler_piece_ < 0) return false;
        auto const* entry = find(scheduler_key_.read_id);
        return entry && entry->ranged && entry->protect && !entry->data.invalidated &&
            entry->data.trace_epoch == stamp() && entry->data.generation == generation;
    }
#endif
    // Caller holds mutex_.
    void record_locked(Stage stage, std::uint64_t generation, int piece, int block, int bytes,
                       std::uint64_t peer, std::uint64_t ticket, Clock::time_point at)
    {
        if (ticket != 0 && ticket != stamp()) { increment(counters_.late_callbacks_dropped); return; }
        Event event{stage, now(at), ++sequence_, stamp(), generation, peer, piece, block, bytes};
        if (peer != 0 && (stage == Stage::request_send_buffered || stage == Stage::request_cancel_buffered || stage == Stage::payload_received))
        {
            auto& sent = sends_[send_hash(event) % send_capacity];
            bool const same = same_key(sent, event);
            if (stage == Stage::request_send_buffered)
            {
                if (sent.used && !same) increment(counters_.send_pairing_overwritten);
                if (!same) sent = Send{};
                observe_send(sent, event);
            }
            else if (same)
            {
                observe_send(sent, event);
                if (stage == Stage::payload_received) sent.used = false;
            }
            auto const owners = protection_owners(event);
            if (owners)
            {
                auto* protected_send = protected_slot(event, stage == Stage::request_send_buffered, owners);
                if (protected_send)
                {
                    protected_send->owners |= owners;
                    for (auto const& entry : reads_)
                        if ((owners & owner_bit(entry)) != 0 && (entry.data.protected_overflow != 0 ||
                            entry.data.request_history_overwritten_at_protection != 0 ||
                            entry.data.send_overwritten_at_protection != 0))
                            protected_send->incomplete = true;
                    observe_send(*protected_send, event);
                    event.association_protected = true;
                }
                else event.send_history_incomplete = true;
            }
            if (stage == Stage::payload_received && !event.last_send_sequence) increment(counters_.payload_without_send);
        }
        bool const request_event = stage == Stage::request_send_buffered || stage == Stage::request_cancel_buffered ||
                                   stage == Stage::deadline_admitted || stage == Stage::request_queue_observed;
        if (request_event)
        {
            request_history_[request_history_next_] = event;
#ifdef NT_EXTENDED_CONSUMER_TRACE
            request_context_[request_history_next_] = PeerContext{};
#endif
            request_history_next_ = (request_history_next_ + 1) % request_history_capacity;
            if (request_history_size_ < request_history_capacity) ++request_history_size_;
            else increment(counters_.request_history_overwritten);
        }
        else
        {
            history_[history_next_] = event;
            history_next_ = (history_next_ + 1) % history_capacity;
            if (history_size_ < history_capacity) ++history_size_;
            else increment(counters_.history_overwritten);
        }
        for (auto& entry : reads_) if (matches(entry, event))
        {
            add(entry.data, event);
            entry.last_sequence = event.sequence;
        }
    }
    struct Entry { bool used = false, ranged = false, protect = false; std::uint64_t last_sequence = 0; Summary data; };
    struct Send
    {
        bool used = false, canceled = false, imported = false, incomplete = false;
        std::uint8_t owners = 0;
        Event event;
        std::uint64_t first_sequence = 0, sends = 0, cancels = 0, payloads = 0, import_serial = 0;
        std::int64_t first_at = 0;
    };
    static std::uint64_t send_hash(Event const& event)
    { return event.peer * 1099511628211ULL + std::uint64_t(event.piece) * 131 + std::uint64_t(event.block); }
    static bool same_key(Send const& sent, Event const& event)
    {
        return sent.used && sent.event.peer == event.peer && sent.event.piece == event.piece &&
            sent.event.block == event.block && sent.event.generation == event.generation &&
            sent.event.trace_epoch == event.trace_epoch;
    }
    // First/latest are retained observations, not a protocol request identity.
    // Keep protected entries after payload/cancel: a late duplicate remains ambiguous.
    static void observe_send(Send& sent, Event& event)
    {
        if (event.stage == Stage::request_send_buffered)
        {
            if (!sent.used)
            {
                sent.used = true;
                sent.first_at = event.at;
                sent.first_sequence = event.sequence;
            }
            if (event.sequence > sent.event.sequence || sent.sends == 0)
            {
                sent.event = event;
                increment(sent.sends);
                sent.canceled = false;
            }
        }
        else if (!sent.used) return;
        else if (event.stage == Stage::request_cancel_buffered) increment(sent.cancels);
        else if (event.stage == Stage::payload_received) increment(sent.payloads);
        event.first_send_sequence = sent.first_sequence;
        event.first_send_age = event.at - sent.first_at;
        event.last_send_sequence = sent.event.sequence;
        event.last_send_age = event.at - sent.event.at;
        event.send_observations = sent.sends;
        event.cancel_observations = sent.cancels;
        event.payload_observations = sent.payloads;
        event.last_send_canceled = sent.canceled;
        event.association_imported = sent.imported;
        event.send_history_incomplete = sent.incomplete;
        if (event.stage == Stage::request_cancel_buffered) sent.canceled = true;
    }
    std::uint8_t owner_bit(Entry const& entry) const
    { return static_cast<std::uint8_t>(1u << static_cast<unsigned>(&entry - reads_.data())); }
    std::uint8_t protection_owners(Event const& event) const
    {
        std::uint8_t owners = 0;
        for (auto const& entry : reads_)
            if (entry.protect && matches(entry, event)) owners |= owner_bit(entry);
        return owners;
    }
    Send* protected_slot(Event const& event, bool create, std::uint8_t owners)
    {
        auto const bucket = (send_hash(event) % protected_buckets) * protected_ways;
        Send* free = nullptr;
        for (std::size_t n = 0; n < protected_ways; ++n)
        {
            auto& candidate = protected_sends_[bucket + n];
            if (same_key(candidate, event)) return &candidate;
            if (!candidate.used && !free) free = &candidate;
        }
        if (!create) return nullptr;
        if (free) { *free = Send{}; free->owners = owners; return free; }
        increment(counters_.protected_overflow);
        for (auto& entry : reads_) if ((owners & owner_bit(entry)) != 0) increment(entry.data.protected_overflow);
        return nullptr; // capacity/bucket pressure never displaces an outstanding protected observation
    }
    void release_protection(Entry& entry)
    {
        if (!entry.protect) return;
        auto const owner = owner_bit(entry);
        for (auto& sent : protected_sends_) if (sent.used && (sent.owners & owner) != 0)
        {
            sent.owners &= static_cast<std::uint8_t>(~owner);
            if (!sent.owners) sent = Send{};
        }
        entry.protect = false;
    }
    void seed_protection(Entry& entry, std::int64_t cutoff)
    {
        auto& value = entry.data;
        value.protected_import_attempted = true;
        value.request_history_overwritten_at_protection = counters_.request_history_overwritten;
        value.send_overwritten_at_protection = counters_.send_pairing_overwritten;
        auto const owner = owner_bit(entry);
        auto const serial = ++import_serial_;
        // Another active read can preserve a send that both global histories lost.
        for (auto& sent : protected_sends_) if (sent.used && matches(entry, sent.event))
        {
            sent.owners |= owner;
            increment(value.protected_shared_imports);
        }
        for (auto const& sent : sends_) if (sent.used && matches(entry, sent.event))
        {
            auto* target = protected_slot(sent.event, true, owner);
            if (target && !target->used)
            {
                *target = sent;
                target->owners = owner;
                target->imported = target->incomplete = true;
                increment(value.protected_imports);
            }
        }
        // Reconstruct only surviving history keys absent from the live tables.
        // Seeded state is explicitly incomplete: older sends/payloads may be gone.
        // Global/shared keys are skipped, preventing a send from being counted twice.
        for (std::size_t n = 0; n < request_history_size_; ++n)
        {
            auto event = request_history_[(request_history_next_ + request_history_capacity - request_history_size_ + n) % request_history_capacity];
            if (!event.peer || event.at < cutoff || !matches(entry, event) ||
                (event.stage != Stage::request_send_buffered && event.stage != Stage::request_cancel_buffered)) continue;
            auto* target = protected_slot(event, event.stage == Stage::request_send_buffered, owner);
            if (!target || (target->used && target->import_serial != serial)) continue;
            if (!target->used)
            {
                target->import_serial = serial;
                target->imported = target->incomplete = true;
                increment(value.protected_imports);
                increment(value.protected_history_imports);
            }
            observe_send(*target, event);
        }
    }
    void finish_locked(Entry& entry, int result, std::int64_t ended, bool ended_by_caller)
    {
        auto& value = entry.data;
        release_protection(entry);
        value.ended = ended;
        value.result = result;
        value.ended_by_caller = ended_by_caller;
        add(value, Event{Stage::read_return, value.ended, ++sequence_, value.trace_epoch,
            value.generation, 0, -1, -1, result > 0 ? result : 0});
        if (value.ended - value.started >= slow_microseconds)
        {
            if (summary_size_ < summary_capacity)
            {
                summaries_[(summary_next_ + summary_size_) % summary_capacity] = value;
                ++summary_size_;
            }
            else increment(counters_.summaries_dropped);
        }
        entry.used = false;
    }
    static void increment(std::uint64_t& value) { if (value != (std::numeric_limits<std::uint64_t>::max)()) ++value; }
    Entry* find(std::uint64_t id)
    { for (auto& entry : reads_) if (entry.used && entry.data.id == id) return &entry; return nullptr; }
    static bool matches(Entry const& entry, Event const& event)
    {
        return entry.used && entry.ranged && !entry.data.invalidated &&
            entry.data.trace_epoch == event.trace_epoch && entry.data.generation == event.generation &&
            event.piece >= entry.data.first_piece && event.piece <= entry.data.last_piece;
    }
    static void add(Summary& value, Event const& event)
    {
        if (event.stage == Stage::payload_received && event.last_send_age >= 0)
        {
            increment(value.payload_send_matches);
            if (event.send_observations != 1 || event.last_send_canceled || event.cancel_observations != 0 ||
                event.payload_observations > 1) increment(value.ambiguous_send_matches);
            if (event.association_protected) increment(value.protected_payload_matches);
            if (value.minimum_last_send_age < 0 || event.last_send_age < value.minimum_last_send_age)
                value.minimum_last_send_age = event.last_send_age;
            if (event.last_send_age > value.maximum_last_send_age) value.maximum_last_send_age = event.last_send_age;
        }
        auto& stage = value.stages[static_cast<unsigned>(event.stage)];
        if (stage.count == 0) stage.first = stage.last = event.at;
        if (event.at < stage.first) stage.first = event.at;
        if (event.at > stage.last) stage.last = event.at;
        increment(stage.count);
        if (event.bytes > 0 && stage.bytes <= (std::numeric_limits<std::int64_t>::max)() - event.bytes)
            stage.bytes += event.bytes;
        value.tail[value.tail_next] = event;
        value.tail_next = (value.tail_next + 1) % tail_capacity;
        if (value.tail_size < tail_capacity) ++value.tail_size;
        else increment(value.tail_overwritten);
    }
    Clock::time_point origin_;
    mutable std::mutex mutex_;
    std::atomic<std::uint64_t> epoch_{1}, next_peer_{1};
    std::uint64_t sequence_ = 0;
    libtorrent::consumer_recovery_observation_key scheduler_key_{};
    std::uint64_t scheduler_serial_ = 0, scheduler_generation_ = 0;
    int scheduler_piece_ = -1;
    std::array<Entry, max_reads> reads_{};
    std::array<Event, history_capacity> history_{};
    std::size_t history_size_ = 0, history_next_ = 0;
    std::array<Event, request_history_capacity> request_history_{};
    std::size_t request_history_size_ = 0, request_history_next_ = 0;
#ifdef NT_EXTENDED_CONSUMER_TRACE
    // Paired 1:1 with request_history_ slots and overwritten with them.
    std::array<PeerContext, request_history_capacity> request_context_{};
#endif
    std::array<Send, send_capacity> sends_{};
    std::array<Send, protected_capacity> protected_sends_{};
    std::uint64_t import_serial_ = 0;
    std::array<Summary, summary_capacity> summaries_{};
    std::size_t summary_size_ = 0, summary_next_ = 0;
    Counters counters_;
};
} // namespace nt
