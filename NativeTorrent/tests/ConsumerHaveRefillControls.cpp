// Direct controls for the candidate's actual torrent methods and HAVE handler.
// Root builds/runs this target; there is no mirrored refill state machine here.
#include "libtorrent/config.hpp"
#include "libtorrent/add_torrent_params.hpp"
#include "libtorrent/bencode.hpp"
#include "libtorrent/entry.hpp"
#include "libtorrent/error_code.hpp"
#include "libtorrent/alert_types.hpp"
#include "libtorrent/extensions.hpp"
#include "libtorrent/torrent_info.hpp"
#include "libtorrent/torrent_flags.hpp"
#include "libtorrent/aux_/torrent.hpp"
#include "libtorrent/aux_/bt_peer_connection.hpp"
#include "libtorrent/aux_/piece_picker.hpp"
#include "libtorrent/aux_/torrent_peer.hpp"
#include "libtorrent/aux_/socket_type.hpp"
#include "libtorrent/disk_interface.hpp"
#include "session_mock.hpp"
#include <algorithm>
#include <atomic>
#include <cstddef>
#include <cstring>
#include <cstdlib>
#include <cstdio>
#include <functional>
#include <memory>
#include <new>
#include <stdexcept>
#include <string>
#include <vector>
#ifdef _WIN32
#include <malloc.h>
#include <windows.h>
#endif

#if defined(TORRENT_DISABLE_STREAMING) || defined(TORRENT_DISABLE_EXTENSIONS)
#error These runtime controls require streaming/extensions; validate disabled profiles by separate compilation.
#endif

namespace fault {
thread_local bool fail_next = false;
thread_local unsigned failures = 0;
thread_local std::size_t failed_size = 0;
inline bool consume() noexcept {
    if (!fail_next) return false;
    fail_next = false; ++failures; return true;
}
}
// Fault injection exists only in this test executable. A one-shot failure resets
// before throwing, permitting production wrap/error handling to allocate safely.
void* operator new(std::size_t n) {
    if (fault::consume()) { fault::failed_size = n; throw std::bad_alloc(); }
    if (void* p = std::malloc(n ? n : 1)) return p;
    throw std::bad_alloc();
}
void* operator new[](std::size_t n) { return ::operator new(n); }
void operator delete(void* p) noexcept { std::free(p); }
void operator delete[](void* p) noexcept { std::free(p); }
void operator delete(void* p, std::size_t) noexcept { std::free(p); }
void operator delete[](void* p, std::size_t) noexcept { std::free(p); }
void* operator new(std::size_t n, std::align_val_t a) {
    if (fault::consume()) { fault::failed_size = n; throw std::bad_alloc(); }
    void* p = nullptr;
#ifdef _WIN32
    p = _aligned_malloc(n ? n : 1, std::size_t(a));
#else
    if (posix_memalign(&p, std::size_t(a), n ? n : 1) != 0) p = nullptr;
#endif
    if (!p) throw std::bad_alloc();
    return p;
}
void operator delete(void* p, std::align_val_t) noexcept {
#ifdef _WIN32
    _aligned_free(p);
#else
    std::free(p);
#endif
}
void operator delete(void* p, std::size_t, std::align_val_t a) noexcept { ::operator delete(p, a); }

namespace lt = libtorrent;
using lt::piece_index_t;
void require(bool v, char const* why) { if (!v) throw std::runtime_error(why); }

