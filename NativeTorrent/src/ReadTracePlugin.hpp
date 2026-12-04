#pragma once
#include "ReadTrace.hpp"
#include <libtorrent/extensions.hpp>
#include <libtorrent/peer_request.hpp>
#include <libtorrent/peer_connection_handle.hpp>
#include <memory>
#ifdef NT_EXTENDED_CONSUMER_TRACE
#include <algorithm>
#include <libtorrent/aux_/peer_connection.hpp>
#include <libtorrent/aux_/piece_picker.hpp>
#include <libtorrent/aux_/torrent.hpp>
#include <libtorrent/time.hpp>
#include <libtorrent/torrent_info.hpp>
#endif

namespace nt
{
// All hooks observe and return the default behavior. sent_request follows
// bt_peer_connection::send_message(), which appends to the send buffer; it is
// NOT an OS socket-write completion or proof of arrival at the remote peer.
class ReadTracePeer final : public libtorrent::peer_plugin
{
  public:
#ifdef NT_EXTENDED_CONSUMER_TRACE
    // The weak connection reference is the plugin owner's own control block:
    // no cycle, no allocation; locking it in a callback is one atomic increment.
    ReadTracePeer(std::shared_ptr<ReadTrace> trace, std::uint64_t generation,
                  std::weak_ptr<libtorrent::aux::peer_connection> connection)
        : trace_(std::move(trace)), generation_(generation), peer_(trace_->next_peer()),
          connection_(std::move(connection)) {}
#else
    ReadTracePeer(std::shared_ptr<ReadTrace> trace, std::uint64_t generation)
        : trace_(std::move(trace)), generation_(generation), peer_(trace_->next_peer()) {}
#endif
    libtorrent::string_view type() const override { return "nt_read_trace"; }
    std::uint64_t trace_peer() const noexcept { return peer_; }
    void sent_request(libtorrent::peer_request const& request) override
    {
#ifdef NT_EXTENDED_CONSUMER_TRACE
        observe_sent(request);
#else
        observe(ReadTrace::Stage::request_send_buffered, request);
#endif
    }
    void sent_cancel(libtorrent::peer_request const& request) override
    { observe(ReadTrace::Stage::request_cancel_buffered, request); }
    bool on_piece(libtorrent::peer_request const& request, libtorrent::span<char const>) override
    {
        // The complete protocol payload is available here, before its normal
        // acceptance checks/disk write. Never inspect or copy the payload.
        observe(ReadTrace::Stage::payload_received, request);
        return false;
    }
  private:
    void observe(ReadTrace::Stage stage, libtorrent::peer_request const& request) noexcept
    {
        try { trace_->record(stage, generation_, static_cast<int>(request.piece),
                            request.start / 16384, request.length, peer_); }
        catch (...) { } // Diagnostics must never suppress a protocol operation.
    }
#ifdef NT_EXTENDED_CONSUMER_TRACE
    // Extended diagnostic builds only. The actual sent request is recorded even
    // when its ancillary context is absent, unknown or raced stale.
    void observe_sent(libtorrent::peer_request const& request) noexcept
    {
        int const piece = static_cast<int>(request.piece);
        ReadTrace::PeerContext context;
        try
        {
            context = trace_->peer_context_begin(generation_);
            if (context.state == ReadTrace::PeerContext::State::valid) sample(context, piece);
        }
        catch (...) { context.clear_observations(); } // identity (or none) survives; values stay unknown
        try { trace_->record_sent_request(generation_, piece, request.start / 16384, request.length, peer_, context); }
        catch (...) { }
    }
    // Same callback, network thread, after send_block_requests_impl moved the
    // selected block into the download queue. Read-only, allocation-free
    // getters; no library state is mutated and the trace mutex is not held.
    void sample(ReadTrace::PeerContext& context, int piece) const
    {
        namespace lt = libtorrent;
        auto const connection = connection_.lock();
        if (!connection) return;
        auto& peer = *connection;
        // Every queue/time-critical getter below dereferences the owning torrent.
        auto const torrent = peer.associated_torrent().lock();
        if (!torrent) return;
        auto const& sent = peer.download_queue();
        auto const& unsent = peer.request_queue();
        context.peer_choking_us = peer.has_peer_choked();
        context.interesting = peer.is_interesting();
        context.time_critical_can_request = peer.can_request_time_critical();
        context.time_critical_rejection_mask = static_cast<std::int32_t>(peer.time_critical_rejection_mask());
        context.sent_queue = static_cast<std::int32_t>(sent.size());
        context.unsent_queue = static_cast<std::int32_t>(unsent.size());
        context.private_desired_queue = peer.time_critical_private_desired();
        context.public_desired_queue = peer.desired_queue_size();
        context.max_out_request_queue = peer.max_out_request_queue();
        context.queue_milliseconds = lt::total_milliseconds(peer.download_queue_time());
        auto const& fast = peer.allowed_fast(); // returns the member vector; never modified here
        context.request_allowed_fast = std::find(fast.begin(), fast.end(), lt::piece_index_t(piece)) != fast.end();
        int const near_piece = context.near_piece;
        // Per-piece getters assert valid metadata and an in-range index.
        if (!torrent->valid_metadata() || near_piece < 0 || near_piece >= torrent->torrent_file().num_pieces()) return;
        context.near_allowed_fast = std::find(fast.begin(), fast.end(), lt::piece_index_t(near_piece)) != fast.end();
        if (near_piece < peer.get_bitfield().size()) context.peer_has_near = peer.has_piece(lt::piece_index_t(near_piece));
        bool const picker_live = torrent->has_picker();
        if (picker_live)
        {
            auto const& picker = torrent->picker();
            lt::aux::piece_picker::downloading_piece info;
            picker.piece_info(lt::piece_index_t(near_piece), info);
            ReadTrace::observe_near_piece(context, picker.blocks_in_piece(lt::piece_index_t(near_piece)),
                                          int(info.finished), int(info.writing), int(info.requested), info.locked != 0);
        }
        ReadTrace::observe_near_queues(context, piece, sent, unsent, picker_live,
            [&](lt::aux::pending_block const& entry) { return torrent->picker().is_downloaded(entry.block); });
    }
#endif
    std::shared_ptr<ReadTrace> trace_;
    std::uint64_t generation_, peer_;
#ifdef NT_EXTENDED_CONSUMER_TRACE
    std::weak_ptr<libtorrent::aux::peer_connection> connection_;
#endif
};
class ReadTraceTorrent final : public libtorrent::torrent_plugin
{
  public:
    ReadTraceTorrent(std::shared_ptr<ReadTrace> trace, std::uint64_t generation)
        : trace_(std::move(trace)), generation_(generation) {}
    libtorrent::consumer_recovery_observation_key consumer_recovery_observation_begin(int piece) noexcept override
    {
        try { return trace_->scheduler_begin(generation_, piece); }
        catch (...) { return {}; }
    }
    std::uint64_t consumer_recovery_observation_peer(libtorrent::peer_connection_handle const& peer) noexcept override
    {
        try
        {
            auto const* plugin = peer.find_plugin("nt_read_trace");
            return plugin ? static_cast<ReadTracePeer const*>(plugin)->trace_peer() : 0;
        }
        catch (...) { return 0; }
    }
    void on_consumer_recovery_observation(libtorrent::consumer_recovery_observation const& value) noexcept override
    {
        try { trace_->scheduler_record(value, generation_); }
        catch (...) { }
    }
#ifdef NT_EXTENDED_CONSUMER_TRACE
    std::shared_ptr<libtorrent::peer_plugin> new_connection(libtorrent::peer_connection_handle const& peer) override
    {
        try { return std::make_shared<ReadTracePeer>(trace_, generation_, peer.native_handle()); }
        catch (...) { return {}; }
    }
#else
    std::shared_ptr<libtorrent::peer_plugin> new_connection(libtorrent::peer_connection_handle const&) override
    {
        try { return std::make_shared<ReadTracePeer>(trace_, generation_); }
        catch (...) { return {}; }
    }
#endif
    void on_piece_pass(libtorrent::piece_index_t piece) override
    { observe(ReadTrace::Stage::piece_hash_passed, piece); }
    void on_piece_failed(libtorrent::piece_index_t piece) override
    { observe(ReadTrace::Stage::piece_hash_failed, piece); }
  private:
    void observe(ReadTrace::Stage stage, libtorrent::piece_index_t piece) noexcept
    {
        try { trace_->record(stage, generation_, static_cast<int>(piece)); }
        catch (...) { }
    }
    std::shared_ptr<ReadTrace> trace_;
    std::uint64_t generation_;
};
} // namespace nt
