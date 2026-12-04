#include "BoundedStore.hpp"
#include <algorithm>
#include <cstring>
#include <stdexcept>

namespace nt
{
namespace
{
[[noreturn]] void fail(char const *text)
{
    throw std::runtime_error(text);
}
} // namespace
BoundedStore::BoundedStore(std::filesystem::path path, std::int64_t budget, Event event, std::shared_ptr<ReadTrace> trace)
    : budget_(budget), event_(std::move(event)), trace_(std::move(trace))
{
    if (budget_ < lt::default_block_size || budget_ > maximum_payload_bytes)
        fail("Invalid payload budget");
    std::filesystem::create_directories(path.parent_path());
    CREATEFILE2_EXTENDED_PARAMETERS params{};
    params.dwSize = sizeof(params);
    params.dwFileAttributes = FILE_ATTRIBUTE_NORMAL;
    file_ = CreateFile2(path.c_str(), GENERIC_READ | GENERIC_WRITE, 0, CREATE_ALWAYS, &params);
    if (file_ == INVALID_HANDLE_VALUE)
        fail("Cannot exclusively open bounded payload file");
    LARGE_INTEGER end;
    end.QuadPart = budget_;
    if (!SetFilePointerEx(file_, end, nullptr, FILE_BEGIN) || !SetEndOfFile(file_))
    {
        CloseHandle(file_);
        file_ = INVALID_HANDLE_VALUE;
        fail("Cannot allocate bounded payload file");
    }
}
BoundedStore::~BoundedStore()
{
    if (file_ != INVALID_HANDLE_VALUE)
        CloseHandle(file_);
}
void BoundedStore::configure(lt::file_storage const &f)
{
    std::lock_guard<std::mutex> l(mutex_);
    if (configured_)
    {
        if (f.piece_length() != piece_length_ || f.total_size() != files_.total_size())
            fail("Storage metadata changed");
        return;
    }
    if (f.piece_length() < lt::default_block_size || f.piece_length() > budget_ ||
        f.piece_length() % lt::default_block_size)
        fail("unsupported_piece: piece size cannot fit payload budget");
    files_ = f;
    piece_length_ = f.piece_length();
    slots_ = static_cast<std::size_t>(budget_ / piece_length_);
    for (std::size_t i = 0; i < slots_; ++i)
        free_.push_back(static_cast<int>(slots_ - i - 1));
    configured_ = true;
}
std::uint64_t BoundedStore::attach()
{
    std::lock_guard<std::mutex> l(mutex_);
    if (active_)
        fail("Old storage still attached");
    ++active_;
    return ++epoch_;
}
void BoundedStore::detach(std::uint64_t e)
{
    std::lock_guard<std::mutex> l(mutex_);
    if (e != epoch_ || active_ != 1)
        fail("Storage detach epoch mismatch");
    active_ = 0;
    detached_.notify_all();
}
bool BoundedStore::wait_detached(std::chrono::milliseconds timeout, std::function<bool()> const &cancel)
{
    std::unique_lock<std::mutex> l(mutex_);
    auto end = std::chrono::steady_clock::now() + timeout;
    while (active_)
    {
        if (cancel())
            return false;
        if (detached_.wait_until(l, (std::min)(end, std::chrono::steady_clock::now() +
                                                        std::chrono::milliseconds(20))) == std::cv_status::timeout &&
            std::chrono::steady_clock::now() >= end)
            return false;
    }
    return true;
}
std::set<int> BoundedStore::combined(std::set<int> const &demand, std::set<int> const &pins) const
{
    auto all = demand;
    all.insert(pins.begin(), pins.end());
    for (int p : all)
        if (p < 0 || p >= files_.num_pieces())
            fail("Invalid piece reservation");
    if (all.size() > slots_)
        fail("cache_exhausted: pinned and demanded pieces exceed payload capacity");
    return all;
}
void BoundedStore::reserve_locked(std::set<int> const &all)
{
    for (int p : all)
        if (!pieces_.count(p))
        {
            if (free_.empty())
                fail("Reservation capacity exhausted");
            int slot = free_.back();
            free_.pop_back();
            auto size = files_.piece_size(lt::piece_index_t(p));
            pieces_.emplace(
                p, Piece{slot, std::vector<bool>((size + lt::default_block_size - 1) / lt::default_block_size, false),
                         false, ++clock_});
        }
    for (int p : all)
        pieces_.at(p).used = ++clock_;
}
bool BoundedStore::reserve(std::set<int> const &demand, std::set<int> const &pins)
{
    std::lock_guard<std::mutex> l(mutex_);
    auto all = combined(demand, pins);
    std::size_t need = 0;
    for (int p : all)
        if (!pieces_.count(p))
            ++need;
    if (need > free_.size())
        return false;
    pins_ = pins;
    reserve_locked(all);
    return true;
}
lt::typed_bitfield<lt::piece_index_t> BoundedStore::retire_and_reserve(std::set<int> const &demand,
                                                                       std::set<int> const &pins, int eviction_floor)
{
    std::lock_guard<std::mutex> l(mutex_);
    if (active_)
        fail("Cannot evict before storage lifetime drain");
    auto all = combined(demand, pins);
    pins_ = pins;
    // Preserve useful completed blocks after every old disk callback has drained.
    // They are resumed as unfinished blocks, never as verified HAVE/media data.
    // Dropping partials outside the new window frees space without losing work
    // still needed by the current read, forward window, or pinned ranges.
    for (auto it = pieces_.begin(); it != pieces_.end();)
    {
        if (!it->second.verified && !all.count(it->first))
        {
            free_.push_back(it->second.slot);
            it = pieces_.erase(it);
        }
        else
            ++it;
    }
    std::size_t need = 0;
    for (int p : all)
        if (!pieces_.count(p))
            ++need;
    // Evict a useful batch to avoid a reconnect for every next piece.
    std::size_t const desired = (std::min)(slots_ - all.size(), (std::max)(std::size_t(1), slots_ / 4));
    // Rank the candidates once: pieces behind the eviction floor first, then
    // least recently used, ties in piece order. Rescanning every piece for each
    // victim was O(pieces x victims) under the store mutex and stalled media
    // reads on a 2 GiB cache.
    std::vector<decltype(pieces_)::iterator> candidates;
    for (auto it = pieces_.begin(); it != pieces_.end(); ++it)
        if (!all.count(it->first))
            candidates.push_back(it);
    auto const behind_floor = [eviction_floor](int piece) { return eviction_floor >= 0 && piece < eviction_floor; };
    std::stable_sort(candidates.begin(), candidates.end(), [&](auto const &a, auto const &b) {
        bool const a_past = behind_floor(a->first);
        if (a_past != behind_floor(b->first))
            return a_past;
        return a->second.used < b->second.used;
    });
    for (auto victim : candidates)
    {
        if (free_.size() >= need + desired)
            break;
        int p = victim->first;
        auto bytes = files_.piece_size(lt::piece_index_t(p));
        ++totals_.evicted_pieces;
        totals_.evicted_bytes += bytes;
        ever_evicted_.insert(p);
        if (event_)
            event_("eviction_commit",
                   "\"piece\":" + std::to_string(p) + ",\"generation\":" + std::to_string(epoch_) +
                       ",\"engine_have_after\":false,\"active_storage\":0,\"bytes\":" + std::to_string(bytes));
        free_.push_back(victim->second.slot);
        pieces_.erase(victim);
    }
    reserve_locked(all);
    lt::typed_bitfield<lt::piece_index_t> bits(files_.num_pieces(), false);
    for (auto const &p : pieces_)
        if (p.second.verified)
            bits.set_bit(lt::piece_index_t(p.first));
    return bits;
}
lt::typed_bitfield<lt::piece_index_t> BoundedStore::verified_bits() const
{
    std::lock_guard<std::mutex> l(mutex_);
    lt::typed_bitfield<lt::piece_index_t> bits(files_.num_pieces(), false);
    for (auto const &p : pieces_)
        if (p.second.verified)
            bits.set_bit(lt::piece_index_t(p.first));
    return bits;
}
UnfinishedSnapshot BoundedStore::unfinished_snapshot() const
{
    std::lock_guard<std::mutex> l(mutex_);
    UnfinishedSnapshot result;
    for (auto const &entry : pieces_)
    {
        if (entry.second.verified)
            continue;
        auto const piece = lt::piece_index_t(entry.first);
        lt::bitfield bits(static_cast<int>(entry.second.blocks.size()), false);
        for (int block = 0; block < bits.size(); ++block)
        {
            if (!entry.second.blocks[block])
                continue;
            int const offset = block * lt::default_block_size;
            int const length = (std::min)(lt::default_block_size, files_.piece_size(piece) - offset);
            std::int64_t real_bytes = 0;
            for (auto const &slice : files_.map_block(piece, offset, length))
                if (!files_.pad_file_at(slice.file_index))
                    real_bytes += slice.size;
            // All-pad blocks require no disk bytes and are already handled by
            // libtorrent. Do not turn virtual padding into resume availability.
            if (real_bytes == 0)
                continue;
            bits.set_bit(block);
            ++result.blocks;
            result.bytes += real_bytes;
        }
        if (bits.count())
            result.pieces.emplace(piece, std::move(bits));
    }
    return result;
}
void BoundedStore::validate_resume(lt::typed_bitfield<lt::piece_index_t> const &have,
                                  std::map<lt::piece_index_t, lt::bitfield> const &unfinished, bool seed) const
{
    std::lock_guard<std::mutex> l(mutex_);
    if (seed)
        fail("Seed mode forbidden for bounded storage");
    // An empty HAVE map is valid for a fresh torrent. Nonempty maps must refer
    // to this exact layout, including its last short piece and pad pieces.
    if (!have.empty() && have.size() != files_.num_pieces())
        fail("Resume HAVE size does not match storage");
    for (int i = 0; i < have.size(); ++i)
    {
        auto const found = pieces_.find(i);
        if (have[lt::piece_index_t(i)] && (found == pieces_.end() || !found->second.verified))
            fail("Resume HAVE has absent piece");
    }
    for (auto const &entry : unfinished)
    {
        int const piece = static_cast<int>(entry.first);
        if (piece < 0 || piece >= files_.num_pieces())
            fail("Resume unfinished piece is out of range");
        int const blocks = (files_.piece_size(entry.first) + lt::default_block_size - 1) / lt::default_block_size;
        if (entry.second.size() != blocks)
            fail("Resume unfinished block map has invalid size");
        auto const found = pieces_.find(piece);
        if (found != pieces_.end() && found->second.verified)
            fail("Resume unfinished piece conflicts with verified storage");
        for (int block = 0; block < blocks; ++block)
        {
            if (!entry.second.get_bit(block))
                continue;
            if (found == pieces_.end() || !found->second.blocks[block])
                fail("Resume unfinished block is absent");
            int const offset = block * lt::default_block_size;
            int const length = (std::min)(lt::default_block_size, files_.piece_size(entry.first) - offset);
            auto const slices = files_.map_block(entry.first, offset, length);
            if (std::all_of(slices.begin(), slices.end(), [&](auto const &slice) { return files_.pad_file_at(slice.file_index); }))
                fail("Resume unfinished block contains only virtual padding");
        }
    }
}
void BoundedStore::validate_epoch(std::uint64_t e, bool media)
{
    if (e != epoch_ || active_ != 1)
    {
        if (media)
            ++totals_.stale_media;
        else
            ++totals_.stale_upload;
        fail("Stale storage generation");
    }
}
void BoundedStore::io(bool writing, std::int64_t at, char *data, int count)
{
    if (at < 0 || count < 0 || at + count > budget_)
        fail("Payload file bounds violation");
    LARGE_INTEGER where;
    where.QuadPart = at;
    if (!SetFilePointerEx(file_, where, nullptr, FILE_BEGIN))
        fail("Payload seek failed");
    DWORD done = 0;
    BOOL ok = writing ? WriteFile(file_, data, static_cast<DWORD>(count), &done, nullptr)
                      : ReadFile(file_, data, static_cast<DWORD>(count), &done, nullptr);
    if (!ok || done != static_cast<DWORD>(count))
        fail(writing ? "Payload write failed" : "Payload read failed");
}
void BoundedStore::write(std::uint64_t e, int p, int offset, char const *data, int count)
{
    std::lock_guard<std::mutex> l(mutex_);
    validate_epoch(e);
    auto it = pieces_.find(p);
    if (it == pieces_.end())
        fail("Unreserved piece write rejected");
    int size = files_.piece_size(lt::piece_index_t(p));
    if (offset < 0 || offset >= size || offset % lt::default_block_size || count <= 0 ||
        count > (std::min)(lt::default_block_size, size - offset))
        fail("Invalid block write");
    // Pure v2 transfers omit the alignment padding at the end of a file.
    // A short block is complete only when every omitted byte is a pad byte.
    int expected = (std::min)(lt::default_block_size, size - offset);
    if (count < expected)
        for (auto const &slice : files_.map_block(lt::piece_index_t(p), offset + count, expected - count))
            if (!files_.pad_file_at(slice.file_index))
                fail("Short write omits real file bytes");
    if (it->second.verified)
        fail("Write to verified piece rejected");
    io(true, std::int64_t(it->second.slot) * piece_length_ + offset, const_cast<char *>(data), count);
    it->second.blocks.at(offset / lt::default_block_size) = true;
}
void BoundedStore::read_locked(int p, int offset, char *data, int count, bool verified_only)
{
    if (p < 0 || p >= files_.num_pieces() || offset < 0 || count < 0 ||
        std::int64_t(offset) + count > files_.piece_size(lt::piece_index_t(p)))
        fail("Invalid piece read");
    auto slices = files_.map_block(lt::piece_index_t(p), offset, count);
    // libtorrent advertises authenticated all-pad pieces without downloading
    // or allocating them. Peer/hash reads may synthesize these defined zeros
    // only after the caller has validated the storage epoch and range. Media
    // reads retain the verified-resident requirement below.
    if (!verified_only && std::all_of(slices.begin(), slices.end(),
                                      [&](auto const &slice) { return files_.pad_file_at(slice.file_index); }))
    {
        std::memset(data, 0, count);
        return;
    }
    auto it = pieces_.find(p);
    if (it == pieces_.end())
        fail("Missing piece");
    if (verified_only && !it->second.verified)
        fail("Piece is not verified");
    int cursor = offset;
    char *out = data;
    for (auto const &s : slices)
    {
        int n = static_cast<int>(s.size);
        if (files_.pad_file_at(s.file_index))
            std::memset(out, 0, n);
        else
        {
            int const first = cursor / lt::default_block_size, last = (cursor + n - 1) / lt::default_block_size;
            for (int b = first; b <= last; ++b)
                if (!it->second.blocks.at(b))
                    fail("Missing non-pad block");
            io(false, std::int64_t(it->second.slot) * piece_length_ + cursor, out, n);
        }
        cursor += n;
        out += n;
    }
    it->second.used = ++clock_;
}
void BoundedStore::read(std::uint64_t e, int p, int offset, char *data, int count, bool verified_only, bool media)
{
    std::lock_guard<std::mutex> l(mutex_);
    validate_epoch(e, media);
    read_locked(p, offset, data, count, verified_only);
}
lt::sha1_hash BoundedStore::hash(std::uint64_t e, int p, lt::span<lt::sha256_hash> v2, bool v1)
{
    std::lock_guard<std::mutex> l(mutex_);
    validate_epoch(e);
    lt::hasher h;
    char block[lt::default_block_size];
    int size = files_.piece_size(lt::piece_index_t(p)),
        size2 = v2.empty() ? 0 : files_.piece_size2(lt::piece_index_t(p));
    for (int offset = 0; offset < size; offset += lt::default_block_size)
    {
        int n = (std::min)(lt::default_block_size, size - offset);
        read_locked(p, offset, block, n, false);
        if (v1)
            h.update({block, n});
        if (!v2.empty() && offset < size2)
        {
            int n2 = (std::min)(lt::default_block_size, size2 - offset);
            v2[offset / lt::default_block_size] = lt::hasher256(lt::span<char const>{block, n2}).final();
        }
    }
    return v1 ? h.final() : lt::sha1_hash{};
}
lt::sha256_hash BoundedStore::hash2(std::uint64_t e, int p, int offset)
{
    std::lock_guard<std::mutex> l(mutex_);
    validate_epoch(e);
    char block[lt::default_block_size];
    int n = (std::min)(lt::default_block_size, files_.piece_size2(lt::piece_index_t(p)) - offset);
    if (n <= 0)
        fail("Invalid v2 hash offset");
    read_locked(p, offset, block, n, false);
    return lt::hasher256(lt::span<char const>{block, n}).final();
}
bool BoundedStore::verify(std::uint64_t e, int p)
{
    std::lock_guard<std::mutex> l(mutex_);
    validate_epoch(e);
    auto it = pieces_.find(p);
    if (it == pieces_.end())
        return false;
    if (it->second.verified)
        return false;
    if (!complete_locked(p, it->second))
        fail("Cannot verify an incomplete piece");
    it->second.verified = true;
    // Observe publication while the same mutex still excludes media readers.
    // No I/O or external callbacks are performed by this bounded recorder.
    if (trace_)
        try { trace_->record(ReadTrace::Stage::verified, e, p); }
        catch (...) { }
    if (ever_evicted_.erase(p))
    {
        ++totals_.redownloaded_pieces;
        totals_.redownloaded_bytes += files_.piece_size(lt::piece_index_t(p));
    }
    return true;
}
void BoundedStore::clear_piece(std::uint64_t e, int p)
{
    std::lock_guard<std::mutex> l(mutex_);
    validate_epoch(e);
    auto it = pieces_.find(p);
    if (it != pieces_.end())
    {
        it->second.verified = false;
        std::fill(it->second.blocks.begin(), it->second.blocks.end(), false);
    }
}
bool BoundedStore::present(int p) const
{
    std::lock_guard<std::mutex> l(mutex_);
    auto it = pieces_.find(p);
    return it != pieces_.end() && it->second.verified;
}
std::vector<int> BoundedStore::unverified_complete() const
{
    std::lock_guard<std::mutex> l(mutex_);
    std::vector<int> result;
    for (auto const &[piece, state] : pieces_)
        if (!state.verified && complete_locked(piece, state))
            result.push_back(piece);
    return result;
}
// Every real (non-pad) block of the piece is written.
bool BoundedStore::complete_locked(int p, Piece const &state) const
{
    int cursor = 0;
    for (auto const &slice : files_.map_block(lt::piece_index_t(p), 0, files_.piece_size(lt::piece_index_t(p))))
    {
        int size = static_cast<int>(slice.size);
        if (!files_.pad_file_at(slice.file_index))
            for (int block = cursor / lt::default_block_size; block <= (cursor + size - 1) / lt::default_block_size;
                 ++block)
                if (!state.blocks.at(block))
                    return false;
        cursor += size;
    }
    return true;
}
std::int64_t BoundedStore::overlap(int p, int file) const
{
    auto i = lt::file_index_t(file);
    auto a = std::int64_t(p) * piece_length_, b = a + files_.piece_size(lt::piece_index_t(p));
    return (std::max)(std::int64_t(0), (std::min)(b, files_.file_offset(i) + files_.file_size(i)) -
                                           (std::max)(a, files_.file_offset(i)));
}
std::int64_t BoundedStore::available(int file) const
{
    std::lock_guard<std::mutex> l(mutex_);
    std::int64_t n = 0;
    for (auto const &p : pieces_)
        if (p.second.verified)
            n += overlap(p.first, file);
    return n;
}
std::int64_t BoundedStore::contiguous(int file, std::int64_t offset, std::int64_t target) const
{
    std::lock_guard<std::mutex> l(mutex_);
    auto f = lt::file_index_t(file);
    if (file < 0 || file >= files_.num_files() || offset < 0 || offset >= files_.file_size(f) || target <= 0)
        return 0;
    auto at = files_.file_offset(f) + offset, end = at + (std::min)(target, files_.file_size(f) - offset), start = at;
    while (at < end)
    {
        int p = static_cast<int>(at / piece_length_);
        auto it = pieces_.find(p);
        if (it == pieces_.end() || !it->second.verified)
            break;
        at = (std::min)(end, std::int64_t(p + 1) * piece_length_);
    }
    return at - start;
}
StoreStats BoundedStore::stats() const
{
    std::lock_guard<std::mutex> l(mutex_);
    auto s = totals_;
    s.capacity = budget_;
    s.epoch = epoch_;
    s.pinned = pins_.size();
    s.allocated = pieces_.size();
    s.slots = slots_;
    s.active_storages = active_;
    for (auto const &p : pieces_)
    {
        if (p.second.verified)
            s.resident += files_.piece_size(lt::piece_index_t(p.first));
        else
            s.reserved += piece_length_;
    }
    return s;
}
lt::file_storage BoundedStore::files() const
{
    std::lock_guard<std::mutex> l(mutex_);
    return files_;
}
int BoundedStore::piece_count() const
{
    std::lock_guard<std::mutex> l(mutex_);
    return files_.num_pieces();
}
std::size_t BoundedStore::slot_count() const
{
    std::lock_guard<std::mutex> l(mutex_);
    return slots_;
}
void BoundedStore::flush()
{
    std::lock_guard<std::mutex> l(mutex_);
    if (!FlushFileBuffers(file_))
        fail("Payload flush failed");
}
void BoundedStore::record_failure(std::string message)
{
    std::lock_guard<std::mutex> lock(mutex_);
    if (failure_.empty())
        failure_ = std::move(message);
}
std::string BoundedStore::failure() const
{
    std::lock_guard<std::mutex> lock(mutex_);
    return failure_;
}
} // namespace nt