#ifdef _WIN32
namespace fault {
using aligned_malloc_function = void* (__cdecl*)(std::size_t, std::size_t);
std::atomic<aligned_malloc_function> real_aligned_malloc{nullptr};
thread_local bool fail_aligned_next = false;
thread_local unsigned aligned_attempts = 0, aligned_failures = 0;
thread_local std::size_t aligned_failed_size = 0, aligned_failed_alignment = 0;

// Asio 1.91 on MSVC uses _aligned_malloc, not global operator new. This
// executable-only import replacement returns the ordinary allocation-failure
// value; Asio itself throws, and the actual torrent method performs rollback.
void* __cdecl aligned_malloc_probe(std::size_t size, std::size_t alignment) {
    ++aligned_attempts;
    if (fail_aligned_next) {
        fail_aligned_next = false; ++aligned_failures;
        aligned_failed_size = size; aligned_failed_alignment = alignment;
        return nullptr;
    }
    return real_aligned_malloc.load(std::memory_order_acquire)(size, alignment);
}

struct aligned_import_fault final {
    void** slot = nullptr;
    void* original = nullptr;
    DWORD original_protection = 0;
    explicit aligned_import_fault() {
        auto* base = reinterpret_cast<unsigned char*>(GetModuleHandleW(nullptr));
        require(base != nullptr, "test executable image must exist");
        auto* dos = reinterpret_cast<IMAGE_DOS_HEADER*>(base);
        require(dos->e_magic == IMAGE_DOS_SIGNATURE, "valid test PE DOS header required");
        auto* nt = reinterpret_cast<IMAGE_NT_HEADERS*>(base + dos->e_lfanew);
        require(nt->Signature == IMAGE_NT_SIGNATURE, "valid test PE NT header required");
        auto const import = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT];
        require(import.VirtualAddress != 0, "test executable import directory required");
        auto* desc = reinterpret_cast<IMAGE_IMPORT_DESCRIPTOR*>(base + import.VirtualAddress);
        unsigned matches = 0;
        for (; desc->Name; ++desc) {
            if (!desc->OriginalFirstThunk) continue;
            auto* names = reinterpret_cast<IMAGE_THUNK_DATA*>(base + desc->OriginalFirstThunk);
            auto* addresses = reinterpret_cast<IMAGE_THUNK_DATA*>(base + desc->FirstThunk);
            for (; names->u1.AddressOfData; ++names, ++addresses) {
                if (IMAGE_SNAP_BY_ORDINAL(names->u1.Ordinal)) continue;
                auto* name = reinterpret_cast<IMAGE_IMPORT_BY_NAME*>(base + names->u1.AddressOfData);
                if (std::strcmp(reinterpret_cast<char const*>(name->Name), "_aligned_malloc") != 0) continue;
                slot = reinterpret_cast<void**>(&addresses->u1.Function); ++matches;
            }
        }
        require(matches == 1 && slot && *slot, "exactly one real CRT aligned allocator import required");
        original = *slot;
        real_aligned_malloc.store(reinterpret_cast<aligned_malloc_function>(original), std::memory_order_release);
        require(VirtualProtect(slot, sizeof(*slot), PAGE_READWRITE, &original_protection) != 0,
            "test-only allocator import must be temporarily writable");
        InterlockedExchangePointer(reinterpret_cast<PVOID volatile*>(slot), reinterpret_cast<void*>(&aligned_malloc_probe));
        DWORD ignored = 0;
        if (!VirtualProtect(slot, sizeof(*slot), original_protection, &ignored)) {
            InterlockedExchangePointer(reinterpret_cast<PVOID volatile*>(slot), original);
            // An un-restorable protection failure is an explicit terminal test
            // failure, never permission to continue with a modified test image.
            std::abort();
        }
    }
    ~aligned_import_fault() noexcept {
        fail_aligned_next = false;
        if (!slot) return;
        DWORD protection = 0, ignored = 0;
        if (!VirtualProtect(slot, sizeof(*slot), PAGE_READWRITE, &protection)) std::abort();
        InterlockedExchangePointer(reinterpret_cast<PVOID volatile*>(slot), original);
        if (!VirtualProtect(slot, sizeof(*slot), original_protection, &ignored)) std::abort();
    }
    aligned_import_fault(aligned_import_fault const&) = delete;
    aligned_import_fault& operator=(aligned_import_fault const&) = delete;
};
}
#endif

