#pragma once
#include "ReadRegionTracker.hpp"
#include <chrono>
#include <cstdint>
#include <map>
#include <mutex>

namespace nt
{
// One entry belongs to one logical caller, not one bounded native polling call.
// Invalidation fences existing IDs until end(), so a read already running at a
// seek cannot publish an old wait again after the new epoch has started.
class ReadWaitTracker
{
  public:
    using Clock = std::chrono::steady_clock;
    struct Snapshot
    {
        int file = -1, piece = -1;
        std::int64_t offset = 0, milliseconds = 0;
    };
    void begin(std::uint64_t id, int file, std::int64_t offset, bool recovery_registered = false)
    {
        std::lock_guard<std::mutex> guard(mutex_);
        auto found = reads_.find(id);
        // ABI 1 callers have no explicit identity: preserve only consecutive
        // same-position retries. New managed callers always use nonzero IDs.
        if (id == 0 && found != reads_.end() &&
            (found->second.file != file || found->second.offset != offset))
            reads_.erase(found);
        auto inserted = reads_.try_emplace(id, Entry{file, offset});
        if (inserted.second) inserted.first->second.recovery_registered = id != 0 && recovery_registered;
    }
    void waiting(std::uint64_t id, int piece, Clock::time_point now = Clock::now())
    {
        std::lock_guard<std::mutex> guard(mutex_);
        auto found = reads_.find(id);
        if (found == reads_.end() || !found->second.valid) return;
        auto &entry = found->second;
        if (entry.piece < 0) entry.started = now;
        entry.piece = piece;
    }
    void end(std::uint64_t id)
    {
        std::lock_guard<std::mutex> guard(mutex_);
        reads_.erase(id);
    }
    void invalidate(int file = -1)
    {
        std::lock_guard<std::mutex> guard(mutex_);
        for (auto &read : reads_)
            if (file < 0 || read.second.file == file) read.second.valid = false;
        clear_regions_locked(file);
    }
    void clear_regions(int file = -1)
    {
        std::lock_guard<std::mutex> guard(mutex_);
        clear_regions_locked(file);
    }
    int recovery_piece(std::uint64_t id, int selected_file) const
    {
        std::lock_guard<std::mutex> guard(mutex_);
        auto found = reads_.find(id);
        if (found == reads_.end() || !found->second.valid || !found->second.recovery_valid || !found->second.recovery_registered ||
            found->second.file != selected_file) return -1;
        return found->second.piece;
    }
    void clear_recovery(int file = -1)
    {
        std::lock_guard<std::mutex> guard(mutex_);
        for (auto& read : reads_)
            if (file < 0 || read.second.file == file) read.second.recovery_valid = false;
    }
    void completed(std::uint64_t id, int file, std::int64_t absolute_start,
                   std::int64_t absolute_end, int piece_length)
    {
        std::lock_guard<std::mutex> guard(mutex_);
        auto found = reads_.find(id);
        if (found == reads_.end() || !found->second.valid || !found->second.region_valid ||
            found->second.file != file || absolute_start < 0 || absolute_end <= absolute_start || piece_length <= 0)
            return;
        regions_.completed(file, absolute_start, absolute_end, piece_length);
    }
    int eviction_floor(int file) const
    {
        std::lock_guard<std::mutex> guard(mutex_);
        return regions_.floor(file);
    }
    struct EvictionHint { int floor = -1, region_count = 0; };
    EvictionHint eviction_hint(int file) const
    {
        std::lock_guard<std::mutex> guard(mutex_);
        return {regions_.floor(file), regions_.count(file)};
    }
    using Forecast = ReadRegionTracker::Forecast;
    Forecast forecast(int file, std::int64_t hint_start, std::int64_t hint_target,
                      std::int64_t maximum_secondary, std::int64_t file_end) const
    {
        std::lock_guard<std::mutex> guard(mutex_);
        return regions_.forecast(file, hint_start, hint_target, maximum_secondary, file_end);
    }
    std::uint64_t region_revision() const
    {
        std::lock_guard<std::mutex> guard(mutex_);
        return regions_.revision();
    }
    bool current(Forecast const& snapshot) const
    {
        std::lock_guard<std::mutex> guard(mutex_);
        return regions_.current(snapshot);
    }
    Snapshot snapshot(int file = -1, std::int64_t offset = -1, Clock::time_point now = Clock::now()) const
    {
        std::lock_guard<std::mutex> guard(mutex_);
        Snapshot result;
        for (auto const &read : reads_)
        {
            auto const &entry = read.second;
            if (!entry.valid || entry.piece < 0 || (file >= 0 && entry.file != file) ||
                (offset >= 0 && entry.offset != offset)) continue;
            auto elapsed = std::chrono::duration_cast<std::chrono::milliseconds>(now - entry.started).count();
            if (elapsed < 0) elapsed = 0;
            if (result.piece < 0 || elapsed > result.milliseconds)
                result = {entry.file, entry.piece, entry.offset, elapsed};
        }
        return result;
    }
  private:
    struct Entry
    {
        int file;
        std::int64_t offset;
        int piece = -1;
        bool valid = true;
        bool region_valid = true;
        bool recovery_valid = true;
        bool recovery_registered = false;
        Clock::time_point started{};
    };
    mutable std::mutex mutex_;
    std::map<std::uint64_t, Entry> reads_;
    ReadRegionTracker regions_;
    void clear_regions_locked(int file)
    {
        regions_.clear(file);
        // Keep a tombstone until logical end(), including across native retry
        // calls. A completion already in flight at seek/clear cannot recreate
        // the old region after the new playback epoch has started.
        for (auto& read : reads_)
            if (file < 0 || read.second.file == file) read.second.region_valid = false;
    }
};
}
