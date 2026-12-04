#include "ReadTrace.hpp"
#include <algorithm>
#include <iostream>
#include <memory>
#include <stdexcept>
#include <thread>
#include <vector>

namespace
{
using Trace = nt::ReadTrace;
using Stage = Trace::Stage;
auto const origin = Trace::Clock::time_point{};
auto at(std::int64_t us) { return origin + std::chrono::microseconds(us); }
void require(bool value, char const* message) { if (!value) throw std::runtime_error(message); }
auto make_trace() { return std::make_unique<Trace>(origin); }
auto const index = [](Stage stage) { return static_cast<unsigned>(stage); };

void retained_retry_and_short_read()
{
    auto trace = make_trace();
    trace->begin(1, 2, 4096, at(100));
    trace->range(1, 1, 3, 3, true, at(100));
    trace->poll(1);
    trace->gate_wait(1, at(100), false, at(500100));
    trace->read_stage(1, Stage::piece_wait, 0, at(200));
    trace->begin(1, 2, 4096, at(500100)); // same explicit ID, second polling slice
    trace->poll(1);
    trace->gate_wait(1, at(500100), true, at(500200));
    trace->finish(1, 65536, at(1000100));
    Trace::Summary result;
    require(trace->pop(result), "slow logical read was lost");
    require(result.started == 100 && result.ended == 1000100 && result.polls == 2,
            "poll retry restarted the logical clock");
    require(result.total_gate_wait == 500100 && result.maximum_gate_wait == 500000 &&
            result.gate_acquisitions == 1 && result.gate_abandoned_slices == 1,
            "serialized gate wait was confused with the logical piece wait");
    require(result.stages[index(Stage::read_return)].count == 1 && result.result == 65536,
            "bounded polling produced terminal summaries");
    trace->finish(1, -4, at(1200000), true);
    require(!trace->pop(result), "managed EndRead duplicated an already completed summary");
    trace->begin(2, 2, 0, at(2000000));
    trace->finish(2, 16, at(2249999));
    require(!trace->pop(result), "subthreshold cached read was logged");
    trace->begin(3, 2, 0, at(3000000));
    trace->finish(3, 16, at(3250000));
    require(trace->pop(result), "exact 250ms threshold was excluded");
    trace->begin(0, 2, 0, at(4000000));
    trace->finish(0, 16, at(5000000));
    require(!trace->pop(result), "legacy implicit read invented a stable identity");
    trace->begin(4, 2, 0, at(6000000));
    trace->finish_all(at(6500000));
    require(trace->pop(result) && result.ended_by_caller && result.id == 4,
            "close discarded a logical wrapper still finishing after gate release");
    trace->finish(4, 16, at(6500100));
    require(!trace->pop(result), "post-close wrapper emitted a second summary");
}
void prehistory_and_actual_send_observation()
{
    auto trace = make_trace();
    trace->record(Stage::request_send_buffered, 1, 9, 7, 16384, 33, 0, at(100));
    // Disk noise uses an independent ring; it must not erase the old send.
    for (int n = 0; n < 2000; ++n)
        trace->record(Stage::disk_write_finished, 1, 99, n, 16384, 0, 0, at(200 + n));
    trace->begin(7, 0, 9 * 2097152LL, at(1000000));
    trace->range(7, 1, 9, 9, true, at(1000000));
    trace->record(Stage::payload_received, 1, 9, 7, 16384, 33, 0, at(1500100));
    trace->record(Stage::hash_callback, 1, 9, -1, 0, 0, 0, at(1500200));
    trace->record(Stage::verified, 1, 9, -1, 0, 0, 0, at(1500300));
    trace->finish(7, 65536, at(1500400));
    Trace::Summary result;
    require(trace->pop(result), "history fixture missing summary");
    require(result.stages[index(Stage::request_send_buffered)].first == 100,
            "pre-consumer send was replaced by consumer start or disk-ring truncation");
    require(result.payload_send_matches == 1 && result.maximum_last_send_age == 1500000 &&
            result.ambiguous_send_matches == 0, "same-peer block observation did not retain its true age");
    require(result.history_earliest == 100 && trace->counters().history_overwritten > 0,
            "history truncation was hidden");
    trace->record(Stage::request_send_buffered, 1, 10, 0, 16384, 33, 0, at(1600000));
    trace->record(Stage::request_send_buffered, 1, 10, 0, 16384, 33, 0, at(1700000));
    trace->record(Stage::request_cancel_buffered, 1, 10, 0, 16384, 33, 0, at(1800000));
    trace->begin(8, 0, 0, at(1900000));
    trace->range(8, 1, 10, 10, true, at(1900000));
    trace->record(Stage::payload_received, 1, 10, 0, 16384, 33, 0, at(2200000));
    trace->finish(8, 1, at(2200100));
    require(trace->pop(result) && result.ambiguous_send_matches == 1 && result.maximum_last_send_age == 500000,
            "reissued/cancelled request was presented as an unambiguous wire match");
}
void tail_and_aggregate_bounds()
{
    auto trace = make_trace();
    trace->begin(1, 0, 0, at(0));
    trace->range(1, 1, 0, 0, true, at(0));
    for (int n = 0; n < 1000; ++n)
        trace->record(Stage::payload_received, 1, 0, n, 16384, 1, 0, at(n + 1));
    trace->record(Stage::hash_callback, 1, 0, -1, 0, 0, 0, at(500000));
    trace->record(Stage::verified, 1, 0, -1, 0, 0, 0, at(500100));
    trace->finish(1, 65536, at(500200));
    Trace::Summary result;
    require(trace->pop(result) && result.tail_size == Trace::tail_capacity && result.tail_overwritten > 0,
            "trace tail is not bounded or hides truncation");
    require(result.stages[index(Stage::payload_received)].count == 1000 &&
            result.stages[index(Stage::payload_received)].bytes == 16384000 &&
            result.stages[index(Stage::verified)].count == 1 && result.stages[index(Stage::read_return)].count == 1,
            "tail truncation lost final hash/verified/return stage aggregates");
    auto const& last = result.tail[(result.tail_next + Trace::tail_capacity - 1) % Trace::tail_capacity];
    require(last.stage == Stage::read_return, "tail did not retain its terminal event");
}
void invalidation_and_late_callbacks()
{
    auto trace = make_trace();
    trace->begin(17, 0, 0, at(0));
    trace->range(17, 1, 0, 0, true, at(0));
    auto const old_ticket = trace->stamp();
    trace->record(Stage::disk_write_queued, 1, 0, 0, 16, 0, old_ticket, at(100));
    trace->invalidate(0, at(200));
    trace->begin(17, 0, 0, at(300));
    trace->range(17, 1, 0, 0, true, at(300));
    trace->read_stage(17, Stage::piece_wait, 0, at(400));
    trace->begin(18, 0, 0, at(500));
    trace->range(18, 1, 0, 0, true, at(500));
    trace->record(Stage::disk_write_callback, 1, 0, 0, 16, 0, old_ticket, at(600));
    trace->record(Stage::payload_received, 1, 0, 1, 16, 2, 0, at(700));
    trace->finish(17, -4, at(500000), true);
    trace->finish(18, 16, at(500001));
    Trace::Summary old_read, fresh;
    require(trace->pop(old_read) && trace->pop(fresh), "invalidation lost terminal evidence");
    require(old_read.invalidated && old_read.ended_by_caller && old_read.started == 0 &&
            old_read.stages[index(Stage::piece_wait)].count == 0,
            "late explicit begin or poll escaped the diagnostic tombstone");
    require(fresh.trace_epoch != old_read.trace_epoch && !fresh.invalidated &&
            fresh.stages[index(Stage::disk_write_callback)].count == 0 &&
            fresh.stages[index(Stage::payload_received)].count == 1 && trace->counters().late_callbacks_dropped == 1,
            "late pre-seek disk callback contaminated a new logical read");
}
void rotation_and_history_expiry()
{
    auto trace = make_trace();
    trace->record(Stage::request_send_buffered, 1, 0, 0, 16, 1, 0, at(0));
    trace->begin(1, 0, 0, at(11000000));
    trace->range(1, 1, 0, 0, true, at(11000000));
    trace->record(Stage::payload_received, 1, 0, 0, 16, 1, 0, at(11000100));
    trace->range(1, 2, 0, 0, true, at(11000200));
    trace->record(Stage::disk_write_callback, 1, 0, 1, 16, 0, 0, at(11000300));
    trace->record(Stage::verified, 2, 0, -1, 0, 0, 0, at(12000000));
    trace->finish(1, 16, at(12000100));
    Trace::Summary result;
    require(trace->pop(result) && result.generation == 2 && result.generation_changes == 1,
            "cross-rotation aggregate was silently attributed to a single generation");
    require(result.stages[index(Stage::request_send_buffered)].count == 0 &&
            result.stages[index(Stage::disk_write_callback)].count == 0 &&
            result.stages[index(Stage::verified)].count == 1,
            "expired history or old-generation callback crossed the capture boundary");
    require(result.maximum_last_send_age == 11000100,
            "bounded outstanding-send cache invented a new start time after history expiry");
}
void capacity_and_concurrency()
{
    auto trace = make_trace();
    for (std::size_t n = 1; n <= Trace::max_reads + 1; ++n) trace->begin(n, 0, 0, at(0));
    require(trace->counters().reads_dropped == 1, "read capacity overflow was not explicit");
    for (std::size_t n = 1; n <= Trace::max_reads; ++n) trace->finish(n, 1, at(500000));
    trace->begin(100, 0, 0, at(0));
    trace->finish(100, 1, at(500000));
    require(trace->counters().summaries_dropped == 1, "summary queue grew beyond its fixed bound");
    Trace::Summary summary;
    while (trace->pop(summary)) {}
    trace->begin(200, 0, 0, at(0));
    trace->range(200, 2, 5, 5, true, at(0));
    std::vector<std::thread> workers;
    for (int worker = 0; worker < 4; ++worker)
        workers.emplace_back([&, worker] {
            for (int n = 0; n < 1000; ++n)
                trace->record(Stage::disk_write_callback, 2, 5, worker, 16, 0, 0, at(n));
        });
    for (auto& worker : workers) worker.join();
    trace->finish(200, 16, at(500000));
    require(trace->pop(summary) && summary.stages[index(Stage::disk_write_callback)].count == 4000,
            "concurrent disk/network observations lost aggregate events");
}
Trace::Event const& last_event(Trace::Summary const& summary, Stage stage)
{
    for (std::size_t n = 0; n < summary.tail_size; ++n)
    {
        auto const& event = summary.tail[(summary.tail_next + Trace::tail_capacity - 1 - n) % Trace::tail_capacity];
        if (event.stage == stage) return event;
    }
    throw std::runtime_error("expected event missing from bounded tail");
}
void unrelated_flood(Trace& trace, std::int64_t started, int count = 5000)
{
    // Every key collides with piece9/block7/peer33 in the ORIGINAL 1024-slot
    // direct-mapped cache. None belongs to the active protected piece9.
    for (int n = 1; n <= count; ++n)
        trace.record(Stage::request_send_buffered, 1, 9 + 1024 * n, 7, 16384, 33, 0, at(started + n));
}
void protected_live_collision_flood()
{
    auto trace = make_trace();
    trace->begin(1, 0, 0, at(0));
    trace->range(1, 1, 9, 9, true, at(0));
    trace->record(Stage::request_send_buffered, 1, 9, 7, 16384, 33, 0, at(100));
    unrelated_flood(*trace, 200);
    trace->record(Stage::payload_received, 1, 9, 7, 16384, 33, 0, at(500100));
    trace->finish(1, 65536, at(500200));
    Trace::Summary summary;
    require(trace->pop(summary), "protected live read lost summary");
    auto const& payload = last_event(summary, Stage::payload_received);
    require(payload.association_protected && !payload.association_imported && !payload.send_history_incomplete &&
            payload.first_send_age == 500000 && payload.last_send_age == 500000 && payload.send_observations == 1,
            "unrelated prefetch displaced active block's first/latest send");
    require(summary.protected_payload_matches == 1 && summary.protected_overflow == 0 &&
            trace->counters().send_pairing_overwritten >= 5000 && trace->counters().payload_without_send == 0,
            "protected/global coverage counters are misleading");
}
void protected_import_and_unknown_history()
{
    auto trace = make_trace();
    trace->record(Stage::request_send_buffered, 1, 9, 7, 16384, 33, 0, at(100));
    unrelated_flood(*trace, 200, 1); // evict global key but retain its request-history event
    trace->begin(1, 0, 0, at(1000));
    trace->range(1, 1, 9, 9, true, at(1000));
    unrelated_flood(*trace, 2000);
    trace->record(Stage::payload_received, 1, 9, 7, 16384, 33, 0, at(501000));
    trace->finish(1, 1, at(501001));
    Trace::Summary summary;
    require(trace->pop(summary), "history-import fixture lost summary");
    auto const& payload = last_event(summary, Stage::payload_received);
    require(summary.protected_imports == 1 && summary.protected_history_imports == 1 &&
            payload.association_protected && payload.association_imported && payload.send_history_incomplete &&
            payload.first_send_age == 500900 && payload.send_observations == 1,
            "surviving prior send was lost, double-counted, or called a complete history");

    trace = make_trace();
    trace->record(Stage::request_send_buffered, 1, 9, 7, 16384, 33, 0, at(100));
    unrelated_flood(*trace, 200); // both histories have lost the critical send before activation
    trace->begin(2, 0, 0, at(10000));
    trace->range(2, 1, 9, 9, true, at(10000));
    trace->record(Stage::payload_received, 1, 9, 7, 16384, 33, 0, at(510000));
    trace->finish(2, 1, at(510001));
    require(trace->pop(summary), "unknown-history fixture lost summary");
    auto const& unknown = last_event(summary, Stage::payload_received);
    require(!unknown.last_send_sequence && unknown.last_send_age == -1 && unknown.first_send_age == -1 &&
            !unknown.association_protected && summary.protected_imports == 0 &&
            summary.request_history_overwritten_at_protection > 0 && summary.send_overwritten_at_protection > 0,
            "activation fabricated an original send time after prehistory loss");
    trace->begin(3, 0, 0, at(600000));
    trace->range(3, 1, 9, 9, true, at(600000));
    trace->record(Stage::request_send_buffered, 1, 9, 7, 16384, 33, 0, at(600100));
    trace->record(Stage::payload_received, 1, 9, 7, 16384, 33, 0, at(900100));
    trace->finish(3, 1, at(900200));
    require(trace->pop(summary) && last_event(summary, Stage::payload_received).send_history_incomplete &&
            summary.protected_overflow == 0,
            "a later live send hid uncertain pre-activation history");
}
void protected_reissue_cancel_and_duplicate_payload()
{
    auto trace = make_trace();
    trace->begin(1, 0, 0, at(0));
    trace->range(1, 1, 9, 9, true, at(0));
    trace->record(Stage::request_send_buffered, 1, 9, 7, 16384, 33, 0, at(100));
    trace->record(Stage::request_cancel_buffered, 1, 9, 7, 16384, 33, 0, at(150));
    trace->record(Stage::request_send_buffered, 1, 9, 7, 16384, 33, 0, at(200));
    unrelated_flood(*trace, 1000);
    trace->record(Stage::payload_received, 1, 9, 7, 16384, 33, 0, at(500000));
    trace->record(Stage::payload_received, 1, 9, 7, 16384, 33, 0, at(500100));
    trace->finish(1, 1, at(500200));
    Trace::Summary summary;
    require(trace->pop(summary), "reissue fixture lost summary");
    auto const& payload = last_event(summary, Stage::payload_received);
    require(payload.first_send_age == 500000 && payload.last_send_age == 499900 &&
            payload.send_observations == 2 && payload.cancel_observations == 1 && payload.payload_observations == 2 &&
            !payload.last_send_canceled && summary.ambiguous_send_matches == 2 && summary.protected_payload_matches == 2,
            "cancel/reissue or late duplicate was labeled a unique request-response");

    // A surviving global key is also in request history: import it only once.
    trace = make_trace();
    trace->record(Stage::request_send_buffered, 1, 9, 7, 16384, 33, 0, at(100));
    trace->record(Stage::request_send_buffered, 1, 9, 7, 16384, 33, 0, at(200));
    trace->begin(2, 0, 0, at(1000));
    trace->range(2, 1, 9, 9, true, at(1000));
    trace->record(Stage::payload_received, 1, 9, 7, 16384, 33, 0, at(501000));
    trace->finish(2, 1, at(501100));
    require(trace->pop(summary) && last_event(summary, Stage::payload_received).send_observations == 2 &&
            summary.protected_imports == 1 && summary.protected_history_imports == 0,
            "global/history overlap inflated send count");
}
void protected_owners_and_range_lifecycle()
{
    auto trace = make_trace();
    trace->begin(1, 0, 0, at(0));
    trace->range(1, 1, 9, 9, true, at(0));
    trace->record(Stage::request_send_buffered, 1, 9, 7, 16384, 33, 0, at(100));
    trace->begin(2, 0, 0, at(200));
    trace->range(2, 1, 9, 9, true, at(200));
    trace->finish(1, -4, at(250000));
    unrelated_flood(*trace, 251000);
    trace->record(Stage::payload_received, 1, 9, 7, 16384, 33, 0, at(500000));
    trace->finish(2, 1, at(500100));
    Trace::Summary first, second;
    require(trace->pop(first) && trace->pop(second) && second.protected_shared_imports == 1 &&
            last_event(second, Stage::payload_received).association_protected,
            "finishing one reader released another reader's protected association");

    trace = make_trace();
    trace->begin(3, 0, 0, at(0));
    trace->range(3, 1, 9, 9, false, at(0));
    trace->record(Stage::request_send_buffered, 1, 9, 7, 16384, 33, 0, at(100));
    trace->range(3, 1, 9, 9, true, at(200)); // unchanged range can become blocked
    unrelated_flood(*trace, 300);
    trace->record(Stage::payload_received, 1, 9, 7, 16384, 33, 0, at(500000));
    trace->range(3, 2, 9, 9, true, at(500100)); // rotation must not inherit old key
    trace->record(Stage::payload_received, 2, 9, 7, 16384, 33, 0, at(500200));
    trace->finish(3, 1, at(500300));
    require(trace->pop(second) && second.protected_payload_matches == 1 && second.generation_changes == 1 &&
            last_event(second, Stage::payload_received).last_send_age == -1,
            "ready-to-blocked transition or generation isolation failed");

    trace = make_trace();
    trace->begin(4, 0, 0, at(0));
    trace->range(4, 1, 9, 9, true, at(0));
    trace->record(Stage::request_send_buffered, 1, 9, 7, 16384, 33, 0, at(100));
    trace->invalidate(0, at(200));
    trace->begin(5, 0, 0, at(300));
    trace->range(5, 1, 9, 9, true, at(300));
    trace->record(Stage::payload_received, 1, 9, 7, 16384, 33, 0, at(500000));
    trace->finish(4, -4, at(500100));
    trace->finish(5, 1, at(500200));
    require(trace->pop(first) && trace->pop(second) && first.invalidated &&
            last_event(second, Stage::payload_received).last_send_age == -1 && second.protected_imports == 0,
            "late pre-seek payload inherited a protected send in the new epoch");
}
void protected_capacity_and_sticky_loss()
{
    auto trace = make_trace();
    trace->begin(1, 0, 0, at(0));
    trace->range(1, 1, 0, 0, true, at(0));
    trace->begin(2, 0, 0, at(0));
    trace->range(2, 1, 256, 256, true, at(0));
    for (std::size_t n = 0; n < Trace::protected_ways; ++n)
        trace->record(Stage::request_send_buffered, 1, 256, 0, 16384, 1 + 256 * n, 0, at(100 + n));
    trace->record(Stage::request_send_buffered, 1, 0, 0, 16384, 1, 0, at(200)); // same full bucket
    trace->finish(2, -4, at(250000)); // releases only the other read's eight slots
    trace->record(Stage::request_send_buffered, 1, 0, 0, 16384, 1, 0, at(300000));
    trace->record(Stage::payload_received, 1, 0, 0, 16384, 1, 0, at(500000));
    trace->finish(1, 1, at(500001));
    Trace::Summary other, result;
    require(trace->pop(other) && trace->pop(result) && result.protected_overflow == 1 &&
            trace->counters().protected_overflow == 1, "protected bucket overflow silently evicted or grew");
    auto const& payload = last_event(result, Stage::payload_received);
    require(payload.association_protected && payload.send_history_incomplete && payload.first_send_age == 200000,
            "later slot acquisition hid an earlier lost observation");

    // Exact global capacity, then deliberate ninth-way collision; every retained
    // key remains until range/owner release, regardless of completed payloads.
    trace = make_trace();
    trace->begin(3, 0, 0, at(0));
    trace->range(3, 1, 0, static_cast<int>(Trace::protected_capacity), true, at(0));
    for (std::size_t n = 0; n <= Trace::protected_capacity; ++n)
        trace->record(Stage::request_send_buffered, 1, static_cast<int>(n), 0, 16384, 1, 0, at(n + 1));
    trace->record(Stage::payload_received, 1, 0, 0, 16384, 1, 0, at(500000));
    trace->finish(3, 1, at(500001));
    require(trace->pop(result) && result.protected_overflow == 1 &&
            last_event(result, Stage::payload_received).association_protected,
            "full protected capacity displaced the oldest retained key");
}
}
namespace
{
void scheduler_observation_bounds_and_lifecycle()
{
    auto trace = make_trace();
    using Observation = libtorrent::consumer_recovery_observation;
    trace->begin(901, 0, 0, at(0));
    trace->range(901, 7, 11, 11, true, at(0));
    require(trace->scheduler_begin(7, 11).read_id == 0, "range alone invented a consumer lease");
    trace->scheduler_lease(901, 11, true);
    auto key = trace->scheduler_begin(7, 11);
    require(key.read_id == 901 && key.epoch == trace->stamp(), "active lease did not preserve read identity");
    require(trace->scheduler_begin(8, 11).read_id == 0 && trace->scheduler_begin(7, 12).read_id == 0,
            "retired generation or other piece received a ticket");
    Observation value;
    value.key = key; value.piece = 11; value.requested = 1; value.free = 0;
    int const capacity = static_cast<int>(Trace::scheduler_capacity);
    for (int pass = 0; pass < capacity + 3; ++pass)
    {
        value.activation_age_microseconds = pass * 1000000;
        trace->scheduler_record(value, 7, at(100 + pass));
    }
    trace->scheduler_lease(901, 11, false);
    require(trace->scheduler_begin(7, 11).read_id == 0, "revoke retained a ticket");
    trace->scheduler_record(value, 7, at(200)); // callback captured before revoke
    trace->scheduler_lease(901, 11, true);
    auto renewed = trace->scheduler_begin(7, 11);
    require(renewed.lease != key.lease, "same piece reacquire inherited old diagnostic lease");
    trace->scheduler_record(value, 7, at(201));
    value.key = renewed;
    trace->range(901, 8, 11, 11, true, at(202));
    trace->scheduler_record(value, 7, at(203)); // generation transition
    trace->scheduler_lease(901, 11, true);
    value.key = trace->scheduler_begin(8, 11);
    trace->invalidate(0, at(204));
    trace->scheduler_record(value, 8, at(205));
    trace->finish(901, -4, at(300000));
    Trace::Summary result;
    require(trace->pop(result) && result.scheduler_size == capacity && result.scheduler_overwritten == 3,
            "scheduler history grew or hid overwritten passes");
    auto const& oldest = result.scheduler[(result.scheduler_next + capacity - result.scheduler_size) % capacity];
    require(oldest.value.activation_age_microseconds == 3000000 && oldest.generation == 7,
            "retained old-generation pass was relabeled as final generation");
    require(trace->counters().scheduler_late == 4, "late observations crossed revoke/renewal/rotation/epoch fences");
    trace->scheduler_record(value, 8, at(300001));
    require(trace->counters().scheduler_late == 5, "ended read accepted a late observer callback");

    trace->begin(902, 0, 0, at(400000));
    trace->range(902, 8, 11, 11, false, at(400000));
    trace->scheduler_lease(902, 11, true);
    require(!trace->scheduler_begin(8, 11).read_id, "cached read reserved scheduler observations");
    trace->range(902, 8, 11, 11, true, at(400001));
    trace->scheduler_lease(902, 11, true);
    value.key = trace->scheduler_begin(8, 11);
    trace->range(902, 8, 12, 12, true, at(400002));
    trace->scheduler_record(value, 8, at(400003));
    require(!trace->scheduler_begin(8, 11).read_id && trace->counters().scheduler_late == 6,
            "range change reused the old-piece ticket");
    trace->finish_all(at(700000));

    Observation bounded;
    for (int block = 0; block < 9; ++block)
    {
        Observation::admission admission;
        admission.block = block; admission.peer = 42; admission.can_request = true;
        bounded.add(admission);
    }
    require(bounded.admission_size == 4 && bounded.admission_overwrites == 5 &&
            bounded.admissions[bounded.admission_next].block == 5,
            "admission examples were not bounded to the latest four");
}
std::vector<Trace::Event> drain_requests(Trace const& trace, std::uint64_t& cursor, std::uint64_t& lost)
{
    std::vector<Trace::Event> events, buffer(256);
    for (;;)
    {
        auto const read = trace.read_requests(cursor, buffer.data(), buffer.size());
        require(read.cursor_before == cursor && read.cursor_after_skip == cursor + read.lost &&
                read.cursor_after == read.cursor_after_skip + read.count && read.count <= buffer.size(),
                "request cursor arithmetic hid or invented records");
        lost += read.lost;
        events.insert(events.end(), buffer.begin(), buffer.begin() + static_cast<std::ptrdiff_t>(read.count));
        cursor = read.cursor_after;
        if (read.count < buffer.size()) return events;
    }
}
void request_cursor_order_and_interleaving()
{
    auto trace = make_trace();
    trace->begin(1, 0, 0, at(0));
    trace->range(1, 1, 2, 2, true, at(0)); // the active read covers only near piece 2
    trace->record(Stage::request_send_buffered, 1, 2, 0, 16384, 5, 0, at(100));   // ordinal 0, near
    trace->record(Stage::disk_write_finished, 1, 2, 0, 16384, 0, 0, at(150));     // global sequence only
    trace->record(Stage::deadline_admitted, 1, 40, -1, 0, 0, 0, at(200));         // ordinal 1, far
    trace->record(Stage::request_queue_observed, 1, 2, 3, 0, 0, 0, at(250));      // ordinal 2
    trace->record(Stage::payload_received, 1, 2, 0, 16384, 5, 0, at(300));        // global sequence only
    trace->record(Stage::request_send_buffered, 1, 40, 0, 16384, 6, 0, at(350));  // ordinal 3, far
    trace->record(Stage::request_cancel_buffered, 1, 40, 0, 16384, 6, 0, at(400)); // ordinal 4
    std::array<Trace::Event, 2> small{};
    auto const first = trace->read_requests(0, small.data(), small.size());
    require(first.count == 2 && first.cursor_after == 2 && first.lost == 0 && first.total == 5 && first.overwritten == 0,
            "bounded cursor read exceeded caller storage or miscounted history");
    require(small[0].stage == Stage::request_send_buffered && small[0].piece == 2 && small[0].peer == 5 &&
            small[1].stage == Stage::deadline_admitted && small[1].piece == 40 &&
            small[1].sequence == small[0].sequence + 2,
            "cursor order diverged from request observation order");
    std::uint64_t cursor = first.cursor_after, lost = 0;
    auto const rest = drain_requests(*trace, cursor, lost);
    require(rest.size() == 3 && lost == 0 && cursor == 5, "interleaved global sequences were reported as loss");
    require(rest[0].stage == Stage::request_queue_observed && rest[1].stage == Stage::request_send_buffered &&
            rest[1].piece == 40 && rest[1].peer == 6 && rest[1].sequence > rest[0].sequence + 1 &&
            rest[2].stage == Stage::request_cancel_buffered && rest[2].at == 400,
            "far request outside the active read range was filtered or reordered");
    auto const idle = trace->read_requests(cursor, nullptr, 0);
    require(idle.count == 0 && idle.lost == 0 && idle.cursor_after == cursor && idle.total == 5,
            "caught-up cursor invented records");
    auto const foreign = trace->read_requests(99, small.data(), small.size());
    require(foreign.count == 0 && foreign.lost == 0 && foreign.cursor_after == 5,
            "out-of-range cursor was not clamped to retained history");
    std::uint64_t replay = 0, replay_lost = 0;
    require(drain_requests(*trace, replay, replay_lost).size() == 5 && replay_lost == 0 && replay == 5,
            "cursor read consumed request history");
    trace->finish(1, 16, at(500000));
    Trace::Summary result;
    require(trace->pop(result) && result.stages[index(Stage::request_send_buffered)].count == 1 &&
            result.stages[index(Stage::request_queue_observed)].count == 1 && result.payload_send_matches == 1,
            "export cursor disturbed live read association");
    // A later read of the far piece must still import the history already exported.
    trace->begin(2, 0, 0, at(1000));
    trace->range(2, 1, 40, 40, true, at(1000));
    trace->finish(2, 16, at(600000));
    require(trace->pop(result) && result.stages[index(Stage::deadline_admitted)].count == 1 &&
            result.stages[index(Stage::request_send_buffered)].count == 1 &&
            result.stages[index(Stage::request_cancel_buffered)].count == 1 && result.history_earliest == 200,
            "export cursor consumed history needed by protected read imports");
}
void request_cursor_overrun_and_delayed_reader()
{
    auto trace = make_trace();
    auto const capacity = Trace::request_history_capacity;
    std::uint64_t written = 0;
    auto const requests = [&](std::size_t count) {
        for (std::size_t n = 0; n < count; ++n, ++written)
        {
            // The block encodes the request ordinal; disk noise interleaves global sequences.
            auto const when = at(static_cast<std::int64_t>(written));
            trace->record(Stage::request_send_buffered, 1, 7, static_cast<int>(written), 16384, 3, 0, when);
            if (written % 3 == 0) trace->record(Stage::hash_queued, 1, 7, -1, 0, 0, 0, when);
        }
    };
    requests(capacity + 100);
    std::vector<Trace::Event> buffer(256);
    auto const late = trace->read_requests(0, buffer.data(), buffer.size());
    require(late.lost == 100 && late.cursor_after_skip == 100 && late.overwritten == 100 &&
            late.total == capacity + 100 && late.count == buffer.size() && buffer[0].block == 100,
            "history overrun was not reported as an exact ordinal gap");
    std::uint64_t cursor = late.cursor_after, lost = late.lost, read = late.count;
    auto events = drain_requests(*trace, cursor, lost);
    events.insert(events.begin(), buffer.begin(), buffer.end());
    read += events.size() - buffer.size();
    require(events.size() == capacity && lost == 100 && cursor == capacity + 100,
            "retained request history was not fully readable");
    for (std::size_t n = 0; n < events.size(); ++n)
        require(events[n].block == static_cast<int>(100 + n) && (n == 0 || events[n].sequence > events[n - 1].sequence),
                "retained records were reordered, duplicated or skipped");
    requests(10);
    auto const partial = trace->read_requests(cursor, buffer.data(), 4);
    require(partial.count == 4 && partial.lost == 0 && buffer[0].block == static_cast<int>(capacity + 100),
            "caller storage bound was not honoured");
    cursor = partial.cursor_after;
    read += partial.count;
    requests(capacity); // a delayed reader falls six unread records behind the ring
    auto const delayed = trace->read_requests(cursor, buffer.data(), buffer.size());
    require(delayed.lost == 6 && delayed.cursor_after_skip == cursor + 6 &&
            delayed.overwritten == trace->counters().request_history_overwritten &&
            delayed.overwritten == capacity + 110 && buffer[0].block == static_cast<int>(capacity + 110),
            "delayed reader lost records without an exact count");
    lost += delayed.lost;
    read += delayed.count;
    cursor = delayed.cursor_after;
    read += drain_requests(*trace, cursor, lost).size();
    require(cursor == written && read + lost == written && lost == 106,
            "exported plus explicitly lost records do not account for every request observation");
}
void request_cursor_epoch_and_late_callbacks()
{
    auto trace = make_trace();
    trace->begin(1, 0, 0, at(0));
    trace->range(1, 1, 3, 3, true, at(0));
    auto const old_ticket = trace->stamp();
    trace->record(Stage::request_send_buffered, 1, 3, 0, 16384, 9, 0, at(100));
    trace->invalidate(0, at(200)); // consumes a global sequence for the tombstoned read
    trace->record(Stage::request_send_buffered, 1, 3, 1, 16384, 9, old_ticket, at(300)); // late pre-seek ticket
    trace->record(Stage::request_send_buffered, 2, 50, 0, 16384, 9, 0, at(400)); // new epoch and generation
    std::uint64_t cursor = 0, lost = 0;
    auto const events = drain_requests(*trace, cursor, lost);
    require(events.size() == 2 && lost == 0 && cursor == 2 && trace->counters().late_callbacks_dropped == 1,
            "dropped late callback consumed an ordinal or an epoch change was reported as loss");
    require(events[0].trace_epoch == old_ticket && events[1].trace_epoch == trace->stamp() &&
            events[1].trace_epoch != old_ticket && events[0].generation == 1 && events[1].generation == 2 &&
            events[1].piece == 50 && events[1].sequence == events[0].sequence + 2,
            "exported records were relabeled across the seek epoch or generation");
    trace->finish(1, -4, at(500000), true);
}
void request_cursor_concurrent_reader()
{
    auto trace = make_trace();
    std::atomic<int> finished{0};
    std::vector<std::thread> producers;
    for (int worker = 0; worker < 4; ++worker)
        producers.emplace_back([&, worker] {
            for (int n = 0; n < 3000; ++n)
            {
                trace->record(worker % 2 ? Stage::request_send_buffered : Stage::deadline_admitted, 1, worker, n,
                              16384, static_cast<std::uint64_t>(worker + 1), 0, at(n));
                trace->record(Stage::disk_write_finished, 1, worker, n, 16384, 0, 0, at(n));
            }
            finished.fetch_add(1);
        });
    std::uint64_t cursor = 0, lost = 0, read = 0, last_sequence = 0;
    bool consistent = true;
    std::array<Trace::Event, 64> buffer{};
    auto const consume = [&] {
        auto const result = trace->read_requests(cursor, buffer.data(), buffer.size());
        consistent = consistent && result.cursor_after_skip == cursor + result.lost &&
                     result.cursor_after == result.cursor_after_skip + result.count;
        for (std::size_t n = 0; n < result.count; ++n)
        {
            consistent = consistent && buffer[n].sequence > last_sequence;
            last_sequence = buffer[n].sequence;
        }
        lost += result.lost;
        read += result.count;
        cursor = result.cursor_after;
        return result.count;
    };
    while (finished.load() < 4) consume();
    for (auto& producer : producers) producer.join();
    while (consume() == buffer.size()) {}
    require(consistent, "concurrent cursor duplicated, reordered or misaccounted request records");
    require(cursor == 12000 && read + lost == 12000 && trace->read_requests(cursor, nullptr, 0).total == 12000,
            "concurrent producers escaped the request ordinal accounting");
}
}
namespace
{
using Context = Trace::PeerContext;
using ContextState = Context::State;
// Stand-in for the network-thread sample: getters run outside the trace mutex.
Context sampled(Trace& trace, std::uint64_t generation)
{
    auto context = trace.peer_context_begin(generation);
    if (context.state != ContextState::valid) return context;
    context.peer_has_near = 1;
    context.peer_choking_us = 0;
    context.time_critical_rejection_mask = 0;
    context.sent_queue = 6;
    context.unsent_queue = 3;
    context.queue_milliseconds = 2500;
    Trace::observe_near_piece(context, 1024, 1000, 4, 16, false);
    context.queue_scanned = true;
    context.near_unsent = 1;
    context.first_near_unsent_position = 2;
    return context;
}
bool unqualified(Context const& context)
{
    return context.state == ContextState::stale && context.read_id != 0 && context.near_piece >= 0 &&
        context.peer_has_near < 0 && context.peer_choking_us < 0 && context.time_critical_rejection_mask < 0 &&
        context.sent_queue < 0 && context.queue_milliseconds < 0 && context.near_free < 0 &&
        !context.queue_scanned && context.near_unsent < 0 && context.first_near_unsent_position < 0;
}
void peer_context_lease_stale_and_consumer_boundaries()
{
    auto trace = make_trace();
    trace->begin(901, 0, 0, at(0));
    trace->range(901, 7, 11, 11, true, at(0));
    auto const unleased = sampled(*trace, 7);
    require(unleased.state == ContextState::none && unleased.near_piece == -1 && unleased.peer_has_near == -1,
            "range alone qualified a peer context without the decoder recovery lease");
    trace->record_sent_request(7, 40, 0, 16384, 5, unleased, at(100));    // ordinal 0: no lease
    trace->scheduler_lease(901, 11, true);
    auto const key = trace->scheduler_begin(7, 11);
    require(trace->peer_context_begin(8).state == ContextState::none,
            "peer of a retired torrent generation inherited the active lease");
    auto const current = sampled(*trace, 7);
    require(current.state == ContextState::valid && current.read_id == 901 && current.lease == key.lease &&
            current.trace_epoch == key.epoch && current.generation == 7 && current.near_piece == 11,
            "peer context identity diverged from the exact scheduler lease");
    trace->record_sent_request(7, 40, 1, 16384, 5, current, at(200));     // ordinal 1: qualified
    auto const reacquired = sampled(*trace, 7);
    trace->scheduler_lease(901, 11, false); // revoke + same-piece reacquire between sample and append
    trace->scheduler_lease(901, 11, true);
    trace->record_sent_request(7, 40, 2, 16384, 5, reacquired, at(300));  // ordinal 2: stale lease
    trace->record(Stage::deadline_admitted, 7, 11, -1, 0, 0, 0, at(350)); // ordinal 3: not a send
    auto const rotated = sampled(*trace, 7);
    trace->range(901, 8, 11, 11, true, at(400)); // generation rotation clears the lease
    trace->record_sent_request(7, 41, 0, 16384, 6, rotated, at(410));     // ordinal 4: stale generation
    require(trace->peer_context_begin(8).state == ContextState::none,
            "rotation qualified peers before the adapter re-enabled recovery");
    trace->scheduler_lease(901, 11, true);
    auto const sought = sampled(*trace, 8);
    auto const old_epoch = trace->stamp();
    trace->invalidate(0, at(500));
    trace->record_sent_request(8, 41, 1, 16384, 6, sought, at(510));      // ordinal 5: stale epoch
    trace->begin(902, 0, 0, at(600));
    trace->range(902, 8, 11, 11, true, at(600));
    trace->scheduler_lease(902, 11, true);
    auto const ended = sampled(*trace, 8);
    trace->finish(902, 16, at(700)); // consumer boundary: the read returns before the append
    trace->record_sent_request(8, 42, 0, 16384, 6, ended, at(710));       // ordinal 6: stale read
    require(sought.state == ContextState::valid && ended.state == ContextState::valid && ended.read_id == 902 &&
            trace->peer_context_begin(8).state == ContextState::none,
            "renewed lease was not sampled or an ended read kept its peer lease");

    std::array<Trace::Event, 8> events{};
    std::array<Context, 8> contexts{};
    auto const read = trace->read_requests(0, events.data(), contexts.data(), events.size());
    require(read.count == 7 && read.lost == 0 && read.total == 7, "peer context changed request ordinal accounting");
    for (int n : {0, 1, 2, 4, 5, 6})
        require(events[std::size_t(n)].stage == Stage::request_send_buffered && events[std::size_t(n)].peer != 0 &&
                events[std::size_t(n)].bytes == 16384, "absent or stale peer context dropped the actual sent request");
    require(contexts[0].state == ContextState::none && events[3].stage == Stage::deadline_admitted &&
            contexts[3].state == ContextState::none, "unleased send or non-send record acquired a peer context");
    require(contexts[1].state == ContextState::valid && contexts[1].peer_has_near == 1 &&
            contexts[1].peer_choking_us == 0 && contexts[1].near_free == 4 && contexts[1].queue_milliseconds == 2500 &&
            contexts[1].near_unsent == 1 && contexts[1].first_near_unsent_position == 2 &&
            events[1].piece == 40 && events[1].block == 1,
            "qualified same-callback snapshot was not paired with its own request");
    for (int n : {2, 4, 5, 6})
        require(unqualified(contexts[std::size_t(n)]),
                "raced lease/rotation/seek/consumer-end context kept qualified observations");
    require(contexts[2].lease == current.lease && contexts[4].generation == 7 && events[4].generation == 7 &&
            contexts[5].trace_epoch == old_epoch && events[5].trace_epoch == trace->stamp() &&
            events[5].trace_epoch != old_epoch && events[5].piece == 41 && contexts[6].read_id == 902,
            "stale context identity or the actual request labels were rewritten");
    auto const counters = trace->counters();
    require(counters.peer_contexts_valid == 1 && counters.peer_contexts_stale == 4,
            "peer context qualification counters are misleading");
    std::uint64_t cursor = 0, lost = 0;
    require(drain_requests(*trace, cursor, lost).size() == 7 && lost == 0 && cursor == 7,
            "context-free cursor read diverged from the paired read");

    // Ring reuse: a slot overwritten by a later non-send record must not
    // present the old request's eligibility as current.
    for (std::size_t n = 0; n < Trace::request_history_capacity; ++n)
        trace->record(Stage::request_queue_observed, 8, 11, static_cast<int>(n % 64), 0, 0, 0, at(800));
    std::vector<Trace::Event> later(Trace::request_history_capacity);
    std::vector<Context> paired(Trace::request_history_capacity);
    auto const overrun = trace->read_requests(0, later.data(), paired.data(), later.size());
    require(overrun.lost == 7 && overrun.count == later.size() &&
            std::all_of(paired.begin(), paired.end(), [](Context const& c) { return c.state == ContextState::none; }),
            "overwritten request slot kept an old eligibility context");
    trace->finish_all(at(900));
}
struct QueuedBlock { int piece_index = -1, block_index = -1; };
struct Queued { QueuedBlock block; bool not_wanted = false, timed_out = false; };
void queued_near_scan_and_picker_boundaries()
{
    auto trace = make_trace();
    trace->begin(1, 0, 0, at(0));
    trace->range(1, 3, 60, 60, true, at(0));
    trace->scheduler_lease(1, 60, true);
    auto const base = trace->peer_context_begin(3);
    require(base.state == ContextState::valid && base.near_piece == 60, "near lease fixture missing");
    // The selected ahead block 61/1 is already at the back of the sent queue.
    std::vector<Queued> const sent = {{{60, 1}}, {{60, 2}, false, true}, {{60, 3}}, {{61, 1}}};
    std::vector<Queued> const unsent = {
        {{61, 2}},              // 0: next ahead send
        {{60, 4}, true},        // 1: not_wanted near
        {{60, 5}, false, true}, // 2: timed-out near
        {{60, 6}},              // 3: picker already downloaded it (duplicate-arrival race)
        {{62, 0}},              // 4
        {{60, 7}},              // 5: first near the send loop would actually send
        {{60, 8}}};             // 6
    int calls = 0;
    auto const downloaded = [&](Queued const& entry) {
        ++calls;
        return entry.block.block_index == 3 || entry.block.block_index == 6;
    };
    auto context = base;
    Trace::observe_near_queues(context, 61, sent, unsent, true, downloaded);
    require(context.queue_scanned && context.near_unsent == 2 && context.first_near_unsent_position == 5 &&
            context.near_unsent_expired == 2 && context.near_unsent_downloaded == 1,
            "expired or picker-downloaded queued near entries were counted as sendable near work");
    require(context.near_sent_active == 1 && context.near_sent_expired == 1 && context.near_sent_downloaded == 1 &&
            calls == 5, "sent near entries were misclassified or the picker was consulted for other/expired entries");
    std::vector<Queued> const only_downloaded = {{{61, 2}}, {{60, 6}}};
    context = base;
    Trace::observe_near_queues(context, 61, sent, only_downloaded, true, downloaded);
    require(context.queue_scanned && context.near_unsent == 0 && context.first_near_unsent_position == -1 &&
            context.near_unsent_downloaded == 1, "a stale downloaded near entry became queued-near ordering evidence");
    context = base;
    Trace::observe_near_queues(context, 61, sent, unsent, false, downloaded);
    require(!context.queue_scanned && context.near_unsent == -1 && context.near_sent_active == -1 &&
            context.first_near_unsent_position == -1, "missing picker reported zero instead of unknown near queue state");
    context = base;
    Trace::observe_near_queues(context, 60, sent, unsent, true, downloaded);
    require(!context.queue_scanned && context.near_unsent == -1, "a near send was scanned as an ahead request");
    Context inactive;
    Trace::observe_near_queues(inactive, 61, sent, unsent, true, downloaded);
    Trace::observe_near_piece(inactive, 1024, 0, 0, 0, false);
    require(inactive.near_unsent == -1 && inactive.near_free == -1, "observations were attached without an active lease");
    context = base;
    Trace::observe_near_piece(context, 1024, 1000, 20, 16, false);
    require(context.near_free == -1 && context.near_blocks == -1, "inconsistent picker sample produced a near-free count");
    Trace::observe_near_piece(context, 1024, 1000, 4, 16, true);
    require(context.near_free == 4 && context.near_requested == 16 && context.near_locked == 1,
            "live picker counts were not retained");
    trace->finish_all(at(100));
}
}
int main()
{
    try
    {
        retained_retry_and_short_read(); prehistory_and_actual_send_observation(); tail_and_aggregate_bounds();
        invalidation_and_late_callbacks(); rotation_and_history_expiry(); capacity_and_concurrency();
        protected_live_collision_flood(); protected_import_and_unknown_history();
        protected_reissue_cancel_and_duplicate_payload(); protected_owners_and_range_lifecycle();
        protected_capacity_and_sticky_loss();
        scheduler_observation_bounds_and_lifecycle();
        request_cursor_order_and_interleaving(); request_cursor_overrun_and_delayed_reader();
        request_cursor_epoch_and_late_callbacks(); request_cursor_concurrent_reader();
        peer_context_lease_stale_and_consumer_boundaries(); queued_near_scan_and_picker_boundaries();
        std::cout << "PASS: 18 bounded read-trace cases; fixed bytes=" << sizeof(Trace)
                  << "; summary bytes=" << sizeof(Trace::Summary) << "; event bytes=" << sizeof(Trace::Event) << '\n';
        return 0;
    }
    catch (std::exception const& error) { std::cerr << error.what() << '\n'; return 1; }
}
