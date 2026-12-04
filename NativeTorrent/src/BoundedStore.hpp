#pragma once
#include "ReadTrace.hpp"
#include <Windows.h>
#include <atomic>
#include <condition_variable>
#include <cstdint>
#include <filesystem>
#include <functional>
#include <libtorrent/add_torrent_params.hpp>
#include <libtorrent/error_code.hpp>
#include <libtorrent/file_storage.hpp>
#include <libtorrent/hasher.hpp>
#include <map>
#include <memory>
#include <mutex>
#include <set>
#include <string>
#include <vector>

namespace nt
{
namespace lt = libtorrent;
constexpr std::int64_t maximum_payload_bytes = 2LL * 1024 * 1024 * 1024;
constexpr std::int64_t default_payload_bytes = maximum_payload_bytes;
struct StoreStats
{
    std::int64_t capacity = 0, resident = 0, reserved = 0, evicted_bytes = 0, redownloaded_bytes = 0;
    std::uint64_t epoch = 0, evicted_pieces = 0, redownloaded_pieces = 0, stale_media = 0, stale_upload = 0;
    std::size_t pinned = 0, allocated = 0, slots = 0, active_storages = 0;
};
struct UnfinishedSnapshot
{
    std::map<lt::piece_index_t, lt::bitfield> pieces;
    std::size_t blocks = 0;
    std::int64_t bytes = 0; // Real file bytes only; virtual padding is excluded.
};

// Whole-piece reservations occupy fixed extents in one bounded file. No slot is
// reassigned while a libtorrent storage lifetime exists. All file operations
// are serialized by mutex_, providing the media/disk/hash lease boundary.
class BoundedStore
{
  public:
    using Event = std::function<void(std::string const &, std::string const &)>;
    BoundedStore(std::filesystem::path path, std::int64_t budget, Event event, std::shared_ptr<ReadTrace> trace = {});
    ~BoundedStore();
    void configure(lt::file_storage const &files);
    std::uint64_t attach();
    void detach(std::uint64_t epoch);
    bool wait_detached(std::chrono::milliseconds timeout, std::function<bool()> const &cancel);
    bool reserve(std::set<int> const &demand, std::set<int> const &pins);
    // Only legal after the actual storage lifetime barrier. Returns HAVE bits
    // exclusively for retained, verified pieces. Wanted/pinned partial blocks
    // retain their slots, but remain unavailable until whole-piece verification.
    // A nonnegative floor prefers consumed-prefix victims before ordinary LRU.
    // It adds no reservations; stale/absent hints cannot prevent allocation.
    lt::typed_bitfield<lt::piece_index_t> retire_and_reserve(std::set<int> const &demand, std::set<int> const &pins,
                                                          int eviction_floor = -1);
    lt::typed_bitfield<lt::piece_index_t> verified_bits() const;
    UnfinishedSnapshot unfinished_snapshot() const;
    void validate_resume(lt::typed_bitfield<lt::piece_index_t> const &have,
                         std::map<lt::piece_index_t, lt::bitfield> const &unfinished, bool seed) const;
    void write(std::uint64_t epoch, int piece, int offset, char const *data, int count);
    void read(std::uint64_t epoch, int piece, int offset, char *data, int count, bool verified_only,
              bool media = false);
    lt::sha1_hash hash(std::uint64_t epoch, int piece, lt::span<lt::sha256_hash> v2, bool v1);
    lt::sha256_hash hash2(std::uint64_t epoch, int piece, int offset);
    bool verify(std::uint64_t epoch, int piece);
    void clear_piece(std::uint64_t epoch, int piece);
    bool present(int piece) const;
    // Reserved pieces whose every real block is written but which are not yet
    // published as verified, in ascending order.
    std::vector<int> unverified_complete() const;
    std::int64_t contiguous(int file, std::int64_t offset, std::int64_t target) const;
    std::int64_t available(int file) const;
    StoreStats stats() const;
    lt::file_storage files() const;
    int piece_count() const;
    std::size_t slot_count() const;
    void flush();
    void record_failure(std::string message);
    std::string failure() const;

  private:
    struct Piece
    {
        int slot;
        std::vector<bool> blocks;
        bool verified = false;
        std::uint64_t used = 0;
    };
    void validate_epoch(std::uint64_t epoch, bool media = false);
    bool complete_locked(int piece, Piece const &state) const;
    void read_locked(int piece, int offset, char *data, int count, bool verified_only);
    void reserve_locked(std::set<int> const &pieces);
    std::set<int> combined(std::set<int> const &, std::set<int> const &) const;
    std::int64_t overlap(int piece, int file) const;
    void io(bool write, std::int64_t at, char *data, int count);
    std::int64_t budget_;
    Event event_;
    std::shared_ptr<ReadTrace> trace_;
    mutable std::mutex mutex_;
    std::condition_variable detached_;
    HANDLE file_ = INVALID_HANDLE_VALUE;
    lt::file_storage files_;
    bool configured_ = false;
    int piece_length_ = 0;
    std::uint64_t epoch_ = 0, clock_ = 0;
    std::size_t active_ = 0, slots_ = 0;
    std::map<int, Piece> pieces_;
    std::vector<int> free_;
    std::set<int> pins_, ever_evicted_;
    StoreStats totals_;
    std::string failure_;
};
} // namespace nt