// The frozen session_mock uses disabled_disk_io, which unconditionally invokes
// its posted release/stop callback. The disk interface permits an empty callback
// (force_recheck uses one). Forward every actual operation and supply only that
// missing test-backend dependency; do not bypass the actual lifecycle method.
struct callback_safe_disk final : lt::disk_interface {
    std::unique_ptr<lt::disk_interface> inner;
    unsigned empty_release_calls = 0, check_calls = 0, check_completions = 0;
    explicit callback_safe_disk(std::unique_ptr<lt::disk_interface> p) : inner(std::move(p)) {}
    lt::storage_holder new_torrent(lt::storage_params const& p, std::shared_ptr<void> const& t) override { return inner->new_torrent(p, t); }
    void remove_torrent(lt::storage_index_t i) override { inner->remove_torrent(i); }
    void async_read(lt::storage_index_t i, lt::peer_request const& r, std::function<void(lt::disk_buffer_holder, lt::storage_error const&)> h, lt::disk_job_flags_t f) override { inner->async_read(i, r, std::move(h), f); }
    bool async_write(lt::storage_index_t i, lt::peer_request const& r, char const* b, std::shared_ptr<lt::disk_observer> o, std::function<void(lt::storage_error const&)> h, lt::disk_job_flags_t f) override { return inner->async_write(i, r, b, std::move(o), std::move(h), f); }
    void async_hash(lt::storage_index_t i, lt::piece_index_t p, lt::span<lt::sha256_hash> v, lt::disk_job_flags_t f, std::function<void(lt::piece_index_t, lt::sha1_hash const&, lt::storage_error const&)> h) override { inner->async_hash(i, p, v, f, std::move(h)); }
    void async_hash2(lt::storage_index_t i, lt::piece_index_t p, int o, lt::disk_job_flags_t f, std::function<void(lt::piece_index_t, lt::sha256_hash const&, lt::storage_error const&)> h) override { inner->async_hash2(i, p, o, f, std::move(h)); }
    void async_move_storage(lt::storage_index_t i, std::string p, lt::move_flags_t f, std::function<void(lt::status_t, std::string const&, lt::storage_error const&)> h) override { inner->async_move_storage(i, std::move(p), f, std::move(h)); }
    void async_release_files(lt::storage_index_t i, std::function<void()> h) override {
        if (!h) { ++empty_release_calls; h = [] {}; }
        inner->async_release_files(i, std::move(h));
    }
    void async_check_files(lt::storage_index_t i, lt::add_torrent_params const* p, lt::aux::vector<std::string, lt::file_index_t> links, std::function<void(lt::status_t, lt::storage_error const&)> h) override {
        ++check_calls;
        inner->async_check_files(i, p, std::move(links), [this, h = std::move(h)](lt::status_t s, lt::storage_error const& e) { ++check_completions; h(s, e); });
    }
    void async_stop_torrent(lt::storage_index_t i, std::function<void()> h) override { if (!h) h = [] {}; inner->async_stop_torrent(i, std::move(h)); }
    void async_rename_file(lt::storage_index_t i, lt::file_index_t f, std::string n, std::function<void(std::string const&, lt::file_index_t, lt::storage_error const&)> h) override { inner->async_rename_file(i, f, std::move(n), std::move(h)); }
    void async_delete_files(lt::storage_index_t i, lt::remove_flags_t f, std::function<void(lt::storage_error const&)> h) override { inner->async_delete_files(i, f, std::move(h)); }
    void async_set_file_priority(lt::storage_index_t i, lt::aux::vector<lt::download_priority_t, lt::file_index_t> p, std::function<void(lt::storage_error const&, lt::aux::vector<lt::download_priority_t, lt::file_index_t>)> h) override { inner->async_set_file_priority(i, std::move(p), std::move(h)); }
    void async_clear_piece(lt::storage_index_t i, lt::piece_index_t p, std::function<void(lt::piece_index_t)> h) override { inner->async_clear_piece(i, p, std::move(h)); }
    void update_stats_counters(lt::counters& c) const override { inner->update_stats_counters(c); }
    std::vector<lt::open_file_state> get_status(lt::storage_index_t i) const override { return inner->get_status(i); }
    void abort(bool wait) override { inner->abort(wait); }
    void submit_jobs() override { inner->submit_jobs(); }
    void settings_updated() override { inner->settings_updated(); }
};

namespace libtorrent::aux {
// The production header grants this friend only; it contributes no runtime data.
struct consumer_have_refill_test_access {
    static void prepare(torrent& t) {
        t.need_picker(); t.m_files_checked = true; t.m_connections_initialized = true;
        t.m_paused = false; t.m_session_paused = false;
        t.set_state(torrent_status::downloading); t.added();
    }
    static bool pending(torrent const& t) { return t.m_consumer_have_pending; }
    static int pending_piece(torrent const& t) { return int(t.m_consumer_have_piece); }
    static std::uint64_t revision(torrent const& t) { return t.m_consumer_have_revision; }
    static std::uint64_t pending_revision(torrent const& t) { return t.m_pending_consumer_have_revision; }
    static bool scope(torrent const& t) { return t.consumer_have_refill_scope(); }
    static bool trigger(torrent const& t, int p) { return t.consumer_have_refill_trigger(piece_index_t(p)); }
    static void run(torrent& t) { t.run_consumer_have_refill(); }
    static void priority_erase(torrent& t, int p) {
        aux::vector<download_priority_t, piece_index_t> priorities(64, default_priority);
        priorities[piece_index_t(p)] = dont_download; t.remove_time_critical_pieces(priorities);
    }
    static void erase(torrent& t, int p) { t.remove_time_critical_piece(piece_index_t(p)); }
    static time_point activation(torrent const& t, int p) {
        for (auto const& e : t.m_time_critical_pieces) if (int(e.piece) == p) return e.recovery.activated;
        throw std::runtime_error("missing actual deadline");
    }
    static time_point deadline(torrent const& t, int p) {
        for (auto const& e : t.m_time_critical_pieces) if (int(e.piece) == p) return e.deadline;
        throw std::runtime_error("missing actual deadline");
    }
    static int allowance(torrent const& t, int p, time_point now, int existing = 0) {
        for (auto const& e : t.m_time_critical_pieces) if (int(e.piece) == p) return e.recovery.allowance(existing, e.deadline, now);
        throw std::runtime_error("missing actual deadline");
    }
    static void blocker(torrent& t, int k) {
        switch (k) {
        case 0: t.m_added = false; break;
        case 1: t.m_abort = true; break;
        case 2: t.m_paused = true; break;
        case 3: t.m_session_paused = true; break;
        case 4: t.m_graceful_pause_mode = true; break;
        case 5: t.m_upload_mode = true; break;
        case 6: t.m_error = errors::no_memory; break;
        case 7: t.m_files_checked = false; break;
        case 8: t.m_connections_initialized = false; break;
        case 9: t.m_picker.reset(); break;
        }
    }
    static void connect_for_reserve(torrent& t, peer_connection* p) { t.m_connections.push_back(p); }
    static void disconnect_for_reserve(torrent& t) { t.m_connections.clear(); }
};
}
using A = lt::aux::consumer_have_refill_test_access;

