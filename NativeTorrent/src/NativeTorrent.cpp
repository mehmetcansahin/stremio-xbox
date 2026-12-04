#include "BoundedDisk.hpp"
#include "ReadWaitTracker.hpp"
#include "ReadTracePlugin.hpp"
#include "native_torrent.h"
#include <Windows.h>
#include <cinttypes>
#include <cstdio>
#include <cstring>
#include <fstream>
#include <libtorrent/alert_types.hpp>
#include <libtorrent/bencode.hpp>
#include <libtorrent/entry.hpp>
#include <libtorrent/hex.hpp>
#include <libtorrent/ip_filter.hpp>
#include <libtorrent/load_torrent.hpp>
#include <libtorrent/magnet_uri.hpp>
#include <libtorrent/peer_info.hpp>
#include <libtorrent/session.hpp>
#include <libtorrent/session_params.hpp>
#include <libtorrent/settings_pack.hpp>
#include <libtorrent/torrent_info.hpp>
#include <libtorrent/torrent_status.hpp>
#include <libtorrent/write_resume_data.hpp>
#include <limits>
#include <nlohmann/json.hpp>

namespace nt
{
using Json = nlohmann::json;
using Clock = std::chrono::steady_clock;
constexpr int max_read = 1024 * 1024;
constexpr std::int64_t warmup_window = 64 * 1024 * 1024;

class Engine
{
  public:
    explicit Engine(Json config) : config_(std::move(config)), start_(Clock::now())
    {
        auto source = config_.at("source").get<std::string>();
        auto source_kind = config_.at("sourceKind").get<std::string>();
        if (source_kind != "torrent" && source_kind != "magnet")
            throw std::invalid_argument("Unknown sourceKind");
        if (source_kind == "magnet")
        {
            if (source.size() < 8 || _strnicmp(source.c_str(), "magnet:?", 8) != 0)
                throw std::invalid_argument("Invalid magnet source");
            source.replace(0, 8, "magnet:?");
        }
        path_ = std::filesystem::u8path(config_.value("cachePath", config_.value("savePath", std::string{})));
        if (path_.empty() || source.empty())
            throw std::runtime_error("source and cachePath are required");
        std::filesystem::create_directories(path_);
        auto payload = config_.value("payloadLimitBytes", default_payload_bytes);
        auto aux = config_.value("auxiliaryLimitBytes", std::int64_t(52428800));
        if (aux < 65536 || aux > 52428800)
            throw std::runtime_error("Invalid auxiliary budget");
        bool const read_trace = config_.value("enableReadTrace", true);
#ifdef NT_EXTENDED_CONSUMER_TRACE
        // Diagnostic builds keep four rotating auxiliary logs inside the same
        // budget: native events and request order, each current + previous.
        std::int64_t const aux_files = read_trace ? 4 : 2;
#else
        std::int64_t const aux_files = 2;
#endif
        log_limit_ = static_cast<std::size_t>((std::min)(aux / aux_files, std::int64_t(4 * 1024 * 1024)));
        log_.open(path_ / L"native-events.ndjson", std::ios::trunc);
        if (!log_)
            throw std::runtime_error("Cannot create native session log");
        head_pin_ = (std::max)(std::int64_t(0), config_.value("headPinBytes", std::int64_t(8 * 1024 * 1024)));
        tail_pin_ = (std::max)(std::int64_t(0), config_.value("tailPinBytes", std::int64_t(8 * 1024 * 1024)));
        prefetch_ = (std::max)(std::int64_t(0), config_.value("prefetchBytes", std::int64_t(2 * 1024 * 1024)));
        if (read_trace) trace_ = std::make_shared<ReadTrace>(start_);
#ifdef NT_EXTENDED_CONSUMER_TRACE
        if (trace_) open_request_order();
        bool const request_order = bool(request_order_);
#else
        bool const request_order = false;
#endif
        store_ = std::make_shared<BoundedStore>(
            path_ / L"payload.ring", payload,
            [this](auto const &event, auto const &fields) { log(event, Json::parse("{" + fields + "}")); }, trace_);
        lt::settings_pack settings;
        settings.set_str(lt::settings_pack::listen_interfaces,
                         config_.value("enableIpv6", false) ? "0.0.0.0:0,[::]:0" : "0.0.0.0:0");
        settings.set_str(lt::settings_pack::user_agent, "Stremio.NativeTorrent/1");
        settings.set_bool(lt::settings_pack::enable_dht, config_.value("enableDht", true));
        settings.set_bool(lt::settings_pack::enable_lsd, config_.value("enableLsd", false));
        settings.set_bool(lt::settings_pack::enable_upnp, config_.value("enableUpnp", false));
        settings.set_bool(lt::settings_pack::enable_natpmp, config_.value("enableNatpmp", false));
        settings.set_bool(lt::settings_pack::enable_incoming_tcp, config_.value("allowIncomingConnections", false));
        settings.set_bool(lt::settings_pack::enable_incoming_utp, config_.value("allowIncomingConnections", false));
        settings.set_bool(lt::settings_pack::close_redundant_connections,
                          config_.value("closeRedundantConnections", false));
        settings.set_int(lt::settings_pack::connections_limit,
                         (std::clamp)(config_.value("maximumConnections", 60), 1, 120));
        settings.set_int(lt::settings_pack::peer_connect_timeout,
                         (std::clamp)(config_.value("connectionTimeoutSeconds", 10), 1, 120));
        settings.set_int(lt::settings_pack::upload_rate_limit, (std::max)(0, config_.value("maximumUploadRate", 0)));
        settings.set_int(lt::settings_pack::unchoke_slots_limit, (std::clamp)(config_.value("uploadSlots", 4), 1, 120));
        settings.set_int(lt::settings_pack::stop_tracker_timeout, 1);
        settings.set_int(lt::settings_pack::max_queued_disk_bytes, 4 * 1024 * 1024);
        settings.set_int(lt::settings_pack::max_allowed_in_request_queue, 64);
        settings.set_int(lt::settings_pack::max_metadata_size, 4 * 1024 * 1024);
        settings.set_int(lt::settings_pack::alert_mask, lt::alert_category::error | lt::alert_category::status |
                                                            lt::alert_category::storage | lt::alert_category::connect |
                                                            lt::alert_category::tracker |
                                                            lt::alert_category::piece_progress | lt::alert_category::dht);
        lt::session_params params(settings);
        auto store = store_;
        params.disk_io_constructor = [store, trace = trace_](lt::io_context &io, lt::settings_interface const &, lt::counters &) {
            return std::make_unique<BoundedDisk>(io, store, trace);
        };
        session_ = std::make_unique<lt::session>(std::move(params));
        if (!config_.value("enableIpv6", false))
        {
            lt::ip_filter filter;
            lt::address_v6::bytes_type last;
            last.fill(255);
            filter.add_rule(lt::address_v6{}, lt::address_v6(last), lt::ip_filter::blocked);
            session_->set_ip_filter(filter);
        }
        lt::error_code ec;
        lt::load_torrent_limits limits;
        limits.max_buffer_size = 4 * 1024 * 1024;
        add_ = source_kind == "magnet" ? lt::parse_magnet_uri(source, ec) : lt::load_torrent_file(source, limits);
        if (ec)
            throw std::runtime_error(ec.message());
        merge_sources(config_);
        add_.save_path = path_.u8string();
        add_.flags &= ~lt::torrent_flags::paused;
        add_.flags &= ~lt::torrent_flags::auto_managed;
        add_.flags &= ~lt::torrent_flags::seed_mode;
        // Permit metadata exchange but forbid unsolicited payload before a full
        // piece capacity reservation has been made, including the magnet path.
        add_.flags |= lt::torrent_flags::upload_mode;
        if (add_.ti)
        {
            add_.piece_priorities.assign(add_.ti->num_pieces(), lt::dont_download);
            add_.file_priorities.clear();
        }
        install_trace(add_, 1);
        handle_ = session_->add_torrent(add_, ec);
        if (ec)
            throw std::runtime_error(ec.message());
        refresh();
        log("session_created", {{"abi", 1},
                                {"payloadLimitBytes", payload},
                                {"auxiliaryLimitBytes", aux},
                                {"maximumHalfOpenConnectionsSupported", false},
                                {"readTraceEnabled", bool(trace_)}, {"requestOrderTraceEnabled", request_order},
                                {"nativeLogFileLimitBytes", log_limit_}, {"clockAnchor", clock_anchor()}});
        pump_ = std::thread([this] { pump(); });
    }
    ~Engine()
    {
        try
        {
            close();
        }
        catch (...)
        {
        }
    }
    Json metadata()
    {
        std::lock_guard<std::mutex> l(state_mutex_);
        return metadata_json_;
    }
    std::vector<char> torrent_blob()
    {
        std::lock_guard<std::mutex> l(state_mutex_);
        return blob_;
    }
    Json status()
    {
        auto s = store_->stats();
        Json result;
        {
            std::lock_guard<std::mutex> l(state_mutex_);
            result = status_;
            auto const sample_age = transport_sampled_ ?
                std::chrono::duration_cast<std::chrono::milliseconds>(Clock::now() - transport_sample_at_).count() : 0;
            result["transportSampleAgeMilliseconds"] = transport_sampled_ ? Json(sample_age) : Json(nullptr);
            if (!transport_sampled_ || transitioning_ || sample_age > 2000)
                result["dataSendingPeers"] = nullptr;
            result["state"] =
                closing_
                    ? "closed"
                    : (!error_.empty() ? "error" : (!ready_ ? "metadata" : (transitioning_ ? "rotating" : "ready")));
            result["error"] = error_;
            result["errorCode"] =
                error_.find("cache_exhausted") != std::string::npos
                    ? "cache_exhausted"
                    : (error_.find("unsupported_piece") != std::string::npos ? "unsupported_piece"
                                                                             : (error_.empty() ? "" : "native_error"));
        }
        result["cacheBytes"] = s.capacity;
        result["cacheLimitBytes"] = s.capacity;
        result["cacheAllocatedBytes"] = s.capacity;
        result["cacheVerifiedBytes"] = s.resident;
        result["residentBytes"] = s.resident;
        result["reservedBytes"] = s.reserved;
        result["evictedPieces"] = s.evicted_pieces;
        result["evictedBytes"] = s.evicted_bytes;
        result["redownloadedPieces"] = s.redownloaded_pieces;
        result["verifiedRedownloadedBytes"] = s.redownloaded_bytes;
        result["rejectedStaleMediaReads"] = s.stale_media;
        result["rejectedStalePeerUploads"] = s.stale_upload;
        result["pinnedPieces"] = s.pinned;
        result["generation"] = s.epoch;
        result["allocatedSlots"] = s.allocated;
        result["slotCapacity"] = s.slots;
        result["activeStorageCount"] = s.active_storages;
        Hint hint;
        {
            std::lock_guard<std::mutex> l(hint_mutex_);
            hint = hint_;
            result["readAheadWarmed"] = hint_warmed_;
            result["readAheadAdmittedBytes"] = hint_admitted_bytes_;
            result["secondaryReadAheadPosition"] = secondary_hint_.file >= 0 ? Json(secondary_hint_.offset) : Json(nullptr);
            result["secondaryReadAheadTargetBytes"] = secondary_hint_.target;
            result["secondaryReadAheadAdmittedBytes"] = secondary_admitted_bytes_;
        }
        result["readAheadTargetBytes"] = hint.target;
        result["readAheadPosition"] = hint.offset;
        result["readAheadContiguousBytes"] = hint.file >= 0 ? store_->contiguous(hint.file, hint.offset, hint.target) : 0;
        append_wait_diagnostics(result, read_waits_.snapshot(selected_.load()));
        result["unsupportedSettings"] = Json::array({"maximumHalfOpenConnections"});
        return result;
    }
    int select_file(int file)
    {
        if (!ready_)
            return -7;
        auto f = store_->files();
        if (file < 0 || file >= f.num_files() || f.pad_file_at(lt::file_index_t(file)))
            return -2;
        std::lock_guard<std::timed_mutex> l(read_mutex_);
        std::lock_guard<std::mutex> hint_guard(hint_mutex_);
        if (selected_ != file)
        {
            invalidate_consumer(-1, true);
            hint_ = {};
            hint_warmed_ = false;
            hint_admitted_bytes_ = 0;
            secondary_hint_ = {};
            secondary_admitted_bytes_ = 0;
            ++hint_revision_;
            hint_pending_ = true;
        }
        selected_ = file;
        return 0;
    }
    Json buffer(int file, std::int64_t offset, std::int64_t target, bool schedule)
    {
        if (!ready_)
            return {{"contiguousBytes", 0},      {"targetBytes", target}, {"availableBytes", 0},
                    {"rangeStart", offset},      {"rangeEnd", offset},    {"generation", 0},
                    {"pieceWaitMilliseconds", 0}};
        validate_file(file, offset);
        if (target < 0)
            throw std::invalid_argument("Negative buffer target");
        // Only the selected media stream owns the durable forward window.
        // A zero target explicitly invalidates it on seek/stop; subtitles may
        // still issue urgent reads without replacing or clearing this hint.
        if (schedule)
        {
            std::lock_guard<std::mutex> l(hint_mutex_);
            if (selected_ == file)
            {
                auto const length = store_->files().file_size(lt::file_index_t(file));
                target = (std::min)(target, (std::max)(std::int64_t(0), length - offset));
                Hint next = target > 0 ? Hint{file, offset, target} : Hint{};
                if (target == 0)
                {
                    read_waits_.clear_regions(file);
                    invalidate_consumer(file, false);
                }
                if (hint_.file != next.file || hint_.offset != next.offset || hint_.target != next.target)
                {
                    if (hint_.file != next.file || next.offset < hint_.offset ||
                        next.offset - hint_.offset > hint_.target)
                        hint_warmed_ = false;
                    hint_ = next;
                    hint_admitted_bytes_ = 0;
                    secondary_hint_ = {};
                    secondary_admitted_bytes_ = 0;
                    ++hint_revision_;
                    hint_pending_ = true;
                }
            }
        }
        auto count = store_->contiguous(file, offset, target);
        Json result = {{"contiguousBytes", count},
                {"targetBytes", target},
                {"availableBytes", store_->available(file)},
                {"rangeStart", offset},
                {"rangeEnd", offset + count},
                {"totalPieceWaitMilliseconds", total_wait_ms_.load()},
                {"totalDiskReadMilliseconds", total_disk_ms_.load()},
                {"generation", store_->stats().epoch}};
        {
            std::lock_guard<std::mutex> l(hint_mutex_);
            // A cold admission is a capacity limit only when the full goal was
            // attempted. Larger goals first need promotion past the cold step.
            if ((hint_warmed_ || hint_.target <= warmup_window) &&
                hint_.file == file && hint_.offset == offset &&
                hint_.target == target && hint_admitted_bytes_ > 0)
                result["warmedReadAheadBytes"] = hint_admitted_bytes_;
        }
        append_wait_diagnostics(result, read_waits_.snapshot(file, offset));
        return result;
    }
    int read(int file, std::int64_t offset, void *output, int count, int timeout_ms, std::uint64_t read_id = 0)
    {
        if (trace_) trace_->poll(read_id);
        try
        {
            int const result = read_impl(file, offset, output, count, timeout_ms, read_id);
            // The read gate is released before copying the bounded summary.
            // No JSON, file I/O or log flush occurs on this consumer path.
            if (trace_ && result != -3) trace_->finish(read_id, result);
            return result;
        }
        catch (...)
        {
            if (trace_) trace_->finish(read_id, -5);
            throw;
        }
    }
    int read_impl(int file, std::int64_t offset, void *output, int count, int timeout_ms, std::uint64_t read_id)
    {
        if (!output || count <= 0 || timeout_ms < 1 || timeout_ms > 120000)
            return -2;
        if (!ready_)
            return -7;
        auto const cancel = cancel_generation_.load();
        {
            std::lock_guard<std::mutex> recovery_guard(recovery_mutex_);
            // An implicit late poll may keep diagnostics, but only the caller's
            // prior explicit registration authorizes the recovery experiment.
            read_waits_.begin(read_id, file, offset);
        }
        // Retryable timeouts retain the logical wait. Every other return,
        // exception, or explicit caller cancellation releases only this ID.
        bool retry = false;
        struct EndRead
        {
            Engine &engine;
            std::uint64_t id;
            bool &retry;
            // Destructors are noexcept: a throwing release would terminate the
            // process instead of returning the read's result.
            ~EndRead()
            {
                if (retry) return;
                try { engine.end_read(id, false); }
                catch (...) { }
            }
        } end_read{*this, read_id, retry};
        auto const deadline = Clock::now() + std::chrono::milliseconds(timeout_ms);
        struct GateObservation
        {
            std::shared_ptr<ReadTrace> trace;
            std::uint64_t id;
            Clock::time_point started = Clock::now();
            bool done = false;
            void finish(bool acquired) noexcept
            {
                if (trace) try { trace->gate_wait(id, started, acquired); } catch (...) { }
                done = true;
            }
            ~GateObservation() { if (!done) finish(false); }
        } gate_observation{trace_, read_id};
        std::unique_lock<std::timed_mutex> gate(read_mutex_, std::defer_lock);
        while (!gate.try_lock_for(std::chrono::milliseconds(10)))
        {
            if (closing_)
                return -1;
            if (cancel != cancel_generation_)
                return -4;
            if (Clock::now() >= deadline)
            {
                retry = true;
                return -3;
            }
        }
        gate_observation.finish(true);
        if (closing_)
            return -1;
        if (cancel != cancel_generation_)
            return -4;
        if (fatal_)
            return -5;
        auto const gate_acquired = Clock::now();
        auto const files = store_->files();
        validate_file(file, offset);
        auto const length = files.file_size(lt::file_index_t(file));
        if (offset >= length)
            return 0;
        int want = static_cast<int>((std::min)({std::int64_t(count), std::int64_t(max_read), length - offset}));
        if (selected_ < 0)
            selected_ = file;
        auto first_piece = static_cast<int>((files.file_offset(lt::file_index_t(file)) + offset) / files.piece_length());
        int const last_piece = static_cast<int>((files.file_offset(lt::file_index_t(file)) + offset + want - 1) / files.piece_length());
        if (trace_) trace_->range(read_id, store_->stats().epoch, first_piece, last_piece,
                                 store_->contiguous(file, offset, want) < want);
        if (trace_) trace_->read_stage(read_id, ReadTrace::Stage::gate_acquired, 0, gate_acquired);
        if (!store_->present(first_piece))
            record_read_wait(read_id, first_piece, false);
        if (trace_) trace_->read_stage(read_id, ReadTrace::Stage::prepare_begin);
        bool const prepared = prepare(file, offset, want + prefetch_, deadline, cancel);
        if (trace_)
        {
            trace_->range(read_id, store_->stats().epoch, first_piece, last_piece,
                          store_->contiguous(file, offset, want) < want);
            trace_->read_stage(read_id, ReadTrace::Stage::prepare_end);
        }
        if (!prepared)
        {
            retry = cancel == cancel_generation_ && !closing_;
            return retry ? -3 : -4;
        }
        int copied = 0;
        while (copied < want)
        {
            if (closing_ || cancel != cancel_generation_)
                return -4;
            if (fatal_)
                return -5;
            auto absolute = files.file_offset(lt::file_index_t(file)) + offset + copied;
            int p = static_cast<int>(absolute / files.piece_length()),
                within = static_cast<int>(absolute % files.piece_length());
            int n = (std::min)(want - copied, files.piece_size(lt::piece_index_t(p)) - within);
            if (store_->present(p))
            {
                release_consumer(read_id);
                auto epoch = store_->stats().epoch;
                auto io_start = Clock::now();
                if (trace_) trace_->read_stage(read_id, ReadTrace::Stage::media_read_begin, n);
                store_->read(epoch, p, within, static_cast<char *>(output) + copied, n, true, true);
                if (trace_) trace_->read_stage(read_id, ReadTrace::Stage::media_read_end, n);
                total_disk_ms_.fetch_add(
                    std::chrono::duration_cast<std::chrono::milliseconds>(Clock::now() - io_start).count());
                copied += n;
                continue;
            }
            if (!window_.count(p))
            {
                if (copied)
                    break;
                if (!prepare(file, offset, want + prefetch_, deadline, cancel))
                    break;
            }
            record_read_wait(read_id, p, true);
            if (Clock::now() >= deadline)
                break;
            auto wait_start = Clock::now();
            std::unique_lock<std::mutex> l(wait_mutex_);
            wait_.wait_until(l, (std::min)(deadline, Clock::now() + std::chrono::milliseconds(20)));
            total_wait_ms_.fetch_add(
                std::chrono::duration_cast<std::chrono::milliseconds>(Clock::now() - wait_start).count());
        }
        if (cancel != cancel_generation_ || closing_)
            return -4;
        if (copied && config_.value("auditReads", false))
        {
            auto hash = lt::hasher256(lt::span<char const>{static_cast<char const *>(output), copied}).final();
            log("read_result", {{"file", file},
                                {"offset", offset},
                                {"result", copied},
                                {"sha256", lt::aux::to_hex(hash.to_string())},
                                {"generation", store_->stats().epoch}});
        }
        retry = copied == 0;
        if (copied && file == selected_)
            read_waits_.completed(read_id, file, files.file_offset(lt::file_index_t(file)) + offset,
                files.file_offset(lt::file_index_t(file)) + offset + copied, files.piece_length());
        return copied ? copied : -3;
    }
    void begin_read(std::uint64_t read_id, int file, std::int64_t offset)
    {
        std::lock_guard<std::mutex> guard(recovery_mutex_);
        read_waits_.begin(read_id, file, offset, true);
        if (trace_) trace_->begin(read_id, file, offset);
    }
    void end_read(std::uint64_t read_id, bool finish_trace = true)
    {
        std::lock_guard<std::mutex> guard(recovery_mutex_);
        read_waits_.end(read_id);
        if (recovery_piece_ >= 0 && recovery_id_ == read_id) revoke_consumer_locked();
        if (trace_ && finish_trace) trace_->finish(read_id, -4, Clock::now(), true);
    }
    void reset_read_waits(int file)
    {
        // Serialize the epoch change with prepare's final schedule application.
        // A drain may reserve the old bounded set, but cannot activate it after
        // a seek/reset has invalidated the read-region forecast.
        std::lock_guard<std::mutex> guard(hint_mutex_);
        invalidate_consumer(file, true);
        if (file < 0 || file == selected_)
        {
            secondary_hint_ = {};
            secondary_admitted_bytes_ = 0;
            ++hint_revision_;
            hint_pending_ = true;
        }
    }
    void cancel()
    {
        clear_hint();
        {
            std::lock_guard<std::mutex> l(wait_mutex_);
            cancel_generation_.fetch_add(1);
            invalidate_consumer(-1, true);
        }
        wait_.notify_all();
    }
    int close()
    {
        std::call_once(close_once_, [&] {
            closing_ = true;
            cancel();
            stop_ = true;
            wait_.notify_all();
            if (pump_.joinable())
                pump_.join();
            std::unique_lock<std::timed_mutex> l(read_mutex_);
            log("shutdown_begin", {});
            session_.reset();
            if (trace_) trace_->finish_all();
            flush_read_traces(ReadTrace::summary_capacity);
#ifdef NT_EXTENDED_CONSUMER_TRACE
            // Protocol and scheduler producers have quiesced: pump joined,
            // session destroyed, read gate held. Final drain plus footer.
            finish_request_order();
#endif
            if (store_->stats().active_storages)
                throw std::runtime_error("Storage remains attached after shutdown");
            store_->flush();
            log("shutdown_complete", {});
        });
        return 0;
    }
    int refresh()
    {
        std::lock_guard<std::recursive_mutex> op(handle_operations_);
        if (closing_ || transitioning_)
            return 0;
        auto h = handle();
        if (!h.is_valid())
            return 0;
        std::vector<lt::tcp::endpoint> peers;
        {
            std::lock_guard<std::mutex> l(source_mutex_);
            peers = peers_;
        }
        for (auto const &p : peers)
            h.connect_peer(p);
        h.force_reannounce();
        if (config_.value("enableDht", true))
            h.force_dht_announce();
        return 1;
    }
    int update_sources(Json const &update)
    {
        std::lock_guard<std::recursive_mutex> op(handle_operations_);
        if (closing_)
            return -1;
        merge_sources(update);
        if (rotation_)
        {
            for (auto const &tracker : update.value("trackers", std::vector<std::string>{}))
                if (std::find(rotation_->resume.trackers.begin(), rotation_->resume.trackers.end(), tracker) ==
                    rotation_->resume.trackers.end())
                    rotation_->resume.trackers.push_back(tracker);
            return 1;
        }
        auto h = handle();
        for (auto const &t : update.value("trackers", std::vector<std::string>{}))
        {
            lt::announce_entry tracker(t);
            h.add_tracker(tracker);
        }
        return refresh();
    }
    void fail(std::string const &error)
    {
        fatal_ = true;
        {
            std::lock_guard<std::mutex> l(state_mutex_);
            error_ = error;
        }
        log("fatal", {{"message", error}});
        wait_.notify_all();
    }