struct count_plugin final : lt::torrent_plugin {
    unsigned starts = 0;
    bool allocation_fault_on_entry = false;
    lt::consumer_recovery_observation_key consumer_recovery_observation_begin(int) noexcept override {
        ++starts;
        if (allocation_fault_on_entry) { allocation_fault_on_entry = false; fault::fail_next = true; }
        return {};
    }
};

lt::add_torrent_params params(bool metadata = true) {
    lt::add_torrent_params p;
    p.flags &= ~lt::torrent_flags::paused; p.flags &= ~lt::torrent_flags::auto_managed;
    p.save_path = ".";
    if (metadata) {
        lt::entry e;
        auto& i = e["info"];
        i["name"] = "consumer-have-refill-native-controls";
        i["piece length"] = 32768; i["length"] = 64 * 32768;
        i["pieces"] = std::string(64 * 20, 'a');
        std::vector<char> b; lt::bencode(std::back_inserter(b), e);
        lt::error_code ec;
        p.ti = std::make_shared<lt::torrent_info>(lt::span<char const>(b), ec, lt::from_span);
        require(!ec, "control metadata must parse");
    } else p.info_hashes = lt::info_hash_t(lt::sha1_hash(std::string(20, 'a').c_str()));
    return p;
}

struct fixture {
    lt::io_context io;
    lt::session_mock session{io};
    std::shared_ptr<count_plugin> observer = std::make_shared<count_plugin>();
    std::shared_ptr<lt::aux::torrent> t;
    callback_safe_disk* disk = nullptr;
    explicit fixture(bool metadata = true) {
        auto safe = std::make_unique<callback_safe_disk>(std::move(session._disk_io));
        disk = safe.get(); session._disk_io = std::move(safe);
        session.mutable_settings().set_bool(lt::settings_pack::close_redundant_connections, false);
        t = std::make_shared<lt::aux::torrent>(session, false, params(metadata));
        if (metadata) A::prepare(*t); else t->added();
        t->add_extension(observer);
    }
    ~fixture() {
        fault::fail_next = false;
        if (t) { A::disconnect_for_reserve(*t); t->abort(); }
        if (io.stopped()) io.restart(); io.poll();
    }
    void drain() { if (io.stopped()) io.restart(); io.poll(); require(!fault::fail_next, "fault was not consumed at intended site"); }
    void deadline(int p, bool enabled = false) {
        t->set_piece_deadline(piece_index_t(p), 0, {});
        if (enabled) t->set_piece_consumer_recovery(piece_index_t(p), true);
    }
    void ready() { deadline(0, true); deadline(1); deadline(2); drain(); require(A::scope(*t), "consumer must be in native scope"); }
    void defer(int p = 1) { t->defer_consumer_have_refill(piece_index_t(p)); }
    void clear_tuple() const {
        require(!A::pending(*t) && A::pending_piece(*t) == -1 && A::pending_revision(*t) == 0, "entire pending tuple must clear");
    }
};