  private:
    // All toggles and ID invalidations share this mutex, so an old read cannot
    // enqueue an enable after end/reset enqueued its revoke. It never acquires
    // hint_mutex_, read_mutex_, or handle_operations_, preserving lock order.
    void revoke_consumer_locked()
    {
        if (recovery_piece_ < 0) return;
        // Clear the lease before calling libtorrent: a handle retired by a
        // generation rotation throws, and a stale lease would be revoked (and
        // throw) again on every later end/reset.
        int const piece = recovery_piece_;
        std::uint64_t const id = recovery_id_;
        lt::torrent_handle handle = recovery_handle_;
        recovery_piece_ = -1;
        recovery_file_ = -1;
        recovery_handle_ = {};
        if (trace_) trace_->scheduler_lease(id, piece, false);
        try
        {
            handle.set_piece_consumer_recovery(lt::piece_index_t(piece), false);
        }
        catch (lt::system_error const &)
        {
            // The removed torrent took its consumer lease with it.
        }
        log("consumer_recovery_disabled", {{"piece", piece}, {"readId", id}});
    }
    void release_consumer(std::uint64_t id)
    {
        std::lock_guard<std::mutex> guard(recovery_mutex_);
        if (recovery_piece_ >= 0 && recovery_id_ == id) revoke_consumer_locked();
    }
    void invalidate_consumer(int file, bool invalidate_wait)
    {
        std::lock_guard<std::mutex> guard(recovery_mutex_);
        if (invalidate_wait) read_waits_.invalidate(file);
        else read_waits_.clear_recovery(file);
        if (file < 0 || recovery_file_ == file) revoke_consumer_locked();
        if (trace_) trace_->invalidate(file);
    }
    void record_read_wait(std::uint64_t id, int piece, bool activate)
    {
        std::lock_guard<std::mutex> guard(recovery_mutex_);
        read_waits_.waiting(id, piece);
        if (trace_) trace_->read_stage(id, ReadTrace::Stage::piece_wait);
        if (!activate || closing_ || fatal_ || transitioning_ ||
            read_waits_.recovery_piece(id, selected_) != piece || !window_deadlines_.count(piece) ||
            store_->present(piece)) return;
        if (recovery_piece_ == piece && recovery_id_ == id) return;
        revoke_consumer_locked();
        recovery_handle_ = handle();
        recovery_file_ = selected_;
        recovery_piece_ = piece;
        recovery_id_ = id;
        if (trace_) trace_->scheduler_lease(id, piece, true);
        recovery_handle_.set_piece_consumer_recovery(lt::piece_index_t(piece), true);
        log("consumer_recovery_enabled", {{"piece", piece}, {"readId", id}});
    }
    void append_wait_diagnostics(Json &result, ReadWaitTracker::Snapshot const &wait)
    {
        result["pieceWaitMilliseconds"] = wait.milliseconds;
        result["waitingPieceIndex"] = wait.piece >= 0 ? Json(wait.piece) : Json(nullptr);
        result["waitingReadOffset"] = wait.piece >= 0 ? Json(wait.offset) : Json(nullptr);
        std::lock_guard<std::mutex> guard(state_mutex_);
        auto const age = transport_sampled_ ?
            std::chrono::duration_cast<std::chrono::milliseconds>(Clock::now() - transport_sample_at_).count() : 0;
        result["transportSampleAgeMilliseconds"] = transport_sampled_ ? Json(age) : Json(nullptr);
        bool const fresh = transport_sampled_ && !transitioning_ && age <= 2000;
        for (auto const *key : {"waitingPieceMissingBlocks", "waitingPieceRequestedBlocks", "waitingPieceWritingBlocks",
                                "waitingPieceAvailability", "waitingPieceOldestObservedRequestMilliseconds",
                                "waitingPieceDeadlineAgeMilliseconds", "waitingPieceDeadlineOverdueMilliseconds"})
            result[key] = fresh && wait.piece >= 0 && wait_diagnostics_.value("waitingPieceIndex", -1) == wait.piece &&
                wait_diagnostics_.contains(key) ? wait_diagnostics_[key] : Json(nullptr);
    }
    Json sample_transport(lt::torrent_handle const &h, Clock::time_point now)
    {
        std::vector<lt::peer_info> peers;
        h.get_peer_info(peers);
        std::map<lt::tcp::endpoint, std::int64_t> next_payload;
        int sending = 0, pending = 0;
        for (auto const &peer : peers)
        {
            auto const endpoint = peer.remote_endpoint();
            auto previous = peer_payload_.find(endpoint);
            if (peer.total_download > 0 && (previous == peer_payload_.end() || peer.total_download != previous->second))
                ++sending;
            next_payload.emplace(endpoint, peer.total_download);
            pending += peer.download_queue_length;
        }
        auto const epoch = store_->stats().epoch;
        bool sampled = transport_sampled_ && transport_epoch_ == epoch;
        Json result = {{"dataSendingPeers", sampled ? Json(sending) : Json(nullptr)},
                       {"peerSampleMilliseconds", sampled ? Json(std::chrono::duration_cast<std::chrono::milliseconds>(
                            now - transport_sample_at_).count()) : Json(nullptr)},
                       {"pendingRequests", pending}};
        // Endpoints are ephemeral comparison keys only; no IP, peer ID, URL,
        // client string, torrent name, or payload enters these diagnostics.
        auto const wait = read_waits_.snapshot(selected_.load());
        bool const report_critical_wait = wait.piece >= 0 && wait.milliseconds >= 5000 && now >= critical_wait_log_due_;
        Json diagnostics = {{"waitingPieceIndex", wait.piece}};
        std::map<int, Clock::time_point> next_requests;
        if (wait.piece >= 0)
        {
            auto const files = store_->files();
            int blocks = (files.piece_size(lt::piece_index_t(wait.piece)) + lt::default_block_size - 1) / lt::default_block_size;
            int missing = store_->present(wait.piece) ? 0 : blocks, requested = 0, writing = 0;
            std::int64_t oldest = 0;
            bool queue_has_piece = false;
            int request_copies = 0, max_copies = 0, duplicate_blocks = 0, unfinished_blocks = 0;
            std::int64_t block_progress_bytes = 0;
            Json unfinished = Json::array();
            auto queue = h.get_download_queue();
            for (auto const &piece : queue)
            {
                if (static_cast<int>(piece.piece_index) != wait.piece) continue;
                queue_has_piece = true;
                missing = (std::max)(0, piece.blocks_in_piece - piece.finished - piece.writing);
                requested = piece.requested;
                writing = piece.writing;
                for (int block = 0; block < piece.blocks_in_piece; ++block)
                {
                    auto const &info = piece.blocks[block];
                    if (report_critical_wait && info.state != lt::block_info::finished)
                    {
                        ++unfinished_blocks;
                        block_progress_bytes += info.bytes_progress;
                        if (unfinished.size() < 8)
                            unfinished.push_back({{"block", block}, {"state", static_cast<int>(info.state)},
                                {"requestCopies", static_cast<int>(info.num_peers)},
                                {"bytesProgress", static_cast<int>(info.bytes_progress)}});
                    }
                    if (piece.blocks[block].state == lt::block_info::requested)
                    {
                        if (report_critical_wait)
                        {
                            int const copies = info.num_peers;
                            request_copies += copies;
                            max_copies = (std::max)(max_copies, copies);
                            if (copies > 1) ++duplicate_blocks;
                        }
                        auto previous = observed_requests_.find(block);
                        auto since = observed_request_piece_ == wait.piece && observed_request_epoch_ == epoch &&
                            previous != observed_requests_.end() ? previous->second : now;
                        if (trace_ && since == now)
                            trace_->record(ReadTrace::Stage::request_queue_observed, epoch, wait.piece, block);
                        next_requests.emplace(block, since);
                        oldest = (std::max)(oldest, std::chrono::duration_cast<std::chrono::milliseconds>(now - since).count());
                    }
                }
                break;
            }
            std::vector<int> availability;
            h.piece_availability(availability);
            diagnostics["waitingPieceMissingBlocks"] = missing;
            diagnostics["waitingPieceRequestedBlocks"] = requested;
            diagnostics["waitingPieceWritingBlocks"] = writing;
            diagnostics["waitingPieceAvailability"] = wait.piece < static_cast<int>(availability.size())
                ? Json(availability[wait.piece]) : Json(nullptr);
            diagnostics["waitingPieceOldestObservedRequestMilliseconds"] = requested > 0 ? Json(oldest) : Json(nullptr);
            auto admitted = window_admitted_.find(wait.piece);
            auto deadline = window_deadlines_.find(wait.piece);
            diagnostics["waitingPieceDeadlineAgeMilliseconds"] = admitted != window_admitted_.end()
                ? Json(std::chrono::duration_cast<std::chrono::milliseconds>(now - admitted->second).count()) : Json(nullptr);
            diagnostics["waitingPieceDeadlineOverdueMilliseconds"] = deadline != window_deadlines_.end()
                ? Json((std::max)(std::int64_t(0), std::chrono::duration_cast<std::chrono::milliseconds>(now - deadline->second).count()))
                : Json(nullptr);
            if (report_critical_wait)
            {
                int owners = 0, unchoked = 0, interested = 0, snubbed = 0, parole = 0;
                int queue_over_target = 0, candidates = 0, short_queue_candidates = 0, payload_senders = 0;
                for (auto const &peer : peers)
                {
                    if (wait.piece >= peer.pieces.size() || !peer.pieces[lt::piece_index_t(wait.piece)]) continue;
                    ++owners;
                    bool const is_unchoked = !(peer.flags & lt::peer_info::remote_choked);
                    bool const is_interested = bool(peer.flags & lt::peer_info::interesting);
                    bool const is_snubbed = bool(peer.flags & lt::peer_info::snubbed);
                    bool const is_parole = bool(peer.flags & lt::peer_info::on_parole);
                    bool const queue_over = peer.download_queue_length > std::int64_t(peer.target_dl_queue_length) * 2;
                    unchoked += is_unchoked;
                    interested += is_interested;
                    snubbed += is_snubbed;
                    parole += is_parole;
                    queue_over_target += queue_over;
                    if (is_unchoked && is_interested && !is_snubbed && !is_parole && !queue_over)
                    {
                        ++candidates;
                        if (peer.download_queue_time <= std::chrono::milliseconds(2000)) ++short_queue_candidates;
                    }
                    auto const previous = peer_payload_.find(peer.remote_endpoint());
                    if (peer.total_download > 0 && (previous == peer_payload_.end() || peer.total_download != previous->second))
                        ++payload_senders;
                }
                // All peer counts below are restricted to peers advertising this piece.
                // Public snapshots omit internal disconnect state and LT's slowest-peer
                // trimming; candidates are not a claim of exact scheduler eligibility.
                // Copies count per-block requests; requestedBlocks counts unique blocks.
                Json detail = diagnostics;
                detail.update({{"generation", epoch}, {"activeWaitMilliseconds", wait.milliseconds},
                    {"peerSampleMilliseconds", result["peerSampleMilliseconds"]},
                    {"downloadQueueContainsPiece", queue_has_piece},
                    {"blockRequestCopies", queue_has_piece ? Json(request_copies) : Json(nullptr)},
                    {"maxBlockRequestCopies", queue_has_piece ? Json(max_copies) : Json(nullptr)},
                    {"duplicateRequestedBlocks", queue_has_piece ? Json(duplicate_blocks) : Json(nullptr)},
                    {"unfinishedBlockProgressBytes", queue_has_piece ? Json(block_progress_bytes) : Json(nullptr)},
                    {"unfinishedBlocks", std::move(unfinished)}, {"unfinishedBlocksTruncated", unfinished_blocks > 8},
                    {"piecePeers", owners}, {"pieceRemotelyUnchokedPeers", unchoked},
                    {"pieceInterestedPeers", interested}, {"pieceSnubbedPeers", snubbed}, {"pieceOnParolePeers", parole},
                    {"pieceQueueOver2xTargetPeers", queue_over_target}, {"publicCandidatePeers", candidates},
                    {"publicCandidatesQueueUnder2s", short_queue_candidates},
                    {"piecePayloadSendingPeers", sampled ? Json(payload_senders) : Json(nullptr)}});
                log("critical_piece_wait", std::move(detail));
                // Global per-engine throttle also spans seek, piece, and storage changes.
                critical_wait_log_due_ = now + std::chrono::seconds(10);
            }
        }
        peer_payload_ = std::move(next_payload);
        transport_epoch_ = epoch;
        observed_requests_ = std::move(next_requests);
        observed_request_piece_ = wait.piece;
        observed_request_epoch_ = epoch;
        {
            std::lock_guard<std::mutex> guard(state_mutex_);
            wait_diagnostics_ = std::move(diagnostics);
            transport_sample_at_ = now;
            transport_sampled_ = true;
        }
        return result;
    }
    struct Hint
    {
        int file = -1;
        std::int64_t offset = 0, target = 0;
    };
    void clear_hint()
    {
        std::lock_guard<std::mutex> l(hint_mutex_);
        invalidate_consumer(-1, false);
        hint_ = {};
        hint_warmed_ = false;
        hint_admitted_bytes_ = 0;
        secondary_hint_ = {};
        secondary_admitted_bytes_ = 0;
        ++hint_revision_;
        hint_pending_ = true;
    }
    lt::torrent_handle handle()
    {
        std::lock_guard<std::mutex> l(state_mutex_);
        return handle_;
    }
    void validate_file(int file, std::int64_t offset)
    {
        auto f = store_->files();
        if (file < 0 || file >= f.num_files() || offset < 0 || f.pad_file_at(lt::file_index_t(file)))
            throw std::invalid_argument("Invalid file range");
    }
    void merge_sources(Json const &input)
    {
        std::lock_guard<std::mutex> l(source_mutex_);
        for (auto const &t : input.value("trackers", std::vector<std::string>{}))
            if (std::find(add_.trackers.begin(), add_.trackers.end(), t) == add_.trackers.end())
                add_.trackers.push_back(t);
        if (input.contains("peers"))
            for (auto const &p : input.at("peers"))
            {
                auto host = p.at("host").get<std::string>();
                int port = p.at("port").get<int>();
                if (port < 1 || port > 65535)
                    throw std::invalid_argument("Invalid peer port");
                lt::error_code ec;
                auto address = lt::make_address(host, ec);
                if (ec)
                    throw std::invalid_argument("Explicit peer host must be numeric IP");
                lt::tcp::endpoint endpoint(address, static_cast<unsigned short>(port));
                if (std::find(peers_.begin(), peers_.end(), endpoint) == peers_.end())
                    peers_.push_back(endpoint);
            }
    }
    std::set<int> pins(lt::file_storage const &f)
    {
        std::set<int> result;
        if (selected_ < 0)
            return result;
        auto file = lt::file_index_t(selected_);
        auto offset = f.file_offset(file), length = f.file_size(file);
        auto add = [&](std::int64_t a, std::int64_t b) {
            for (auto p = a / f.piece_length(); a < b && p <= (b - 1) / f.piece_length(); ++p)
                result.insert(static_cast<int>(p));
        };
        add(offset, offset + (std::min)(head_pin_, length));
        add(offset + (std::max)(std::int64_t(0), length - tail_pin_), offset + length);
        return result;
    }
    bool prepare(int file, std::int64_t offset, std::int64_t target, Clock::time_point deadline, std::uint64_t cancel,
                 bool background = false)
    {
        std::lock_guard<std::recursive_mutex> op(handle_operations_);
        if (rotation_ && !finish_rotation(deadline, cancel))
            return false;
        Hint hint;
        bool warmed;
        std::uint64_t revision;
        auto f = store_->files();
        ReadWaitTracker::Forecast forecast;
        {
            std::lock_guard<std::mutex> l(hint_mutex_);
            hint = hint_;
            warmed = hint_warmed_;
            revision = hint_revision_;
            auto const index = lt::file_index_t(hint.file);
            auto const absolute = hint.file >= 0 ? f.file_offset(index) : 0;
            forecast = read_waits_.forecast(hint.file, absolute + hint.offset, hint.target,
                warmup_window, hint.file >= 0 ? absolute + f.file_size(index) : 0);
        }
        auto pin = pins(f);
        auto capacity = store_->slot_count();
        std::set<int> demand, all = pin;
        std::map<int, int> deadlines;
        auto add_range = [&](int range_file, std::int64_t range_offset, std::int64_t range_target, bool urgent) -> std::int64_t {
            auto index = lt::file_index_t(range_file);
            auto length = f.file_size(index);
            auto bytes = (std::min)(range_target, length - range_offset);
            if (bytes <= 0)
                return 0;
            auto absolute = f.file_offset(index) + range_offset;
            int first = static_cast<int>(absolute / f.piece_length());
            int last = static_cast<int>((absolute + bytes - 1) / f.piece_length());
            std::int64_t admitted = 0;
            for (int p = first; p <= last; ++p)
            {
                auto added = all.insert(p);
                if (all.size() > capacity)
                {
                    if (added.second)
                        all.erase(p);
                    break;
                }
                demand.insert(p);
                admitted = (std::min)(bytes, (std::int64_t(p) + 1) * f.piece_length() - absolute);
                // Order time-critical pieces by distance. The persistent
                // horizon represents about 20 seconds; a direct read always
                // gets the earliest deadline, including a remote index seek.
                int ms = urgent ? (p - first) * 150
                    : static_cast<int>((std::int64_t(p - first) * f.piece_length() * 20000) / hint.target);
                auto entry = deadlines.emplace(p, ms);
                if (!entry.second)
                    entry.first->second = (std::min)(entry.first->second, ms);
            }
            return admitted;
        };
        // Reserve the actual read first so a wide hint can never crowd it out.
        if (!background)
            add_range(file, offset, target, true);
        std::int64_t admitted_hint = 0;
        Hint secondary;
        std::int64_t admitted_secondary = 0;
        bool promote = false;
        if (hint.file >= 0)
        {
            auto const initial_target = warmed ? hint.target : (std::min)(hint.target, warmup_window);
            admitted_hint = add_range(hint.file, hint.offset, initial_target, false);
            // A cold seek must not force a reconnect just to reserve hundreds
            // of MiB speculatively. First build a verified safety margin, then
            // admit the full horizon. Use the actually fitting piece range so
            // small stores/pins cannot leave an unreachable warming threshold.
            promote = !warmed && hint.target > warmup_window && admitted_hint > 0 &&
                store_->contiguous(hint.file, hint.offset, admitted_hint) == admitted_hint;
            if (promote)
                admitted_hint = add_range(hint.file, hint.offset, hint.target, false);
            // Only confirmed alternating forward reads may keep one secondary
            // horizon. Admit it last: urgent reads, pins, and the complete
            // primary target retain their existing capacity/readiness contract.
            if (admitted_hint == hint.target && forecast.target > 0)
            {
                secondary = {hint.file, forecast.absolute_start - f.file_offset(lt::file_index_t(hint.file)),
                    forecast.target};
                admitted_secondary = add_range(secondary.file, secondary.offset, secondary.target, false);
            }
        }
        if (!background && demand.empty())
            throw std::runtime_error("cache_exhausted: pinned and requested pieces exceed payload capacity");
        if (!demand.empty() && !store_->reserve(demand, pin))
        {
            // Extending the forward window retires old slots while verified
            // data ahead is still protected in demand, before the decoder
            // reaches the first missing piece. The storage drain barrier and
            // retained HAVE/proof validation remain unchanged.
            log("window_capacity_wait", {{"background", background},
                                          {"readAheadPosition", hint.offset},
                                          {"readAheadTargetBytes", hint.target},
                                          {"secondaryReadAheadPosition", secondary.file >= 0 ? Json(secondary.offset) : Json(nullptr)},
                                          {"secondaryReadAheadTargetBytes", secondary.target},
                                          {"secondaryReadAheadAdmittedBytes", admitted_secondary},
                                          {"readAheadContiguousBytes", hint.file >= 0
                                              ? store_->contiguous(hint.file, hint.offset, hint.target) : 0}});
            if (!rotate(demand, pin, deadline, cancel))
                return false;
        }
        // Buffer/seek can arrive while a storage generation drains. Never
        // reapply a copied stale hint after its invalidation. The new pending
        // revision will be picked up by the next read or pump iteration.
        std::lock_guard<std::mutex> hint_guard(hint_mutex_);
        if (revision != hint_revision_ || !read_waits_.current(forecast))
            return false;
        auto h = handle();
        auto const now = Clock::now();
        for (int p : demand)
        {
            if (!window_.count(p))
                h.piece_priority(lt::piece_index_t(p), lt::top_priority);
            int ms = deadlines.at(p);
            auto const due = now + std::chrono::milliseconds(ms);
            auto previous = window_deadlines_.find(p);
            // Frequent decoder reads must not keep moving a missing piece's
            // deadline into the future. Only add a deadline or bring it closer.
            if (previous == window_deadlines_.end() || due < previous->second)
            {
                h.set_piece_deadline(lt::piece_index_t(p), ms);
                window_deadlines_[p] = due;
                window_admitted_.try_emplace(p, now);
                if (trace_) trace_->record(ReadTrace::Stage::deadline_admitted, store_->stats().epoch, p);
            }
        }
        for (int p : window_)
            if (!demand.count(p))
            {
                {
                    std::lock_guard<std::mutex> recovery_guard(recovery_mutex_);
                    if (recovery_piece_ == p) revoke_consumer_locked();
                }
                h.reset_piece_deadline(lt::piece_index_t(p));
                h.piece_priority(lt::piece_index_t(p), lt::dont_download);
                window_deadlines_.erase(p);
                window_admitted_.erase(p);
            }
        window_ = std::move(demand);
        hint_warmed_ = warmed || promote;
        hint_admitted_bytes_ = admitted_hint;
        secondary_hint_ = secondary;
        secondary_admitted_bytes_ = admitted_secondary;
        applied_region_revision_ = forecast.revision;
        hint_pending_ = false;
        if (!window_.empty())
            h.unset_flags(lt::torrent_flags::upload_mode);
        else
            h.set_flags(lt::torrent_flags::upload_mode);
        return true;
    }
    struct Rotation
    {
        lt::add_torrent_params resume;
        std::set<int> demand, pins;
        Clock::time_point started;
    };
    bool rotate(std::set<int> const &demand, std::set<int> const &pin, Clock::time_point deadline, std::uint64_t cancel)
    {
        transitioning_ = true;
        auto old = handle();
        auto before = store_->stats();
        log("generation_retire_begin",
            {{"generation", before.epoch}, {"residentBytes", before.resident}, {"reservedBytes", before.reserved}});
        old.set_flags(lt::torrent_flags::upload_mode);
        {
            std::lock_guard<std::mutex> recovery_guard(recovery_mutex_);
            revoke_consumer_locked();
        }
        old.clear_piece_deadlines();
        auto previous_status = old.status();
        download_base_ += previous_status.total_payload_download;
        upload_base_ += previous_status.total_payload_upload;
        rotation_ = std::make_unique<Rotation>(
            Rotation{old.get_resume_data(lt::torrent_handle::save_info_dict), demand, pin, Clock::now()});
        session_->remove_torrent(old);
        return finish_rotation(deadline, cancel);
    }
    bool finish_rotation(Clock::time_point deadline, std::uint64_t cancel)
    {
        if (!rotation_)
            return true;
        auto drain_limit = rotation_->started + std::chrono::milliseconds(2500);
        auto end = (std::min)(deadline, drain_limit);
        auto remaining = (std::max)(std::chrono::milliseconds(0),
                                    std::chrono::duration_cast<std::chrono::milliseconds>(end - Clock::now()));
        if (!store_->wait_detached(remaining, [&] { return closing_.load() || cancel != cancel_generation_; }))
        {
            if (!closing_ && Clock::now() >= drain_limit)
                throw std::runtime_error("Old storage failed to drain before eviction; slots retained");
            return false;
        }
        auto &resume = rotation_->resume;
        auto const &demand = rotation_->demand;
        auto const eviction_hint = read_waits_.eviction_hint(selected_);
        int eviction_floor = eviction_hint.floor;
        if (eviction_floor >= 0 && !demand.empty()) eviction_floor = (std::min)(eviction_floor, *demand.begin());
        auto bits = store_->retire_and_reserve(demand, rotation_->pins, eviction_floor);
        // Snapshot physical completed blocks after the old storage lifetime has
        // drained. A partially downloaded piece is not a HAVE claim; libtorrent
        // hashes the complete piece before our media path can read it.
        auto partial = store_->unfinished_snapshot();
        resume.have_pieces = bits;
        resume.verified_pieces.clear();
        resume.unfinished_pieces = std::move(partial.pieces);
        auto const retained_partial_pieces = resume.unfinished_pieces.size();
        resume.file_priorities.clear();
        resume.total_downloaded = 0;
        resume.total_uploaded = 0;
        resume.flags &= ~lt::torrent_flags::seed_mode;
        resume.flags &= ~lt::torrent_flags::paused;
        resume.flags &= ~lt::torrent_flags::auto_managed;
        resume.flags |= lt::torrent_flags::upload_mode;
        resume.piece_priorities.assign(store_->piece_count(), lt::dont_download);
        // The hint/region epoch can change while the old storage drains. Only
        // prepare's validated snapshot may activate priorities on this handle;
        // retained HAVE and unfinished blocks are independent of priorities.
        lt::error_code ec;
        install_trace(resume, store_->stats().epoch + 1);
        auto replacement = session_->add_torrent(resume, ec);
        if (ec)
            throw std::runtime_error(ec.message());
        {
            std::lock_guard<std::mutex> l(state_mutex_);
            handle_ = replacement;
        }
        window_.clear();
        window_deadlines_.clear();
        window_admitted_.clear();
        rotation_.reset();
        transitioning_ = false;
        refresh();
        log("generation_readded", {{"generation", store_->stats().epoch},
                                   {"evictionFloorPiece", eviction_floor >= 0 ? Json(eviction_floor) : Json(nullptr)},
                                   {"evictionReadRegions", eviction_hint.region_count},
                                   {"retainedVerifiedPieces", bits.count()},
                                   {"retainedPartialPieces", retained_partial_pieces},
                                   {"retainedPartialBlocks", partial.blocks},
                                   {"retainedPartialBytes", partial.bytes},
                                   {"oldStorageDrained", true}});
        return true;
    }
    void capture_metadata(lt::torrent_handle const &h)
    {
        auto info = h.torrent_file();
        if (!info)
            return;
        auto params = h.get_resume_data(lt::torrent_handle::save_info_dict);
        auto const &f = info->layout();
        Json result = {{"ready", true},
                       {"name", info->name()},
                       {"pieceLength", f.piece_length()},
                       {"isPrivate", info->priv()},
                       {"files", Json::array()}};
        auto hashes = info->info_hashes();
        if (hashes.has_v1())
            result["infoHashV1"] = lt::aux::to_hex(hashes.v1.to_string());
        if (hashes.has_v2())
            result["infoHashV2"] = lt::aux::to_hex(hashes.v2.to_string());
        for (int i = 0; i < f.num_files(); ++i)
        {
            auto n = lt::file_index_t(i);
            result["files"].push_back({{"index", i},
                                       {"path", f.file_path(n)},
                                       {"length", f.file_size(n)},
                                       {"offset", f.file_offset(n)},
                                       {"pad", f.pad_file_at(n)}});
        }
        // Root-only/sparse BEP52 trees are valid live metadata. Upstream's
        // writer rejects them even with allow_missing_piece_layer when the
        // merkle_trees vector is nonempty. Use its exact raw-info serializer,
        // then publish only complete available layers via the public API.
        // This export copy does not modify the live torrent's hash proofs.
        params.merkle_trees.clear();
        params.merkle_tree_mask.clear();
        params.verified_leaf_hashes.clear();
        auto exported_entry = lt::write_torrent_file(params, lt::write_flags::allow_missing_piece_layer);
        if (hashes.has_v2())
        {
            auto layers = h.piece_layers();
            for (int i = 0; i < f.num_files() && i < static_cast<int>(layers.size()); ++i)
            {
                auto index = lt::file_index_t(i);
                auto const &layer = layers[i];
                if (f.pad_file_at(index) || f.file_size(index) <= f.piece_length() ||
                    layer.size() != static_cast<std::size_t>(f.file_num_pieces(index)) ||
                    std::any_of(layer.begin(), layer.end(), [](auto const &hash) { return hash.is_all_zeros(); }))
                    continue;
                auto &bytes = exported_entry["piece layers"][f.root(index).to_string()].string();
                for (auto const &hash : layer)
                    bytes += hash.to_string();
            }
        }
        std::vector<char> blob;
        lt::bencode(std::back_inserter(blob), exported_entry);
        if (blob.size() > 4 * 1024 * 1024)
            throw std::runtime_error("unsupported_metadata: exported metainfo exceeds 4 MiB");
        // Verify exported raw info hashes before publishing it to managed caches.
        auto exported = lt::load_torrent_buffer(blob);
        if (exported.ti->info_hashes() != hashes)
            throw std::runtime_error("Metadata export changed info hash");
        h.prioritize_pieces(std::vector<lt::download_priority_t>(f.num_pieces(), lt::dont_download));
        {
            std::lock_guard<std::mutex> l(state_mutex_);
            metadata_json_ = std::move(result);
            blob_ = std::move(blob);
        }
        ready_ = true;
        log("metadata_ready",
            {{"pieceCount", f.num_pieces()}, {"totalSize", f.total_size()}, {"private", info->priv()}});
        wait_.notify_all();
    }
    void pump()
    {
        try
        {
        auto next = Clock::now();
        auto next_warm_check = Clock::now();
            while (!stop_)
            {
                auto disk_failure = store_->failure();
                if (!fatal_ && !disk_failure.empty())
                    fail(disk_failure);
                {
                    std::lock_guard<std::recursive_mutex> op(handle_operations_);
                    auto h = handle();
                    if (!ready_ && h.torrent_file())
                        capture_metadata(h);
                    std::vector<lt::alert *> alerts;
                    session_->pop_alerts(&alerts);
                    bool reconcile_verified = false;
                    for (auto *a : alerts)
                    {
                        auto *ta = dynamic_cast<lt::torrent_alert *>(a);
                        if (transitioning_ || (ta && ta->handle != h))
                            continue;
                        if (auto *p = lt::alert_cast<lt::piece_finished_alert>(a))
                        {
                            store_->verify(store_->stats().epoch, static_cast<int>(p->piece_index));
                            wait_.notify_all();
                        }
                        else if (auto *dropped = lt::alert_cast<lt::alerts_dropped_alert>(a))
                        {
                            bool const pieces = dropped->dropped_alerts.test(lt::piece_finished_alert::alert_type);
                            reconcile_verified = reconcile_verified || pieces;
                            log("alert", {{"type", a->what()}, {"pieceFinishedDropped", pieces}});
                        }
                        else if (lt::alert_cast<lt::dht_bootstrap_alert>(a))
                        {
                            if (!dht_bootstrap_observed_)
                            {
                                dht_bootstrap_observed_ = true;
                                log("dht_bootstrap_complete", {});
                                // A cold get_peers lookup can finish before bootstrap
                                // discovers routing nodes. The ordinary retry interval
                                // is 15 minutes, so retry once when bootstrap completes.
                                if (config_.value("enableDht", true) && !ready_ && h.is_valid())
                                {
                                    h.force_dht_announce();
                                    log("dht_metadata_announce", {{"reason", "bootstrap_complete"}});
                                }
                            }
                        }
                        else if (auto *error = lt::alert_cast<lt::file_error_alert>(a))
                            fail(error->error.message());
                        else if (auto *error = lt::alert_cast<lt::torrent_error_alert>(a))
                            fail(error->error.message());
                        else if (auto *error = lt::alert_cast<lt::tracker_error_alert>(a))
                            // These are library-generated error descriptions, not
                            // tracker-supplied failure text or URLs with passkeys.
                            log("alert", {{"type", a->what()},
                                          {"errorCategory", error->error.category().name()},
                                          {"errorCode", error->error.value()},
                                          {"errorMessage", error->error.message()}});
                        else if (auto *reply = lt::alert_cast<lt::tracker_reply_alert>(a))
                            log("alert", {{"type", a->what()}, {"peerCount", reply->num_peers}});
                        else if (a->category() &
                                 (lt::alert_category::error | lt::alert_category::connect | lt::alert_category::status))
                            log("alert", {{"type", a->what()}});
                    }
                    if (reconcile_verified && !transitioning_ && h.is_valid())
                    {
                        // libtorrent dropped piece_finished alerts: publish every piece it has
                        // already passed, or media reads of those pieces wait forever.
                        auto const epoch = store_->stats().epoch;
                        int recovered = 0;
                        for (int piece : store_->unverified_complete())
                            if (h.have_piece(lt::piece_index_t(piece)) && store_->verify(epoch, piece))
                                ++recovered;
                        if (recovered > 0)
                            wait_.notify_all();
                        log("verified_reconciled", {{"recoveredPieces", recovered}});
                    }
                    if (config_.value("enableDht", true) && !ready_ && !dht_bootstrap_observed_ &&
                        dht_fallback_retries_ < 2 && h.is_valid() &&
                        Clock::now() - start_ >= std::chrono::seconds(dht_fallback_retries_ == 0 ? 30 : 90))
                    {
                        // Bound recovery when no bootstrap-complete event arrives.
                        ++dht_fallback_retries_;
                        h.force_dht_announce();
                        log("dht_metadata_announce", {{"reason", "bootstrap_pending_fallback"},
                                                      {"attempt", dht_fallback_retries_}});
                    }
                    if (ready_ && !transitioning_ && Clock::now() >= next)
                    {
                        auto s = h.status();
                        auto files = store_->files();
                        auto selected = selected_.load();
                        std::int64_t available = selected >= 0 ? store_->available(selected) : store_->stats().resident;
                        auto transport = sample_transport(h, Clock::now());
                        {
                            std::lock_guard<std::mutex> l(state_mutex_);
                            status_ = {{"downloadRate", s.download_payload_rate},
                                       {"uploadRate", s.upload_payload_rate},
                                       {"downloadedBytes", download_base_ + s.total_payload_download},
                                       {"uploadedBytes", upload_base_ + s.total_payload_upload},
                                       {"pendingRequests", transport["pendingRequests"]},
                                       {"dataSendingPeers", transport["dataSendingPeers"]},
                                       {"peerSampleMilliseconds", transport["peerSampleMilliseconds"]},
                                       {"p2pDownloadedBytes", nullptr},
                                       {"webSeedDownloadedBytes", nullptr},
                                       {"connectedPeers", s.num_peers},
                                       {"knownPeers", s.list_peers},
                                       {"progress",
                                        selected >= 0 && files.file_size(lt::file_index_t(selected)) > 0
                                            ? 100.0 * double(available) / files.file_size(lt::file_index_t(selected))
                                            : 0.0}};
                        }
                        next = Clock::now() + std::chrono::milliseconds(250);
                    }
                }
                if (ready_ && !fatal_ && read_mutex_.try_lock())
                {
                    std::unique_lock<std::timed_mutex> guard(read_mutex_, std::adopt_lock);
                    bool pending;
                    {
                        std::lock_guard<std::recursive_mutex> op(handle_operations_);
                        if (rotation_)
                            finish_rotation(Clock::now(), cancel_generation_);
                    }
                    {
                        std::lock_guard<std::mutex> l(hint_mutex_);
                        pending = hint_pending_ || (hint_.file >= 0 &&
                            (read_waits_.region_revision() != applied_region_revision_ || (!hint_warmed_ &&
                            hint_.target > warmup_window && Clock::now() >= next_warm_check)));
                        if (pending)
                            next_warm_check = Clock::now() + std::chrono::milliseconds(250);
                    }
                    if (pending)
                        prepare(-1, 0, 0, Clock::now(), cancel_generation_, true);
                }
                flush_read_traces(2);
#ifdef NT_EXTENDED_CONSUMER_TRACE
                drain_request_order();
#endif
                std::this_thread::sleep_for(std::chrono::milliseconds(10));
            }
        }
        catch (std::exception const &e)
        {
            fail(e.what());
        }
        catch (...)
        {
            fail("Unknown native worker failure");
        }
        wait_.notify_all();
    }
    void install_trace(lt::add_torrent_params& params, std::uint64_t generation)
    {
        // This engine owns its add_torrent_params extension list. Resume data
        // must not retain a diagnostic factory bound to the retired lifetime.
        params.extensions.clear();
        if (trace_)
            params.extensions.push_back([trace = trace_, generation](lt::torrent_handle const&, lt::client_data_t) {
                return std::make_shared<ReadTraceTorrent>(trace, generation);
            });
    }
    Json clock_anchor() const
    {
        auto const before = Clock::now();
        auto const utc = std::chrono::system_clock::now();
        auto const after = Clock::now();
        return {{"sessionBeforeMicroseconds", std::chrono::duration_cast<std::chrono::microseconds>(before - start_).count()},
                {"sessionAfterMicroseconds", std::chrono::duration_cast<std::chrono::microseconds>(after - start_).count()},
                {"unixMicroseconds", std::chrono::duration_cast<std::chrono::microseconds>(utc.time_since_epoch()).count()}};
    }
    void flush_read_traces(std::size_t maximum) noexcept
    {
        if (!trace_) return;
        try
        {
            ReadTrace::Summary summary;
            while (maximum-- && trace_->pop(summary))
            {
                Json stages = Json::object(), tail = Json::array(), scheduler = Json::array();
                for (std::size_t n = 0; n < summary.scheduler_size; ++n)
                {
                    auto const& snapshot = summary.scheduler[(summary.scheduler_next + summary.scheduler.size() -
                                                              summary.scheduler_size + n) % summary.scheduler.size()];
                    auto const& value = snapshot.value;
                    Json admissions = Json::array();
                    for (int a = 0; a < value.admission_size; ++a)
                    {
                        auto const& item = value.admissions[(value.admission_next + value.sample_capacity -
                                                            value.admission_size + a) % value.sample_capacity];
                        admissions.push_back({{"peer", item.peer ? Json(item.peer) : Json(nullptr)}, {"block", item.block},
                            {"ownersBefore", item.owners_before}, {"ownersAfter", item.owners_after},
                            {"sentQueue", item.sent_queue}, {"unsentQueue", item.unsent_queue}, {"privateDesired", item.private_desired},
                            {"queueMilliseconds", item.queue_milliseconds}, {"passMicroseconds", item.pass_microseconds},
                            {"canRequest", item.can_request}, {"restricted", item.restricted}, {"orphan", item.orphan},
                            {"busy", item.busy}, {"promoted", item.promoted}});
                    }
                    scheduler.push_back({{"schema", 1}, {"readId", value.key.read_id}, {"traceEpoch", value.key.epoch},
                        {"lease", value.key.lease}, {"generation", snapshot.generation}, {"piece", value.piece},
                        {"callbackSessionMicroseconds", snapshot.callback_at}, {"passDurationMicroseconds", value.pass_duration_microseconds},
                        {"activationAgeMicroseconds", value.activation_age_microseconds}, {"deadlineOverdueMicroseconds", value.deadline_overdue_microseconds},
                        {"pickerActivationAgeMicroseconds", value.picker_called ? Json(value.picker_activation_age_microseconds) : Json(nullptr)},
                        {"pickerDeadlineOverdueMicroseconds", value.picker_called ? Json(value.picker_deadline_overdue_microseconds) : Json(nullptr)},
                        {"explicitAllowance", value.explicit_allowance}, {"effectiveAllowance", value.effective_allowance},
                        {"pickerExplicitAllowance", value.picker_called ? Json(value.picker_explicit_allowance) : Json(nullptr)},
                        {"blocks", value.blocks}, {"finished", value.finished}, {"writing", value.writing},
                        {"requested", value.requested}, {"free", value.free}, {"ownersOne", value.owners_one},
                        {"pickerLastCounts", value.picker_called ? Json{{"finished", value.picker_finished},
                            {"writing", value.picker_writing}, {"requested", value.picker_requested}, {"free", value.picker_free}} : Json(nullptr)},
                        {"ownersTwo", value.owners_two}, {"ownersThreeOrMore", value.owners_three_or_more},
                        {"connectedPeers", value.connected_peers}, {"piecePeers", value.piece_peers},
                        {"eligiblePiecePeers", value.eligible_piece_peers}, {"retainedPiecePeers", value.retained_piece_peers},
                        {"piecePeerRejections", {{"choked", value.piece_peer_rejections[0]}, {"notInteresting", value.piece_peer_rejections[1]},
                            {"queueOver2Desired", value.piece_peer_rejections[2]}, {"parole", value.piece_peer_rejections[3]},
                            {"disconnecting", value.piece_peer_rejections[4]}, {"uploadMode", value.piece_peer_rejections[5]},
                            {"snubbed", value.piece_peer_rejections[6]}}},
                        {"eligibilityMismatches", value.eligibility_mismatches}, {"frontCutoffs", value.front_cutoffs},
                        {"selectedCutoffs", value.selected_cutoffs}, {"outerCutoffsBeforePiece", value.outer_cutoffs_before_piece},
                        {"sameOwnerSent", value.same_owner_sent}, {"sameOwnerUnsent", value.same_owner_unsent},
                        {"noInterestingBlocks", value.no_interesting_blocks}, {"noCandidate", value.no_candidate},
                        {"restrictedIneligible", value.restricted_ineligible}, {"addFailures", value.add_failures},
                        {"admitted", value.admitted}, {"promoted", value.promoted}, {"visited", value.visited},
                        {"pickerCalled", value.picker_called}, {"horizonStoppedBeforePiece", value.horizon_stopped_before_piece},
                        {"noPeersBeforePiece", value.no_peers_before_piece}, {"fullWithoutAllowance", value.full_without_allowance},
                        {"recoveryOnlySkip", value.recovery_only_skip}, {"admissions", std::move(admissions)},
                        {"admissionCapacity", value.sample_capacity}, {"admissionOverwrites", value.admission_overwrites}});
                }
                for (std::size_t n = 0; n < ReadTrace::stage_count; ++n)
                {
                    auto const& stage = summary.stages[n];
                    if (stage.count)
                        stages[ReadTrace::name(static_cast<ReadTrace::Stage>(n))] =
                            { {"count", stage.count}, {"firstSessionMicroseconds", stage.first},
                              {"lastSessionMicroseconds", stage.last}, {"bytes", stage.bytes} };
                }
                for (std::size_t n = 0; n < summary.tail_size; ++n)
                {
                    auto const& event = summary.tail[(summary.tail_next + ReadTrace::tail_capacity - summary.tail_size + n)
                                                     % ReadTrace::tail_capacity];
                    tail.push_back({{"stage", ReadTrace::name(event.stage)}, {"sessionMicroseconds", event.at},
                        {"sequence", event.sequence}, {"traceEpoch", event.trace_epoch}, {"generation", event.generation},
                        {"peer", event.peer ? Json(event.peer) : Json(nullptr)},
                        {"piece", event.piece >= 0 ? Json(event.piece) : Json(nullptr)},
                        {"block", event.block >= 0 ? Json(event.block) : Json(nullptr)}, {"bytes", event.bytes},
                        {"lastSendSequence", event.last_send_sequence ? Json(event.last_send_sequence) : Json(nullptr)},
                        {"lastSendAgeMicroseconds", event.last_send_age >= 0 ? Json(event.last_send_age) : Json(nullptr)},
                        {"sendObservations", event.send_observations}, {"lastSendCanceled", event.last_send_canceled},
                        {"firstObservedSendSequence", event.first_send_sequence ? Json(event.first_send_sequence) : Json(nullptr)},
                        {"firstObservedSendAgeMicroseconds", event.first_send_age >= 0 ? Json(event.first_send_age) : Json(nullptr)},
                        {"sendCancelObservations", event.cancel_observations}, {"sendPayloadObservations", event.payload_observations},
                        {"sendAssociationProtected", event.association_protected}, {"sendAssociationImported", event.association_imported},
                        {"sendHistoryMayBeIncomplete", event.send_history_incomplete}});
                }
                auto const counters = trace_->counters();
                log("slow_read_summary", {{"schema", 1}, {"readId", summary.id}, {"file", summary.file},
                    {"clockAnchor", clock_anchor()},
                    {"offset", summary.offset}, {"result", summary.ended_by_caller ? Json(nullptr) : Json(summary.result)},
                    {"endedByCaller", summary.ended_by_caller}, {"invalidated", summary.invalidated},
                    {"nativeReadElapsedMicroseconds", summary.ended - summary.started},
                    {"readStartedSessionMicroseconds", summary.started}, {"readEndedSessionMicroseconds", summary.ended},
                    {"traceEpoch", summary.trace_epoch}, {"finalGeneration", summary.generation},
                    {"mixedGenerations", summary.generation_changes != 0}, {"generationChanges", summary.generation_changes},
                    {"rangeChanges", summary.range_changes}, {"firstPiece", summary.first_piece}, {"lastPiece", summary.last_piece},
                    {"nativePolls", summary.polls}, {"thresholdMicroseconds", ReadTrace::slow_microseconds},
                    {"totalGateWaitMicroseconds", summary.total_gate_wait},
                    {"maximumGateWaitMicroseconds", summary.maximum_gate_wait},
                    {"gateAcquisitions", summary.gate_acquisitions}, {"gateAbandonedSlices", summary.gate_abandoned_slices},
                    {"stages", std::move(stages)}, {"eventsTail", std::move(tail)},
                    {"schedulerObservations", std::move(scheduler)}, {"schedulerObservationCapacity", summary.scheduler.size()},
                    {"schedulerObservationsOverwritten", summary.scheduler_overwritten}, {"schedulerLateObservationsDropped", counters.scheduler_late},
                    {"schedulerObservationSemantics", "network_thread_pass_start_counts_and_in_pass_decisions_before_send_commit"},
                    {"schedulerAdmissionSemantics", "request_queue_admission_or_promotion_not_wire_send"},
                    {"tailOverwrittenEvents", summary.tail_overwritten}, {"tailCapacity", ReadTrace::tail_capacity},
                    {"historyEarliestSessionMicroseconds", summary.history_earliest >= 0 ? Json(summary.history_earliest) : Json(nullptr)},
                    {"historyWindowMicroseconds", ReadTrace::history_microseconds}, {"prehistoryIsBestEffort", true},
                    {"requestAssignmentObserved", false}, {"socketWriteCompletionObserved", false},
                    {"sendMatchSemantics", "most_recent_same_peer_piece_block_observation_not_wire_request_identity"},
                    {"payloadObservationSemantics", "complete_protocol_payload_before_acceptance_checks"},
                    {"firstSendSemantics", "first_retained_observation_not_proven_first_request"},
                    {"protectedSendCapacity", ReadTrace::protected_capacity}, {"protectedSendBucketCapacity", ReadTrace::protected_ways},
                    {"protectedSendImportAttempted", summary.protected_import_attempted}, {"protectedSendImportIsBestEffort", true},
                    {"protectedSendImports", summary.protected_imports}, {"protectedSendHistoryImports", summary.protected_history_imports},
                    {"protectedSendSharedImports", summary.protected_shared_imports}, {"protectedSendOverflowEvents", summary.protected_overflow},
                    {"protectedPayloadSendMatches", summary.protected_payload_matches},
                    {"requestHistoryOverwrittenAtProtection", summary.request_history_overwritten_at_protection},
                    {"sendPairingOverwrittenAtProtection", summary.send_overwritten_at_protection},
                    {"globalProtectedSendOverflowEvents", counters.protected_overflow},
                    {"payloadSendMatches", summary.payload_send_matches}, {"ambiguousSendMatches", summary.ambiguous_send_matches},
                    {"minimumLastSendAgeMicroseconds", summary.minimum_last_send_age >= 0 ? Json(summary.minimum_last_send_age) : Json(nullptr)},
                    {"maximumLastSendAgeMicroseconds", summary.maximum_last_send_age >= 0 ? Json(summary.maximum_last_send_age) : Json(nullptr)},
                    {"historyOverwrittenEvents", counters.history_overwritten},
                    {"requestHistoryOverwrittenEvents", counters.request_history_overwritten},
                    {"historyOverwrittenAtBegin", summary.history_overwritten_at_begin},
                    {"readSlotsDropped", counters.reads_dropped}, {"summaryQueueDropped", counters.summaries_dropped},
                    {"lateCallbacksDropped", counters.late_callbacks_dropped},
                    {"sendPairingOverwritten", counters.send_pairing_overwritten}, {"payloadWithoutSend", counters.payload_without_send}});
            }
        }
        catch (...) { } // Never fail playback because diagnostic serialization failed.
    }
#ifdef NT_EXTENDED_CONSUMER_TRACE
    // Extended diagnostic builds only. Every request-history record (all four
    // stages, every piece; never filtered to an active read range) is exported
    // by a dense ordinal cursor. Bounded batches are copied under the trace
    // mutex; serialization and file I/O run unlocked on the pump, or in close
    // after protocol producers quiesced. Network callbacks never wait on this
    // file, and export failures are reported without affecting media results.
    struct RequestOrder
    {
        std::ofstream out;
        std::size_t bytes = 0, limit = 0;
        std::uint64_t cursor = 0, lost = 0, rotations = 0, rotation_retries = 0;
        bool failed = false;
        Clock::time_point retry_at{};
        std::array<ReadTrace::Event, 256> batch{};
        std::array<ReadTrace::PeerContext, 256> contexts{}; // paired 1:1 with batch
    };
    enum class OrderWrite { written, deferred, failed };
    static constexpr wchar_t const *request_order_file = L"native-request-order.ndjson";
    static constexpr wchar_t const *request_order_previous_file = L"native-request-order.previous.ndjson";
    // Data rows leave this headroom so the stop row never needs a rotation.
    static constexpr std::size_t request_order_footer_reserve = 1024;
    void open_request_order() noexcept
    {
        try
        {
            request_order_ = std::make_unique<RequestOrder>();
            request_order_->limit = log_limit_;
            std::error_code ec;
            // A reused cache root must not merge an older session's rotation.
            std::filesystem::remove(path_ / request_order_previous_file, ec);
            if (!start_request_order(*request_order_))
                fail_request_order("open");
        }
        catch (...)
        {
            if (request_order_)
                fail_request_order("open");
        }
    }
    void fail_request_order(char const *reason) noexcept
    {
        auto &order = *request_order_;
        if (order.failed)
            return;
        order.failed = true;
        order.out.close();
        try
        {
            log("request_order_failed", {{"reason", reason}, {"cursor", order.cursor}, {"lostTotal", order.lost},
                                         {"rotations", order.rotations}, {"exportComplete", false}});
        }
        catch (...)
        {
        }
    }
    bool start_request_order(RequestOrder &order)
    {
        order.bytes = 0;
        order.out.open(path_ / request_order_file, std::ios::binary | std::ios::trunc);
        if (!order.out)
            return false;
        auto const text = Json({{"event", "request_order_start"}, {"schema", "stremio.request-order.v1"},
                                {"historyCapacity", ReadTrace::request_history_capacity},
                                {"clockAnchor", clock_anchor()},
                                {"semantics", "libtorrent send-buffer observation; not socket/arrival"},
                                {"newRequestStage", "request_send_buffered"}, {"cursor", order.cursor},
                                {"rotation", order.rotations}, {"fileLimitBytes", order.limit},
                                {"peerContextSchema", "stremio.same-peer-near.v1"},
                                {"peerContextScope", "activeDecoderRecoveryLease"},
                                {"peerContextPoint", "postSendBufferAppend_selectedAlreadyInDownloadQueue"},
                                {"peerContextSemantics",
                                 "request_send_buffered rows only, sampled in the same network-thread callback; "
                                 "null: no active lease at sample; valid false: lease/epoch/generation/read changed "
                                 "before append, observations null; null field: unknown; near queue counts need a live "
                                 "picker, exclude timed_out/not_wanted and picker-downloaded blocks, and are scanned "
                                 "only for sends of another piece; firstNearUnsentPosition is unsent-queue order, not "
                                 "admission order; peerHasNear is the peer's advertised bitfield; gate fields are raw "
                                 "peer predicates, not observed picker rejections"}})
                              .dump() + "\n";
        order.out.write(text.data(), static_cast<std::streamsize>(text.size()));
        order.bytes = text.size();
        return bool(order.out);
    }
    OrderWrite rotate_request_order(RequestOrder &order)
    {
        order.out.close();
        if (!order.out)
            return OrderWrite::failed; // buffered rows could not be flushed
        std::error_code ec;
        std::filesystem::remove(path_ / request_order_previous_file, ec);
        std::filesystem::rename(path_ / request_order_file, path_ / request_order_previous_file, ec);
        if (ec)
        {
            // A reader can briefly hold either file. Keep the current rows and
            // retry later; unread records stay in the ring until an overrun,
            // which is then reported as an explicit ordinal gap.
            order.out.open(path_ / request_order_file, std::ios::binary | std::ios::app);
            if (!order.out)
                return OrderWrite::failed;
            ++order.rotation_retries;
            order.retry_at = Clock::now() + std::chrono::milliseconds(250);
            return OrderWrite::deferred;
        }
        ++order.rotations;
        return start_request_order(order) ? OrderWrite::written : OrderWrite::failed;
    }
    OrderWrite write_request_order(RequestOrder &order, char const *text, std::size_t size, bool footer = false)
    {
        if (order.bytes + size + (footer ? 0 : request_order_footer_reserve) > order.limit)
        {
            if (footer)
                return OrderWrite::failed;
            auto const rotated = rotate_request_order(order);
            if (rotated != OrderWrite::written)
                return rotated;
        }
        order.out.write(text, static_cast<std::streamsize>(size));
        if (!order.out)
            return OrderWrite::failed;
        order.bytes += size;
        return OrderWrite::written;
    }
    // Fixed-buffer `,"peerContext":...` suffix of one request_send_buffered row
    // (stremio.same-peer-near.v1), built on the pump; -1 when it cannot fit.
    // -1 sentinels are JSON null (unknown), never false/zero.
    static int peer_context_json(char *out, std::size_t capacity, ReadTrace::PeerContext const &context)
    {
        using State = ReadTrace::PeerContext::State;
        if (context.state == State::none)
            return std::snprintf(out, capacity, ",\"peerContext\":null");
        std::size_t size = 0;
        bool fits = true;
        auto const add = [&](char const *format, auto... values) {
            if (!fits)
                return;
            int const written = std::snprintf(out + size, capacity - size, format, values...);
            fits = written >= 0 && static_cast<std::size_t>(written) < capacity - size;
            if (fits)
                size += static_cast<std::size_t>(written);
        };
        auto const number = [&](char const *name, std::int64_t value) {
            if (value < 0)
                add(",\"%s\":null", name);
            else
                add(",\"%s\":%" PRId64, name, value);
        };
        auto const flag = [&](char const *name, std::int8_t value) {
            add(",\"%s\":%s", name, value < 0 ? "null" : value ? "true" : "false");
        };
        add(",\"peerContext\":{\"valid\":%s,\"readId\":%" PRIu64 ",\"lease\":%" PRIu64 ",\"traceEpoch\":%" PRIu64
            ",\"generation\":%" PRIu64,
            context.state == State::valid ? "true" : "false", context.read_id, context.lease, context.trace_epoch,
            context.generation);
        number("nearPiece", context.near_piece);
        flag("peerHasNear", context.peer_has_near);
        flag("peerChokingUs", context.peer_choking_us);
        flag("nearAllowedFast", context.near_allowed_fast);
        flag("requestAllowedFast", context.request_allowed_fast);
        flag("interesting", context.interesting);
        flag("timeCriticalCanRequest", context.time_critical_can_request);
        number("timeCriticalRejectionMask", context.time_critical_rejection_mask);
        number("sentQueue", context.sent_queue);
        number("unsentQueue", context.unsent_queue);
        number("privateDesiredQueue", context.private_desired_queue);
        number("publicDesiredQueue", context.public_desired_queue);
        number("maxOutRequestQueue", context.max_out_request_queue);
        number("queueMilliseconds", context.queue_milliseconds);
        number("nearBlocks", context.near_blocks);
        number("nearFinished", context.near_finished);
        number("nearWriting", context.near_writing);
        number("nearRequested", context.near_requested);
        number("nearFree", context.near_free);
        flag("nearLocked", context.near_locked);
        number("nearUnsent", context.near_unsent);
        number("firstNearUnsentPosition", context.first_near_unsent_position);
        number("nearUnsentExpired", context.near_unsent_expired);
        number("nearUnsentDownloaded", context.near_unsent_downloaded);
        number("nearSentActive", context.near_sent_active);
        number("nearSentExpired", context.near_sent_expired);
        number("nearSentDownloaded", context.near_sent_downloaded);
        add(",\"queueScanned\":%s}", context.queue_scanned ? "true" : "false");
        return fits ? static_cast<int>(size) : -1;
    }
    void drain_request_order(bool final_drain = false) noexcept
    {
        auto *order = request_order_.get();
        if (!order || order->failed || (!final_drain && Clock::now() < order->retry_at))
            return;
        try
        {
            bool wrote = false;
            auto status = OrderWrite::written;
            char row[2048], context[1280];
            auto const emit = [&](int size) {
                status = size > 0 && size < int(sizeof row)
                             ? write_request_order(*order, row, static_cast<std::size_t>(size))
                             : OrderWrite::failed;
                wrote = wrote || status == OrderWrite::written;
                return status == OrderWrite::written;
            };
            // One full ring per call; a delayed pump resumes from its cursor.
            for (std::size_t pass = 0; status == OrderWrite::written &&
                                       pass <= ReadTrace::request_history_capacity / order->batch.size(); ++pass)
            {
                auto const read = trace_->read_requests(order->cursor, order->batch.data(), order->contexts.data(),
                                                        order->batch.size());
                if (read.lost)
                {
                    auto const maximum = (std::numeric_limits<std::uint64_t>::max)();
                    auto const lost_total = read.lost > maximum - order->lost ? maximum : order->lost + read.lost;
                    // State advances only once the gap row is written; a deferred
                    // row is recomputed later from the unchanged cursor.
                    if (!emit(std::snprintf(row, sizeof row,
                            "{\"event\":\"request_order_gap\",\"lost\":%" PRIu64 ",\"cursorBefore\":%" PRIu64
                            ",\"cursorAfterSkip\":%" PRIu64 ",\"overwrittenTotal\":%" PRIu64 ",\"lostTotal\":%" PRIu64
                            ",\"detectedSessionMicroseconds\":%" PRId64 "}\n",
                            read.lost, read.cursor_before, read.cursor_after_skip, read.overwritten, lost_total,
                            trace_->now())))
                        break;
                    order->lost = lost_total;
                    order->cursor = read.cursor_after_skip;
                }
                for (std::size_t n = 0; n < read.count; ++n)
                {
                    auto const &event = order->batch[n];
                    char peer[24] = "null", piece[16] = "null", block[16] = "null";
                    if (event.peer)
                        std::snprintf(peer, sizeof peer, "%" PRIu64, event.peer);
                    if (event.piece >= 0)
                        std::snprintf(piece, sizeof piece, "%d", event.piece);
                    if (event.block >= 0)
                        std::snprintf(block, sizeof block, "%d", event.block);
                    // Only sent-request rows gain the additive peerContext suffix.
                    context[0] = '\0';
                    if (event.stage == ReadTrace::Stage::request_send_buffered &&
                        peer_context_json(context, sizeof context, order->contexts[n]) < 0)
                    {
                        emit(-1);
                        break;
                    }
                    if (!emit(std::snprintf(row, sizeof row,
                            "{\"event\":\"request_order\",\"ordinal\":%" PRIu64 ",\"sessionMicroseconds\":%" PRId64
                            ",\"sequence\":%" PRIu64 ",\"traceEpoch\":%" PRIu64 ",\"generation\":%" PRIu64
                            ",\"peer\":%s,\"stage\":\"%s\",\"piece\":%s,\"block\":%s,\"bytes\":%d%s}\n",
                            order->cursor, event.at, event.sequence, event.trace_epoch, event.generation, peer,
                            ReadTrace::name(event.stage), piece, block, event.bytes, context)))
                        break;
                    ++order->cursor;
                }
                if (read.count < order->batch.size())
                    break;
            }
            if (wrote && status != OrderWrite::failed)
            {
                order->out.flush();
                if (!order->out)
                    status = OrderWrite::failed;
            }
            if (status == OrderWrite::failed)
                fail_request_order("write");
        }
        catch (...)
        {
            fail_request_order("exception");
        }
    }
    void finish_request_order() noexcept
    {
        auto *order = request_order_.get();
        if (!order)
            return;
        drain_request_order(true);
        try
        {
            auto const probe = trace_->read_requests(order->cursor, nullptr, 0);
            // Retained-but-unwritten records plus any overrun past the cursor.
            auto const unexported = probe.total - probe.cursor_after_skip + probe.lost;
            // Session-wide sent-request context qualification (additive; not loss).
            auto const counters = trace_->counters();
            bool const complete = !order->failed && order->lost == 0 && unexported == 0;
            bool stop_written = false;
            if (!order->failed)
            {
                auto const text = Json({{"event", "request_order_stop"}, {"cursor", order->cursor},
                                        {"total", probe.total}, {"overwritten", probe.overwritten},
                                        {"lostTotal", order->lost}, {"unexported", unexported},
                                        {"rotations", order->rotations}, {"rotationRetries", order->rotation_retries},
                                        {"exportComplete", complete}, {"clockAnchor", clock_anchor()},
                                        {"peerContextsValid", counters.peer_contexts_valid},
                                        {"peerContextsStale", counters.peer_contexts_stale}})
                                      .dump() + "\n";
                stop_written = write_request_order(*order, text.data(), text.size(), true) == OrderWrite::written;
                order->out.close();
                stop_written = stop_written && bool(order->out);
                if (!stop_written)
                    fail_request_order("stop");
            }
            log("request_order_closed", {{"cursor", order->cursor}, {"total", probe.total},
                                         {"overwritten", probe.overwritten}, {"lostTotal", order->lost},
                                         {"unexported", unexported}, {"rotations", order->rotations},
                                         {"rotationRetries", order->rotation_retries}, {"failed", order->failed},
                                         {"stopWritten", stop_written}, {"exportComplete", complete && stop_written},
                                         {"peerContextsValid", counters.peer_contexts_valid},
                                         {"peerContextsStale", counters.peer_contexts_stale}});
        }
        catch (...)
        {
        }
    }
#endif
    void log(std::string const &event, Json fields)
    {
        std::lock_guard<std::mutex> l(log_mutex_);
        if (!fields.is_object())
            fields = Json::object();
        fields["event"] = event;
        fields["elapsed_ms"] = std::chrono::duration_cast<std::chrono::milliseconds>(Clock::now() - start_).count();
        auto text = fields.dump() + "\n";
        if (text.size() > log_limit_)
            text = Json({{"event", "oversized_event_omitted"}, {"bytes", text.size()}}).dump() + "\n";
        if (log_bytes_ + text.size() > log_limit_)
        {
            log_.close();
            std::error_code ec;
            std::filesystem::remove(path_ / L"native-events.previous.ndjson", ec);
            std::filesystem::rename(path_ / L"native-events.ndjson", path_ / L"native-events.previous.ndjson", ec);
            log_.open(path_ / L"native-events.ndjson", std::ios::trunc);
            log_bytes_ = 0;
        }
        log_ << text;
        log_.flush();
        log_bytes_ += text.size();
    }
    Json config_;
    Clock::time_point start_;
    std::filesystem::path path_;
    std::ofstream log_;
    std::mutex log_mutex_;
    std::size_t log_bytes_ = 0, log_limit_ = 0;
    std::shared_ptr<BoundedStore> store_;
    std::shared_ptr<ReadTrace> trace_;
#ifdef NT_EXTENDED_CONSUMER_TRACE
    std::unique_ptr<RequestOrder> request_order_;
#endif
    std::unique_ptr<lt::session> session_;
    lt::add_torrent_params add_;
    lt::torrent_handle handle_;
    std::mutex state_mutex_, source_mutex_, wait_mutex_, hint_mutex_;
    std::condition_variable wait_;
    std::timed_mutex read_mutex_;
    std::once_flag close_once_;
    std::recursive_mutex handle_operations_;
    std::unique_ptr<Rotation> rotation_;
    Json metadata_json_ = {{"ready", false}}, status_ = Json::object();
    bool dht_bootstrap_observed_ = false;
    int dht_fallback_retries_ = 0;
    std::vector<char> blob_;
    std::string error_;
    std::vector<lt::tcp::endpoint> peers_;
    std::set<int> window_;
    std::map<int, Clock::time_point> window_deadlines_;
    std::map<int, Clock::time_point> window_admitted_;
    ReadWaitTracker read_waits_;
    std::mutex recovery_mutex_;
    lt::torrent_handle recovery_handle_;
    int recovery_piece_ = -1, recovery_file_ = -1;
    std::uint64_t recovery_id_ = 0;
    Json wait_diagnostics_ = Json::object();
    std::map<lt::tcp::endpoint, std::int64_t> peer_payload_;
    Clock::time_point transport_sample_at_;
    Clock::time_point critical_wait_log_due_{};
    std::uint64_t transport_epoch_ = 0, observed_request_epoch_ = 0;
    bool transport_sampled_ = false;
    int observed_request_piece_ = -1;
    std::map<int, Clock::time_point> observed_requests_;
    Hint hint_;
    Hint secondary_hint_;
    bool hint_warmed_ = false;
    std::int64_t hint_admitted_bytes_ = 0;
    std::int64_t secondary_admitted_bytes_ = 0;
    std::uint64_t hint_revision_ = 0;
    std::uint64_t applied_region_revision_ = 0;
    bool hint_pending_ = false;
    std::atomic<bool> ready_{false}, closing_{false}, stop_{false}, fatal_{false}, transitioning_{false};
    std::atomic<std::uint64_t> cancel_generation_{0};
    std::atomic<int> selected_{-1};
    std::atomic<std::int64_t> total_wait_ms_{0}, total_disk_ms_{0};
    std::int64_t download_base_ = 0, upload_base_ = 0;
    std::int64_t head_pin_ = 0, tail_pin_ = 0, prefetch_ = 0;
    std::thread pump_;
};

std::mutex registry_mutex;
std::map<std::uint64_t, std::shared_ptr<Engine>> registry;
std::atomic<std::uint64_t> next_token{1};
std::shared_ptr<Engine> get(std::uint64_t token)
{
    std::lock_guard<std::mutex> l(registry_mutex);
    auto it = registry.find(token);
    return it == registry.end() ? nullptr : it->second;
}
int copy(std::string const &text, void *buffer, int cap)
{
    if (cap < 0 || (!buffer && cap))
        return -2;
    if (text.size() >= std::numeric_limits<int>::max())
        return -5;
    int n = static_cast<int>(text.size() + 1);
    if (cap >= n && buffer)
        std::memcpy(buffer, text.c_str(), n);
    return n;
}
// For export catch handlers: failing the session logs and allocates, and no
// exception may cross the C ABI.
void fail_quietly(std::shared_ptr<Engine> const &engine, char const *reason) noexcept
{
    if (!engine) return;
    try { engine->fail(reason); }
    catch (...) { }
}
} // namespace nt
// 2 adds the logical read exports: nt_begin_read, nt_read_at_id, nt_end_read
// and nt_reset_read_waits.
NT_API int NT_CALL nt_version()
{
    return 2;
}
NT_API std::uint64_t NT_CALL nt_create(char const *config)
{
    try
    {
        if (!config || std::strlen(config) > 1024 * 1024)
            return 0;
        auto e = std::make_shared<nt::Engine>(nt::Json::parse(config));
        auto token = nt::next_token.fetch_add(1);
        std::lock_guard<std::mutex> l(nt::registry_mutex);
        nt::registry.emplace(token, std::move(e));
        return token;
    }
    catch (...)
    {
        return 0;
    }
}
NT_API int NT_CALL nt_metadata(std::uint64_t t, void *b, int n)
{
    try
    {
        auto e = nt::get(t);
        return e ? nt::copy(e->metadata().dump(), b, n) : -1;
    }
    catch (...)
    {
        return -5;
    }
}
NT_API int NT_CALL nt_status(std::uint64_t t, void *b, int n)
{
    try
    {
        auto e = nt::get(t);
        return e ? nt::copy(e->status().dump(), b, n) : -1;
    }
    catch (...)
    {
        return -5;
    }
}
NT_API int NT_CALL nt_get_torrent_blob(std::uint64_t t, void *b, int cap)
{
    try
    {
        if (cap < 0 || (!b && cap))
            return -2;
        auto e = nt::get(t);
        if (!e)
            return -1;
        auto blob = e->torrent_blob();
        if (blob.empty())
            return -7;
        if (blob.size() > std::numeric_limits<int>::max())
            return -5;
        int n = static_cast<int>(blob.size());
        if (b && cap >= n)
            std::memcpy(b, blob.data(), n);
        return n;
    }
    catch (...)
    {
        return -5;
    }
}
NT_API int NT_CALL nt_select_file(std::uint64_t t, int f)
{
    try
    {
        auto e = nt::get(t);
        return e ? e->select_file(f) : -1;
    }
    catch (std::invalid_argument const &)
    {
        return -2;
    }
    catch (...)
    {
        return -5;
    }
}
NT_API int NT_CALL nt_read_at(std::uint64_t t, int f, std::int64_t o, void *b, int n, int ms)
{
    std::shared_ptr<nt::Engine> e;
    try
    {
        e = nt::get(t);
        return e ? e->read(f, o, b, n, ms) : -1;
    }
    catch (std::invalid_argument const &)
    {
        return -2;
    }
    catch (std::exception const &error)
    {
        nt::fail_quietly(e, error.what());
        return -6;
    }
    catch (...)
    {
        return -5;
    }
}
NT_API int NT_CALL nt_read_at_id(std::uint64_t t, std::uint64_t id, int f, std::int64_t o, void *b, int n, int ms)
{
    if (!id) return -2;
    std::shared_ptr<nt::Engine> e;
    try
    {
        e = nt::get(t);
        return e ? e->read(f, o, b, n, ms, id) : -1;
    }
    catch (std::invalid_argument const &) { return -2; }
    catch (std::exception const &error)
    {
        nt::fail_quietly(e, error.what());
        return -6;
    }
    catch (...) { return -5; }
}
NT_API void NT_CALL nt_begin_read(std::uint64_t t, std::uint64_t id, int file, std::int64_t offset)
{
    std::shared_ptr<nt::Engine> e;
    try
    {
        e = nt::get(t);
        if (e && id) e->begin_read(id, file, offset);
    }
    catch (std::exception const &error) { nt::fail_quietly(e, error.what()); }
    catch (...) { nt::fail_quietly(e, "Cannot register logical read"); }
}
NT_API void NT_CALL nt_end_read(std::uint64_t t, std::uint64_t id)
{
    try { if (auto e = nt::get(t)) e->end_read(id); }
    catch (...) { }
}
NT_API void NT_CALL nt_reset_read_waits(std::uint64_t t, int file)
{
    try { if (file >= 0) if (auto e = nt::get(t)) e->reset_read_waits(file); }
    catch (...) { }
}
NT_API int NT_CALL nt_buffer(std::uint64_t t, int f, std::int64_t o, std::int64_t target, int schedule, void *b,
                             int cap)
{
    try
    {
        auto e = nt::get(t);
        return e ? nt::copy(e->buffer(f, o, target, schedule != 0).dump(), b, cap) : -1;
    }
    catch (std::invalid_argument const &)
    {
        return -2;
    }
    catch (...)
    {
        return -5;
    }
}
NT_API void NT_CALL nt_cancel(std::uint64_t t)
{
    try
    {
        if (auto e = nt::get(t))
            e->cancel();
    }
    catch (...)
    {
    }
}
NT_API int NT_CALL nt_close(std::uint64_t t)
{
    try
    {
        auto e = nt::get(t);
        if (!e)
            return -1;
        int result = e->close();
        if (result == 0)
        {
            std::lock_guard<std::mutex> l(nt::registry_mutex);
            auto it = nt::registry.find(t);
            if (it != nt::registry.end() && it->second == e)
                nt::registry.erase(it);
        }
        return result;
    }
    catch (...)
    {
        return -5;
    }
}
NT_API int NT_CALL nt_refresh_peers(std::uint64_t t)
{
    try
    {
        auto e = nt::get(t);
        return e ? e->refresh() : -1;
    }
    catch (...)
    {
        return -5;
    }
}
NT_API int NT_CALL nt_update_peers(std::uint64_t t, char const *json)
{
    try
    {
        auto e = nt::get(t);
        return !e ? -1 : (!json ? -2 : e->update_sources(nt::Json::parse(json)));
    }
    catch (...)
    {
        return -2;
    }
}