// Real incoming_have implementation, deterministic transport-free peer. Only
// handshake/connection prerequisites are set; outbound writes stay in native bt
// code except INTERESTED, whose wire side effect is irrelevant to ingress tests.
struct test_peer final : lt::aux::bt_peer_connection {
    explicit test_peer(lt::aux::peer_connection_args& a, std::shared_ptr<lt::aux::torrent> const& t)
        : bt_peer_connection(a) {
        m_torrent = t; m_bitfield_received = true; m_have_piece.resize(64, false);
        m_interesting = true; m_peer_choked = true;
    }
    bool in_handshake() const override { return false; }
    void set_disconnecting() { m_disconnecting = true; }
    void set_interesting(bool b) { m_interesting = b; }
    void set_choked(bool b) { m_peer_choked = b; }
    void set_snubbed(bool b) { m_snubbed = b; }
    void set_endgame(bool b) { m_endgame_mode = b; }
    void write_interested() override {}
};

struct peer_fixture {
    fixture f;
    lt::aux::ipv4_peer info{lt::tcp::endpoint(lt::make_address("127.0.0.1"), 27991), false, {}};
    std::shared_ptr<test_peer> p;
    explicit peer_fixture(bool metadata = true) : f(metadata) {
        lt::aux::peer_connection_args a{&f.session, &f.session.settings(), &f.session.stats_counters(),
            &f.session.disk_thread(), &f.io, {}, lt::aux::socket_type(lt::tcp::socket(f.io)),
            info.ip(), &info, {}};
        p = std::make_shared<test_peer>(a, f.t); info.connection = p.get();
    }
    ~peer_fixture() {
        if (p && !p->is_disconnecting()) p->disconnect(lt::errors::stopping_torrent, lt::operation_t::bittorrent);
        p.reset(); f.drain();
    }
};

struct test_case { char const* group; char const* name; std::function<void()> body; };
std::vector<test_case> cases() {
    return {
    {"queue", "actual_post_is_deferred_and_burst_coalesced", [] {
        fixture f; f.ready(); auto d = A::deadline(*f.t, 0); auto a = A::activation(*f.t, 0);
        f.defer(1); require(A::pending(*f.t) && f.observer->starts == 0, "defer must not synchronously schedule");
        f.defer(2); f.defer(1); require(A::pending_piece(*f.t) == 1, "last independent trigger retained");
        f.drain(); f.clear_tuple(); require(f.observer->starts == 1, "one real scheduler entry for burst");
        require(A::deadline(*f.t, 0) == d && A::activation(*f.t, 0) == a, "HAVE must not rebase deadline/consumer activation");
        f.defer(2); f.drain(); require(f.observer->starts == 2, "later burst must be schedulable");
    }},
    {"queue", "false_true_stale_drop", [] {
        fixture f; f.ready(); f.defer(); auto r = A::revision(*f.t);
        f.t->set_piece_consumer_recovery(piece_index_t(0), false);
        f.t->set_piece_consumer_recovery(piece_index_t(0), true);
        require(A::revision(*f.t) != r, "actual false/true must invalidate old scope");
        f.drain(); f.clear_tuple(); require(f.observer->starts == 0, "stale task must not refill a new consumer episode");
    }},
    {"queue", "independent_have_refreshes_stale_pending", [] {
        fixture f; f.ready(); f.defer();
        f.t->set_piece_consumer_recovery(piece_index_t(0), false);
        f.t->set_piece_consumer_recovery(piece_index_t(0), true); f.defer(2);
        require(A::pending_revision(*f.t) == A::revision(*f.t), "fresh HAVE refreshes queued tuple");
        f.drain(); require(f.observer->starts == 1, "refreshed queued task runs exactly once");
    }},
    {"queue", "repeated_true_preserves_episode", [] {
        fixture f; f.ready(); f.defer(); auto r = A::revision(*f.t); auto a = A::activation(*f.t, 0);
        f.t->set_piece_consumer_recovery(piece_index_t(0), true);
        require(A::revision(*f.t) == r && A::activation(*f.t, 0) == a, "idempotent true must preserve native episode");
        f.drain(); require(f.observer->starts == 1, "idempotent true must not stale-drop task");
    }},
    {"queue", "queued_last_trigger_or_consumer_completed_or_unwanted_drops", [] {
        for (int k = 0; k < 4; ++k) {
            fixture f; f.ready(); f.defer(1); f.defer(2);
            auto revision = A::revision(*f.t);
            require(A::pending(*f.t) && A::pending_piece(*f.t) == 2 && f.observer->starts == 0,
                "coalesced actual task must retain latest trigger before dispatch");
            if (k == 0) f.t->picker().piece_flushed(piece_index_t(2));
            if (k == 1) f.t->picker().set_piece_priority(piece_index_t(2), lt::dont_download);
            if (k == 2) f.t->picker().piece_flushed(piece_index_t(0));
            if (k == 3) f.t->picker().set_piece_priority(piece_index_t(0), lt::dont_download);
            require(A::revision(*f.t) == revision,
                "direct native picker state change must test dispatch guards without revision invalidation");
            require(A::trigger(*f.t, 1), "earlier coalesced trigger remains live, missing and wanted");
            f.drain(); f.clear_tuple();
            require(f.observer->starts == 0,
                "queued completed/unwanted latest trigger or consumer must conservatively drop before scheduler");
        }
    }},
    {"queue", "expired_weak_handler_does_not_retain_torrent", [] {
        fixture f; f.ready(); f.defer(); std::weak_ptr<lt::aux::torrent> weak = f.t;
        f.t.reset(); require(weak.expired(), "new posted handler must not retain torrent");
        f.drain(); require(f.observer->starts == 0, "expired weak handler must do nothing");
    }},
    {"lifecycle", "all_deadline_erase_paths_drop_stale", [] {
        for (int k = 0; k < 4; ++k) {
            fixture f; f.ready(); f.defer(); auto r = A::revision(*f.t);
            if (k == 0) f.t->reset_piece_deadline(piece_index_t(1));
            if (k == 1) A::erase(*f.t, 1);
            if (k == 2) f.t->clear_time_critical();
            if (k == 3) A::priority_erase(*f.t, 1);
            require(A::revision(*f.t) != r, "actual deadline erase must invalidate");
            f.drain(); f.clear_tuple(); require(f.observer->starts == 0, "erased deadline task must drop");
        }
    }},
    {"lifecycle", "torrent_session_graceful_pause_and_resume_drop_stale", [] {
        for (int k = 0; k < 2; ++k) {
            fixture f; f.ready(); f.defer(); auto r = A::revision(*f.t);
            if (k == 0) { f.t->set_paused(true); f.t->set_paused(false); }
            if (k == 1) { f.t->set_session_paused(true); f.t->set_session_paused(false); }
            require(A::revision(*f.t) != r, "effective pause must invalidate even after resume");
            f.drain(); f.clear_tuple(); require(f.observer->starts == 0, "pre-pause task must not run after resume");
        }
    }},
    {"lifecycle", "effective_pause_only_idempotent_and_masked_revision", [] {
        fixture f; f.ready(); auto r = A::revision(*f.t);
        f.t->set_paused(false); f.t->set_session_paused(false);
        require(A::revision(*f.t) == r, "idempotent false preserves revision");
        f.defer(); f.t->set_paused(true); auto paused = A::revision(*f.t);
        require(paused != r, "first effective pause invalidates");
        f.defer(2); require(A::pending_revision(*f.t) == r, "fresh HAVE while paused must not refresh old tuple");
        f.t->set_paused(true); f.t->set_session_paused(true);
        require(A::revision(*f.t) == paused, "idempotent and torrent-masked session pause preserve revision");
        f.t->set_paused(false); require(A::revision(*f.t) == paused && f.t->is_paused(), "session masks torrent resume");
        f.t->set_session_paused(false); require(A::revision(*f.t) == paused, "effective resume does not invalidate again");
        f.drain(); f.clear_tuple(); require(f.observer->starts == 0, "pre-pause work stays stale after final resume");
    }},
    {"lifecycle", "actual_graceful_to_regular_no_extra_revision", [] {
        peer_fixture pf; pf.f.ready(); A::connect_for_reserve(*pf.f.t, pf.p.get());
        pf.f.defer(); auto before = A::revision(*pf.f.t);
        pf.f.t->set_paused(true, lt::torrent_handle::graceful_pause);
        auto paused = A::revision(*pf.f.t);
        require(paused != before && pf.f.t->graceful_pause(), "real peer allows initial graceful pause and invalidation");
        pf.f.defer(2); require(A::pending_revision(*pf.f.t) == before, "graceful pause rejects fresh HAVE");
        pf.f.t->set_paused(true);
        require(!pf.f.t->graceful_pause() && A::revision(*pf.f.t) == paused, "graceful-to-regular branch adds no revision");
        pf.f.t->set_paused(false); pf.f.drain(); pf.f.clear_tuple();
        require(pf.f.observer->starts == 0, "initial graceful entry invalidates task across resume");
        A::disconnect_for_reserve(*pf.f.t);
    }},
    {"lifecycle", "upload_on_off_recheck_abort_invalidate", [] {
        for (int k = 0; k < 3; ++k) {
            fixture f; f.ready(); f.defer(); auto r = A::revision(*f.t);
            if (k == 0) { f.t->set_upload_mode(true); f.t->set_upload_mode(false); }
            if (k == 1) f.t->force_recheck();
            if (k == 2) f.t->abort();
            require(A::revision(*f.t) != r, "actual lifecycle transition must invalidate");
            f.drain(); f.clear_tuple(); require(f.observer->starts == 0, "pre-transition task must drop");
            if (k == 1) require(f.disk->empty_release_calls == 1 && f.disk->check_calls == 1 && f.disk->check_completions == 1,
                "actual force_recheck must submit and finish its real disk check after callback dependency is provided");
        }
    }},
    {"lifecycle", "every_scope_guard_clears_actual_dispatch_tuple", [] {
        for (int k = 0; k < 10; ++k) {
            fixture f; f.ready(); f.defer(); A::blocker(*f.t, k);
            f.drain(); f.clear_tuple(); require(f.observer->starts == 0, "blocked dispatch must not enter scheduler");
        }
    }},
    {"have", "actual_accepted_unique_have_then_duplicate", [] {
        peer_fixture pf; pf.f.ready(); pf.p->incoming_have(piece_index_t(1));
        require(pf.p->has_piece(piece_index_t(1)) && A::pending(*pf.f.t), "accepted owned missing wanted deadline HAVE must post");
        pf.f.drain(); require(pf.f.observer->starts == 1, "accepted HAVE drives actual scheduler");
        pf.p->incoming_have(piece_index_t(1)); require(!A::pending(*pf.f.t), "redundant HAVE must not repost");
        pf.f.drain(); require(pf.f.observer->starts == 1, "duplicate must not dispatch");
    }},
    {"have", "actual_invalid_have_never_posts", [] {
        for (int p : {-1, 64}) {
            peer_fixture pf; pf.f.ready(); pf.p->incoming_have(piece_index_t(p));
            require(pf.p->is_disconnecting() && !A::pending(*pf.f.t), "invalid HAVE disconnects without posting");
            pf.f.drain(); require(pf.f.observer->starts == 0, "invalid HAVE must not schedule");
        }
    }},
    {"have", "actual_disconnecting_forecast_disabled_and_irrelevant_have", [] {
        for (int k = 0; k < 4; ++k) {
            peer_fixture pf;
            if (k == 0) { pf.f.ready(); pf.p->set_disconnecting(); }
            if (k == 1) { pf.f.deadline(0); pf.f.deadline(1); pf.f.drain(); }
            if (k == 2) { pf.f.ready(); pf.f.t->set_piece_consumer_recovery(piece_index_t(0), false); }
            if (k == 3) { pf.f.ready(); pf.f.t->reset_piece_deadline(piece_index_t(1)); }
            pf.p->incoming_have(piece_index_t(1)); require(!A::pending(*pf.f.t), "out-of-scope/irrelevant ingress must not post");
            pf.f.drain(); require(pf.f.observer->starts == 0, "out-of-scope ingress must not schedule");
        }
    }},
    {"have", "actual_no_metadata_have_never_posts", [] {
        peer_fixture pf(false); pf.p->incoming_have(piece_index_t(1));
        require(pf.p->has_piece(piece_index_t(1)) && !A::pending(*pf.f.t), "HAVE can update magnet peer bitfield without scheduling");
        pf.f.drain(); require(pf.f.observer->starts == 0, "no-metadata HAVE must not enter scheduler");
    }},
    {"have", "trigger_guards_completed_unwanted_invalid_and_no_deadline", [] {
        fixture f; f.ready();
        f.t->picker().piece_flushed(piece_index_t(1)); f.defer(1); require(!A::pending(*f.t), "completed trigger rejected");
        f.t->picker().set_piece_priority(piece_index_t(2), lt::dont_download); f.defer(2); require(!A::pending(*f.t), "unwanted trigger rejected");
        f.defer(-1); f.defer(64); f.defer(3); require(!A::pending(*f.t), "invalid/no-deadline triggers rejected");
        f.drain(); require(f.observer->starts == 0, "no rejected trigger enters scheduler");
    }},
    {"faults", "actual_post_allocation_failure_rolls_back_and_retry_posts", [] {
        fixture f; f.ready(); bool threw = false;
#ifdef _WIN32
        auto n = fault::aligned_failures; auto calls = fault::aligned_attempts;
        {
            fault::aligned_import_fault scoped;
            fault::fail_aligned_next = true;
            try { f.defer(); } catch (std::bad_alloc const&) { threw = true; }
            fault::fail_aligned_next = false;
        } // Restore the actual import before assertions, drain, or retry.
        require(threw && fault::aligned_failures == n + 1 && fault::aligned_attempts == calls + 1,
            "actual Asio CRT aligned allocation must fail once and throw through post");
        require(fault::aligned_failed_size > 0 && fault::aligned_failed_alignment >= alignof(std::max_align_t),
            "actual handler allocation size/alignment must be recorded");
        std::printf("POST_ALLOCATION_FAULT allocator=_aligned_malloc size=%zu alignment=%zu failures=1 restored=true\n",
            fault::aligned_failed_size, fault::aligned_failed_alignment);
#else
        auto n = fault::failures; fault::fail_next = true;
        try { f.defer(); } catch (std::bad_alloc const&) { threw = true; }
        fault::fail_next = false;
        require(threw && fault::failures == n + 1, "actual non-Windows post allocation fault must be reached");
#endif
        f.clear_tuple(); f.drain(); require(f.observer->starts == 0, "failed post must queue no refill");
        f.defer(); f.drain(); require(f.observer->starts == 1, "retry after actual rollback must work");
    }},
    {"faults", "actual_scheduler_reserve_failure_runs_wrapped_error_path", [] {
        peer_fixture pf; pf.f.ready();
        A::connect_for_reserve(*pf.f.t, pf.p.get());
        auto n = fault::failures; pf.f.observer->allocation_fault_on_entry = true;
        pf.f.defer(); pf.f.drain(); pf.f.clear_tuple();
        require(pf.f.observer->starts == 1 && fault::failures == n + 1, "actual scheduler entry and peers.reserve allocation fault reached");
        require(fault::failed_size == sizeof(lt::aux::peer_connection*), "one-peer scheduler reserve must be the failed allocation");
        require(pf.f.t->is_paused(), "real torrent::wrap must contain scheduler bad_alloc and pause torrent");
        std::vector<lt::alert*> alerts; pf.f.session.alerts().get_all(alerts);
        require(std::any_of(alerts.begin(), alerts.end(), [](lt::alert const* a) { return lt::alert_cast<lt::torrent_error_alert>(a) != nullptr; }),
            "real wrap must publish torrent_error_alert");
        A::disconnect_for_reserve(*pf.f.t);
    }},
    {"policy", "same_consumer_allowance_deadline_and_activation", [] {
        fixture f; f.ready(); auto a = A::activation(*f.t, 0); auto d = A::deadline(*f.t, 0);
        auto now = a + lt::seconds(4); auto allowed = A::allowance(*f.t, 0, now);
        f.defer(); f.drain();
        require(A::activation(*f.t, 0) == a && A::deadline(*f.t, 0) == d && A::allowance(*f.t, 0, now) == allowed,
            "deferred full scheduler must preserve actual consumer allowance inputs and activation");
        require(allowed == 2, "unchanged control recovery allowance cap remains two (three total owners)");
        require(A::allowance(*f.t, 0, now, 3) == 3, "existing allowance argument above recovery cap remains preserved");
    }},
    {"policy", "native_peer_eligibility_and_endgame_desired_queue_unchanged", [] {
        peer_fixture pf; pf.f.ready();
        pf.p->set_interesting(true); pf.p->set_choked(false); require(pf.p->can_request_time_critical(), "eligible native peer baseline");
        pf.p->set_snubbed(true); require(!pf.p->can_request_time_critical(), "snubbed native peer remains excluded");
        pf.p->set_snubbed(false); pf.p->set_choked(true); require(!pf.p->can_request_time_critical(), "choked peer remains excluded");
        pf.p->set_choked(false); pf.p->set_endgame(true); require(pf.p->desired_queue_size() == 1, "existing endgame effective desired queue remains one");
        pf.f.defer(); pf.f.drain();
        require(pf.p->desired_queue_size() == 1 && pf.p->can_request_time_critical(), "defer does not alter peer budget/eligibility");
    }}
    };
}

int main(int argc, char** argv) {
    char const* group = argc == 2 ? argv[1] : "all";
    unsigned passed = 0, failed = 0;
    for (auto const& c : cases()) {
        if (std::string(group) != "all" && std::string(group) != c.group) continue;
        try { c.body(); ++passed; std::printf("PASS %s.%s\n", c.group, c.name); }
        catch (std::exception const& e) { fault::fail_next = false; ++failed; std::printf("FAIL %s.%s: %s\n", c.group, c.name, e.what()); }
        catch (...) { fault::fail_next = false; ++failed; std::printf("FAIL %s.%s: unknown exception\n", c.group, c.name); }
    }
    if (passed + failed == 0) { std::printf("Unknown test group\n"); return 2; }
    std::printf("{\"schema\":\"stremio.consumer-have-refill.native-controls.v1\",\"group\":\"%s\",\"passed\":%u,\"failed\":%u,\"releaseActiveChecks\":true}\n", group, passed, failed);
    return failed ? 1 : 0;
}
